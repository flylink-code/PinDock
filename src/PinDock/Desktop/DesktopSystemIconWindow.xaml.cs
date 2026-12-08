using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace PinDock.Desktop;

/// <summary>
/// 在隐藏原生桌面图标时，以 1:1 原生风格贴附在桌面上保留「此电脑」「回收站」等系统图标。
/// </summary>
public partial class DesktopSystemIconWindow : Window, IDesktopSelectableIcon
{
    private static readonly Brush HoverFill = CreateFrozenBrush(Color.FromArgb(64, 255, 255, 255));
    private static readonly Brush HoverStroke = CreateFrozenBrush(Color.FromArgb(115, 255, 255, 255));
    private static readonly Brush SelectedFill = CreateFrozenBrush(Color.FromArgb(92, 0, 120, 212));
    private static readonly Brush SelectedStroke = CreateFrozenBrush(Color.FromArgb(205, 96, 205, 255));

    private const uint WmRecycleBinNotify = 0x8031;

    private readonly DesktopBoxManager manager;
    private readonly AppController controller;
    private readonly DispatcherTimer? recycleRefreshDebounceTimer;

    private IDisposable? desktopHook;
    private HwndSource? hwndSource;
    private uint recycleNotifyId;
    private bool isDragging;
    private bool isGroupDragging;
    private bool dragMoved;
    private bool marqueeSelected;
    private (int X, int Y) dragStartCursor;
    private ScreenRect dragStartBounds;
    private ScreenRect groupDragOrigin;
    private bool? lastRecycleHasItems;

    public SystemDesktopIconKind Kind { get; }
    public bool IsMarqueeSelected => marqueeSelected;
    public bool IsPositionLocked => false;
    public ScreenRect GetPixelBounds() => NativeWindow.GetPixelBounds(this);

    public void SetMarqueeSelected(bool selected)
    {
        if (marqueeSelected == selected) return;
        marqueeSelected = selected;
        UpdateTileHighlight();
    }

    public void BeginGroupDrag() => groupDragOrigin = NativeWindow.GetPixelBounds(this);

    public void ApplyGroupDragOffset(int dx, int dy) =>
        NativeWindow.MoveTo(this, groupDragOrigin.X + dx, groupDragOrigin.Y + dy);

    public void CommitGroupDragPosition()
    {
        var bounds = NativeWindow.GetPixelBounds(this);
        manager.Workspace.SystemIconPositions[Kind] = new DesktopIconPosition
        {
            X = Math.Round(bounds.X),
            Y = Math.Round(bounds.Y)
        };
        ApplyPosition();
    }

    private void UpdateTileHighlight()
    {
        if (marqueeSelected)
        {
            TileBorder.Background = SelectedFill;
            TileBorder.BorderBrush = SelectedStroke;
        }
        else if (IsMouseOver)
        {
            TileBorder.Background = HoverFill;
            TileBorder.BorderBrush = HoverStroke;
        }
        else
        {
            TileBorder.Background = Brushes.Transparent;
            TileBorder.BorderBrush = Brushes.Transparent;
        }
    }

