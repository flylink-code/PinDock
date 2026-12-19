using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace PinDock.Desktop;

public sealed record DesktopDisplayEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    DateTime LastWriteTime,
    long FileSize,
    Bookmark? LinkedBookmark = null);

/// <summary>
/// 统一管理所有桌面盒子/手机文件夹图标、独立脱离管理的桌面图标、系统保留图标与桌面目录监听。
/// </summary>
public sealed class DesktopBoxManager : IDisposable
{
    private readonly DesktopBoxStore store;
    private readonly AppController controller;
    private readonly ShellIconService icons;
    private readonly Dictionary<Guid, DesktopBoxWindow> openWindows = [];
    private readonly Dictionary<Guid, DesktopFolderIconWindow> openFolderIconWindows = [];
    private readonly Dictionary<SystemDesktopIconKind, DesktopSystemIconWindow> openSystemIconWindows = [];
    private readonly Dictionary<string, DesktopDetachedIconWindow> openDetachedIconWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> desktopWatchers = [];
    private readonly DispatcherTimer desktopRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private readonly DesktopNativeIconService nativeIconService = new();
    private readonly DispatcherTimer nativeParkingTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer nativeParkingDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer nativeReparkTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private DesktopFolderFlyoutWindow? folderFlyout;
    private DesktopFolderIconWindow? hoveredDropTargetFolder;
    private readonly DesktopMarqueeSelector marqueeSelector;
    private DockEdge lastDockEdge;
    private DisplayMode lastDockDisplayMode;
    private bool nativeParkingBusy;
    private bool nativeParkingReschedule;
    private bool nativeGuardStarted;
    private int nativePollTicks;
    private IntPtr nativeListViewHwnd;
    private IntPtr nativeWinEventHook;
    private WinEventProc? nativeWinEventProc;
    private bool disposed;

    public DesktopWorkspaceData Workspace { get; }
    public bool IsNativeHybridActive => Workspace.DesktopModeEnabled && Workspace.NativeHybridMode;
    public bool IsContextMenuOpen { get; private set; }
    public DesktopFolderAnchor EffectiveFolderAnchor =>
        DesktopOrganizerService.ResolveEffectiveFolderAnchor(Workspace.FolderAnchor, controller.Data.Settings.DockEdge);
    public event Action? StateChanged;

    public DesktopBoxManager(string dataDirectory, AppController controller, ShellIconService icons)
    {
        store = new DesktopBoxStore(dataDirectory);
        this.controller = controller;
        this.icons = icons;
        lastDockEdge = controller.Data.Settings.DockEdge;
        lastDockDisplayMode = controller.Data.Settings.DisplayMode;
        marqueeSelector = new DesktopMarqueeSelector(this);

        try
        {
            Workspace = store.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            Workspace = new DesktopWorkspaceData();
        }

        desktopRefreshTimer.Tick += (_, _) =>
        {
            desktopRefreshTimer.Stop();
            if (disposed) return;
            foreach (string dir in DesktopOrganizerService.GetSystemDesktopDirectories())
                DirectoryBrowserService.InvalidateCache(dir);
            if (IsNativeHybridActive)
            {
                RefreshCategoryBoxes();
                ReconcileNativeDesktopParking();
                return;
            }
            bool autoChanged = ReconcileAutoUnmanagedDesktopItems();
            RefreshCategoryBoxes();
            SyncDetachedIconWindows();
            if (autoChanged)
            {
                Save();
                NotifyStateChanged();
            }
        };

        nativeReparkTimer.Tick += (_, _) =>
        {
            nativeReparkTimer.Stop();
            if (disposed || !IsNativeHybridActive || nativeParkingBusy) return;
            nativeParkingBusy = true;
            try
            {
                if (!nativeIconService.TryReparkIcons(GetReparkCandidates(Workspace)))
                    nativeParkingDebounceTimer.Start();
            }
            finally
            {
                nativeParkingBusy = false;
            }
            if (nativeParkingReschedule) ReconcileNativeDesktopParking();
        };

        nativeParkingDebounceTimer.Tick += (_, _) =>
        {
            nativeParkingDebounceTimer.Stop();
            if (disposed || !IsNativeHybridActive) return;
            ReconcileNativeDesktopParking();
        };

        nativeParkingTimer.Tick += (_, _) =>
        {
            if (disposed || !IsNativeHybridActive)
            {
                StopNativeParkingWatch();
                return;
            }
            var handles = DesktopHostService.FindDesktopShellHandles();
            if (handles.ListView != nativeListViewHwnd)
            {
                HookNativeDesktopListView(handles.ListView);
                RequestReconcileNativeParking();
                return;
            }
            // Explorer 有时不发送排序事件。每 2 秒检查已接管项，仍每 16 秒完整核对分类和视图标志。
            if (++nativePollTicks % 8 == 0 || nativeWinEventHook == IntPtr.Zero)
                RequestReconcileNativeParking();
            else
                ScheduleNativeRepark();
        };
    }

    public void Initialize()
    {
        if (Workspace.NativeIconsHiddenByPinDock &&
            (!Workspace.DesktopModeEnabled || !Workspace.HideNativeDesktopIcons || Workspace.NativeHybridMode))
        {
            RestoreNativeIconsIfHiddenByUs();
        }
        if (!Workspace.DesktopModeEnabled || Workspace.NativeHybridMode)
        {
            Workspace.DetachedDesktopItems.RemoveAll(i => i.AutoUnmanaged);
        }

        if (Workspace.DesktopModeEnabled)
        {
            ApplyActiveDesktopMode();
        }
        else if (Workspace.ParkedNativeIcons.Count > 0 || Workspace.HasSavedDesktopFolderFlags)
        {
            RestoreParkedNativeIcons();
            Save();
        }
    }

