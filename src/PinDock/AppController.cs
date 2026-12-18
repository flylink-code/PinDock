using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using PinDock.Desktop;

namespace PinDock;

public sealed class AppController : IDisposable
{
    private const int PersistentAvoidEnterDelayMs = 200;
    private const int PersistentAvoidExitDelayMs = 300;

    private readonly LibraryStore store;
    private readonly ShellIconService icons = new();
    private readonly ThemeService theme = new();
    private readonly HotkeyService hotkeys = new();
    private readonly TrayService tray = new();
    private readonly FullscreenWatcher fullscreen = new();
    private readonly AutoHideController autoHide = new();
    private readonly DockWindow dock;
    private readonly EdgeHandleWindow edgeHandle = new();
    private readonly WebPanelWindow webPanel;
    private readonly TrayFlyoutWindow trayFlyout;
    private readonly DispatcherTimer environmentRelayoutTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer foregroundMaxPollTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private DisplayMode appliedMode;
    private bool appliedDesktopLayerOnly;
    private bool dialogOpen;
    private bool suppressedByFullscreen;
    private bool persistentAvoidActive;
    private long persistentAvoidMatchSince;
    private long persistentAvoidClearSince;
    private bool disposed;
    // 常驻模式下表示“被快捷键临时收起”，快捷键呼出模式下表示“被快捷键呼出”。
    private bool toggled;
    // 仅桌面显示子模式：表示被快捷键/托盘临时呼出到最顶层。
    private bool desktopSummoned;

    public LibraryData Data { get; }
    public DesktopBoxManager DesktopBoxes { get; }
    public InstalledAppsService InstalledApps { get; } = new();
    public IReadOnlyList<Bookmark> OverflowItems => dock.OverflowItems;
    public bool IsDockVisible => dock.IsShown;
    public bool IsDesktopLayerOnly => IsDesktopLayerOnlyConfigured;
    public bool IsDesktopSummoned => IsDesktopLayerOnlyConfigured && desktopSummoned;
    public bool IsDesktopModeEnabled => DesktopBoxes.Workspace.DesktopModeEnabled;

