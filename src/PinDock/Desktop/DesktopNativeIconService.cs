using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PinDock.Desktop;

/// <summary>
/// 通过 Explorer 桌面视图的公开 Shell COM 接口（IShellWindows → IFolderView / IFolderView2）
/// 读取并移动桌面原生图标位置，实现“保留原生桌面、仅把被分类盒子接管的图标移到屏外”。
/// 全程在 PinDock 进程内以 STA 调用，不注入 explorer.exe。
/// </summary>
public sealed class DesktopNativeIconService
{
    public const int ParkX = 30000;
    public const int ParkY = 30000;
    public const int ParkedThreshold = 20000;
    public const uint FwfAutoArrange = 0x1;
    public const uint FwfSnapToGrid = 0x4;
    public const uint BlockingFlags = FwfAutoArrange | FwfSnapToGrid;

    private const int SwcDesktop = 8;
    private const int SwfoNeedDispatch = 1;
    private const uint SvgioAllView = 2;
    private const uint SvsiPositionItem = 0x80;

    private static readonly Guid ClsidShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SidSTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    public static bool IsParked((int X, int Y) position) =>
        position.X >= ParkedThreshold && position.Y >= ParkedThreshold;

    public bool TryGetPositions(out Dictionary<string, (int X, int Y)> positions)
    {
        positions = new Dictionary<string, (int X, int Y)>(StringComparer.OrdinalIgnoreCase);
        var view = TryGetView();
        if (view is null) return false;

        try
        {
            view.ItemCount(SvgioAllView, out int count);
            var pathBuffer = new StringBuilder(1024);
            for (int i = 0; i < count; i++)
            {
                IntPtr pidl;
                try { view.Item(i, out pidl); }
                catch (COMException) { continue; }
                if (pidl == IntPtr.Zero) continue;

                try
                {
                    pathBuffer.Clear();
                    if (!SHGetPathFromIDListW(pidl, pathBuffer) || pathBuffer.Length == 0)
                        continue;
                    view.GetItemPosition(pidl, out POINT point);
                    positions[pathBuffer.ToString()] = (point.X, point.Y);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pidl);
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(view);
        }
    }

    internal bool TryReparkIcons(IEnumerable<string> paths)
    {
        if (!TryGetPositions(out var current)) return false;
        var moves = paths.Where(path => current.TryGetValue(path, out var pos) && !IsParked(pos))
            .Select(path => (Path: path, X: ParkX, Y: ParkY)).ToList();
        if (moves.Count == 0) return true;
        int reparked = moves.Count;
        AppendSortMoves(current, moves);
        if (!TrySetPositions(moves)) return false;
        CrashLog.Report($"Desktop.Repark count={reparked} compacted={moves.Count - reparked}", null);
        return true;
    }

    internal static void AppendSortMoves(Dictionary<string, (int X, int Y)> current,
        List<(string Path, int X, int Y)> moves)
    {
        if (moves.Count < 2) return;
        var list = DesktopHostService.FindDesktopShellHandles().ListView;
        var origin = new NativePoint();
        if (list == IntPtr.Zero || !ScreenToClient(list, ref origin)) return;
        var monitors = MonitorQuery.All().OrderByDescending(m => m.IsPrimary).Select(m =>
            new ScreenRect(m.Bounds.X + origin.X, m.Bounds.Y + origin.Y, m.Bounds.Width, m.Bounds.Height)).ToArray();
        var vacated = moves.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        moves.AddRange(PlanSortMoves(current, vacated, monitors));
    }

    // Explorer 按列从上到下排布。仅复用文件图标实际占过的格子，虚拟系统图标不参与。
    internal static IEnumerable<(string Path, int X, int Y)> PlanSortMoves(
        IReadOnlyDictionary<string, (int X, int Y)> current, IReadOnlySet<string> vacated,
        IReadOnlyList<ScreenRect> monitors)
    {
        // 局部位置变化时其余接管项仍在屏外，不应打乱用户手动摆放的图标。
        if (vacated.Count < 2 || current.Values.Any(IsParked)) yield break;
        foreach (var monitor in monitors)
        {
            var slots = current.Where(p => !IsParked(p.Value) && monitor.Contains(p.Value.X, p.Value.Y))
                .OrderBy(p => p.Value.X).ThenBy(p => p.Value.Y).ToArray();
            if (slots.Select(p => p.Value).Distinct().Count() != slots.Length) continue;
            int next = 0;
            foreach (var item in slots)
            {
                if (vacated.Contains(item.Key)) continue;
                var target = slots[next++].Value;
                if (target != item.Value) yield return (item.Key, target.X, target.Y);
            }
        }
    }

    public bool TrySetPositions(IReadOnlyList<(string Path, int X, int Y)> moves)
    {
        if (moves.Count == 0) return true;
        var wanted = new Dictionary<string, (int X, int Y)>(StringComparer.OrdinalIgnoreCase);
        foreach (var move in moves)
            wanted[move.Path] = (move.X, move.Y);
        var view = TryGetView();
        if (view is null) return false;

        var matchedPidls = new List<IntPtr>();
        var points = new List<(int X, int Y)>();
        IntPtr pidlArray = IntPtr.Zero;
        IntPtr pointArray = IntPtr.Zero;
        try
        {
            view.ItemCount(SvgioAllView, out int count);
            var pathBuffer = new StringBuilder(1024);
            for (int i = 0; i < count; i++)
            {
                IntPtr pidl;
                try { view.Item(i, out pidl); }
                catch (COMException) { continue; }
                if (pidl == IntPtr.Zero) continue;

                try
                {
                    pathBuffer.Clear();
                    if (!SHGetPathFromIDListW(pidl, pathBuffer) ||
                        !wanted.TryGetValue(pathBuffer.ToString(), out var target))
                        continue;
                    matchedPidls.Add(pidl);
                    pidl = IntPtr.Zero;
                    points.Add(target);
                }
                finally
                {
                    if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
                }
            }

            if (matchedPidls.Count == 0)
                return false;

            pidlArray = Marshal.AllocHGlobal(IntPtr.Size * matchedPidls.Count);
            pointArray = Marshal.AllocHGlobal(8 * matchedPidls.Count);
            for (int i = 0; i < matchedPidls.Count; i++)
            {
                Marshal.WriteIntPtr(pidlArray, i * IntPtr.Size, matchedPidls[i]);
                Marshal.WriteInt32(pointArray, i * 8, points[i].X);
                Marshal.WriteInt32(pointArray, i * 8 + 4, points[i].Y);
            }

            view.SelectAndPositionItems((uint)matchedPidls.Count, pidlArray, pointArray, SvsiPositionItem);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            foreach (IntPtr pidl in matchedPidls)
                Marshal.FreeCoTaskMem(pidl);
            if (pidlArray != IntPtr.Zero) Marshal.FreeHGlobal(pidlArray);
            if (pointArray != IntPtr.Zero) Marshal.FreeHGlobal(pointArray);
            Marshal.ReleaseComObject(view);
        }
    }

    /// <summary>
    /// 将桌面图标放到指定屏幕像素坐标（左上角）。用于拖出整理后把原生图标放回落点。
    /// </summary>
    public bool TrySetScreenTopLeft(string path, int screenX, int screenY)
    {
        var handles = DesktopHostService.FindDesktopShellHandles();
        if (handles.ListView == IntPtr.Zero) return false;

        var clientPoint = new NativePoint { X = screenX, Y = screenY };
        if (!ScreenToClient(handles.ListView, ref clientPoint)) return false;
        return TrySetPositions([(path, clientPoint.X, clientPoint.Y)]);
    }

    public bool TryGetFolderFlags(out uint flags)
    {
        flags = 0;
        var view = TryGetView();
        if (view is not IFolderView2 view2)
        {
            if (view is not null) Marshal.ReleaseComObject(view);
            return false;
        }
        try
        {
            view2.GetCurrentFolderFlags(out flags);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(view);
        }
    }

    public bool TrySetFolderFlags(uint mask, uint flags)
    {
        var view = TryGetView();
        if (view is not IFolderView2 view2)
        {
            if (view is not null) Marshal.ReleaseComObject(view);
            return false;
        }
        try
        {
            view2.SetCurrentFolderFlags(mask, flags);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(view);
        }
    }

    /// <summary>
    /// 将已保存的屏外图标恢复到原位置，并恢复临时关闭的“自动排列/对齐网格”视图标志。
    /// 退出、关闭桌面模式、关闭原生混合模式以及崩溃守护进程共用。
    /// </summary>
    public static bool RestoreParkedWorkspace(DesktopWorkspaceData workspace)
    {
        var service = new DesktopNativeIconService();
        bool positionsRestored = true;
        if (workspace.ParkedNativeIcons.Count > 0)
        {
            if (!service.TryGetPositions(out var current))
                return false;

            var restoreMoves = new List<(string Path, int X, int Y)>();
            var resolvedPaths = new List<string>();
            foreach (var kv in workspace.ParkedNativeIcons.ToList())
            {
                if (!current.TryGetValue(kv.Key, out var pos))
                {
                    if (!File.Exists(kv.Key) && !Directory.Exists(kv.Key))
                        resolvedPaths.Add(kv.Key);
                    continue;
                }

                if (IsParked(pos))
                {
                    restoreMoves.Add((kv.Key, (int)Math.Round(kv.Value.X), (int)Math.Round(kv.Value.Y)));
                    resolvedPaths.Add(kv.Key);
                }
                else
                {
                    // 已不在屏外（被 Explorer 刷新/用户拖回），不再覆盖其当前位置。
                    resolvedPaths.Add(kv.Key);
                }
            }

            if (restoreMoves.Count > 0 && !service.TrySetPositions(restoreMoves))
                positionsRestored = false;

            if (positionsRestored)
            {
                foreach (string path in resolvedPaths)
                    workspace.ParkedNativeIcons.Remove(path);
            }
        }

        bool flagsRestored = true;
        if (positionsRestored && workspace.HasSavedDesktopFolderFlags)
        {
            if (service.TrySetFolderFlags(BlockingFlags, workspace.SavedDesktopFolderFlags))
            {
                workspace.HasSavedDesktopFolderFlags = false;
                workspace.SavedDesktopFolderFlags = 0;
            }
            else
            {
                flagsRestored = false;
            }
        }

        return positionsRestored && flagsRestored;
    }

    private static IFolderView? TryGetView()
    {
        object? windows = null;
        object? dispatch = null;
        object? browser = null;
        try
        {
            Type? type = Type.GetTypeFromCLSID(ClsidShellWindows);
            if (type is null) return null;
            windows = Activator.CreateInstance(type);
            if (windows is not IShellWindows shellWindows) return null;

            object loc = 0;
            object? root = null;
            dispatch = shellWindows.FindWindowSW(ref loc, ref root, SwcDesktop, out _, SwfoNeedDispatch);
            if (dispatch is not IServiceProvider provider) return null;

            Guid serviceGuid = SidSTopLevelBrowser;
            Guid browserGuid = typeof(IShellBrowser).GUID;
            browser = provider.QueryService(ref serviceGuid, ref browserGuid);
            if (browser is not IShellBrowser shellBrowser) return null;

            object? shellView = shellBrowser.QueryActiveShellView();
            return shellView as IFolderView;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or MissingMethodException)
        {
            return null;
        }
        finally
        {
            if (browser is not null && Marshal.IsComObject(browser))
                Marshal.ReleaseComObject(browser);
            if (dispatch is not null && Marshal.IsComObject(dispatch))
                Marshal.ReleaseComObject(dispatch);
            if (windows is not null && Marshal.IsComObject(windows))
                Marshal.ReleaseComObject(windows);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder path);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint point);

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellWindows
    {
        void _Count();
        void _NewEnum();
        void _Item();
        void _Register();
        void _RegisterPending();
        void _Revoke();
        void _OnNavigate();
        void _OnActivated();
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW(ref object pvarloc, ref object? pvarlocRoot, int swClass, out int phwnd, int swfwOptions);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object QueryService(ref Guid guidService, ref Guid riid);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object QueryActiveShellView();
    }

    [ComImport, Guid("cde725b0-ccc9-4519-917e-325d72fab4ce"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        void GetCurrentViewMode(out uint viewMode);
        void SetCurrentViewMode(uint viewMode);
        void GetFolder(ref Guid riid, out IntPtr ppv);
        void Item(int itemIndex, out IntPtr pidl);
        void ItemCount(uint flags, out int count);
        void Items(uint flags, ref Guid riid, out IntPtr ppv);
        void GetSelectionMarkedItem(out int item);
        void GetFocusedItem(out int item);
        void GetItemPosition(IntPtr pidl, out POINT point);
        void GetSpacing(ref POINT point);
        void GetDefaultSpacing(out POINT point);
        [PreserveSig] int GetAutoArrange();
        void SelectItem(int item, uint flags);
        void SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint flags);
    }

    [ComImport, Guid("1af3a467-214f-4298-908e-06b03e0b39f9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView2
    {
        void _GetCurrentViewMode();
        void _SetCurrentViewMode();
        void _GetFolder();
        void _Item();
        void _ItemCount();
        void _Items();
        void _GetSelectionMarkedItem();
        void _GetFocusedItem();
        void _GetItemPosition();
        void _GetSpacing();
        void _GetDefaultSpacing();
        void _GetAutoArrange();
        void _SelectItem();
        void _SelectAndPositionItems();
        void SetGroupBy();
        void GetGroupBy();
        void SetViewProperty();
        void GetViewProperty();
        void SetTileViewProperties();
        void SetExtendedTileViewProperties();
        void SetText();
        void SetCurrentFolderFlags(uint mask, uint flags);
        void GetCurrentFolderFlags(out uint flags);
    }
}
