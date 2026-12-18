using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace PinDock;

public sealed class FullscreenWatcher : IDisposable
{
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;

    private readonly Timer timer;
    private volatile bool enabled = true;
    private Func<ScreenRect?>? targetMonitorBounds;
    private int busy;

    public event Action<bool>? Changed;

    public bool IsFullscreen { get; private set; }

    public FullscreenWatcher()
    {
        timer = new Timer(_ => Poll(), null, TimeSpan.FromMilliseconds(800), TimeSpan.FromMilliseconds(800));
    }

    public void Configure(Func<ScreenRect?> targetMonitorBounds)
    {
        this.targetMonitorBounds = targetMonitorBounds;
    }

    public void SetEnabled(bool value)
    {
        enabled = value;
        if (!enabled && IsFullscreen)
        {
            IsFullscreen = false;
            Changed?.Invoke(false);
        }
    }

    public void Dispose() => timer.Dispose();

    private void Poll()
    {
        if (!enabled || Interlocked.Exchange(ref busy, 1) == 1) return;
        try
        {
            if (SHQueryUserNotificationState(out int state) != 0) return;
            bool fullscreen = EvaluateState(state);
            if (fullscreen == IsFullscreen) return;
            IsFullscreen = fullscreen;
            Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke(fullscreen));
        }
        finally { Interlocked.Exchange(ref busy, 0); }
    }

    private bool EvaluateState(int qunsState)
    {
        if (qunsState is not (2 or 3 or 4))
            return false;

        ScreenRect? monitorBounds = targetMonitorBounds?.Invoke();
        if (monitorBounds is not ScreenRect target || target.Width <= 0 || target.Height <= 0)
            return false;

        IntPtr fg = GetForegroundWindow();
        if (EvaluateWindowFullscreen(qunsState, fg, target))
            return true;

        // 当另一个显示器上的全屏应用占据前台时，前台窗口不在 Dock 所在显示器；
        // 继续检查该显示器中心的顶层窗口，避免漏判本屏上仍在显示的全屏应用。
        int centerX = (int)Math.Round(target.X + target.Width / 2);
        int centerY = (int)Math.Round(target.Y + target.Height / 2);
        IntPtr topOnMonitor = GetTopWindowAtPoint(centerX, centerY);
        return topOnMonitor != IntPtr.Zero &&
               topOnMonitor != fg &&
               EvaluateWindowFullscreen(qunsState, topOnMonitor, target);
    }

    private static bool EvaluateWindowFullscreen(int qunsState, IntPtr hwnd, ScreenRect monitorBounds)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        bool visible = IsWindowVisible(hwnd);
        bool minimized = IsIconic(hwnd);
        bool cloaked = DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloakedVal, sizeof(int)) == 0 && cloakedVal != 0;
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        bool ownProcess = pid == (uint)Environment.ProcessId;
        string className = GetWindowClassName(hwnd);
        return EvaluateFullscreenState(
            qunsState,
            hasForeground: true,
            TryGetForegroundRect(hwnd),
            className,
            ownProcess,
            visible,
            minimized,
            cloaked,
            monitorBounds);
    }

    private static IntPtr GetTopWindowAtPoint(int x, int y)
    {
        IntPtr hwnd = WindowFromPoint(new Point32 { X = x, Y = y });
        if (hwnd == IntPtr.Zero)
            return IntPtr.Zero;
        IntPtr root = GetAncestor(hwnd, 2 /* GA_ROOT */);
        return root != IntPtr.Zero ? root : hwnd;
    }

    /// <summary>
    /// 仅当系统处于全屏/演示通知态，且目标显示器上的可见非壳层/非本进程窗口确实覆盖该显示器全屏范围时才避让，
    /// 避免桌面假阳性 QUNS_BUSY 或无窗口时误隐藏自动隐藏触发条。
    /// </summary>
    public static bool EvaluateFullscreenState(
        int qunsState,
        bool hasForeground,
        ScreenRect? foregroundRect,
        string? foregroundClassName,
        bool isForegroundOwnProcess,
        bool isForegroundVisible,
        bool isForegroundMinimized,
        bool isForegroundCloaked,
        ScreenRect? monitorBounds)
    {
        if (qunsState is not (2 or 3 or 4))
            return false;

        if (monitorBounds is not ScreenRect mon || mon.Width <= 0 || mon.Height <= 0)
            return false;

        if (!hasForeground || !isForegroundVisible || isForegroundMinimized || isForegroundCloaked || isForegroundOwnProcess)
            return false;

        if (string.Equals(foregroundClassName, "Progman", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
            return false;

        if (foregroundRect is not ScreenRect fg)
            return false;

        const double tolerance = 2;
        return fg.X <= mon.X + tolerance &&
               fg.Y <= mon.Y + tolerance &&
               fg.X + fg.Width >= mon.X + mon.Width - tolerance &&
               fg.Y + fg.Height >= mon.Y + mon.Height - tolerance;
    }

    /// <summary>实时判断当前前台窗口在 Dock 所在显示器上是否处于最大化或无边框全屏工作态。</summary>
    public static bool IsForegroundMaximizedOrFullscreen(ScreenRect? monitorBounds, ScreenRect? workArea)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
            return false;

        bool visible = IsWindowVisible(fg);
        bool minimized = IsIconic(fg);
        bool zoomed = IsZoomed(fg);
        bool cloaked = DwmGetWindowAttribute(fg, DwmwaCloaked, out int cloakedVal, sizeof(int)) == 0 && cloakedVal != 0;
        _ = GetWindowThreadProcessId(fg, out uint pid);
        bool ownProcess = pid == (uint)Environment.ProcessId;
        string className = GetWindowClassName(fg);

        ScreenRect? fgRect = TryGetForegroundRect(fg);
        return EvaluateMaximizedOrFullscreenState(
            hasForeground: true,
            isZoomed: zoomed,
            fgRect,
            className,
            ownProcess,
            visible,
            minimized,
            cloaked,
            monitorBounds,
            workArea);
    }

    /// <summary>实时判断当前前台窗口是否最大化了 Dock 所在显示器，或窗口区域遮挡了 Dock。</summary>
    public static bool IsForegroundMaximized(ScreenRect? monitorBounds, ScreenRect? workArea, ScreenRect? dockBounds = null)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
            return false;

        bool visible = IsWindowVisible(fg);
        bool minimized = IsIconic(fg);
        bool zoomed = IsZoomed(fg);
        bool cloaked = DwmGetWindowAttribute(fg, DwmwaCloaked, out int cloakedVal, sizeof(int)) == 0 && cloakedVal != 0;
        _ = GetWindowThreadProcessId(fg, out uint pid);
        bool ownProcess = pid == (uint)Environment.ProcessId;
        string className = GetWindowClassName(fg);
        ScreenRect? fgRect = TryGetForegroundRect(fg);
        return EvaluateMaximizedState(
            hasForeground: true,
            isZoomed: zoomed,
            fgRect,
            className,
            ownProcess,
            visible,
            minimized,
            cloaked,
            monitorBounds,
            workArea,
            dockBounds);
    }

    /// <summary>
    /// 标准最大化与窗口遮挡判定：覆盖整块显示器的无边框窗口视为真正全屏，由 AvoidFullscreen 独立处理；
    /// 最大化窗口、覆盖工作区的窗口，以及任意与 Dock 区域重叠的前台窗口都视为需要临时避让的遮挡状态。
    /// </summary>
    public static bool EvaluateMaximizedState(
        bool hasForeground,
        bool isZoomed,
        ScreenRect? foregroundRect,
        string? foregroundClassName,
        bool isForegroundOwnProcess,
        bool isForegroundVisible,
        bool isForegroundMinimized,
        bool isForegroundCloaked,
        ScreenRect? monitorBounds,
        ScreenRect? workArea,
        ScreenRect? dockBounds = null)
    {
        if (monitorBounds is not ScreenRect mon || mon.Width <= 0 || mon.Height <= 0)
            return false;

        if (!hasForeground || !isForegroundVisible || isForegroundMinimized || isForegroundCloaked || isForegroundOwnProcess)
            return false;

        if (string.Equals(foregroundClassName, "Progman", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
            return false;

        if (foregroundRect is not ScreenRect fg || fg.Width <= 0 || fg.Height <= 0)
            return false;

        double centerX = fg.X + fg.Width / 2;
        double centerY = fg.Y + fg.Height / 2;
        if (!mon.Contains(centerX, centerY))
            return false;

        if (isZoomed)
            return true;

        const double monitorTolerance = 2;
        bool coversMonitor = fg.X <= mon.X + monitorTolerance &&
                             fg.Y <= mon.Y + monitorTolerance &&
                             fg.X + fg.Width >= mon.X + mon.Width - monitorTolerance &&
                             fg.Y + fg.Height >= mon.Y + mon.Height - monitorTolerance;
        if (coversMonitor)
            return false;

        var target = workArea is ScreenRect wa && wa.Width > 0 && wa.Height > 0 ? wa : mon;
        const double tolerance = 16;
        bool coversWorkArea = fg.X <= target.X + tolerance &&
                              fg.Y <= target.Y + tolerance &&
                              fg.X + fg.Width >= target.X + target.Width - tolerance &&
                              fg.Y + fg.Height >= target.Y + target.Height - tolerance;
        if (coversWorkArea)
            return true;

        if (dockBounds is not ScreenRect dock || dock.Width <= 0 || dock.Height <= 0)
            return false;

        const double dockPadding = 4;
        return fg.X < dock.X + dock.Width + dockPadding &&
               fg.X + fg.Width > dock.X - dockPadding &&
               fg.Y < dock.Y + dock.Height + dockPadding &&
               fg.Y + fg.Height > dock.Y - dockPadding;
    }

    public static bool EvaluateMaximizedOrFullscreenState(
        bool hasForeground,
        bool isZoomed,
        ScreenRect? foregroundRect,
        string? foregroundClassName,
        bool isForegroundOwnProcess,
        bool isForegroundVisible,
        bool isForegroundMinimized,
        bool isForegroundCloaked,
        ScreenRect? monitorBounds,
        ScreenRect? workArea)
    {
        if (monitorBounds is not ScreenRect mon || mon.Width <= 0 || mon.Height <= 0)
            return false;

        if (!hasForeground || !isForegroundVisible || isForegroundMinimized || isForegroundCloaked || isForegroundOwnProcess)
            return false;

        if (string.Equals(foregroundClassName, "Progman", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(foregroundClassName, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
            return false;

        if (foregroundRect is not ScreenRect fg || fg.Width <= 0 || fg.Height <= 0)
            return false;

        double centerX = fg.X + fg.Width / 2;
        double centerY = fg.Y + fg.Height / 2;
        if (!mon.Contains(centerX, centerY))
            return false;

        if (isZoomed)
            return true;

        var target = workArea is ScreenRect wa && wa.Width > 0 && wa.Height > 0 ? wa : mon;
        const double tolerance = 16;
        return fg.X <= target.X + tolerance &&
               fg.Y <= target.Y + tolerance &&
               fg.X + fg.Width >= target.X + target.Width - tolerance &&
               fg.Y + fg.Height >= target.Y + target.Height - tolerance;
    }

    private static ScreenRect? TryGetForegroundRect(IntPtr hwnd)
    {
        if (DwmGetWindowAttributeRect(hwnd, DwmwaExtendedFrameBounds, out var rect, Marshal.SizeOf<Rect>()) == 0 &&
            rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return new ScreenRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        }
        if (GetWindowRect(hwnd, out rect) && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return new ScreenRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        }
        return null;
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32 { public int X, Y; }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point32 point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int attrValue, int attrSize);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int attr, out Rect rect, int attrSize);
}