    public AppController(string? initialAddPath = null)
    {
        string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PinDock");
        store = new LibraryStore(dataDir);
        try { Data = store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or UnsupportedLibraryVersionException)
        {
            MessageBox.Show($"无法读取收藏，未覆盖配置：{ex.Message}");
            throw;
        }

        theme.Apply(Data.Settings);
        DesktopBoxes = new DesktopBoxManager(dataDir, this, icons);
        dock = new DockWindow(icons);
        webPanel = new WebPanelWindow(this, icons);
        trayFlyout = new TrayFlyoutWindow(this, icons);
        webPanel.Prewarm();

        DesktopBoxes.StateChanged += () =>
        {
            webPanel.RefreshIfVisible();
            trayFlyout.RefreshIfVisible();
        };

        dock.LaunchRequested += bookmark => _ = LaunchAsync(bookmark);
        dock.AppRecentLaunchRequested += (app, recentItem) => _ = LaunchAppRecentAsync(app, recentItem);
        dock.EditRequested += EditBookmarkInteractive;
        dock.UnpinRequested += TogglePin;
        dock.RemoveRequested += RemoveBookmarkWithConfirm;
        dock.ConfigureGroupRequested += groupName => webPanel.ShowGroupModal(groupName);
        dock.LibraryRequested += () => webPanel.ShowLibrary();
        dock.InstalledAppsRequested += () => webPanel.ShowLibrary(focusInstalledApps: true);
        dock.OverflowRequested += () => webPanel.ShowLibrary(true);
        dock.AddRequested += AddBookmarkInteractive;
        dock.AddFolderRequested += AddFolderInteractive;
        dock.AddFileRequested += AddFileInteractive;
        dock.FilesDropped += AddPaths;
        dock.FilesDroppedAt += (paths, targetToken, insertAfter) => AddPathsAt(paths, targetToken, insertAfter);
        dock.FilesDroppedToGroup += (paths, groupName) => AddPathsToGroup(paths, groupName);
        dock.SettingsRequested += () => webPanel.ShowSettings();
        dock.DesktopSettingsRequested += () => webPanel.ShowSettings("desktop");
        dock.ToggleDesktopModeRequested += ToggleDesktopMode;
        dock.OneClickOrganizeDesktopRequested += () => RunOneClickOrganizeDesktopInteractive();
        dock.AddDesktopFolderBoxRequested += CreateFolderPortalBoxInteractive;
        dock.ProjectGroupToDesktopRequested += ProjectGroupToDesktopBox;
        dock.ToggleThemeRequested += QuickToggleLightDarkTheme;
        dock.DrawerToggled += () =>
        {
            if (appliedMode == DisplayMode.EdgeAutoHide || persistentAvoidActive)
                autoHide.Reveal(true);
        };
        dock.QuickSettingsChanged += () =>
        {
            ApplySettings();
            webPanel.RefreshIfVisible();
            trayFlyout.RefreshIfVisible();
        };
        dock.ExitRequested += RequestExitApplication;
        dock.DragEnded += () =>
        {
            Persist();
            webPanel.RefreshIfVisible();
        };
        dock.EnvironmentChanged += ScheduleEnvironmentRelayout;
        dock.SummonedDeactivated += () =>
        {
            if (IsDesktopLayerOnlyConfigured && desktopSummoned)
            {
                desktopSummoned = false;
                SyncVisuals();
            }
        };

        environmentRelayoutTimer.Tick += (_, _) =>
        {
            environmentRelayoutTimer.Stop();
            if (!disposed)
            {
                RelayoutDock();
                DesktopBoxes.HandleDisplaySettingsChanged();
            }
        };

        foregroundMaxPollTimer.Tick += (_, _) => EvaluatePersistentAvoidance();

        edgeHandle.Hovered += () => autoHide.NotifyEdgeHovered();
        edgeHandle.Clicked += () =>
        {
            if (!suppressedByFullscreen && !autoHide.IsEdgeSuppressedByMaximized)
                autoHide.Reveal(false);
        };
        edgeHandle.DragHovered += () =>
        {
            if (!suppressedByFullscreen && !autoHide.IsEdgeSuppressedByMaximized)
                autoHide.Reveal(false);
        };
        autoHide.Configure(
            () => dock.IsGroupOpen || trayFlyout.IsVisible,
            () => dock.IsDragging,
            () => dialogOpen || (webPanel.IsVisible && webPanel.WindowState != WindowState.Minimized && NativeWindow.IsForeground(webPanel)),
            () => suppressedByFullscreen,
            () => dock.HitArea,
            () => dock.GroupBounds,
            () => DockLayout.EdgeTriggerFor(dock.CurrentWorkArea, dock.CurrentMonitorBounds, Data.Settings.DockEdge, dock.CurrentBounds, dock.CurrentDpiScale),
            () => dock.EdgeHandleRect,
            () => DockLayout.PhysicalEdgeFor(dock.CurrentMonitorBounds, Data.Settings.DockEdge, dock.CurrentBounds, dock.CurrentDpiScale),
            () => Data.Settings.DockEdge,
            () => Data.Settings.AutoHideRevealDelayMs,
            () => Data.Settings.MaximizedAutoHideMode,
            () => persistentAvoidActive || FullscreenWatcher.IsForegroundMaximizedOrFullscreen(dock.CurrentMonitorBounds, dock.CurrentWorkArea),
            OnAutoHideHiddenHealthCheck);
        autoHide.StateChanged += _ => SyncVisuals();
        autoHide.MaximizedEdgeSuppressionChanged += _ => SyncVisuals();
        autoHide.HoverFeedbackChanged += active => edgeHandle.SetHoverActive(active);

        tray.FlyoutRequested += () => trayFlyout.ToggleFlyout();
        tray.ToggleRequested += ToggleVisibility;
        tray.DesktopOrganizerRequested += () => webPanel.ShowSettings("desktop");
        tray.LibraryRequested += () => webPanel.ShowLibrary();
        tray.SettingsRequested += () => webPanel.ShowSettings();
        tray.ExitRequested += RequestExitApplication;

        hotkeys.Pressed += ToggleVisibility;
        fullscreen.Configure(() => dock.CurrentMonitorBounds);
        fullscreen.Changed += OnFullscreenChanged;
        theme.Changed += () =>
        {
            RelayoutDock();
            DesktopBoxes.RefreshThemeAndLanguage();
            webPanel.RefreshIfVisible();
            trayFlyout.RefreshIfVisible();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        tray.ApplyLanguage(Data.Settings.IsEnglish);
        if (Data.Settings.ExplorerContextMenu || ExplorerMenuService.IsRegistered())
        {
            try
            {
                ExplorerMenuService.SetRegistered(true, null, Data.Settings.IsEnglish);
                Data.Settings.ExplorerContextMenu = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException or Win32Exception)
            {
                CrashLog.Report("ExplorerMenu.StartupRegister", ex);
            }
        }
        if (ExplorerMenuService.IsDesktopBackgroundRegistered())
        {
            try { ExplorerMenuService.SetDesktopBackgroundRegistered(true, null, Data.Settings.IsEnglish); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException or Win32Exception)
            {
                CrashLog.Report("ExplorerMenu.StartupDesktopRegister", ex);
            }
        }

        dock.Bind(Data);
        dock.Relayout();
        ApplyDisplayMode();
        if (!IsDesktopLayerOnlyConfigured && !(appliedMode == DisplayMode.Persistent && persistentAvoidActive))
            RevealDock();
        RegisterHotkey();
        fullscreen.SetEnabled(Data.Settings.AvoidFullscreen);
        DesktopBoxes.Initialize();

        if (!string.IsNullOrWhiteSpace(initialAddPath))
            AddPaths([initialAddPath]);
    }

    public void ToggleDesktopMode() => DesktopBoxes.SetDesktopModeEnabled(!DesktopBoxes.Workspace.DesktopModeEnabled);

    public void HandleDesktopActionCommand(string command)
    {
        switch (command.ToLowerInvariant())
        {
            case ExplorerMenuService.CmdDesktopOrganize:
                RunOneClickOrganizeDesktopInteractive();
                break;
            case ExplorerMenuService.CmdDesktopAnchorRight:
                DesktopBoxes.SetFolderAnchor(DesktopFolderAnchor.Right);
                break;
            case ExplorerMenuService.CmdDesktopAnchorTop:
                DesktopBoxes.SetFolderAnchor(DesktopFolderAnchor.Top);
                break;
            case ExplorerMenuService.CmdDesktopAnchorBottom:
                DesktopBoxes.SetFolderAnchor(DesktopFolderAnchor.Bottom);
                break;
            case ExplorerMenuService.CmdDesktopAnchorLeft:
                DesktopBoxes.SetFolderAnchor(DesktopFolderAnchor.Left);
                break;
            case ExplorerMenuService.CmdDesktopArrange:
                DesktopBoxes.ArrangeAllDesktopIcons(DesktopIconSortMode.Default);
                break;
            case ExplorerMenuService.CmdDesktopSortName:
                DesktopBoxes.ArrangeAllDesktopIcons(DesktopIconSortMode.NameAsc);
                break;
            case ExplorerMenuService.CmdDesktopSortCount:
                DesktopBoxes.ArrangeAllDesktopIcons(DesktopIconSortMode.ItemCountDesc);
                break;
            case ExplorerMenuService.CmdDesktopToggle:
                ToggleDesktopMode();
                break;
            case ExplorerMenuService.CmdDesktopAddFolder:
                CreateFolderPortalBoxInteractive();
                break;
            case ExplorerMenuService.CmdDesktopAddCollection:
                CreateCollectionBoxInteractive();
                break;
            case ExplorerMenuService.CmdDesktopSettings:
                OpenSettingsPanel("desktop");
                break;
        }
    }

    public void SetDesktopModeEnabled(bool enabled) => DesktopBoxes.SetDesktopModeEnabled(enabled);

    public void SetHideNativeDesktopIcons(bool hide) => DesktopBoxes.SetHideNativeDesktopIcons(hide);

    public int RunOneClickOrganizeDesktopInteractive(bool? hideNativeOverride = null)
    {
        foreach (string dir in DesktopOrganizerService.GetSystemDesktopDirectories())
            DirectoryBrowserService.InvalidateCache(dir);
        var entries = DesktopOrganizerService.ScanDesktopEntries();
        if (entries.Count == 0)
        {
            MessageBox.Show(
                I18n.T(Data.Settings, "当前系统桌面没有可整理的图标或文件。", "No desktop icons or files were found to organize."),
                "PinDock",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return 0;
        }

        if (hideNativeOverride.HasValue)
            return DesktopBoxes.OneClickOrganizeDesktop(hideNativeOverride.Value);

        dialogOpen = true;
        try
        {
            var dialog = new DesktopOrganizeDialog(
                entries,
                icons,
                Data.Settings.IsEnglish,
                initialSmartCategorize: DesktopBoxes.Workspace.SmartAppCategorization,
                initialHideNativeIcons: DesktopBoxes.Workspace.HideNativeDesktopIcons || !DesktopBoxes.Workspace.DesktopModeEnabled,
                initialOrganizeAsFolderIcons: DesktopBoxes.Workspace.OrganizeAsFolderIcons,
                excludedPaths: DesktopBoxes.GetExplicitDetachedPathSet());

            if (dialog.ShowDialog() != true)
                return 0;

            if (DesktopBoxes.Workspace.SmartAppCategorization != dialog.SmartCategorize)
                DesktopBoxes.SetSmartAppCategorization(dialog.SmartCategorize);

            return DesktopBoxes.OneClickOrganizeDesktop(
                hideNativeIcons: dialog.HideNativeIcons,
                asFolderIcons: dialog.OrganizeAsFolderIcons);
        }
        finally
        {
            dialogOpen = false;
        }
    }

    public void CreateFolderPortalBoxInteractive()
    {
        dialogOpen = true;
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = I18n.T(Data.Settings, "选择要映射到桌面的文件夹", "Select a folder to map onto the desktop"),
                Multiselect = false
            };
            if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                DesktopBoxes.CreateFolderPortalBox(dialog.FolderName);
            }
        }
        finally
        {
            dialogOpen = false;
        }
    }

    public void CreateCollectionBoxInteractive()
    {
        dialogOpen = true;
        try
        {
            var prompt = new PromptDialog(
                I18n.T(Data.Settings, "新建桌面收藏盒子", "New Desktop Collection Box"),
                I18n.T(Data.Settings, "输入收藏盒子名称（可拖入常用应用、文件或文件夹，不移动原文件）：", "Enter a title for the collection box (drop apps, files, or folders without moving them):"),
                I18n.T(Data.Settings, "常用工具", "Quick Tools"));
            if (prompt.ShowDialog() == true && !string.IsNullOrWhiteSpace(prompt.Result))
            {
                DesktopBoxes.CreateCollectionBox(prompt.Result.Trim());
            }
        }
        finally
        {
            dialogOpen = false;
        }
    }

    public void ProjectGroupToDesktopBox(string groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName)) return;
        DesktopBoxes.CreateCollectionBox(groupName.Trim(), linkedGroupName: groupName.Trim());
    }

    public void ToggleDockFromFlyout() => ToggleVisibility();

    public void OpenEditorForNew() => webPanel.ShowEditor(null);

    public void OpenLibraryPanel() => webPanel.ShowLibrary();

    public void OpenSettingsPanel(string? page = null) => webPanel.ShowSettings(page);

    public void QuickToggleLightDarkTheme()
    {
        bool currentlyDark = Data.Settings.ThemeMode == ThemeMode.Dark ||
                             (Data.Settings.ThemeMode == ThemeMode.System && ThemeService.IsSystemDark());
        Data.Settings.ThemeMode = currentlyDark ? ThemeMode.Light : ThemeMode.Dark;
        ApplySettings();
        webPanel.RefreshIfVisible();
        trayFlyout.RefreshIfVisible();
    }

    public void ToggleLanguage()
    {
        Data.Settings.Language = Data.Settings.IsEnglish ? "zh-CN" : "en-US";
        if (Data.Settings.ExplorerContextMenu)
        {
            try { ExplorerMenuService.SetRegistered(true, null, Data.Settings.IsEnglish); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException or Win32Exception)
            {
                CrashLog.Report("ExplorerMenu.ToggleLanguage", ex);
            }
        }
        if (ExplorerMenuService.IsDesktopBackgroundRegistered())
        {
            try { ExplorerMenuService.SetDesktopBackgroundRegistered(true, null, Data.Settings.IsEnglish); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException or Win32Exception)
            {
                CrashLog.Report("ExplorerMenu.ToggleLanguageDesktop", ex);
            }
        }
        ApplySettings();
        webPanel.RefreshIfVisible();
        trayFlyout.RefreshIfVisible();
    }

    public void RequestExitApplication()
    {
        if (Data.Settings.ConfirmBeforeExit)
        {
            dialogOpen = true;
            try
            {
                string msg = I18n.T(Data.Settings, "确定要退出 PinDock 吗？", "Are you sure you want to exit PinDock?");
                string title = I18n.T(Data.Settings, "退出 PinDock", "Exit PinDock");
                if (MessageBox.Show(msg, title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
            }
            finally
            {
                dialogOpen = false;
            }
        }
        Application.Current.Shutdown();
    }

    public void UpdateOpacityOnly()
    {
        dock.Bind(Data);
        SyncVisuals();
        Persist();
    }

    public void UpdateHotkey()
    {
        RegisterHotkey();
        Persist();
    }

    public void RevealDock()
    {
        if (IsDesktopLayerOnlyConfigured)
        {
            if (Data.Settings.MonitorPolicy == MonitorPolicy.FollowCursor)
                dock.Relayout();
            desktopSummoned = true;
            SyncVisuals();
            return;
        }
        if (appliedMode == DisplayMode.Persistent && IsPersistentAvoidanceConfigured)
            EvaluatePersistentAvoidance();
        if (appliedMode == DisplayMode.EdgeAutoHide || persistentAvoidActive)
        {
            if (Data.Settings.MonitorPolicy == MonitorPolicy.FollowCursor)
                dock.Relayout();
            autoHide.Reveal(true);
            return;
        }
        toggled = appliedMode == DisplayMode.Hotkey;
        SyncVisuals();
    }

    public void ApplySettings()
    {
        tray.ApplyLanguage(Data.Settings.IsEnglish);
        dock.Bind(Data);
        theme.Apply(Data.Settings);
        DesktopBoxes.RefreshThemeAndLanguage();
        DesktopBoxes.OnDockSettingsChanged();
        edgeHandle.Topmost = Data.Settings.Topmost;
        fullscreen.SetEnabled(Data.Settings.AvoidFullscreen);
        autoHide.RefreshConfig();
        dock.Relayout();
        bool desktopLayerTarget = Data.Settings.DisplayMode == DisplayMode.Persistent && Data.Settings.DesktopLayerOnly;
        if (Data.Settings.DisplayMode != appliedMode || desktopLayerTarget != appliedDesktopLayerOnly)
        {
            ApplyDisplayMode();
        }
        else
        {
            UpdatePersistentAvoidancePolling();
            SyncVisuals();
        }
        Persist();
    }

    public async Task LaunchAsync(Bookmark item)
    {
        try { await Task.Run(() => BookmarkLauncher.Open(item)); }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show($"无法打开收藏“{item.Name}”（{item.Path}）：{ex.Message}");
            return;
        }
        if (Data.Items.Contains(item))
        {
            item.LastLaunchedTicks = DateTime.UtcNow.Ticks;
            item.LaunchCount++;
            Persist();
        }
        if (!Data.Settings.CollapseAfterLaunch) return;
        if (appliedMode == DisplayMode.EdgeAutoHide) autoHide.HideNow();
        else if (appliedMode == DisplayMode.Hotkey)
        {
            toggled = false;
            SyncVisuals();
        }
        else if (IsDesktopLayerOnlyConfigured && desktopSummoned)
        {
            desktopSummoned = false;
            SyncVisuals();
        }
    }

    public async Task LaunchAppRecentAsync(Bookmark appBookmark, AppRecentItem recentItem)
    {
        try
        {
            await Task.Run(() => AppRecentService.LaunchRecentItem(appBookmark, recentItem, Data));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show($"无法用“{appBookmark.Name}”打开“{recentItem.Name}”（{recentItem.FullPath}）：{ex.Message}");
            return;
        }
        if (Data.Items.Contains(appBookmark))
        {
            appBookmark.LastLaunchedTicks = DateTime.UtcNow.Ticks;
            appBookmark.LaunchCount++;
        }
        Persist();
        trayFlyout.RefreshIfVisible();
        if (!Data.Settings.CollapseAfterLaunch) return;
        if (appliedMode == DisplayMode.EdgeAutoHide) autoHide.HideNow();
        else if (appliedMode == DisplayMode.Hotkey)
        {
            toggled = false;
            SyncVisuals();
        }
        else if (IsDesktopLayerOnlyConfigured && desktopSummoned)
        {
            desktopSummoned = false;
            SyncVisuals();
        }
    }

    public void AddPaths(IEnumerable<string> paths) => AddPathsAt(paths, null, insertAfter: true);

    public void AddPathsAt(IEnumerable<string> paths, string? targetToken, bool insertAfter)
    {
        var items = new List<Bookmark>(Data.Items);
        var addedTokens = new List<string>();
        int duplicates = 0;
        foreach (string rawPath in paths)
        {
            string path = rawPath.Trim();
            if (path.Length == 0) continue;
            var item = new Bookmark
            {
                Name = BookmarkEditor.SuggestDisplayName(path),
                Path = path,
                Pinned = true
            };
            if (!LibraryStore.IsDuplicate(items, item))
            {
                items.Add(item);
                addedTokens.Add("bm:" + item.Id.ToString("D"));
            }
            else
            {
                duplicates++;
            }
        }
        if (addedTokens.Count > 0)
        {
            Data.Items = items;
            Data.NormalizeDockOrder();
            if (!string.IsNullOrEmpty(targetToken))
            {
                foreach (string t in addedTokens)
                    Data.DockOrder.Remove(t);
                int idx = Data.DockOrder.IndexOf(targetToken);
                if (idx >= 0)
                {
                    int insertPos = insertAfter ? idx + 1 : idx;
                    for (int i = 0; i < addedTokens.Count; i++)
                        Data.DockOrder.Insert(Math.Min(insertPos + i, Data.DockOrder.Count), addedTokens[i]);
                }
                else
                {
                    Data.DockOrder.AddRange(addedTokens);
                }
            }
            Persist();
            RelayoutDock();
            webPanel.RefreshIfVisible();
            trayFlyout.RefreshIfVisible();
        }
        if (duplicates > 0)
            MessageBox.Show(I18n.T(Data.Settings, $"{duplicates} 项已收藏，未重复添加。", $"{duplicates} item(s) already in library."));
    }

    public void AddPathsToGroup(IEnumerable<string> paths, string groupName)
    {
        var items = new List<Bookmark>(Data.Items);
        int changed = 0;
        foreach (string rawPath in paths)
        {
            string path = rawPath.Trim();
            if (path.Length == 0) continue;
            var existing = items.FirstOrDefault(x => string.Equals(x.Path.Trim(), path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Group = groupName;
                changed++;
            }
            else
            {
                items.Add(new Bookmark
                {
                    Name = BookmarkEditor.SuggestDisplayName(path),
                    Path = path,
                    Group = groupName,
                    Pinned = false
                });
                changed++;
            }
        }
        if (!Data.Groups.Contains(groupName, StringComparer.Ordinal))
            Data.Groups.Add(groupName);
        if (changed > 0)
        {
            ReplaceItems(items);
            trayFlyout.RefreshIfVisible();
        }
    }

    public void SaveEdited(Bookmark result, Bookmark? original)
    {
        var items = new List<Bookmark>(Data.Items);
        int index = original is null ? items.Count : items.IndexOf(original);
        if (original is not null) items.Remove(original);
        if (LibraryStore.IsDuplicate(items, result)) { MessageBox.Show("该目标及启动配置已收藏。"); return; }
        items.Insert(index, result);
        if (result.Group.Length > 0 && !Data.Groups.Contains(result.Group, StringComparer.Ordinal))
            Data.Groups.Add(result.Group);
        ReplaceItems(items);
    }

    public void Remove(Bookmark item)
    {
        var items = new List<Bookmark>(Data.Items);
        items.Remove(item);
        ReplaceItems(items);
    }

    public void TogglePin(Bookmark item)
    {
        item.Pinned = !item.Pinned;
        Persist();
        RelayoutDock();
    }

    public void AddGroup(string name)
    {
        if (Data.Groups.Contains(name, StringComparer.Ordinal)) return;
        Data.Groups.Add(name);
        Persist();
        RelayoutDock();
    }

    public void SetBookmarkGroup(Bookmark item, string group)
    {
        item.Group = group;
        if (group.Length > 0 && !Data.Groups.Contains(group, StringComparer.Ordinal))
            Data.Groups.Add(group);
        Persist();
        RelayoutDock();
        webPanel.RefreshIfVisible();
    }

    public void SaveGroupConfig(string originalName, string newName, IReadOnlySet<Guid> memberIds, GroupIconConfig? iconConfig = null)
    {
        if (!string.IsNullOrEmpty(originalName) && !string.Equals(originalName, newName, StringComparison.Ordinal))
        {
            int idx = Data.Groups.IndexOf(originalName);
            if (idx >= 0) Data.Groups[idx] = newName;
            else if (!Data.Groups.Contains(newName, StringComparer.Ordinal)) Data.Groups.Add(newName);

            if (Data.GroupIcons.Remove(originalName, out var oldIcon))
                Data.GroupIcons[newName] = oldIcon;
            for (int i = 0; i < Data.DockOrder.Count; i++)
            {
                if (string.Equals(Data.DockOrder[i], "grp:" + originalName, StringComparison.Ordinal))
                    Data.DockOrder[i] = "grp:" + newName;
            }
        }
        else if (!Data.Groups.Contains(newName, StringComparer.Ordinal))
        {
            Data.Groups.Add(newName);
        }

        if (iconConfig is not null)
        {
            Data.GroupIcons[newName] = iconConfig;
        }

        foreach (var item in Data.Items)
        {
            if (memberIds.Contains(item.Id))
            {
                item.Group = newName;
            }
            else if ((!string.IsNullOrEmpty(originalName) && item.Group == originalName) || item.Group == newName)
            {
                item.Group = "";
            }
        }

        Data.NormalizeDockOrder();
        Persist();
        RelayoutDock();
        DesktopBoxes.RefreshCollectionBoxes();
        webPanel.RefreshIfVisible();
        trayFlyout.RefreshIfVisible();
    }

    public void AutoSeparateDockItems()
    {
        Data.AutoSeparateByKind();
        Persist();
        RelayoutDock();
        webPanel.RefreshIfVisible();
    }

    public void DeleteGroup(string groupName)
    {
        LibraryTransfer.RemoveGroup(Data, groupName);
        Persist();
        RelayoutDock();
        DesktopBoxes.RefreshCollectionBoxes();
        webPanel.RefreshIfVisible();
    }

    public (int Added, int Skipped) Import(string path)
    {
        var result = LibraryTransfer.Import(Data, path);
        Persist();
        RelayoutDock();
        webPanel.RefreshIfVisible();
        return result;
    }

    public void Export(string path) => LibraryTransfer.Export(Data, path);

    public void Dispose()
    {
        disposed = true;
        environmentRelayoutTimer.Stop();
        foregroundMaxPollTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        autoHide.Dispose();
        fullscreen.Dispose();
        hotkeys.Dispose();
        DesktopBoxes.Dispose();
        tray.Dispose();
        theme.Dispose();
    }

    private void AddBookmarkInteractive() => webPanel.ShowEditor(null);

    private void EditBookmarkInteractive(Bookmark target) => webPanel.ShowEditor(target);

    private void AddFolderInteractive()
    {
        dialogOpen = true;
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择要添加到 PinDock 的文件夹",
                Multiselect = true
            };
            if (dialog.ShowDialog() == true) AddPaths(dialog.FolderNames);
        }
        finally { dialogOpen = false; }
    }

    private void AddFileInteractive()
    {
        dialogOpen = true;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要添加到 PinDock 的应用或文件",
                Filter = "常用目标 (*.exe;*.lnk;*.bat;*.cmd;*.*)|*.exe;*.lnk;*.bat;*.cmd;*.*|所有文件 (*.*)|*.*",
                Multiselect = true,
                DereferenceLinks = false
            };
            if (dialog.ShowDialog() == true) AddPaths(dialog.FileNames);
        }
        finally { dialogOpen = false; }
    }

    private void RemoveBookmarkWithConfirm(Bookmark item)
    {
        dialogOpen = true;
        try
        {
            if (MessageBox.Show($"移除收藏“{item.Name}”？不会删除目标文件。", "PinDock", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                Remove(item);
        }
        finally { dialogOpen = false; }
    }

    private void ReplaceItems(List<Bookmark> items)
    {
        Data.Items = items;
        Persist();
        RelayoutDock();
        DesktopBoxes.RefreshCollectionBoxes();
        webPanel.RefreshIfVisible();
    }

    private void RelayoutDock()
    {
        dock.Relayout();
        SyncVisuals();
    }

    private void Persist()
    {
        try { store.Save(Data); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"保存失败，收藏未更改：{ex.Message}");
        }
    }

    private void ApplyDisplayMode()
    {
        appliedMode = Data.Settings.DisplayMode;
        appliedDesktopLayerOnly = appliedMode == DisplayMode.Persistent && Data.Settings.DesktopLayerOnly;
        toggled = false;
        desktopSummoned = false;
        persistentAvoidActive = false;
        persistentAvoidMatchSince = 0;
        persistentAvoidClearSince = 0;
        foregroundMaxPollTimer.Stop();
        autoHide.SetEnabled(appliedMode == DisplayMode.EdgeAutoHide);
        UpdatePersistentAvoidancePolling();
        SyncVisuals();
    }

    private bool IsDesktopLayerOnlyConfigured => appliedMode == DisplayMode.Persistent && appliedDesktopLayerOnly;

    private bool IsPersistentAvoidanceConfigured =>
        appliedMode == DisplayMode.Persistent &&
        !appliedDesktopLayerOnly &&
        Data.Settings.Topmost &&
        Data.Settings.AvoidMaximizedWindows;

    private void UpdatePersistentAvoidancePolling()
    {
        if (IsPersistentAvoidanceConfigured)
        {
            if (!foregroundMaxPollTimer.IsEnabled)
                foregroundMaxPollTimer.Start();
            EvaluatePersistentAvoidance();
            return;
        }

        foregroundMaxPollTimer.Stop();
        persistentAvoidMatchSince = 0;
        persistentAvoidClearSince = 0;
        if (persistentAvoidActive)
        {
            persistentAvoidActive = false;
            autoHide.SetEnabled(appliedMode == DisplayMode.EdgeAutoHide);
            SyncVisuals();
        }
    }

    private void EvaluatePersistentAvoidance()
    {
        if (disposed)
            return;

        bool obstructing = IsPersistentAvoidanceConfigured &&
                           AutoHideLogic.ShouldUsePersistentAvoidance(
                               appliedMode,
                               Data.Settings.Topmost,
                               Data.Settings.AvoidMaximizedWindows,
                               suppressedByFullscreen,
                               FullscreenWatcher.IsDockMonitorObstructed(
                                   dock.CurrentMonitorBounds,
                                   dock.CurrentWorkArea,
                                   dock.CurrentBounds));
        long now = Environment.TickCount64;

        if (!obstructing)
        {
            persistentAvoidMatchSince = 0;
            if (!persistentAvoidActive)
            {
                persistentAvoidClearSince = 0;
                return;
            }
            if (persistentAvoidClearSince == 0)
                persistentAvoidClearSince = now;
            if (now - persistentAvoidClearSince < PersistentAvoidExitDelayMs)
                return;
            persistentAvoidClearSince = 0;
            persistentAvoidActive = false;
            autoHide.SetEnabled(appliedMode == DisplayMode.EdgeAutoHide);
            SyncVisuals();
            return;
        }

        persistentAvoidClearSince = 0;
        if (persistentAvoidActive)
            return;
        if (persistentAvoidMatchSince == 0)
            persistentAvoidMatchSince = now;
        if (now - persistentAvoidMatchSince < PersistentAvoidEnterDelayMs)
            return;
        persistentAvoidMatchSince = 0;
        persistentAvoidActive = true;
        autoHide.SetEnabled(appliedMode == DisplayMode.EdgeAutoHide || persistentAvoidActive);
        SyncVisuals();
    }

    private void SyncVisuals()
    {
        if (IsDesktopLayerOnlyConfigured)
        {
            edgeHandle.Hide();
            dock.ShowOnDesktopLayer(desktopSummoned);
            return;
        }

        if (suppressedByFullscreen)
        {
            dock.HideDock();
            edgeHandle.Hide();
            return;
        }

        if (appliedMode == DisplayMode.EdgeAutoHide || persistentAvoidActive)
        {
            if (autoHide.State == AutoHideState.Visible)
            {
                edgeHandle.Hide();
                dock.ShowDock(Data.Settings.Topmost);
            }
            else
            {
                dock.HideDock();
                if (autoHide.IsEdgeSuppressedByMaximized)
                    edgeHandle.Hide();
                else
                    edgeHandle.ShowAt(dock.EdgeHandleRect, Data.Settings.Topmost);
            }
            return;
        }

        switch (appliedMode)
        {
            case DisplayMode.Persistent:
                edgeHandle.Hide();
                if (toggled) dock.HideDock();
                else dock.ShowDock(Data.Settings.Topmost);
                break;
            case DisplayMode.Hotkey:
                edgeHandle.Hide();
                if (toggled) dock.ShowDock(Data.Settings.Topmost);
                else dock.HideDock();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(appliedMode), appliedMode, null);
        }
    }

    private void ToggleVisibility()
    {
        if (IsDesktopLayerOnlyConfigured)
        {
            bool summoning = !desktopSummoned;
            if (summoning && Data.Settings.MonitorPolicy == MonitorPolicy.FollowCursor)
                dock.Relayout();
            desktopSummoned = summoning;
            SyncVisuals();
            return;
        }
        if (appliedMode == DisplayMode.Persistent && IsPersistentAvoidanceConfigured)
            EvaluatePersistentAvoidance();
        if (appliedMode == DisplayMode.EdgeAutoHide || persistentAvoidActive)
        {
            if (autoHide.State == AutoHideState.Visible)
            {
                autoHide.HideNow();
            }
            else
            {
                if (Data.Settings.MonitorPolicy == MonitorPolicy.FollowCursor)
                    dock.Relayout();
                autoHide.Reveal(true);
            }
            return;
        }
        toggled = !toggled;
        bool showing = appliedMode == DisplayMode.Persistent ? !toggled : toggled;
        if (showing && Data.Settings.MonitorPolicy == MonitorPolicy.FollowCursor)
            dock.Relayout();
        SyncVisuals();
    }

    private void OnAutoHideHiddenHealthCheck()
    {
        if (disposed ||
            (appliedMode != DisplayMode.EdgeAutoHide && !persistentAvoidActive) ||
            autoHide.State != AutoHideState.Hidden)
            return;

        if (Data.Settings.MonitorPolicy == MonitorPolicy.FollowCursor)
        {
            var resolved = MonitorQuery.Resolve(Data.Settings);
            if (!string.Equals(resolved.DeviceName, dock.CurrentMonitorDeviceName, StringComparison.OrdinalIgnoreCase) ||
                resolved.WorkingArea != dock.CurrentWorkArea)
            {
                RelayoutDock();
                return;
            }
        }

        if (suppressedByFullscreen || autoHide.IsEdgeSuppressedByMaximized)
            return;

        // 防止因锁屏、任务栏刷新、Win+D 或其他置顶窗口导致触发条掉出顶层或意外隐藏后无法呼出。
        edgeHandle.EnsureVisibleAndTopmost(
            dock.EdgeHandleRect,
            Data.Settings.Topmost,
            allowZOrderRefresh: !trayFlyout.IsVisible && !webPanel.IsVisible);
    }

    private void ScheduleEnvironmentRelayout()
    {
        if (disposed) return;
        environmentRelayoutTimer.Stop();
        environmentRelayoutTimer.Start();
    }

    private void ScheduleEnvironmentRelayoutFromBackground()
    {
        if (disposed) return;
        Application.Current?.Dispatcher.BeginInvoke(ScheduleEnvironmentRelayout);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => ScheduleEnvironmentRelayoutFromBackground();

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            ScheduleEnvironmentRelayoutFromBackground();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            ScheduleEnvironmentRelayoutFromBackground();
    }

    private void OnFullscreenChanged(bool isFullscreen)
    {
        suppressedByFullscreen = isFullscreen && Data.Settings.AvoidFullscreen;
        EvaluatePersistentAvoidance();
        SyncVisuals();
    }

    private void RegisterHotkey()
    {
        try { hotkeys.Register(Data.Settings.HotkeyModifiers, Data.Settings.HotkeyKey); }
        catch (InvalidOperationException ex) { MessageBox.Show(ex.Message); }
    }
}
