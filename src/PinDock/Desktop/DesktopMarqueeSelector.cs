using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace PinDock.Desktop;

/// <summary>
/// 支持桌面框选高亮与批量拖动的桌面图标接口（微缩文件夹、系统保留图标、独立脱管图标）。
/// </summary>
public interface IDesktopSelectableIcon
{
    ScreenRect GetPixelBounds();
    string SortDisplayName { get; }
    int SortItemCount { get; }
    bool IsMarqueeSelected { get; }
    bool IsPositionLocked { get; }
    void SetMarqueeSelected(bool selected);
    void BeginGroupDrag();
    void ApplyGroupDragOffset(int dx, int dy);
    void CommitGroupDragPosition(IReadOnlySet<IDesktopSelectableIcon>? ignoreOverlapIcons = null);
    void MoveAndCommitPosition(double x, double y);
}

/// <summary>
/// 当隐藏系统原生桌面图标时（Explorer 的 SysListView32 随之隐藏导致原生蓝框失效），
/// 以无全局钩子的轻量级方式恢复桌面空白处左键拖框选择：
/// - 仅在鼠标按下命中真正空桌面（Progman / WorkerW / SHELLDLL_DefView）时激活；
/// - 绘制 Windows 11 风格半透明蓝框（点击穿透，不抢焦点）；
/// - 实时高亮框内所有微缩文件夹、保留系统图标与独立桌面图标，并支持整组批量拖动。
/// </summary>
public sealed class DesktopMarqueeSelector : IDisposable
{
    private const int VkLbutton = 0x01;
    private const int VkEscape = 0x1B;
    private const int GaRoot = 2;
    private const int GwlExstyle = -20;
    private const int WsExTransparent = 0x00000020;

    private readonly DesktopBoxManager manager;
    private readonly DispatcherTimer pollTimer;
    private Window? marqueeWindow;
    private IDisposable? desktopHook;

    private bool enabled;
    private bool wasLeftDown;
    private bool trackingDesktopDrag;
    private bool marqueeVisible;
    private (int X, int Y) startPoint;
    private bool disposed;

    public DesktopMarqueeSelector(DesktopBoxManager manager)
    {
        this.manager = manager;
        pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };
        pollTimer.Tick += OnPollTick;
    }

    public void SetEnabled(bool active)
    {
        if (disposed || enabled == active) return;
        enabled = active;
        if (active)
        {
            wasLeftDown = IsKeyDown(VkLbutton);
            trackingDesktopDrag = false;
            HideMarquee();
            pollTimer.Start();
        }
        else
        {
            pollTimer.Stop();
            trackingDesktopDrag = false;
            HideMarquee();
            manager.ClearMarqueeSelection();
        }
    }

    public static bool RectsIntersect(ScreenRect a, ScreenRect b) =>
        a.X < b.X + b.Width &&
        a.X + a.Width > b.X &&
        a.Y < b.Y + b.Height &&
        a.Y + a.Height > b.Y;

    public static ScreenRect BuildSelectionRect((int X, int Y) p1, (int X, int Y) p2)
    {
        double left = Math.Min(p1.X, p2.X);
        double top = Math.Min(p1.Y, p2.Y);
        double width = Math.Max(2, Math.Abs(p2.X - p1.X));
        double height = Math.Max(2, Math.Abs(p2.Y - p1.Y));
        return new ScreenRect(left, top, width, height);
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (disposed || !enabled) return;

        if (manager.HasMarqueeSelection && IsKeyDown(VkEscape))
        {
            manager.ClearMarqueeSelection();
        }

        bool leftDown = IsKeyDown(VkLbutton);

        if (leftDown && !wasLeftDown)
        {
            if (manager.IsContextMenuOpen)
            {
                wasLeftDown = leftDown;
                return;
            }

            if (AutoHideController.TryGetCursorPoint(out var pt))
            {
                if (IsEmptyDesktopWallpaperPoint(pt))
                {
                    trackingDesktopDrag = true;
                    marqueeVisible = false;
                    startPoint = pt;
                    pollTimer.Interval = TimeSpan.FromMilliseconds(16);
                }
                else if (manager.HasMarqueeSelection && !manager.IsPointInsideSelectableIcon(pt))
                {
                    manager.ClearMarqueeSelection();
                }
            }
        }
        else if (trackingDesktopDrag && leftDown)
        {
            if (AutoHideController.TryGetCursorPoint(out var pt))
            {
                int dx = pt.X - startPoint.X;
                int dy = pt.Y - startPoint.Y;
                if (!marqueeVisible && (Math.Abs(dx) >= 6 || Math.Abs(dy) >= 6))
                {
                    marqueeVisible = true;
                    EnsureMarqueeWindow();
                    marqueeWindow!.Show();
                    DesktopHostService.ReattachOwnerAndBottom(marqueeWindow);
                }

                if (marqueeVisible && marqueeWindow is not null)
                {
                    var rect = BuildSelectionRect(startPoint, pt);
                    NativeWindow.SetBounds(marqueeWindow, rect);
                    manager.UpdateMarqueeSelection(rect);
                }
            }
        }
        else if (trackingDesktopDrag && !leftDown)
        {
            if (marqueeVisible)
            {
                HideMarquee();
            }
            else
            {
                manager.ClearMarqueeSelection();
            }
            trackingDesktopDrag = false;
            pollTimer.Interval = TimeSpan.FromMilliseconds(24);
        }

        wasLeftDown = leftDown;
    }

    private void EnsureMarqueeWindow()
    {
        if (marqueeWindow is not null) return;

        var fill = new SolidColorBrush(Color.FromArgb(54, 0, 120, 212));
        fill.Freeze();
        var stroke = new SolidColorBrush(Color.FromArgb(205, 0, 120, 212));
        stroke.Freeze();

        var win = new Window
        {
            Title = "PinDock Desktop Marquee",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Topmost = false,
            IsHitTestVisible = false,
            Width = 2,
            Height = 2,
            Content = new Border
            {
                Background = fill,
                BorderBrush = stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                IsHitTestVisible = false
            }
        };

        win.SourceInitialized += (_, _) =>
        {
            desktopHook = DesktopHostService.AttachToDesktopLayer(win);
            IntPtr hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int ex = GetWindowLong(hwnd, GwlExstyle);
                SetWindowLong(hwnd, GwlExstyle, ex | WsExTransparent);
            }
        };

        marqueeWindow = win;
    }

    private void HideMarquee()
    {
        marqueeVisible = false;
        if (marqueeWindow is not null && marqueeWindow.IsVisible)
            marqueeWindow.Hide();
    }

    private static bool IsEmptyDesktopWallpaperPoint((int X, int Y) pt)
    {
        IntPtr hit = WindowFromPoint(new NativePoint { X = pt.X, Y = pt.Y });
        if (hit == IntPtr.Zero) return false;

        string cls = GetWindowClassName(hit);
        if (cls is "Progman" or "WorkerW" or "SHELLDLL_DefView")
            return true;

        if (cls == "SysListView32")
        {
            IntPtr root = GetAncestor(hit, GaRoot);
            string rootCls = root != IntPtr.Zero ? GetWindowClassName(root) : "";
            return rootCls is "Progman" or "WorkerW";
        }

        return false;
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }

    private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        pollTimer.Stop();
        desktopHook?.Dispose();
        desktopHook = null;
        if (marqueeWindow is not null)
        {
            marqueeWindow.Close();
            marqueeWindow = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