    public HashSet<string> GetDetachedPathSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Workspace.DetachedDesktopItems)
        {
            if (!string.IsNullOrWhiteSpace(item.Path))
                set.Add(item.Path);
        }
        return set;
    }

    /// <summary>
    /// 仅包含用户明确拖出「放弃整理」的图标路径；自动补出的未整理桌面图标会继续参与一键整理预览与重新纳入流程。
    /// </summary>
    public HashSet<string> GetExplicitDetachedPathSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Workspace.DetachedDesktopItems)
        {
            if (!item.AutoUnmanaged && !string.IsNullOrWhiteSpace(item.Path))
                set.Add(item.Path);
        }
        return set;
    }

    public List<DesktopDisplayEntry> ResolveBoxEntries(DesktopBoxConfig config, string? effectiveFolderOverride = null)
    {
        switch (config.Kind)
        {
            case DesktopBoxKind.FolderPortal:
            {
                string dir = !string.IsNullOrWhiteSpace(effectiveFolderOverride) ? effectiveFolderOverride : config.FolderPath;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    return [];
                return DirectoryBrowserService.ListEntries(dir, config.SortMode, maxEntries: 300)
                    .Select(e => new DesktopDisplayEntry(e.Name, e.FullPath, e.IsDirectory, e.LastWriteTime, e.FileSize))
                    .ToList();
            }

            case DesktopBoxKind.DesktopCategory:
            {
                var allDesktop = DesktopOrganizerService.ScanDesktopEntries(sortMode: config.SortMode);
                var excluded = GetDetachedPathSet();
                return DesktopOrganizerService.FilterByCategory(
                        allDesktop, config.Category, Workspace.SmartAppCategorization, excluded, Workspace.CategoryOverrides)
                    .Select(e => new DesktopDisplayEntry(e.Name, e.FullPath, e.IsDirectory, e.LastWriteTime, e.FileSize))
                    .ToList();
            }

            case DesktopBoxKind.Collection:
            default:
            {
                if (!string.IsNullOrWhiteSpace(config.LinkedGroupName))
                {
                    return controller.Data.Items
                        .Where(b => string.Equals(b.Group, config.LinkedGroupName, StringComparison.Ordinal))
                        .Select(b => new DesktopDisplayEntry(
                            b.Name,
                            b.Path,
                            Directory.Exists(b.Path),
                            DateTime.MinValue,
                            0,
                            b))
                        .ToList();
                }

                return config.Items
                    .Select(i => new DesktopDisplayEntry(
                        string.IsNullOrWhiteSpace(i.Name) ? BookmarkEditor.SuggestDisplayName(i.Path) : i.Name,
                        i.Path,
                        Directory.Exists(i.Path),
                        DateTime.MinValue,
                        0))
                    .ToList();
            }
        }
    }

    public void OpenFolderFlyout(DesktopBoxConfig config, ScreenRect anchorBounds)
    {
        folderFlyout ??= new DesktopFolderFlyoutWindow(this, controller, icons);
        folderFlyout.OpenForBox(config, anchorBounds);
    }

    public void SetDesktopModeEnabled(bool enabled)
    {
        if (Workspace.DesktopModeEnabled == enabled)
            return;

        Workspace.DesktopModeEnabled = enabled;
        if (enabled)
        {
            ApplyActiveDesktopMode();
        }
        else
        {
            marqueeSelector.SetEnabled(false);
            StopNativeParkingTimer();
            RestoreParkedNativeIcons();
            folderFlyout?.Hide();
            CloseAllBoxWindows();
            CloseAllSystemIconWindows();
            Workspace.DetachedDesktopItems.RemoveAll(i => i.AutoUnmanaged);
            CloseAllDetachedIconWindows();
            StopDesktopWatchers();
            RestoreNativeIconsIfHiddenByUs();
        }

        Save();
        NotifyStateChanged();
    }

    public void SetHideNativeDesktopIcons(bool hide)
    {
        Workspace.HideNativeDesktopIcons = hide;

        if (Workspace.DesktopModeEnabled && !Workspace.NativeHybridMode)
        {
            if (hide)
            {
                CaptureNativeSystemIconPositions();
                if (DesktopHostService.SetNativeDesktopIconsVisible(false))
                    Workspace.NativeIconsHiddenByPinDock = true;
            }
            else
            {
                RestoreNativeIconsIfHiddenByUs();
                Workspace.DetachedDesktopItems.RemoveAll(i => i.AutoUnmanaged);
            }
            SyncSystemIconWindows();
            if (Workspace.DesktopModeEnabled && Workspace.HideNativeDesktopIcons)
                ReconcileAutoUnmanagedDesktopItems();
            SyncDetachedIconWindows();
            SyncDesktopWatchers();
            marqueeSelector.SetEnabled(Workspace.DesktopModeEnabled && Workspace.HideNativeDesktopIcons);
        }
        else if (Workspace.NativeHybridMode)
        {
            // 原生混合模式始终保留 Explorer 原生桌面图标，该开关只属于旧版模拟模式
            RestoreNativeIconsIfHiddenByUs();
            SyncDesktopWatchers();
        }
        else
        {
            marqueeSelector.SetEnabled(false);
            Workspace.DetachedDesktopItems.RemoveAll(i => i.AutoUnmanaged);
            CloseAllSystemIconWindows();
            CloseAllDetachedIconWindows();
            SyncDesktopWatchers();
            RestoreNativeIconsIfHiddenByUs();
        }

        Save();
        NotifyStateChanged();
    }

    public void SetNativeHybridMode(bool enabled)
    {
        if (Workspace.NativeHybridMode == enabled)
            return;

        if (!enabled)
        {
            StopNativeParkingTimer();
            RestoreParkedNativeIcons();
            if (Workspace.DesktopModeEnabled)
                Workspace.HideNativeDesktopIcons = true;
        }

        Workspace.NativeHybridMode = enabled;
        if (enabled)
            Workspace.DetachedDesktopItems.RemoveAll(i => i.AutoUnmanaged);

        if (Workspace.DesktopModeEnabled)
        {
            ApplyActiveDesktopMode();
        }
        else if (!enabled)
        {
            CloseAllSystemIconWindows();
        }

        Save();
        NotifyStateChanged();
    }

    /// <summary>
    /// 判断桌面拖放来源是否包含原生桌面项目；原生混合模式下拖入分类控件即接管并隐藏原生图标。
    /// </summary>
    public static bool ContainsDesktopPaths(IEnumerable<string>? paths) =>
        paths is not null && paths.Any(DesktopOrganizerService.IsOnDesktop);

    /// <summary>
    /// 原生混合模式：接收从原生桌面拖入分类文件夹/分类盒子的文件，按目标分类接管（必要时覆盖分类）。
    /// </summary>
    public bool ManageDroppedDesktopPaths(IReadOnlyList<string> paths, Guid targetBoxId)
    {
        if (!IsNativeHybridActive) return false;
        var box = Workspace.Boxes.FirstOrDefault(b => b.Id == targetBoxId);
        if (box is null || box.Kind != DesktopBoxKind.DesktopCategory) return false;

        var desktopPaths = paths
            .Where(DesktopOrganizerService.IsOnDesktop)
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (desktopPaths.Count == 0) return false;

        MoveItemsToCategory(desktopPaths, box.Category);
        return true;
    }

    public void SetKeepSystemIconsOnDesktop(bool keep)
    {
        if (Workspace.KeepSystemIconsOnDesktop == keep)
            return;
        Workspace.KeepSystemIconsOnDesktop = keep;
        SyncSystemIconWindows();
        Save();
        NotifyStateChanged();
    }

    public void SetSystemIconKept(SystemDesktopIconKind kind, bool kept)
    {
        if (kept)
        {
            if (!Workspace.KeptSystemIcons.Contains(kind))
                Workspace.KeptSystemIcons.Add(kind);
        }
        else
        {
            Workspace.KeptSystemIcons.RemoveAll(k => k == kind);
        }

        SyncSystemIconWindows();
        Save();
        NotifyStateChanged();
    }

    public void SetSmartAppCategorization(bool enabled)
    {
        if (Workspace.SmartAppCategorization == enabled)
            return;
        Workspace.SmartAppCategorization = enabled;
        if (Workspace.DesktopModeEnabled)
        {
            if (Workspace.NativeHybridMode)
            {
                RefreshCategoryBoxes();
                ReconcileNativeDesktopParking();
            }
            else if (Workspace.HideNativeDesktopIcons)
            {
                ReconcileAutoUnmanagedDesktopItems();
                SyncDetachedIconWindows();
            }
        }
        Save();
        NotifyStateChanged();
    }

    public void SetOrganizeAsFolderIcons(bool asFolderIcons)
    {
        if (Workspace.OrganizeAsFolderIcons == asFolderIcons)
            return;
        Workspace.OrganizeAsFolderIcons = asFolderIcons;
        Save();
        NotifyStateChanged();
    }

    public void SetBoxDisplayStyle(Guid id, DesktopBoxDisplayStyle style)
    {
        var box = Workspace.Boxes.FirstOrDefault(b => b.Id == id);
        if (box is null || box.DisplayStyle == style) return;

        box.DisplayStyle = style;
        folderFlyout?.Hide();

        if (Workspace.DesktopModeEnabled && box.Visible)
        {
            CloseBoxWindow(id);
            EnsureBoxWindowShown(box);
            if (style == DesktopBoxDisplayStyle.FolderIcon && Workspace.FolderAnchor != DesktopFolderAnchor.Free)
            {
                ArrangeAllDesktopIcons(DesktopIconSortMode.Default, arrangeSystemIcons: false);
                return;
            }
        }

        Save();
        NotifyStateChanged();
    }

    public void SetAllCategoryBoxesDisplayStyle(DesktopBoxDisplayStyle style)
    {
        bool changed = false;
        folderFlyout?.Hide();

        foreach (var box in Workspace.Boxes.Where(b => b.Kind == DesktopBoxKind.DesktopCategory))
        {
            if (box.DisplayStyle != style)
            {
                box.DisplayStyle = style;
                changed = true;
                if (Workspace.DesktopModeEnabled && box.Visible)
                {
                    CloseBoxWindow(box.Id);
                    EnsureBoxWindowShown(box);
                }
            }
        }

        bool nextPref = style == DesktopBoxDisplayStyle.FolderIcon;
        bool prefChanged = Workspace.OrganizeAsFolderIcons != nextPref;
        Workspace.OrganizeAsFolderIcons = nextPref;
        if (changed || prefChanged)
        {
            Save();
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// 将整理分类中的某个图标拖出到桌面独立显示（放弃对该图标的整理管理，原文件零移动），
    /// 并自动避开已有桌面图标防止重叠。
    /// </summary>
    public void DetachItemToDesktop(string fullPath, string displayName, double dropX, double dropY)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        string normalized = fullPath.Trim();

        if (IsNativeHybridActive)
        {
            DetachItemToNativeDesktop(normalized, displayName, dropX, dropY);
            return;
        }

        openDetachedIconWindows.TryGetValue(normalized, out var existingWin);
        var (dpiX, dpiY) = GetActiveDpiScale();
        double pixelW = Math.Round(84 * dpiX);
        double pixelH = Math.Round(94 * dpiY);
        var (resolvedX, resolvedY) = ResolveNonOverlappingPositionFor(existingWin, dropX, dropY, pixelW, pixelH);

        var existing = Workspace.DetachedDesktopItems.FirstOrDefault(i =>
            string.Equals(i.Path, normalized, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            Workspace.DetachedDesktopItems.Add(new DetachedDesktopItem
            {
                Path = normalized,
                Name = string.IsNullOrWhiteSpace(displayName) ? BookmarkEditor.SuggestDisplayName(normalized) : displayName.Trim(),
                X = resolvedX,
                Y = resolvedY
            });
        }
        else
        {
            existing.AutoUnmanaged = false;
            existing.X = resolvedX;
            existing.Y = resolvedY;
        }

        RefreshCategoryBoxes();
        SyncDetachedIconWindows();
        Save();
        NotifyStateChanged();
    }

    /// <summary>
    /// 原生混合模式：拖出分类控件的文件恢复成桌面上的原生图标（取消接管并尽量放到落点）。
    /// </summary>
    private void DetachItemToNativeDesktop(string path, string displayName, double dropX, double dropY)
    {
        double resolvedX = double.IsFinite(dropX) ? Math.Round(dropX) : 120;
        double resolvedY = double.IsFinite(dropY) ? Math.Round(dropY) : 120;
        var existing = Workspace.DetachedDesktopItems.FirstOrDefault(i =>
            string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            Workspace.DetachedDesktopItems.Add(new DetachedDesktopItem
            {
                Path = path,
                Name = string.IsNullOrWhiteSpace(displayName) ? BookmarkEditor.SuggestDisplayName(path) : displayName.Trim(),
                X = resolvedX,
                Y = resolvedY,
                AutoUnmanaged = false
            });
        }
        else
        {
            existing.AutoUnmanaged = false;
            existing.X = resolvedX;
            existing.Y = resolvedY;
        }

        // 先保存“显式拖出 + 原屏外位置”，再移动原生图标；若移动失败，后续对账会先恢复到原位置避免丢失在屏外。
        Save();
        bool moved = nativeIconService.TrySetScreenTopLeft(path, (int)resolvedX, (int)resolvedY);
        if (moved && Workspace.ParkedNativeIcons.Remove(path))
            Save();

        ReconcileNativeDesktopParking();
        RefreshCategoryBoxes();
        NotifyStateChanged();
    }

    public void ReattachItemToOrganizer(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        string normalized = fullPath.Trim();
        int removed = Workspace.DetachedDesktopItems.RemoveAll(i =>
            string.Equals(i.Path, normalized, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;

        if (openDetachedIconWindows.Remove(normalized, out var win))
            win.Close();

        var createdBoxes = EnsureCategoryBoxesForPaths([normalized]);
        if (Workspace.NativeHybridMode)
        {
            ReconcileNativeDesktopParking();
        }
        else
        {
            ReconcileAutoUnmanagedDesktopItems();
            SyncDetachedIconWindows();
        }
        if (createdBoxes.Count > 0 && Workspace.OrganizeAsFolderIcons && Workspace.FolderAnchor != DesktopFolderAnchor.Free)
        {
            ArrangeAllDesktopIcons(DesktopIconSortMode.Default, arrangeSystemIcons: false);
            return;
        }

        RefreshCategoryBoxes();
        Save();
        NotifyStateChanged();
    }

    /// <summary>
    /// 将一个或多个图标直接归入指定桌面分类文件夹（支持从桌面拖回原分类，或拖入其他自定义分类）。
    /// </summary>
    public void MoveItemsToCategory(IEnumerable<string> fullPaths, DesktopCategoryKind targetCategory)
    {
        bool changed = false;
        foreach (string raw in fullPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string normalized = raw.Trim();

            if (Workspace.DetachedDesktopItems.RemoveAll(i =>
                    string.Equals(i.Path, normalized, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                changed = true;
            }

            if (openDetachedIconWindows.Remove(normalized, out var win))
                win.Close();

            var probe = new DirectoryEntryItem(
                Path.GetFileName(normalized),
                normalized,
                Directory.Exists(normalized),
                DateTime.MinValue,
                DateTime.MinValue);
            var defaultCat = DesktopOrganizerService.Classify(probe, Workspace.SmartAppCategorization);
            if (defaultCat == targetCategory)
            {
                if (Workspace.CategoryOverrides.Remove(normalized))
                    changed = true;
            }
            else if (!Workspace.CategoryOverrides.TryGetValue(normalized, out var prev) || prev != targetCategory)
            {
                Workspace.CategoryOverrides[normalized] = targetCategory;
                changed = true;
            }
        }

        if (!changed) return;

        if (Workspace.NativeHybridMode)
        {
            ReconcileNativeDesktopParking();
        }
        else
        {
            ReconcileAutoUnmanagedDesktopItems();
            SyncDetachedIconWindows();
        }
        RefreshCategoryBoxes();
        Save();
        NotifyStateChanged();
    }

    public DesktopBoxConfig? UpdateFolderDropHover((int X, int Y) cursor, Guid? excludeBoxId = null)
    {
        var hit = FindDropTargetBoxAt(cursor, excludeBoxId, allowCollection: excludeBoxId is null);
        DesktopFolderIconWindow? nextFolderWin = hit is not null && openFolderIconWindows.TryGetValue(hit.Id, out var fwin)
            ? fwin
            : null;

        if (!ReferenceEquals(hoveredDropTargetFolder, nextFolderWin))
        {
            hoveredDropTargetFolder?.SetDropTargetHighlight(false);
            hoveredDropTargetFolder = nextFolderWin;
            hoveredDropTargetFolder?.SetDropTargetHighlight(true);
        }

        return hit;
    }

    public void ClearFolderDropHover()
    {
        if (hoveredDropTargetFolder is not null)
        {
            hoveredDropTargetFolder.SetDropTargetHighlight(false);
            hoveredDropTargetFolder = null;
        }
    }

    public bool TryDropEntryOnCategoryTarget(string fullPath, (int X, int Y) cursor, Guid excludeBoxId)
    {
        ClearFolderDropHover();
        var target = FindDropTargetBoxAt(cursor, excludeBoxId, allowCollection: false);
        if (target is null || target.Kind != DesktopBoxKind.DesktopCategory)
            return false;

        MoveItemsToCategory([fullPath], target.Category);
        return true;
    }

    public bool TryDropDetachedItems(IReadOnlyList<DesktopDetachedIconWindow> draggedWindows, (int X, int Y) cursor)
    {
        ClearFolderDropHover();
        if (draggedWindows.Count == 0)
            return false;

        var target = FindDropTargetBoxAt(cursor, excludeBoxId: null, allowCollection: true);
        if (target is null && draggedWindows.Count == 1)
        {
            var b = draggedWindows[0].GetPixelBounds();
            target = FindDropTargetBoxAt(((int)Math.Round(b.X + b.Width / 2), (int)Math.Round(b.Y + b.Height / 2)),
                excludeBoxId: null, allowCollection: true);
        }

        if (target is null)
            return false;

        var paths = draggedWindows.Select(w => w.Item.Path).ToList();
        if (target.Kind == DesktopBoxKind.DesktopCategory)
        {
            MoveItemsToCategory(paths, target.Category);
            return true;
        }

        if (target.Kind == DesktopBoxKind.Collection)
        {
            AddItemsToCollectionBox(target, paths);
            // 收藏盒不隐藏原桌面图标：把拖动的图标轻推到不与收藏文件夹重叠的最近位置
            foreach (var win in draggedWindows)
                win.CommitGroupDragPosition();
            Save();
            return true;
        }

        return false;
    }

    public (double X, double Y) ResolveNonOverlappingPositionFor(
        IDesktopSelectableIcon? target,
        double desiredX,
        double desiredY,
        double pixelW,
        double pixelH,
        IReadOnlySet<IDesktopSelectableIcon>? ignoreIcons = null)
    {
        var monitors = MonitorQuery.All();
        var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
        var targetMon = monitors.FirstOrDefault(m => m.WorkingArea.Contains(desiredX + pixelW / 2, desiredY + pixelH / 2))
                        ?? primary;
        var (dpiX, dpiY) = GetActiveDpiScale();
        var safeWork = DesktopOrganizerService.GetSafeDesktopWorkArea(
            targetMon.WorkingArea, controller.Data.Settings, dpiX, dpiY);

        var occupied = new List<ScreenRect>();
        foreach (var icon in AllSelectableIcons())
        {
            if (ReferenceEquals(icon, target)) continue;
            if (ignoreIcons is not null && ignoreIcons.Contains(icon)) continue;
            var rect = icon.GetPixelBounds();
            if (rect.Width > 0 && rect.Height > 0)
                occupied.Add(rect);
        }

        return DesktopOrganizerService.ResolveNonOverlappingPosition(
            desiredX, desiredY, pixelW, pixelH, safeWork, occupied, dpiX, dpiY);
    }

    private DesktopBoxConfig? FindDropTargetBoxAt((int X, int Y) point, Guid? excludeBoxId, bool allowCollection)
    {
        bool Accepts(DesktopBoxConfig cfg) =>
            (excludeBoxId is null || cfg.Id != excludeBoxId.Value) &&
            (cfg.Kind == DesktopBoxKind.DesktopCategory || (allowCollection && cfg.Kind == DesktopBoxKind.Collection));

        if (folderFlyout is not null && folderFlyout.IsVisible &&
            folderFlyout.CurrentConfig is { } flyoutCfg &&
            Accepts(flyoutCfg) &&
            NativeWindow.GetPixelBounds(folderFlyout).Contains(point.X, point.Y))
        {
            return flyoutCfg;
        }

        foreach (var iconWin in openFolderIconWindows.Values)
        {
            if (Accepts(iconWin.Config) && iconWin.GetPixelBounds().Contains(point.X, point.Y))
                return iconWin.Config;
        }

        foreach (var boxWin in openWindows.Values)
        {
            if (Accepts(boxWin.Config) && NativeWindow.GetPixelBounds(boxWin).Contains(point.X, point.Y))
                return boxWin.Config;
        }

        return null;
    }

    private void AddItemsToCollectionBox(DesktopBoxConfig box, IReadOnlyList<string> paths)
    {
        if (!string.IsNullOrWhiteSpace(box.LinkedGroupName))
        {
            controller.AddPathsToGroup(paths, box.LinkedGroupName);
        }
        else
        {
            bool changed = false;
            foreach (string raw in paths)
            {
                string p = raw.Trim();
                if (p.Length == 0) continue;
                if (!box.Items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase)))
                {
                    box.Items.Add(new DesktopBoxItem { Name = BookmarkEditor.SuggestDisplayName(p), Path = p });
                    changed = true;
                }
            }
            if (changed)
                Save();
        }
        RefreshCollectionBoxes();
        folderFlyout?.RefreshIfOpenFor(box.Id);
        NotifyStateChanged();
    }

    public void ReattachAllDetachedItems()
    {
        if (Workspace.DetachedDesktopItems.Count == 0) return;
        var paths = Workspace.DetachedDesktopItems.Select(i => i.Path).ToList();
        Workspace.DetachedDesktopItems.Clear();
        CloseAllDetachedIconWindows();
        var createdBoxes = EnsureCategoryBoxesForPaths(paths);
        if (Workspace.NativeHybridMode)
        {
            ReconcileNativeDesktopParking();
        }
        else
        {
            ReconcileAutoUnmanagedDesktopItems();
        }
        if (createdBoxes.Count > 0 && Workspace.OrganizeAsFolderIcons && Workspace.FolderAnchor != DesktopFolderAnchor.Free)
        {
            ArrangeAllDesktopIcons(DesktopIconSortMode.Default, arrangeSystemIcons: false);
            return;
        }

        RefreshCategoryBoxes();
        Save();
        NotifyStateChanged();
    }

    /// <summary>
    /// 切换收纳文件夹图标停靠边缘（右侧 / 顶部居中 / 左侧 / 自由摆放）；
    /// 自动与 PinDock 悬浮栏（DockEdge）互斥避让，不与系统图标混排。
    /// </summary>
    public void SetFolderAnchor(DesktopFolderAnchor anchor)
    {
        Workspace.FolderAnchor = anchor;
        if (anchor != DesktopFolderAnchor.Free)
        {
            ArrangeAllDesktopIcons(DesktopIconSortMode.Default, arrangeSystemIcons: false);
        }
        else
        {
            Save();
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// 当用户切换 PinDock 停靠边缘或显示模式（常驻 / 边缘隐藏 / 快捷键）时调用，
    /// 若收纳文件夹启用了贴边停靠，自动迁移并避开 PinDock 占用边与安全禁区。
    /// </summary>
    public void OnDockSettingsChanged()
    {
        var curEdge = controller.Data.Settings.DockEdge;
        var curMode = controller.Data.Settings.DisplayMode;
        bool dockLayoutChanged = curEdge != lastDockEdge || curMode != lastDockDisplayMode;
        lastDockEdge = curEdge;
        lastDockDisplayMode = curMode;

        if (!dockLayoutChanged || !Workspace.DesktopModeEnabled)
            return;

        if (Workspace.FolderAnchor != DesktopFolderAnchor.Free &&
            Workspace.Boxes.Any(b => b.Visible && b.DisplayStyle == DesktopBoxDisplayStyle.FolderIcon))
        {
            ArrangeAllDesktopIcons(DesktopIconSortMode.Default, arrangeSystemIcons: false);
        }
    }

    /// <summary>
    /// 按收纳区停靠边缘（右侧纵排 / 顶部居中 / 左侧独立列）整齐排列手机文件夹图标，
    /// 全程自动扣除 PinDock 悬浮栏安全禁区；原生系统图标与独立脱管图标保持独立分区不混排。
    /// </summary>
    public void ArrangeAllDesktopIcons(DesktopIconSortMode sortMode = DesktopIconSortMode.Default, bool arrangeSystemIcons = true)
    {
        var monitor = MonitorQuery.Resolve(controller.Data.Settings);
        var (dpiX, dpiY) = GetActiveDpiScale();
        var safeWork = DesktopOrganizerService.GetSafeDesktopWorkArea(
            monitor.WorkingArea, controller.Data.Settings, dpiX, dpiY);

        bool showSystemIcons = Workspace.DesktopModeEnabled &&
                               Workspace.HideNativeDesktopIcons &&
                               Workspace.KeepSystemIconsOnDesktop &&
                               Workspace.KeptSystemIcons.Count > 0;

        if (arrangeSystemIcons && showSystemIcons)
        {
            int sysSlot = 0;
            var keptSet = new HashSet<SystemDesktopIconKind>(Workspace.KeptSystemIcons);
            foreach (var desc in DesktopSystemIconsService.AllDescriptors)
            {
                if (!keptSet.Contains(desc.Kind)) continue;
                var (x, y) = DesktopOrganizerService.ComputeDesktopIconSlot(
                    safeWork, sysSlot++, dpiX, dpiY, itemDipWidth: 84, itemDipHeight: 94);
                Workspace.SystemIconPositions[desc.Kind] = new DesktopIconPosition { X = x, Y = y };
                if (openSystemIconWindows.TryGetValue(desc.Kind, out var sysWin))
                    sysWin.ApplyPosition();
            }

            if (Workspace.DetachedDesktopItems.Count > 0)
            {
                IEnumerable<DetachedDesktopItem> orderedDetached = sortMode switch
                {
                    DesktopIconSortMode.NameAsc => Workspace.DetachedDesktopItems
                        .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase),
                    DesktopIconSortMode.NameDesc => Workspace.DetachedDesktopItems
                        .OrderByDescending(i => i.Name, StringComparer.CurrentCultureIgnoreCase),
                    _ => Workspace.DetachedDesktopItems
                };

                foreach (var item in orderedDetached)
                {
                    if (!File.Exists(item.Path) && !Directory.Exists(item.Path))
                        continue;
                    var (x, y) = DesktopOrganizerService.ComputeDesktopIconSlot(
                        safeWork, sysSlot++, dpiX, dpiY, itemDipWidth: 84, itemDipHeight: 94);
                    item.X = x;
                    item.Y = y;
                    if (openDetachedIconWindows.TryGetValue(item.Path, out var detWin))
                        detWin.ApplyPosition();
                }
            }
        }

        var folderBoxes = Workspace.Boxes
            .Where(b => b.Visible && b.DisplayStyle == DesktopBoxDisplayStyle.FolderIcon)
            .ToList();

        var orderedBoxes = (sortMode switch
        {
            DesktopIconSortMode.NameAsc => folderBoxes
                .OrderBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase),
            DesktopIconSortMode.NameDesc => folderBoxes
                .OrderByDescending(b => b.Title, StringComparer.CurrentCultureIgnoreCase),
            DesktopIconSortMode.ItemCountDesc => folderBoxes
                .Select(b => (Box: b, Count: ResolveBoxEntries(b).Count))
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Box.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(x => x.Box),
            _ => folderBoxes
                .OrderBy(b => b.Kind == DesktopBoxKind.DesktopCategory ? 0 : b.Kind == DesktopBoxKind.FolderPortal ? 1 : 2)
                .ThenBy(b => b.Category)
                .ThenBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase)
        }).ToList();

        var targetAnchor = EffectiveFolderAnchor == DesktopFolderAnchor.Free
            ? DesktopOrganizerService.ResolveEffectiveFolderAnchor(DesktopFolderAnchor.Right, controller.Data.Settings.DockEdge)
            : EffectiveFolderAnchor;

        for (int i = 0; i < orderedBoxes.Count; i++)
        {
            var box = orderedBoxes[i];
            var (x, y) = DesktopOrganizerService.ComputeAnchoredFolderSlot(
                safeWork,
                targetAnchor,
                i,
                orderedBoxes.Count,
                reserveLeftSystemColumn: showSystemIcons,
                dpiScaleX: dpiX,
                dpiScaleY: dpiY);
            box.IconX = x;
            box.IconY = y;
            box.MonitorDeviceName = monitor.DeviceName;
            if (openFolderIconWindows.TryGetValue(box.Id, out var iconWin))
                iconWin.ApplyPositionFromConfig();
        }

        Save();
        NotifyStateChanged();
    }

    public bool TryShowMultiSelectionContextMenu(IDesktopSelectableIcon clickedIcon, FrameworkElement placementTarget)
    {
        if (!clickedIcon.IsMarqueeSelected)
        {
            ClearMarqueeSelection();
            return false;
        }

        var selected = AllSelectableIcons().Where(i => i.IsMarqueeSelected).ToList();
        if (selected.Count < 2)
            return false;

        bool isEn = controller.Data.Settings.IsEnglish;
        var dockEdge = controller.Data.Settings.DockEdge;
        var selectedFolders = selected.OfType<DesktopFolderIconWindow>().ToList();
        var selectedDetached = selected.OfType<DesktopDetachedIconWindow>().ToList();
        bool coversAllVisibleFolders = openFolderIconWindows.Count > 0 &&
                                       selectedFolders.Count == openFolderIconWindows.Count &&
                                       selected.Count == selectedFolders.Count;

        var menu = new ContextMenu();
        menu.Opened += (_, _) => IsContextMenuOpen = true;
        menu.Closed += (_, _) => IsContextMenuOpen = false;

        menu.Items.Add(new MenuItem
        {
            Header = isEn ? $"{selected.Count} items selected" : $"已选中 {selected.Count} 项",
            IsEnabled = false
        });
        menu.Items.Add(new Separator());

        void AddDockItem(DesktopFolderAnchor anchor, DesktopSelectionAlignMode alignMode, string zh, string en)
        {
            bool occupied = DesktopOrganizerService.IsAnchorOccupiedByDock(anchor, dockEdge);
            string suffix = occupied ? (isEn ? " (Used by PinDock)" : "（PinDock 已占用）") : "";
            var item = new MenuItem
            {
                Header = (isEn ? en : zh) + suffix,
                IsChecked = coversAllVisibleFolders && Workspace.FolderAnchor == anchor,
                IsEnabled = !occupied
            };
            item.Click += (_, _) =>
            {
                if (coversAllVisibleFolders)
                    SetFolderAnchor(anchor);
                else
                    ArrangeSelectedIcons(selected, alignMode);
            };
            menu.Items.Add(item);
        }

        AddDockItem(DesktopFolderAnchor.Right, DesktopSelectionAlignMode.DockRight, "靠右排列（停靠右侧）", "Dock on Right Edge");
        AddDockItem(DesktopFolderAnchor.Top, DesktopSelectionAlignMode.DockTop, "靠上排列（顶部居中）", "Dock Centered at Top");
        AddDockItem(DesktopFolderAnchor.Bottom, DesktopSelectionAlignMode.DockBottom, "靠下排列（底部居中）", "Dock Centered at Bottom");
        AddDockItem(DesktopFolderAnchor.Left, DesktopSelectionAlignMode.DockLeft, "靠左排列（左侧独立列）", "Dock on Left Edge");

        if (coversAllVisibleFolders)
        {
            var miFree = new MenuItem
            {
                Header = isEn ? "Free Placement (No Auto-Arrange)" : "自由摆放（不自动重排）",
                IsChecked = Workspace.FolderAnchor == DesktopFolderAnchor.Free
            };
            miFree.Click += (_, _) => SetFolderAnchor(DesktopFolderAnchor.Free);
            menu.Items.Add(miFree);
        }

        menu.Items.Add(new Separator());

        var miRow = new MenuItem { Header = isEn ? "Align in Horizontal Row" : "横向整齐排成一行" };
        miRow.Click += (_, _) => ArrangeSelectedIcons(selected, DesktopSelectionAlignMode.HorizontalRow);
        menu.Items.Add(miRow);

        var miCol = new MenuItem { Header = isEn ? "Align in Vertical Column" : "纵向整齐排成一列" };
        miCol.Click += (_, _) => ArrangeSelectedIcons(selected, DesktopSelectionAlignMode.VerticalColumn);
        menu.Items.Add(miCol);

        menu.Items.Add(new Separator());

        var miSortName = new MenuItem { Header = isEn ? "Sort Selected: Name (A → Z)" : "排序：按名称 (A → Z)" };
        miSortName.Click += (_, _) => SortSelectedIcons(selected, DesktopIconSortMode.NameAsc);
        menu.Items.Add(miSortName);

        if (selectedFolders.Count > 0)
        {
            var miSortCount = new MenuItem { Header = isEn ? "Sort Selected: App Count" : "排序：按应用数量（多 → 少）" };
            miSortCount.Click += (_, _) => SortSelectedIcons(selected, DesktopIconSortMode.ItemCountDesc);
            menu.Items.Add(miSortCount);
        }

        if (selectedDetached.Count > 0 || selectedFolders.Count > 0)
            menu.Items.Add(new Separator());

        if (selectedDetached.Count > 0)
        {
            var miReattach = new MenuItem
            {
                Header = isEn
                    ? $"Return {selectedDetached.Count} item(s) to organizer"
                    : $"将所选 {selectedDetached.Count} 项重新纳入整理分类"
            };
            miReattach.Click += (_, _) =>
            {
                foreach (var det in selectedDetached)
                    ReattachItemToOrganizer(det.Item.Path);
            };
            menu.Items.Add(miReattach);
        }

        if (selectedFolders.Count > 0)
        {
            bool allLocked = selectedFolders.All(f => f.Config.Locked);
            var miToggleLock = new MenuItem
            {
                Header = allLocked
                    ? (isEn ? "Unlock Selected Folder Positions" : "解锁所选文件夹位置")
                    : (isEn ? "Lock Selected Folder Positions" : "锁定所选文件夹位置")
            };
            miToggleLock.Click += (_, _) =>
            {
                bool nextLocked = !allLocked;
                foreach (var folder in selectedFolders)
                    folder.Config.Locked = nextLocked;
                Save();
                NotifyStateChanged();
            };
            menu.Items.Add(miToggleLock);
        }

        menu.Items.Add(new Separator());

        var miClear = new MenuItem { Header = isEn ? "Clear Selection" : "取消多选" };
        miClear.Click += (_, _) => ClearMarqueeSelection();
        menu.Items.Add(miClear);

        menu.PlacementTarget = placementTarget;
        menu.IsOpen = true;
        return true;
    }

    public void ArrangeSelectedIcons(IReadOnlyList<IDesktopSelectableIcon> selected, DesktopSelectionAlignMode mode)
    {
        var movable = selected.Where(i => !i.IsPositionLocked).ToList();
        if (movable.Count == 0)
            return;

        var ordered = (mode is DesktopSelectionAlignMode.DockTop or DesktopSelectionAlignMode.HorizontalRow
            ? movable.OrderBy(i => i.GetPixelBounds().X).ThenBy(i => i.GetPixelBounds().Y)
            : movable.OrderBy(i => i.GetPixelBounds().Y).ThenBy(i => i.GetPixelBounds().X)).ToList();

        var movableSet = new HashSet<IDesktopSelectableIcon>(ordered);
        var unselectedOccupied = AllSelectableIcons()
            .Where(i => !movableSet.Contains(i))
            .Select(i => i.GetPixelBounds())
            .Where(r => r.Width > 0 && r.Height > 0)
            .ToList();

        var monitor = MonitorQuery.Resolve(controller.Data.Settings);
        var (dpiX, dpiY) = GetActiveDpiScale();
        var safeWork = DesktopOrganizerService.GetSafeDesktopWorkArea(
            monitor.WorkingArea, controller.Data.Settings, dpiX, dpiY);
        bool reserveLeftSys = mode == DesktopSelectionAlignMode.DockLeft &&
                              openSystemIconWindows.Values.Any(s => !movableSet.Contains(s));

        var slots = DesktopOrganizerService.ComputeSelectionArrangement(
            ordered.Select(i => i.GetPixelBounds()).ToList(),
            mode,
            safeWork,
            unselectedOccupied,
            reserveLeftSys,
            dpiX,
            dpiY);

        for (int i = 0; i < ordered.Count && i < slots.Count; i++)
            ordered[i].MoveAndCommitPosition(slots[i].X, slots[i].Y);

        Save();
        NotifyStateChanged();
    }

    public void SortSelectedIcons(IReadOnlyList<IDesktopSelectableIcon> selected, DesktopIconSortMode sortMode)
    {
        if (openFolderIconWindows.Count > 0 &&
            selected.Count == openFolderIconWindows.Count &&
            selected.All(i => i is DesktopFolderIconWindow))
        {
            ArrangeAllDesktopIcons(sortMode, arrangeSystemIcons: false);
            return;
        }

        var movable = selected.Where(i => !i.IsPositionLocked).ToList();
        if (movable.Count < 2)
            return;

        var currentBounds = movable.Select(i => i.GetPixelBounds()).ToList();
        double spanX = currentBounds.Max(b => b.X) - currentBounds.Min(b => b.X);
        double spanY = currentBounds.Max(b => b.Y) - currentBounds.Min(b => b.Y);

        var targetSlots = (spanX >= spanY
            ? currentBounds.OrderBy(b => Math.Round(b.Y / 48.0)).ThenBy(b => b.X)
            : currentBounds.OrderBy(b => Math.Round(b.X / 48.0)).ThenBy(b => b.Y)).ToList();

        var sortedIcons = (sortMode switch
        {
            DesktopIconSortMode.NameDesc => movable.OrderByDescending(i => i.SortDisplayName, StringComparer.CurrentCultureIgnoreCase),
            DesktopIconSortMode.ItemCountDesc => movable.OrderByDescending(i => i.SortItemCount)
                .ThenBy(i => i.SortDisplayName, StringComparer.CurrentCultureIgnoreCase),
            _ => movable.OrderBy(i => i.SortDisplayName, StringComparer.CurrentCultureIgnoreCase)
        }).ToList();

        var movableSet = new HashSet<IDesktopSelectableIcon>(sortedIcons);
        var occupied = AllSelectableIcons()
            .Where(i => !movableSet.Contains(i))
            .Select(i => i.GetPixelBounds())
            .Where(r => r.Width > 0 && r.Height > 0)
            .ToList();

        var monitor = MonitorQuery.Resolve(controller.Data.Settings);
        var (dpiX, dpiY) = GetActiveDpiScale();
        var safeWork = DesktopOrganizerService.GetSafeDesktopWorkArea(
            monitor.WorkingArea, controller.Data.Settings, dpiX, dpiY);

        for (int i = 0; i < sortedIcons.Count && i < targetSlots.Count; i++)
        {
            var icon = sortedIcons[i];
            var cur = icon.GetPixelBounds();
            var slot = targetSlots[i];
            var (rx, ry) = DesktopOrganizerService.ResolveNonOverlappingPosition(
                slot.X, slot.Y, cur.Width, cur.Height, safeWork, occupied, dpiX, dpiY);
            icon.MoveAndCommitPosition(rx, ry);
            occupied.Add(new ScreenRect(rx, ry, cur.Width, cur.Height));
        }

        Save();
        NotifyStateChanged();
    }

    public MenuItem BuildArrangeIconsMenuItem(bool isEnglish)
    {
        var dockEdge = controller.Data.Settings.DockEdge;
        var root = new MenuItem { Header = isEnglish ? "Folder Shelf Layout & Sort" : "收纳区停靠与排序" };

        void AddAnchorItem(DesktopFolderAnchor anchor, string zh, string en)
        {
            bool occupied = DesktopOrganizerService.IsAnchorOccupiedByDock(anchor, dockEdge);
            string suffix = occupied ? (isEnglish ? " (Used by PinDock)" : "（PinDock 已占用）") : "";
            var item = new MenuItem
            {
                Header = (isEnglish ? en : zh) + suffix,
                IsChecked = Workspace.FolderAnchor == anchor,
                IsEnabled = !occupied
            };
            item.Click += (_, _) => SetFolderAnchor(anchor);
            root.Items.Add(item);
        }

        AddAnchorItem(DesktopFolderAnchor.Right, "停靠屏幕右侧（推荐）", "Dock on Right Edge (Recommended)");
        AddAnchorItem(DesktopFolderAnchor.Top, "停靠顶部居中", "Dock Centered at Top");
        AddAnchorItem(DesktopFolderAnchor.Bottom, "停靠底部居中", "Dock Centered at Bottom");
        AddAnchorItem(DesktopFolderAnchor.Left, "停靠屏幕左侧（独立列）", "Dock on Left Edge");
        AddAnchorItem(DesktopFolderAnchor.Free, "自由摆放（不自动重排）", "Free Placement");

        root.Items.Add(new Separator());

        var miDefault = new MenuItem { Header = isEnglish ? "Sort: Default Category Order" : "排序：默认分类顺序" };
        miDefault.Click += (_, _) => ArrangeAllDesktopIcons(DesktopIconSortMode.Default);
        root.Items.Add(miDefault);

        var miNameAsc = new MenuItem { Header = isEnglish ? "Sort: Name (A → Z)" : "排序：按名称 (A → Z)" };
        miNameAsc.Click += (_, _) => ArrangeAllDesktopIcons(DesktopIconSortMode.NameAsc);
        root.Items.Add(miNameAsc);

        var miNameDesc = new MenuItem { Header = isEnglish ? "Sort: Name (Z → A)" : "排序：按名称倒序 (Z → A)" };
        miNameDesc.Click += (_, _) => ArrangeAllDesktopIcons(DesktopIconSortMode.NameDesc);
        root.Items.Add(miNameDesc);

        var miCount = new MenuItem { Header = isEnglish ? "Sort: App Count (Most → Fewest)" : "排序：按应用数量（多 → 少）" };
        miCount.Click += (_, _) => ArrangeAllDesktopIcons(DesktopIconSortMode.ItemCountDesc);
        root.Items.Add(miCount);

        return root;
    }

    private (double ScaleX, double ScaleY) GetActiveDpiScale()
    {
        Visual? visual = (Visual?)openFolderIconWindows.Values.FirstOrDefault()
                         ?? (Visual?)openSystemIconWindows.Values.FirstOrDefault()
                         ?? (Visual?)openDetachedIconWindows.Values.FirstOrDefault()
                         ?? (Visual?)openWindows.Values.FirstOrDefault()
                         ?? Application.Current?.MainWindow;
        if (visual is not null)
        {
            var dpi = VisualTreeHelper.GetDpi(visual);
            return (dpi.DpiScaleX, dpi.DpiScaleY);
        }
        return (1.0, 1.0);
    }

    public DesktopOrganizePreview PreviewOneClickOrganize()
    {
        foreach (string dir in DesktopOrganizerService.GetSystemDesktopDirectories())
            DirectoryBrowserService.InvalidateCache(dir);
        var entries = DesktopOrganizerService.ScanDesktopEntries();
        return DesktopOrganizerService.BuildPreview(
            entries,
            controller.Data.Settings.IsEnglish,
            Workspace.SmartAppCategorization,
            GetExplicitDetachedPathSet(),
            Workspace.CategoryOverrides);
    }

    /// <summary>
    /// 方案 A 一键整理：不移动任何真实文件，只替换桌面分类盒子（保留用户的文件夹映射盒、收藏盒与已拖出独立显示的桌面项）。
    /// </summary>
    public int OneClickOrganizeDesktop(bool hideNativeIcons, bool? asFolderIcons = null)
    {
        if (asFolderIcons.HasValue)
            Workspace.OrganizeAsFolderIcons = asFolderIcons.Value;

        var preview = PreviewOneClickOrganize();
        if (preview.Buckets.Count == 0)
            return 0;

        var monitor = MonitorQuery.Resolve(controller.Data.Settings);
        bool reserveSysColumn = !Workspace.NativeHybridMode &&
                                hideNativeIcons &&
                                Workspace.KeepSystemIconsOnDesktop &&
                                Workspace.KeptSystemIcons.Count > 0;
        var style = Workspace.OrganizeAsFolderIcons ? DesktopBoxDisplayStyle.FolderIcon : DesktopBoxDisplayStyle.ExpandedBox;
        var (dpiX, dpiY) = GetActiveDpiScale();
        var safeWork = DesktopOrganizerService.GetSafeDesktopWorkArea(
            monitor.WorkingArea, controller.Data.Settings, dpiX, dpiY);
        var newCategoryBoxes = DesktopOrganizerService.CreateCategoryBoxes(
            preview,
            safeWork,
            monitor.DeviceName,
            reserveLeftSystemIconColumn: reserveSysColumn,
            displayStyle: style,
            effectiveAnchor: EffectiveFolderAnchor,
            dpiScaleX: dpiX,
            dpiScaleY: dpiY);

        folderFlyout?.Hide();
        var oldCategoryIds = Workspace.Boxes
            .Where(b => b.Kind == DesktopBoxKind.DesktopCategory)
            .Select(b => b.Id)
            .ToList();
        foreach (Guid id in oldCategoryIds)
            CloseBoxWindow(id);
        Workspace.Boxes.RemoveAll(b => b.Kind == DesktopBoxKind.DesktopCategory);

        Workspace.Boxes.AddRange(newCategoryBoxes);
        Workspace.DesktopModeEnabled = true;
        Workspace.HideNativeDesktopIcons = hideNativeIcons;

        ApplyActiveDesktopMode();
        if (style == DesktopBoxDisplayStyle.FolderIcon)
            ArrangeAllDesktopIcons(DesktopIconSortMode.Default, arrangeSystemIcons: false);
        else
        {
            Save();
            NotifyStateChanged();
        }
        return newCategoryBoxes.Count;
    }

    public DesktopBoxConfig CreateFolderPortalBox(string folderPath, string? customTitle = null)
    {
        string normalized = folderPath.Trim();
        var (x, y, monitorName) = NextCascadePosition();
        var box = new DesktopBoxConfig
        {
            Id = Guid.NewGuid(),
            Title = string.IsNullOrWhiteSpace(customTitle) ? BookmarkEditor.SuggestDisplayName(normalized) : customTitle.Trim(),
            Kind = DesktopBoxKind.FolderPortal,
            FolderPath = normalized,
            ViewMode = DesktopBoxViewMode.Grid,
            DisplayStyle = DesktopBoxDisplayStyle.ExpandedBox,
            SortMode = DirectorySortMode.NameAsc,
            X = x,
            Y = y,
            IconX = x,
            IconY = y,
            Width = DesktopBoxConfig.DefaultWidth,
            Height = DesktopBoxConfig.DefaultHeight,
            MonitorDeviceName = monitorName,
            Opacity = DesktopBoxConfig.DefaultOpacity,
            Visible = true
        };

        Workspace.Boxes.Add(box);
        Workspace.DesktopModeEnabled = true;
        ApplyActiveDesktopMode();
        Save();
        NotifyStateChanged();
        return box;
    }

    public DesktopBoxConfig CreateCollectionBox(string title, string? linkedGroupName = null, IEnumerable<string>? initialPaths = null)
    {
        var (x, y, monitorName) = NextCascadePosition();
        var box = new DesktopBoxConfig
        {
            Id = Guid.NewGuid(),
            Title = string.IsNullOrWhiteSpace(title)
                ? I18n.T(controller.Data.Settings, "收藏盒子", "Collection Box")
                : title.Trim(),
            Kind = DesktopBoxKind.Collection,
            LinkedGroupName = (linkedGroupName ?? "").Trim(),
            ViewMode = DesktopBoxViewMode.Grid,
            DisplayStyle = DesktopBoxDisplayStyle.ExpandedBox,
            X = x,
            Y = y,
            IconX = x,
            IconY = y,
            Width = DesktopBoxConfig.DefaultWidth,
            Height = DesktopBoxConfig.DefaultHeight,
            MonitorDeviceName = monitorName,
            Opacity = DesktopBoxConfig.DefaultOpacity,
            Visible = true
        };

        if (initialPaths is not null)
        {
            foreach (string raw in initialPaths)
            {
                string p = raw.Trim();
                if (p.Length == 0) continue;
                box.Items.Add(new DesktopBoxItem
                {
                    Name = BookmarkEditor.SuggestDisplayName(p),
                    Path = p
                });
            }
        }

        Workspace.Boxes.Add(box);
        Workspace.DesktopModeEnabled = true;
        ApplyActiveDesktopMode();
        Save();
        NotifyStateChanged();
        return box;
    }

    public void SetBoxVisible(Guid id, bool visible)
    {
        var box = Workspace.Boxes.FirstOrDefault(b => b.Id == id);
        if (box is null) return;
        box.Visible = visible;

        if (Workspace.DesktopModeEnabled)
        {
            if (visible) EnsureBoxWindowShown(box);
            else CloseBoxWindow(id);
            if (Workspace.NativeHybridMode)
            {
                ReconcileNativeDesktopParking();
            }
            else if (Workspace.HideNativeDesktopIcons)
            {
                ReconcileAutoUnmanagedDesktopItems();
                SyncDetachedIconWindows();
            }
            SyncDesktopWatchers();
        }

        Save();
        NotifyStateChanged();
    }

    public void RemoveBox(Guid id)
    {
        folderFlyout?.Hide();
        CloseBoxWindow(id);
        Workspace.Boxes.RemoveAll(b => b.Id == id);
        if (Workspace.DesktopModeEnabled)
        {
            if (Workspace.NativeHybridMode)
            {
                ReconcileNativeDesktopParking();
            }
            else if (Workspace.HideNativeDesktopIcons)
            {
                ReconcileAutoUnmanagedDesktopItems();
                SyncDetachedIconWindows();
            }
        }
        SyncDesktopWatchers();
        Save();
        NotifyStateChanged();
    }

    public void ClearCategoryBoxesAndRestoreDesktop()
    {
        folderFlyout?.Hide();
        StopNativeParkingTimer();
        var categoryIds = Workspace.Boxes
            .Where(b => b.Kind == DesktopBoxKind.DesktopCategory)
            .Select(b => b.Id)
            .ToList();
        foreach (Guid id in categoryIds)
            CloseBoxWindow(id);

        Workspace.Boxes.RemoveAll(b => b.Kind == DesktopBoxKind.DesktopCategory);
        Workspace.HideNativeDesktopIcons = false;
        RestoreParkedNativeIcons();
        marqueeSelector.SetEnabled(false);
        CloseAllSystemIconWindows();
        Workspace.DetachedDesktopItems.RemoveAll(i => i.AutoUnmanaged);
        CloseAllDetachedIconWindows();
        RestoreNativeIconsIfHiddenByUs();
        SyncDesktopWatchers();
        Save();
        NotifyStateChanged();
    }

    public void RefreshThemeAndLanguage()
    {
        folderFlyout?.Hide();
        foreach (var win in openWindows.Values)
        {
            win.ApplyVisualChrome();
            win.RefreshContent();
        }
        foreach (var iconWin in openFolderIconWindows.Values)
            iconWin.RefreshContent();
        foreach (var sysWin in openSystemIconWindows.Values)
            sysWin.RefreshVisual();
        foreach (var detWin in openDetachedIconWindows.Values)
            detWin.RefreshVisual();
    }

    public void RefreshCollectionBoxes()
    {
        foreach (var win in openWindows.Values)
        {
            if (win.Config.Kind == DesktopBoxKind.Collection)
                win.RefreshContent();
        }
        foreach (var iconWin in openFolderIconWindows.Values)
        {
            if (iconWin.Config.Kind == DesktopBoxKind.Collection)
                iconWin.RefreshContent();
        }
    }

    public void HandleDisplaySettingsChanged()
    {
        foreach (var win in openWindows.Values)
            win.ApplyBoundsFromConfig();
        if (Workspace.FolderAnchor != DesktopFolderAnchor.Free && openFolderIconWindows.Count > 0)
            ArrangeAllDesktopIcons(DesktopIconSortMode.Default, arrangeSystemIcons: false);
        else
        {
            foreach (var iconWin in openFolderIconWindows.Values)
                iconWin.ApplyPositionFromConfig();
        }
        foreach (var sysWin in openSystemIconWindows.Values)
            sysWin.ApplyPosition();
        foreach (var detWin in openDetachedIconWindows.Values)
            detWin.ApplyPosition();
        if (IsNativeHybridActive)
            ReconcileNativeDesktopParking();
    }

    public void HandleExplorerRestarted()
    {
        if (disposed || !Workspace.DesktopModeEnabled) return;

        foreach (var win in openWindows.Values)
            DesktopHostService.ReattachOwnerAndBottom(win);
        foreach (var iconWin in openFolderIconWindows.Values)
            DesktopHostService.ReattachOwnerAndBottom(iconWin);
        foreach (var sysWin in openSystemIconWindows.Values)
            DesktopHostService.ReattachOwnerAndBottom(sysWin);
        foreach (var detWin in openDetachedIconWindows.Values)
            DesktopHostService.ReattachOwnerAndBottom(detWin);

        if (Workspace.NativeHybridMode)
        {
            // Explorer 重启后桌面视图重建，已移走的图标会被拉回可见区，需要重新停靠到屏外
            ReconcileNativeDesktopParking();
            SyncDesktopWatchers();
            return;
        }

        if (Workspace.HideNativeDesktopIcons)
        {
            if (DesktopHostService.SetNativeDesktopIconsVisible(false))
                Workspace.NativeIconsHiddenByPinDock = true;
        }
        SyncSystemIconWindows();
        bool autoChanged = ReconcileAutoUnmanagedDesktopItems();
        SyncDetachedIconWindows();
        if (autoChanged)
            Save();
    }

    public void Save()
    {
        try
        {
            store.Save(Workspace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void NotifyStateChanged() => StateChanged?.Invoke();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        desktopRefreshTimer.Stop();
        StopNativeParkingWatch();
        marqueeSelector.Dispose();
        folderFlyout?.Close();
        folderFlyout = null;
        CloseAllBoxWindows();
        CloseAllSystemIconWindows();
        CloseAllDetachedIconWindows();
        StopDesktopWatchers();
        RestoreParkedNativeIcons();
        RestoreNativeIconsIfHiddenByUs();
        Save();
    }

    private const uint EventObjectCreate = 0x8000;
    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectReorder = 0x8004;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint WinEventOutOfContext = 0;

    private delegate void WinEventProc(
        IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    private void StopNativeParkingTimer() => StopNativeParkingWatch();

    private void StopNativeParkingWatch()
    {
        nativeParkingTimer.Stop();
        nativeReparkTimer.Stop();
        nativeParkingDebounceTimer.Stop();
        UnhookNativeDesktopListView();
    }

    private void StartNativeParkingWatch()
    {
        IntPtr lv = DesktopHostService.FindDesktopShellHandles().ListView;
        if (lv != IntPtr.Zero && lv != nativeListViewHwnd)
            HookNativeDesktopListView(lv);
        if (!nativeParkingTimer.IsEnabled)
        {
            nativePollTicks = 0;
            nativeParkingTimer.Start();
        }
    }

    internal static IEnumerable<string> GetReparkCandidates(DesktopWorkspaceData workspace) =>
        workspace.ParkedNativeIcons.Keys.Except(
            workspace.DetachedDesktopItems.Select(item => item.Path), StringComparer.OrdinalIgnoreCase);

    private void ScheduleNativeRepark()
    {
        // 以首个事件为准合并一帧内的通知，不让后续图标的位置变化不断延后处理。
        if (Workspace.ParkedNativeIcons.Count > 0 && !nativeReparkTimer.IsEnabled)
            nativeReparkTimer.Start();
    }

    private void RequestReconcileNativeParking()
    {
        if (disposed || !IsNativeHybridActive) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(RequestReconcileNativeParking);
            return;
        }

        ScheduleNativeRepark();
        nativeParkingDebounceTimer.Stop();
        nativeParkingDebounceTimer.Start();
    }

    private void HookNativeDesktopListView(IntPtr lv)
    {
        UnhookNativeDesktopListView();
        if (lv == IntPtr.Zero) return;
        GetWindowThreadProcessId(lv, out uint pid);
        nativeWinEventProc ??= OnNativeWinEvent;
        nativeWinEventHook = SetWinEventHook(
            EventObjectCreate, EventObjectLocationChange, IntPtr.Zero,
            nativeWinEventProc, pid, 0, WinEventOutOfContext);
        nativeListViewHwnd = lv;
    }

    private void UnhookNativeDesktopListView()
    {
        if (nativeWinEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(nativeWinEventHook);
            nativeWinEventHook = IntPtr.Zero;
        }
        nativeListViewHwnd = IntPtr.Zero;
    }

    private void OnNativeWinEvent(
        IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd != nativeListViewHwnd) return;
        if (ev == EventObjectCreate || ev == EventObjectDestroy ||
            ev == EventObjectReorder || ev == EventObjectLocationChange)
        {
            RequestReconcileNativeParking();
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private bool RestoreParkedNativeIcons()
    {
        if (Workspace.ParkedNativeIcons.Count == 0 && !Workspace.HasSavedDesktopFolderFlags)
            return true;
        return DesktopNativeIconService.RestoreParkedWorkspace(Workspace);
    }

    private void EnsureNativeParkingGuard()
    {
        if (nativeGuardStarted || Workspace.ParkedNativeIcons.Count == 0)
            return;
        nativeGuardStarted = true;
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("--desktop-icon-guard");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            using var guard = System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
        }
    }

    // 目录枚举可能因临时访问失败或数量上限缺项。只补回 Explorer 仍列出的已接管项，
    // 随后仍按当前分类、可见性和拖出记录决定是否释放，不能仅凭漏扫恢复图标。
    internal static IReadOnlyList<DirectoryEntryItem> IncludeMissingParkedEntries(
        IReadOnlyList<DirectoryEntryItem> entries, IEnumerable<string> parked,
        IReadOnlyDictionary<string, (int X, int Y)> shellPositions)
    {
        var seen = entries.Select(e => e.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<DirectoryEntryItem>? combined = null;
        foreach (string path in parked)
        {
            if (seen.Contains(path) || !shellPositions.ContainsKey(path)) continue;
            combined ??= entries.ToList();
            combined.Add(new DirectoryEntryItem(Path.GetFileName(path), path, Directory.Exists(path), default, default));
        }
        return combined ?? entries;
    }

    private HashSet<string> GetManagedDesktopPaths(IReadOnlyDictionary<string, (int X, int Y)> shellPositions)
    {
        var managedCategories = Workspace.Boxes
            .Where(b => b.Visible && b.Kind == DesktopBoxKind.DesktopCategory)
            .Select(b => b.Category)
            .ToHashSet();
        if (managedCategories.Count == 0)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var scanned = DesktopOrganizerService.ScanDesktopEntries();
        var entries = IncludeMissingParkedEntries(scanned, Workspace.ParkedNativeIcons.Keys, shellPositions);
        if (entries.Count > scanned.Count)
            CrashLog.Report($"Desktop.ScanMissing count={entries.Count - scanned.Count}", null);
        return DesktopOrganizerService.FindManagedDesktopPaths(
            entries,
            managedCategories,
            Workspace.SmartAppCategorization,
            GetDetachedPathSet(),
            Workspace.CategoryOverrides);
    }

    /// <summary>
    /// 原生混合模式的核心对账：把可见分类盒子接管的桌面图标保存原位置后移到屏外，
    /// 把不再接管的图标恢复原位，并在有屏外图标期间临时关闭“自动排列/对齐网格”以保证显式坐标生效。
    /// </summary>
    private void ReconcileNativeDesktopParking()
    {
        if (disposed || !IsNativeHybridActive)
            return;
        if (nativeParkingBusy)
        {
            nativeParkingReschedule = true;
            return;
        }

        nativeParkingBusy = true;
        try
        {
            do
            {
                nativeParkingReschedule = false;
                ReconcileNativeDesktopParkingCore();
            }
            while (nativeParkingReschedule && !disposed && IsNativeHybridActive);
        }
        finally
        {
            nativeParkingBusy = false;
        }
    }

    private void ReconcileNativeDesktopParkingCore()
    {
        // 原生桌面上显式拖出的项目若文件已删除/改名，及时清理记录，避免长期占用“取消接管”路径。
        if (Workspace.DetachedDesktopItems.RemoveAll(i => !File.Exists(i.Path) && !Directory.Exists(i.Path)) > 0)
        {
            Save();
            NotifyStateChanged();
        }

        bool hasVisibleCategoryBoxes = Workspace.Boxes.Any(b =>
            b.Visible && b.Kind == DesktopBoxKind.DesktopCategory);
        if (!hasVisibleCategoryBoxes &&
            Workspace.ParkedNativeIcons.Count == 0 &&
            !Workspace.HasSavedDesktopFolderFlags)
        {
            StopNativeParkingWatch();
            return;
        }

        StartNativeParkingWatch();
        if (Workspace.ParkedNativeIcons.Count > 0)
            EnsureNativeParkingGuard();
        if (!nativeIconService.TryGetPositions(out var current)) return;

        var managedPaths = GetManagedDesktopPaths(current);
        if (managedPaths.Count == 0 &&
            Workspace.ParkedNativeIcons.Count == 0 &&
            !Workspace.HasSavedDesktopFolderFlags)
        {
            StopNativeParkingWatch();
            return;
        }

        bool stateChanged = false;
        bool changedBeforeMoves = false;
        var parkMoves = new List<(string Path, int X, int Y)>();
        var restoreMoves = new List<(string Path, int X, int Y)>();
        var restoreResolvedPaths = new List<string>();

        // 已不再接管的记录：仍在屏外则恢复原位置；缺失文件直接清理记录
        foreach (var kv in Workspace.ParkedNativeIcons.ToList())
        {
            if (managedPaths.Contains(kv.Key)) continue;

            if (current.TryGetValue(kv.Key, out var pos))
            {
                if (DesktopNativeIconService.IsParked(pos))
                {
                    restoreMoves.Add((kv.Key, (int)Math.Round(kv.Value.X), (int)Math.Round(kv.Value.Y)));
                    restoreResolvedPaths.Add(kv.Key);
                }
                else
                {
                    Workspace.ParkedNativeIcons.Remove(kv.Key);
                    stateChanged = true;
                    changedBeforeMoves = true;
                }
            }
            else if (!File.Exists(kv.Key) && !Directory.Exists(kv.Key))
            {
                Workspace.ParkedNativeIcons.Remove(kv.Key);
                stateChanged = true;
                changedBeforeMoves = true;
            }
        }

        // 新接管图标：先记录原位置（落盘后再移动），再收集屏外移动
        foreach (string path in managedPaths)
        {
            if (!current.TryGetValue(path, out var pos)) continue;
            if (DesktopNativeIconService.IsParked(pos)) continue;

            if (!Workspace.ParkedNativeIcons.ContainsKey(path))
            {
                Workspace.ParkedNativeIcons[path] = new DesktopIconPosition { X = pos.X, Y = pos.Y };
                stateChanged = true;
                changedBeforeMoves = true;
            }
            parkMoves.Add((path, DesktopNativeIconService.ParkX, DesktopNativeIconService.ParkY));
        }

        // 仅在有已接管/待接管图标时关闭自动排列与对齐网格，并保存原始标志
        bool hasManagedOrParked = managedPaths.Count > 0 || Workspace.ParkedNativeIcons.Count > 0;
        if (hasManagedOrParked && nativeIconService.TryGetFolderFlags(out uint flags))
        {
            uint blockingOn = flags & DesktopNativeIconService.BlockingFlags;
            if (blockingOn != 0)
            {
                Workspace.SavedDesktopFolderFlags = Workspace.HasSavedDesktopFolderFlags
                    ? Workspace.SavedDesktopFolderFlags | blockingOn
                    : blockingOn;
                Workspace.HasSavedDesktopFolderFlags = true;
                stateChanged = true;
                changedBeforeMoves = true;
                nativeIconService.TrySetFolderFlags(DesktopNativeIconService.BlockingFlags, 0);
            }
        }

        if (changedBeforeMoves)
        {
            Save();
            NotifyStateChanged();
        }
        else if (stateChanged)
        {
            Save();
            NotifyStateChanged();
        }

        if (parkMoves.Count > 0)
        {
            // 首次整理或用户变更分类不是 Explorer 重排，保留其他图标的手动位置。
            if (!changedBeforeMoves && restoreMoves.Count == 0)
                DesktopNativeIconService.AppendSortMoves(current, parkMoves);
            nativeIconService.TrySetPositions(parkMoves);
        }
        if (restoreMoves.Count > 0)
            CrashLog.Report($"Desktop.ReleaseRequested count={restoreMoves.Count}", null);

        bool restoreSucceeded = true;
        if (restoreMoves.Count > 0)
            restoreSucceeded = nativeIconService.TrySetPositions(restoreMoves);

        if (restoreSucceeded && restoreResolvedPaths.Count > 0)
        {
            bool removed = false;
            foreach (string path in restoreResolvedPaths)
                removed |= Workspace.ParkedNativeIcons.Remove(path);
            if (removed)
            {
                Save();
                NotifyStateChanged();
            }
        }

        // 所有接管都已释放后恢复桌面视图原始标志
        bool stillHasManagedOrParked = managedPaths.Count > 0 || Workspace.ParkedNativeIcons.Count > 0;
        if (!stillHasManagedOrParked && Workspace.HasSavedDesktopFolderFlags)
        {
            if (nativeIconService.TrySetFolderFlags(
                    DesktopNativeIconService.BlockingFlags, Workspace.SavedDesktopFolderFlags))
            {
                Workspace.HasSavedDesktopFolderFlags = false;
                Workspace.SavedDesktopFolderFlags = 0;
                Save();
                NotifyStateChanged();
            }
        }

        if (managedPaths.Count > 0 || Workspace.ParkedNativeIcons.Count > 0)
        {
            EnsureNativeParkingGuard();
            StartNativeParkingWatch();
        }
        else
        {
            StopNativeParkingWatch();
        }
    }

    private void ApplyActiveDesktopMode()
    {
        foreach (var box in Workspace.Boxes)
        {
            if (box.Visible)
                EnsureBoxWindowShown(box);
            else
                CloseBoxWindow(box.Id);
        }

        if (Workspace.NativeHybridMode)
        {
            RestoreNativeIconsIfHiddenByUs();
            Workspace.DetachedDesktopItems.RemoveAll(i => i.AutoUnmanaged);
        }
        else
        {
            StopNativeParkingTimer();
            RestoreParkedNativeIcons();
            if (Workspace.HideNativeDesktopIcons)
            {
                CaptureNativeSystemIconPositions();
                if (DesktopHostService.SetNativeDesktopIconsVisible(false))
                    Workspace.NativeIconsHiddenByPinDock = true;
            }
            else
            {
                RestoreNativeIconsIfHiddenByUs();
                Workspace.DetachedDesktopItems.RemoveAll(i => i.AutoUnmanaged);
            }
        }

        // 旧版退出时可能已将多个停靠文件夹保存到同一个屏幕边角。
        if (Workspace.FolderAnchor != DesktopFolderAnchor.Free && openFolderIconWindows.Count > 1 &&
            openFolderIconWindows.Values.Select(w => w.GetPixelBounds()).DistinctBy(b => (b.X, b.Y)).Count() < openFolderIconWindows.Count)
        {
            ArrangeAllDesktopIcons(arrangeSystemIcons: false);
        }

        if (Workspace.NativeHybridMode)
        {
            CloseAllSystemIconWindows();
            CloseAllDetachedIconWindows();
            marqueeSelector.SetEnabled(false);
            ResolveExistingOverlaps();
            SyncDesktopWatchers();
            ReconcileNativeDesktopParking();
            Save();
            return;
        }

        SyncSystemIconWindows();
        bool autoChanged = ReconcileAutoUnmanagedDesktopItems();
        SyncDetachedIconWindows();
        ResolveExistingOverlaps();
        SyncDesktopWatchers();
        marqueeSelector.SetEnabled(Workspace.DesktopModeEnabled && Workspace.HideNativeDesktopIcons);
        if (autoChanged)
            Save();
    }

    /// <summary>
    /// 启动或恢复桌面模式时检查已有独立图标是否与收纳文件夹、系统图标或其它独立图标重叠，
    /// 若存在重叠则自动轻推至最近无重叠空位，避免历史重叠状态无法点击。
    /// </summary>
    private void ResolveExistingOverlaps()
    {
        if (openDetachedIconWindows.Count == 0)
            return;

        bool movedAny = false;
        foreach (var detWin in openDetachedIconWindows.Values.ToList())
        {
            var cur = detWin.GetPixelBounds();
            if (cur.Width <= 0 || cur.Height <= 0)
                continue;

            bool overlaps = false;
            foreach (var other in AllSelectableIcons())
            {
                if (ReferenceEquals(other, detWin)) continue;
                var o = other.GetPixelBounds();
                if (o.Width > 0 && o.Height > 0 && DesktopOrganizerService.RectsOverlap(cur, o))
                {
                    overlaps = true;
                    break;
                }
            }

            if (!overlaps)
                continue;

            var (rx, ry) = ResolveNonOverlappingPositionFor(detWin, cur.X, cur.Y, cur.Width, cur.Height);
            if (Math.Abs(rx - detWin.Item.X) > 0.5 || Math.Abs(ry - detWin.Item.Y) > 0.5)
            {
                detWin.Item.X = rx;
                detWin.Item.Y = ry;
                detWin.ApplyPosition();
                movedAny = true;
            }
        }

        if (movedAny)
            Save();
    }

    public bool HasMarqueeSelection => AllSelectableIcons().Any(i => i.IsMarqueeSelected);

    public bool IsPointInsideSelectableIcon((int X, int Y) pt) =>
        AllSelectableIcons().Any(i => i.GetPixelBounds().Contains(pt.X, pt.Y));

    public void UpdateMarqueeSelection(ScreenRect marqueeRect)
    {
        foreach (var icon in AllSelectableIcons())
            icon.SetMarqueeSelected(DesktopMarqueeSelector.RectsIntersect(icon.GetPixelBounds(), marqueeRect));
    }

    public void ClearMarqueeSelection()
    {
        foreach (var icon in AllSelectableIcons())
            icon.SetMarqueeSelected(false);
    }

    public bool BeginGroupDragIfMultiSelected(IDesktopSelectableIcon leader)
    {
        if (!leader.IsMarqueeSelected)
        {
            ClearMarqueeSelection();
            return false;
        }

        var selected = AllSelectableIcons().Where(i => i.IsMarqueeSelected && !i.IsPositionLocked).ToList();
        if (selected.Count <= 1)
            return false;

        foreach (var icon in selected)
            icon.BeginGroupDrag();
        return true;
    }

    public void MoveSelectedGroupBy(int dx, int dy)
    {
        foreach (var icon in AllSelectableIcons())
        {
            if (icon.IsMarqueeSelected && !icon.IsPositionLocked)
                icon.ApplyGroupDragOffset(dx, dy);
        }
    }

    public bool IsGroupAllDetachedIcons()
    {
        var selected = AllSelectableIcons().Where(i => i.IsMarqueeSelected && !i.IsPositionLocked).ToList();
        return selected.Count > 0 && selected.All(i => i is DesktopDetachedIconWindow);
    }

    public void CommitSelectedGroupDrag((int X, int Y)? dropCursor = null)
    {
        ClearFolderDropHover();
        var selected = AllSelectableIcons().Where(i => i.IsMarqueeSelected && !i.IsPositionLocked).ToList();
        if (selected.Count == 0)
            return;

        if (dropCursor.HasValue && selected.All(i => i is DesktopDetachedIconWindow))
        {
            var detachedList = selected.OfType<DesktopDetachedIconWindow>().ToList();
            if (TryDropDetachedItems(detachedList, dropCursor.Value))
                return;
        }

        var remaining = new HashSet<IDesktopSelectableIcon>(selected);
        foreach (var icon in selected)
        {
            remaining.Remove(icon);
            icon.CommitGroupDragPosition(remaining);
        }
        Save();
    }

    private IEnumerable<IDesktopSelectableIcon> AllSelectableIcons()
    {
        foreach (var icon in openFolderIconWindows.Values) yield return icon;
        foreach (var icon in openSystemIconWindows.Values) yield return icon;
        foreach (var icon in openDetachedIconWindows.Values) yield return icon;
    }

    private void CaptureNativeSystemIconPositions()
    {
        if (DesktopHostService.AreNativeDesktopIconsVisible() != true)
            return;

        var nativePositions = DesktopSystemIconsService.TryReadNativeSystemIconPositions();
        foreach (var kv in nativePositions)
        {
            if (!Workspace.SystemIconPositions.ContainsKey(kv.Key))
                Workspace.SystemIconPositions[kv.Key] = kv.Value;
        }
    }

    private void SyncSystemIconWindows()
    {
        bool shouldShow = Workspace.DesktopModeEnabled &&
                          !Workspace.NativeHybridMode &&
                          Workspace.HideNativeDesktopIcons &&
                          Workspace.KeepSystemIconsOnDesktop;

        if (!shouldShow)
        {
            CloseAllSystemIconWindows();
            return;
        }

        var desired = new HashSet<SystemDesktopIconKind>(Workspace.KeptSystemIcons);
        foreach (var kind in openSystemIconWindows.Keys.ToList())
        {
            if (!desired.Contains(kind))
            {
                openSystemIconWindows[kind].Close();
                openSystemIconWindows.Remove(kind);
            }
        }

        foreach (var kind in Workspace.KeptSystemIcons)
        {
            if (openSystemIconWindows.TryGetValue(kind, out var existing))
            {
                existing.RefreshVisual();
                existing.ApplyPosition();
                continue;
            }

            var win = new DesktopSystemIconWindow(kind, this, controller);
            openSystemIconWindows[kind] = win;
            win.Show();
        }
    }

    /// <summary>
    /// 将不属于任何可见分类盒子的桌面项目同步为独立桌面图标（复用脱管图标窗口，AutoUnmanaged=true）。
    /// 新复制/拖入桌面的文件、隐藏分类盒子后露出的项目以及没有对应分类盒子的文档/图片/文件夹都会落到这里，
    /// 避免隐藏原生桌面图标时不可见；当分类盒子重新可见或被一键整理接管后自动收回独立图标。
    /// </summary>
    private bool ReconcileAutoUnmanagedDesktopItems()
    {
        if (!Workspace.DesktopModeEnabled || !Workspace.HideNativeDesktopIcons || Workspace.NativeHybridMode)
            return false;

        var explicitPaths = GetExplicitDetachedPathSet();
        var managedCategories = Workspace.Boxes
            .Where(b => b.Visible && b.Kind == DesktopBoxKind.DesktopCategory)
            .Select(b => b.Category)
            .ToHashSet();

        var entries = DesktopOrganizerService.ScanDesktopEntries();
        var desiredPaths = DesktopOrganizerService.FindUnmanagedDesktopPaths(
            entries,
            managedCategories,
            Workspace.SmartAppCategorization,
            explicitPaths,
            Workspace.CategoryOverrides);

        bool changed = false;
        for (int i = Workspace.DetachedDesktopItems.Count - 1; i >= 0; i--)
        {
            var item = Workspace.DetachedDesktopItems[i];
            if (!item.AutoUnmanaged) continue;
            if (desiredPaths.Contains(item.Path)) continue;

            Workspace.DetachedDesktopItems.RemoveAt(i);
            if (openDetachedIconWindows.Remove(item.Path, out var staleWindow))
                staleWindow.Close();
            changed = true;
        }

        var existingAutoPaths = new HashSet<string>(
            Workspace.DetachedDesktopItems
                .Where(i => i.AutoUnmanaged)
                .Select(i => i.Path),
            StringComparer.OrdinalIgnoreCase);

        var newEntries = entries
            .Where(e => desiredPaths.Contains(e.FullPath) && !existingAutoPaths.Contains(e.FullPath))
            .ToList();
        if (newEntries.Count == 0)
            return changed;

        var (dpiX, dpiY) = GetActiveDpiScale();
        double pixelW = Math.Round(84 * dpiX);
        double pixelH = Math.Round(94 * dpiY);

        var occupied = new List<ScreenRect>();
        foreach (var icon in AllSelectableIcons())
        {
            var rect = icon.GetPixelBounds();
            if (rect.Width > 0 && rect.Height > 0)
                occupied.Add(rect);
        }

        var monitors = MonitorQuery.All();
        var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
        var primarySafeWork = DesktopOrganizerService.GetSafeDesktopWorkArea(
            primary.WorkingArea, controller.Data.Settings, dpiX, dpiY);
        bool anchorAtCursor = DesktopHostService.TryGetDesktopCursorPoint(out var cursor);

        foreach (var entry in newEntries)
        {
            double desiredX = anchorAtCursor ? cursor.X - pixelW / 2 : primarySafeWork.X + Math.Round(14 * dpiX);
            double desiredY = anchorAtCursor ? cursor.Y - pixelH / 2 : primarySafeWork.Y + Math.Round(14 * dpiY);
            var targetMonitor = monitors.FirstOrDefault(m => m.WorkingArea.Contains(desiredX + pixelW / 2, desiredY + pixelH / 2))
                                ?? primary;
            var targetSafeWork = ReferenceEquals(targetMonitor, primary)
                ? primarySafeWork
                : DesktopOrganizerService.GetSafeDesktopWorkArea(
                    targetMonitor.WorkingArea, controller.Data.Settings, dpiX, dpiY);

            var (resolvedX, resolvedY) = DesktopOrganizerService.ResolveNonOverlappingPosition(
                desiredX, desiredY, pixelW, pixelH, targetSafeWork, occupied, dpiX, dpiY);
            occupied.Add(new ScreenRect(resolvedX, resolvedY, pixelW, pixelH));

            Workspace.DetachedDesktopItems.Add(new DetachedDesktopItem
            {
                Path = entry.FullPath,
                Name = GetDesktopEntryDisplayName(entry),
                X = resolvedX,
                Y = resolvedY,
                AutoUnmanaged = true
            });
            changed = true;
        }

        return changed;
    }

    private static string GetDesktopEntryDisplayName(DirectoryEntryItem entry)
    {
        if (!entry.IsDirectory &&
            (entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
             entry.Name.EndsWith(".url", StringComparison.OrdinalIgnoreCase)))
        {
            string baseName = Path.GetFileNameWithoutExtension(entry.Name);
            if (baseName.Length > 0)
                return baseName;
        }
        return entry.Name;
    }

    /// <summary>
    /// 重新纳入整理时为仍缺少可见分类盒子的分类补建盒子，避免用户点击「重新纳入整理」后项目因分类没有盒子而消失。
    /// </summary>
    private List<DesktopBoxConfig> EnsureCategoryBoxesForPaths(IEnumerable<string> paths)
    {
        var pathSet = new HashSet<string>(
            paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var created = new List<DesktopBoxConfig>();
        if (pathSet.Count == 0)
            return created;

        var desktopEntries = DesktopOrganizerService.ScanDesktopEntries();
        var matchingEntries = desktopEntries
            .Where(e => pathSet.Contains(e.FullPath))
            .ToList();
        if (matchingEntries.Count == 0)
            return created;

        var visibleCategories = Workspace.Boxes
            .Where(b => b.Visible && b.Kind == DesktopBoxKind.DesktopCategory)
            .Select(b => b.Category)
            .ToHashSet();

        DesktopCategoryKind EffectiveCategory(DirectoryEntryItem entry) =>
            Workspace.CategoryOverrides.TryGetValue(entry.FullPath, out var overridden)
                ? overridden
                : DesktopOrganizerService.Classify(entry, Workspace.SmartAppCategorization);

        var buckets = new List<DesktopCategoryBucket>();
        foreach (var group in matchingEntries
                     .GroupBy(EffectiveCategory)
                     .Where(g => !visibleCategories.Contains(g.Key)))
        {
            var title = DesktopOrganizerService.GetCategoryTitle(
                group.Key, controller.Data.Settings.IsEnglish, Workspace.SmartAppCategorization);
            buckets.Add(new DesktopCategoryBucket(group.Key, title, group.ToList()));
        }
        if (buckets.Count == 0)
            return created;

        var monitor = MonitorQuery.Resolve(controller.Data.Settings);
        var (dpiX, dpiY) = GetActiveDpiScale();
        var safeWork = DesktopOrganizerService.GetSafeDesktopWorkArea(
            monitor.WorkingArea, controller.Data.Settings, dpiX, dpiY);
        bool reserveSystemColumn = Workspace.DesktopModeEnabled &&
                                   !Workspace.NativeHybridMode &&
                                   Workspace.HideNativeDesktopIcons &&
                                   Workspace.KeepSystemIconsOnDesktop &&
                                   Workspace.KeptSystemIcons.Count > 0;
        var style = Workspace.OrganizeAsFolderIcons
            ? DesktopBoxDisplayStyle.FolderIcon
            : DesktopBoxDisplayStyle.ExpandedBox;
        var preview = new DesktopOrganizePreview(buckets, buckets.Sum(b => b.Items.Count));
        created = DesktopOrganizerService.CreateCategoryBoxes(
            preview,
            safeWork,
            monitor.DeviceName,
            reserveSystemColumn,
            style,
            EffectiveFolderAnchor,
            dpiX,
            dpiY);

        foreach (var box in created)
        {
            if (box.DisplayStyle == DesktopBoxDisplayStyle.ExpandedBox)
            {
                var (cascadeX, cascadeY, _) = NextCascadePosition();
                box.X = cascadeX;
                box.Y = cascadeY;
            }
            Workspace.Boxes.Add(box);
            if (Workspace.DesktopModeEnabled && box.Visible)
                EnsureBoxWindowShown(box);
        }

        return created;
    }

    private void SyncDetachedIconWindows()
    {
        bool shouldShow = Workspace.DesktopModeEnabled &&
                          !Workspace.NativeHybridMode &&
                          Workspace.HideNativeDesktopIcons;
        if (!shouldShow)
        {
            CloseAllDetachedIconWindows();
            return;
        }

        // 清理已从磁盘删除的残留项
        Workspace.DetachedDesktopItems.RemoveAll(i => !File.Exists(i.Path) && !Directory.Exists(i.Path));

        var desired = new HashSet<string>(Workspace.DetachedDesktopItems.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
        foreach (string path in openDetachedIconWindows.Keys.ToList())
        {
            if (!desired.Contains(path))
            {
                openDetachedIconWindows[path].Close();
                openDetachedIconWindows.Remove(path);
            }
        }

        foreach (var item in Workspace.DetachedDesktopItems)
        {
            if (openDetachedIconWindows.TryGetValue(item.Path, out var existing))
            {
                existing.ApplyPosition();
                continue;
            }

            var win = new DesktopDetachedIconWindow(item, this, controller, icons);
            openDetachedIconWindows[item.Path] = win;
            win.Show();
        }
    }

    private void CloseAllSystemIconWindows()
    {
        foreach (var win in openSystemIconWindows.Values.ToList())
            win.Close();
        openSystemIconWindows.Clear();
    }

    private void CloseAllDetachedIconWindows()
    {
        foreach (var win in openDetachedIconWindows.Values.ToList())
            win.Close();
        openDetachedIconWindows.Clear();
    }

    private void EnsureBoxWindowShown(DesktopBoxConfig box)
    {
        if (box.DisplayStyle == DesktopBoxDisplayStyle.FolderIcon)
        {
            if (openWindows.Remove(box.Id, out var oldExpanded))
                oldExpanded.Close();

            if (openFolderIconWindows.TryGetValue(box.Id, out var existingIcon))
            {
                existingIcon.ApplyPositionFromConfig();
                existingIcon.RefreshContent();
                return;
            }

            var iconWindow = new DesktopFolderIconWindow(box, this, controller, icons);
            openFolderIconWindows[box.Id] = iconWindow;
            iconWindow.Show();
            return;
        }

        if (openFolderIconWindows.Remove(box.Id, out var oldIcon))
            oldIcon.Close();

        if (openWindows.TryGetValue(box.Id, out var existing))
        {
            existing.ApplyVisualChrome();
            existing.ApplyBoundsFromConfig();
            existing.RefreshContent();
            return;
        }

        var window = new DesktopBoxWindow(box, this, controller, icons);
        openWindows[box.Id] = window;
        window.Show();
    }

    private void CloseBoxWindow(Guid id)
    {
        if (openWindows.Remove(id, out var window))
            window.Close();
        if (openFolderIconWindows.Remove(id, out var iconWindow))
            iconWindow.Close();
    }

    private void CloseAllBoxWindows()
    {
        foreach (var window in openWindows.Values.ToList())
            window.Close();
        openWindows.Clear();

        foreach (var iconWin in openFolderIconWindows.Values.ToList())
            iconWin.Close();
        openFolderIconWindows.Clear();
    }

    private void RefreshCategoryBoxes()
    {
        foreach (var win in openWindows.Values)
        {
            if (win.Config.Kind == DesktopBoxKind.DesktopCategory)
                win.RefreshContent();
        }
        foreach (var iconWin in openFolderIconWindows.Values)
        {
            if (iconWin.Config.Kind == DesktopBoxKind.DesktopCategory)
            {
                iconWin.RefreshContent();
                folderFlyout?.RefreshIfOpenFor(iconWin.Config.Id);
            }
        }
    }

    private void RestoreNativeIconsIfHiddenByUs()
    {
        if (!Workspace.NativeIconsHiddenByPinDock)
            return;

        DesktopHostService.SetNativeDesktopIconsVisible(true);
        Workspace.NativeIconsHiddenByPinDock = false;
    }

    private void SyncDesktopWatchers()
    {
        bool needWatch = Workspace.DesktopModeEnabled &&
                         (Workspace.HideNativeDesktopIcons ||
                          Workspace.Boxes.Any(b => b.Visible && b.Kind == DesktopBoxKind.DesktopCategory));

        if (!needWatch)
        {
            StopDesktopWatchers();
            return;
        }

        if (desktopWatchers.Count > 0)
            return;

        foreach (string dir in DesktopOrganizerService.GetSystemDesktopDirectories())
        {
            try
            {
                var watcher = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                    EnableRaisingEvents = true
                };
                FileSystemEventHandler onChanged = (_, _) => ScheduleDesktopCategoryRefresh();
                RenamedEventHandler onRenamed = (_, _) => ScheduleDesktopCategoryRefresh();
                watcher.Created += onChanged;
                watcher.Deleted += onChanged;
                watcher.Changed += onChanged;
                watcher.Renamed += onRenamed;
                desktopWatchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }
    }

    private void ScheduleDesktopCategoryRefresh()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (disposed) return;
            desktopRefreshTimer.Stop();
            desktopRefreshTimer.Start();
        });
    }

    private void StopDesktopWatchers()
    {
        foreach (var watcher in desktopWatchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        desktopWatchers.Clear();
    }

    private (double X, double Y, string? MonitorName) NextCascadePosition()
    {
        var monitor = MonitorQuery.Resolve(controller.Data.Settings);
        var work = monitor.WorkingArea;
        int offsetIndex = Workspace.Boxes.Count % 8;
        double x = work.X + 36 + offsetIndex * 34;
        double y = work.Y + 36 + offsetIndex * 34;
        return (Math.Round(x), Math.Round(y), monitor.DeviceName);
    }
}
