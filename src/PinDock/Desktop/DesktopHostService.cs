using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace PinDock.Desktop;

/// <summary>
/// 纯 Win32 桌面宿主集成（不注入 explorer.exe，兼容 MSIX）：
/// 1. 定位 Progman / WorkerW 中的 SHELLDLL_DefView 与 SysListView32；
/// 2. 将桌面盒子窗口挂靠到桌面层（始终贴底、不进 Alt+Tab、Win+D 显示桌面不最小化）；
/// 3. 安全切换 Windows 原生桌面图标显示/隐藏。
/// </summary>
public static class DesktopHostService
{
    private const int GwlExstyle = -20;
    private const int GwlpHwndParent = -8;
    private const int WsExToolwindow = 0x00000080;
    private const int WsExAppwindow = 0x00040000;
    private const int WsExNoActivate = 0x08000000;

    private const int WmCommand = 0x0111;
    private const int WmWindowPosChanging = 0x0046;
    private const int ToggleDesktopIconsCommand = 0x7402;

    private const uint SwpNosize = 0x0001;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNozorder = 0x0004;
    private const uint SwpNoactivate = 0x0010;
    private static readonly IntPtr HwndBottom = new(1);

    private static readonly uint TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

    public readonly record struct DesktopShellHandles(IntPtr HostWindow, IntPtr DefView, IntPtr ListView);

    public static DesktopShellHandles FindDesktopShellHandles()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                IntPtr listView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
                return new DesktopShellHandles(progman, defView, listView);
            }
        }

        // 壁纸幻灯片或动态壁纸激活时，SHELLDLL_DefView 会迁移到某个 WorkerW 下
        IntPtr foundHost = IntPtr.Zero;
        IntPtr foundDefView = IntPtr.Zero;
        IntPtr foundListView = IntPtr.Zero;

        EnumWindows((hwnd, _) =>
        {
            IntPtr defView = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                foundHost = hwnd;
                foundDefView = defView;
                foundListView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return new DesktopShellHandles(foundHost, foundDefView, foundListView);
    }

    public static bool? AreNativeDesktopIconsVisible()
    {
        var handles = FindDesktopShellHandles();
        if (handles.ListView == IntPtr.Zero)
            return null;
        return IsWindowVisible(handles.ListView);
    }

    /// <summary>
    /// 通过 Explorer 原生命令切换桌面图标可见性。返回是否执行成功。
    /// </summary>
    public static bool SetNativeDesktopIconsVisible(bool visible)
    {
        var handles = FindDesktopShellHandles();
        if (handles.DefView == IntPtr.Zero || handles.ListView == IntPtr.Zero)
            return false;

        bool currentVisible = IsWindowVisible(handles.ListView);
        if (currentVisible == visible)
            return true;

        SendMessage(handles.DefView, WmCommand, (IntPtr)ToggleDesktopIconsCommand, IntPtr.Zero);
        return IsWindowVisible(handles.ListView) == visible;
    }

    /// <summary>
    /// 把 WPF 桌面盒子窗口挂靠到桌面层：保持底部 Z-Order、不出现在 Alt+Tab、Win+D 不最小化。
    /// 返回 IDisposable 用于在窗口关闭时卸载消息钩子。
    /// </summary>
    public static IDisposable AttachToDesktopLayer(Window window, Action? onExplorerRestarted = null)
    {
        var helper = new WindowInteropHelper(window);
        IntPtr hwnd = helper.EnsureHandle();

        ApplyDesktopStylesAndOwner(hwnd);
        SendToBottom(hwnd);

        var source = HwndSource.FromHwnd(hwnd);
        HwndSourceHook hook = (IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WmWindowPosChanging && lParam != IntPtr.Zero)
            {
                var pos = Marshal.PtrToStructure<WindowPos>(lParam);
                pos.hwndInsertAfter = HwndBottom;
                pos.flags &= ~SwpNozorder;
                Marshal.StructureToPtr(pos, lParam, false);
            }
            else if (TaskbarCreatedMessage != 0 && (uint)msg == TaskbarCreatedMessage)
            {
                // explorer.exe 重启后重新挂靠桌面宿主
                ApplyDesktopStylesAndOwner(h);
                SendToBottom(h);
                onExplorerRestarted?.Invoke();
            }

            return IntPtr.Zero;
        };

        source?.AddHook(hook);
        return new HookSubscription(source, hook);
    }

    public static void ReattachOwnerAndBottom(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        ApplyDesktopStylesAndOwner(hwnd);
        SendToBottom(hwnd);
    }

    private static void ApplyDesktopStylesAndOwner(IntPtr hwnd)
    {
        int exStyle = GetWindowLong(hwnd, GwlExstyle);
        exStyle = (exStyle | WsExToolwindow | WsExNoActivate) & ~WsExAppwindow;
        SetWindowLong(hwnd, GwlExstyle, exStyle);

        var handles = FindDesktopShellHandles();
        IntPtr owner = handles.HostWindow != IntPtr.Zero ? handles.HostWindow : FindWindow("Progman", null);
        if (owner != IntPtr.Zero)
        {
            SetWindowLongPtr(hwnd, GwlpHwndParent, owner);
        }
    }

    private static void SendToBottom(IntPtr hwnd)
    {
        SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SwpNomove | SwpNosize | SwpNoactivate);
    }

    /// <summary>
    /// 读取当前光标位置；仅当光标位于真正桌面背景或桌面图标宿主上时返回 true，
    /// 用于把新复制/拖入桌面的文件放到用户落点附近。
    /// </summary>
    public static bool TryGetDesktopCursorPoint(out (int X, int Y) point)
    {
        point = default;
        if (!GetCursorPos(out var nativePoint))
            return false;

        IntPtr hit = WindowFromPoint(nativePoint);
        if (hit == IntPtr.Zero)
            return false;

        var sb = new StringBuilder(64);
        int len = GetClassName(hit, sb, sb.Capacity);
        if (len <= 0)
            return false;

        string cls = sb.ToString(0, len);
        if (cls is not ("Progman" or "WorkerW" or "SHELLDLL_DefView" or "SysListView32"))
            return false;

        point = (nativePoint.X, nativePoint.Y);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    private sealed class HookSubscription(HwndSource? source, HwndSourceHook hook) : IDisposable
    {
        public void Dispose() => source?.RemoveHook(hook);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        => IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
}