    public DesktopSystemIconWindow(SystemDesktopIconKind kind, DesktopBoxManager manager, AppController controller)
    {
        Kind = kind;
        this.manager = manager;
        this.controller = controller;

        InitializeComponent();

        if (kind == SystemDesktopIconKind.RecycleBin)
        {
            recycleRefreshDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            recycleRefreshDebounceTimer.Tick += (_, _) =>
            {
                recycleRefreshDebounceTimer.Stop();
                RefreshRecycleIconIfChanged();
            };
        }

        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        desktopHook = DesktopHostService.AttachToDesktopLayer(this, () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                RebindRecycleBinNotify();
                manager.HandleExplorerRestarted();
            });
        });

        if (Kind == SystemDesktopIconKind.RecycleBin)
        {
            hwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            hwndSource?.AddHook(WndProc);
            RebindRecycleBinNotify();
        }

        RefreshVisual();
        ApplyPosition();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        recycleRefreshDebounceTimer?.Stop();
        UnregisterRecycleBinNotify();
        if (hwndSource is not null)
        {
            hwndSource.RemoveHook(WndProc);
            hwndSource = null;
        }
        desktopHook?.Dispose();
        desktopHook = null;
    }

    public void RefreshVisual()
    {
        LabelText.Text = DesktopSystemIconsService.GetDisplayName(Kind, controller.Data.Settings.IsEnglish);
        if (Kind == SystemDesktopIconKind.RecycleBin)
        {
            bool hasItems = DesktopSystemIconsService.HasRecycleBinItems();
            lastRecycleHasItems = hasItems;
            IconImage.Source = DesktopSystemIconsService.LoadRecycleBinIcon(hasItems);
        }
        else
        {
            IconImage.Source = DesktopSystemIconsService.LoadSystemIcon(Kind);
        }
    }

    public void ApplyPosition()
    {
        var monitors = MonitorQuery.All();
        var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];

        if (!manager.Workspace.SystemIconPositions.TryGetValue(Kind, out var pos))
        {
            pos = DesktopSystemIconsService.GetDefaultPosition(Kind, primary.WorkingArea);
            manager.Workspace.SystemIconPositions[Kind] = pos;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        double pixelW = Math.Round(Width * dpi.DpiScaleX);
        double pixelH = Math.Round(Height * dpi.DpiScaleY);

        var targetMon = monitors.FirstOrDefault(m => m.WorkingArea.Contains(pos.X + pixelW / 2, pos.Y + pixelH / 2))
                        ?? primary;
        var work = targetMon.WorkingArea;
        double clampedX = Math.Clamp(pos.X, work.X + 4, Math.Max(work.X + 4, work.X + work.Width - pixelW - 4));
        double clampedY = Math.Clamp(pos.Y, work.Y + 4, Math.Max(work.Y + 4, work.Y + work.Height - pixelH - 4));

        pos.X = Math.Round(clampedX);
        pos.Y = Math.Round(clampedY);
        NativeWindow.MoveTo(this, pos.X, pos.Y);
        DesktopHostService.ReattachOwnerAndBottom(this);
    }

    private void RebindRecycleBinNotify()
    {
        if (Kind != SystemDesktopIconKind.RecycleBin) return;
        UnregisterRecycleBinNotify();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            recycleNotifyId = DesktopSystemIconsService.RegisterRecycleBinChangeNotification(hwnd, WmRecycleBinNotify);
    }

    private void UnregisterRecycleBinNotify()
    {
        if (recycleNotifyId != 0)
        {
            DesktopSystemIconsService.UnregisterChangeNotification(recycleNotifyId);
            recycleNotifyId = 0;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == WmRecycleBinNotify)
        {
            DesktopSystemIconsService.AcknowledgeShellChangeNotification(wParam, lParam);
            if (recycleRefreshDebounceTimer is not null)
            {
                recycleRefreshDebounceTimer.Stop();
                recycleRefreshDebounceTimer.Start();
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void RefreshRecycleIconIfChanged()
    {
        if (!IsLoaded || Kind != SystemDesktopIconKind.RecycleBin) return;
        bool hasItems = DesktopSystemIconsService.HasRecycleBinItems();
        if (lastRecycleHasItems != hasItems)
        {
            lastRecycleHasItems = hasItems;
            IconImage.Source = DesktopSystemIconsService.LoadRecycleBinIcon(hasItems);
        }
    }

    private void TileBorder_MouseEnter(object sender, MouseEventArgs e) => UpdateTileHighlight();

    private void TileBorder_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!isDragging)
            UpdateTileHighlight();
    }

    private void TileBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            LaunchTarget();
            return;
        }

        if (AutoHideController.TryGetCursorPoint(out var cursor))
        {
            isDragging = true;
            dragMoved = false;
            isGroupDragging = manager.BeginGroupDragIfMultiSelected(this);
            dragStartCursor = cursor;
            dragStartBounds = NativeWindow.GetPixelBounds(this);
            TileBorder.CaptureMouse();
            e.Handled = true;
        }
    }

    private void TileBorder_MouseMove(object sender, MouseEventArgs e)
    {
        if (!isDragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag();
            return;
        }

        if (AutoHideController.TryGetCursorPoint(out var cursor))
        {
            int dx = cursor.X - dragStartCursor.X;
            int dy = cursor.Y - dragStartCursor.Y;
            if (!dragMoved && Math.Abs(dx) < 5 && Math.Abs(dy) < 5)
                return;

            dragMoved = true;
            if (isGroupDragging)
                manager.MoveSelectedGroupBy(dx, dy);
            else
                NativeWindow.MoveTo(this, dragStartBounds.X + dx, dragStartBounds.Y + dy);
        }
    }

    private void TileBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (isDragging)
        {
            FinishDrag();
            e.Handled = true;
        }
    }

    private void FinishDrag()
    {
        bool wasGroup = isGroupDragging;
        isDragging = false;
        isGroupDragging = false;
        TileBorder.ReleaseMouseCapture();
        UpdateTileHighlight();

        if (dragMoved)
        {
            if (wasGroup)
            {
                manager.CommitSelectedGroupDrag();
            }
            else
            {
                CommitGroupDragPosition();
                manager.Save();
            }
        }
    }

    private void TileBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = new ContextMenu();

        var miOpen = new MenuItem { Header = T("打开", "Open") };
        miOpen.Click += (_, _) => LaunchTarget();
        menu.Items.Add(miOpen);

        if (Kind == SystemDesktopIconKind.RecycleBin)
        {
            bool hasItems = DesktopSystemIconsService.HasRecycleBinItems();
            if (lastRecycleHasItems != hasItems)
            {
                lastRecycleHasItems = hasItems;
                IconImage.Source = DesktopSystemIconsService.LoadRecycleBinIcon(hasItems);
            }

            var miEmpty = new MenuItem
            {
                Header = T("清空回收站", "Empty Recycle Bin"),
                IsEnabled = hasItems
            };
            miEmpty.Click += (_, _) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                DesktopSystemIconsService.EmptyRecycleBin(hwnd);
                RefreshVisual();
            };
            menu.Items.Add(miEmpty);
        }
        else if (Kind == SystemDesktopIconKind.ThisPc)
        {
            var miProps = new MenuItem { Header = T("系统属性", "System Properties") };
            miProps.Click += (_, _) =>
            {
                try { DesktopSystemIconsService.OpenSystemProperties(); }
                catch (Win32Exception) { }
            };
            menu.Items.Add(miProps);
        }

        menu.Items.Add(new Separator());

        menu.Items.Add(manager.BuildArrangeIconsMenuItem(controller.Data.Settings.IsEnglish));

        var miRemove = new MenuItem { Header = T("不再在桌面保留此系统图标", "Hide this system icon") };
        miRemove.Click += (_, _) => manager.SetSystemIconKept(Kind, false);
        menu.Items.Add(miRemove);

        menu.PlacementTarget = TileBorder;
        menu.IsOpen = true;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (Kind == SystemDesktopIconKind.RecycleBin && e.Data.GetDataPresent(DataFormats.FileDrop))
            e.Effects = DragDropEffects.Move;
        else
            e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (Kind != SystemDesktopIconKind.RecycleBin ||
            !e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] paths ||
            paths.Length == 0)
        {
            return;
        }

        e.Handled = true;
        foreach (string path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                        path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
                else if (File.Exists(path))
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                        path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
            }
        }

        RefreshVisual();
    }

    private void LaunchTarget()
    {
        try
        {
            DesktopSystemIconsService.Launch(Kind);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            MessageBox.Show(
                T($"无法打开“{LabelText.Text}”：{ex.Message}", $"Could not open \"{LabelText.Text}\": {ex.Message}"),
                "PinDock",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private string T(string zh, string en) => I18n.T(controller.Data.Settings, zh, en);

    private static Brush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
