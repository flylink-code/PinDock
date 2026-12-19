using PinDock;
using PinDock.Desktop;
using System.IO;
using System.ComponentModel;
using System.Text.Json;

if (args.Length == 3 && args[0] == "--launch-probe")
{
    string tempOutput = args[1] + ".tmp";
    File.WriteAllText(tempOutput, JsonSerializer.Serialize(new { Argument = args[2], WorkingDirectory = Environment.CurrentDirectory }));
    File.Move(tempOutput, args[1]);
    return;
}

static void TestNativeSortCompaction()
{
    var screens = new[] { new ScreenRect(1920, 0, 1920, 1080), new ScreenRect(3840, 0, 1920, 1080) };
    var sorted = new Dictionary<string, (int X, int Y)>
    {
        ["second"] = (2086, 601), ["managed1"] = (1934, 201), ["first"] = (2086, 501),
        ["managed2"] = (1934, 301), ["right"] = (3854, 501)
    };
    var managed = new HashSet<string> { "managed1", "managed2" };
    var moves = DesktopNativeIconService.PlanSortMoves(sorted, managed, screens).ToArray();
    if (moves.Length != 2 || moves[0] != ("first", 1934, 201) || moves[1] != ("second", 1934, 301))
        throw new Exception("Sorted native icons must fill holes in column order without moving system or other monitor icons");
    sorted["still parked"] = (30000, 30000);
    if (DesktopNativeIconService.PlanSortMoves(sorted, managed, screens).Any())
        throw new Exception("Partial icon movement must not compact a manual desktop layout");
}

static void TestDesktopMonitorRestore()
{
    var leftWork = new ScreenRect(-1920, 0, 1920, 1032);
    var mainWork = new ScreenRect(0, 0, 1920, 1032);
    MonitorInfo[] renumberedScreens =
    {
        new MonitorInfo { DeviceName = "DISPLAY1", DisplayName = "Left", Bounds = leftWork, WorkingArea = leftWork, IsPrimary = false },
        new MonitorInfo { DeviceName = "DISPLAY2", DisplayName = "Main", Bounds = mainWork, WorkingArea = mainWork, IsPrimary = true }
    };
    for (int slot = 0; slot < 7; slot++)
    {
        var saved = new ScreenRect(607 + slot * 102, 908, 94, 108);
        var restored = DesktopOrganizerService.ResolveFolderIconPosition(saved, renumberedScreens, "DISPLAY1");
        if (restored != (saved.X, saved.Y))
            throw new Exception($"Folder slot {slot} moved to {restored} after display renumbering");
    }
    var leftBox = DesktopOrganizerService.ClampBoxBounds(-1800, 20, 340, 290, renumberedScreens, "DISPLAY2");
    if (leftBox.X != -1800)
        throw new Exception("Desktop box lost its negative screen coordinate");
    var offscreenIcon = new ScreenRect(4200, 908, 94, 108);
    if (DesktopOrganizerService.ResolveFolderIconPosition(offscreenIcon, renumberedScreens, "DISPLAY1") != (-98, 908) ||
        DesktopOrganizerService.ResolveFolderIconPosition(offscreenIcon, renumberedScreens, "DISCONNECTED") != (1822, 908))
        throw new Exception("Offscreen folder should use the saved monitor or the primary screen");
}

string directory = Path.Combine(Path.GetTempPath(), "PinDock-tests-" + Guid.NewGuid());
try
{
    var store = new LibraryStore(directory);
    var item = new Bookmark { Name = "示例", Path = @"C:\Test\项目", Pinned = true, Group = "" };
    var data = new LibraryData();
    data.Items.Add(item);
    data.Settings.Opacity = 0.94;
    data.Settings.DisplayMode = DisplayMode.EdgeAutoHide;
    store.Save(data);
    var loaded = store.Load();
    if (loaded.Items.Single().Name != item.Name) throw new Exception("Round trip failed");
    if (loaded.Version != 2) throw new Exception("Saved version must be 2");
    if (loaded.Settings.DisplayMode != DisplayMode.EdgeAutoHide) throw new Exception("Settings round trip failed");
    if (!LibraryStore.IsDuplicate(data.Items, new Bookmark { Path = @"c:\test\项目" })) throw new Exception("Duplicate check failed");
    if (LibraryStore.IsDuplicate(data.Items, new Bookmark { Path = item.Path, Arguments = "--other" })) throw new Exception("Arguments not considered");
    data.Items.Add(new Bookmark { Name = "Second", Path = @"C:\Second" });
    store.Save(data);
    File.WriteAllText(Path.Combine(directory, "library.json"), "broken");
    var recovered = store.Load();
    if (recovered.Items.Count != 1) throw new Exception("Backup recovery failed");
    store.Save(recovered);
    if (store.Load().Items.Count != 1) throw new Exception("Recovery save failed");
    string path = Path.Combine(directory, "library.json");
    File.WriteAllText(path, "{\"Version\":3,\"Items\":[]}");
    try { store.Load(); throw new Exception("Future version must not use backup"); }
    catch (UnsupportedLibraryVersionException) { }
    if (!File.ReadAllText(path).Contains("\"Version\":3")) throw new Exception("Future version was changed");
    File.WriteAllText(path, "{\"Version\":1,\"Items\":[{\"Path\":null}]}");
    if (store.Load().Items.Count != 1) throw new Exception("Invalid item did not recover from backup");

    File.WriteAllText(path, "{\"Version\":1,\"Items\":[{\"Name\":\"旧\",\"Path\":\"C:\\\\Old\",\"Arguments\":\"\",\"WorkingDirectory\":\"\",\"Pinned\":true}]}");
    var migrated = store.Load();
    if (migrated.Version != 2 || migrated.Items.Single().Group != "" || migrated.Settings is null) throw new Exception("v1 migration failed");

    // 连续保存两次，使 .bak 也是 Opacity 0.9 的有效内容，再写入越界的主文件。
    store.Save(new LibraryData { Items = [new Bookmark { Name = "ok", Path = @"C:\ok" }], Settings = new AppSettings { Opacity = 0.9 } });
    store.Save(new LibraryData { Items = [new Bookmark { Name = "ok", Path = @"C:\ok" }], Settings = new AppSettings { Opacity = 0.9 } });
    File.WriteAllText(path, JsonSerializer.Serialize(new LibraryData { Settings = new AppSettings { Opacity = 0.2 } }));
    var opacityRecovered = store.Load();
    if (Math.Abs(opacityRecovered.Settings.Opacity - 0.9) > 0.001) throw new Exception("Opacity out of range did not recover from backup");

    var icons = new ShellIconService();
    var folderIcon = await icons.GetAsync(directory);
    var executableIcon = await icons.GetAsync(Environment.ProcessPath!);
    string textFile = Path.Combine(directory, "文档.txt");
    File.WriteAllText(textFile, "PinDock");
    var fileIcon = await icons.GetAsync(textFile);
    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
    dynamic shortcut = shell.CreateShortcut(Path.Combine(directory, "快捷方式.lnk"));
    shortcut.TargetPath = Environment.ProcessPath;
    shortcut.Save();
    var shortcutIcon = await icons.GetAsync(Path.Combine(directory, "快捷方式.lnk"));
    if (!folderIcon.IsFrozen || !executableIcon.IsFrozen || !fileIcon.IsFrozen || !shortcutIcon.IsFrozen) throw new Exception("Shell icon must be frozen for UI use");
    if (!ReferenceEquals(folderIcon, await icons.GetAsync(directory))) throw new Exception("Icon cache missed");
    string? exeDataUri = await icons.GetDataUriAsync(Environment.ProcessPath!);
    if (string.IsNullOrWhiteSpace(exeDataUri) || !exeDataUri.StartsWith("data:image/png;base64,", StringComparison.Ordinal))
        throw new Exception("Icon DataURI generation failed");
    if (icons.TryGetCachedDataUri(Environment.ProcessPath!) != exeDataUri)
        throw new Exception("Icon DataURI cache missed");
    Console.WriteLine("PASS: Windows Shell folder, executable, file and shortcut icons, frozen images, DataURI and cache reuse");

    string workingDirectory = Path.Combine(directory, "工作 目录");
    Directory.CreateDirectory(workingDirectory);
    string output = Path.Combine(directory, "启动 结果.json");
    BookmarkLauncher.Open(new Bookmark { Path = Environment.ProcessPath!, Arguments = $"--launch-probe \"{output}\" \"中文 参数\"", WorkingDirectory = workingDirectory });
    await CheckLaunch(output, workingDirectory, "中文 参数");
    File.Delete(output);
    shortcut.Arguments = $"--launch-probe \"{output}\" \"快捷方式 参数\"";
    shortcut.WorkingDirectory = workingDirectory;
    shortcut.Save();
    BookmarkLauncher.Open(new Bookmark { Path = Path.Combine(directory, "快捷方式.lnk") });
    await CheckLaunch(output, workingDirectory, "快捷方式 参数");
    try { BookmarkLauncher.Open(new Bookmark { Path = Path.Combine(directory, "不存在.exe") }); throw new Exception("Missing executable unexpectedly started"); }
    catch (Win32Exception) { }
    Console.WriteLine("PASS: EXE and .lnk Shell launch, arguments, working directory, missing target");

    if (BookmarkKindHelper.FromPath(directory) != BookmarkKind.Folder) throw new Exception("Directory kind");
    if (BookmarkKindHelper.FromPath(Environment.ProcessPath!) != BookmarkKind.Application) throw new Exception("Exe kind");
    if (BookmarkKindHelper.FromPath(textFile) != BookmarkKind.File) throw new Exception("File kind");

    // MSIX / 商店应用：AUMID 路径识别、枚举、名称解析与图标提取
    const string storeAppPath = @"shell:AppsFolder\Claude_pzs8sxrjxfjjc!Claude";
    if (!PackagedApps.IsPackagedPath(storeAppPath) || BookmarkKindHelper.FromPath(storeAppPath) != BookmarkKind.Application)
        throw new Exception("Packaged app kind detection failed");
    if (PackagedApps.IsPackagedPath(Environment.ProcessPath!))
        throw new Exception("Regular executable path mistaken as packaged app");
    var packagedApps = PackagedApps.Enumerate();
    if (packagedApps.Count == 0)
        throw new Exception("Packaged app enumeration returned no entries");
    if (packagedApps.Any(a => !PackagedApps.IsPackagedPath(a.Path) ||
                              !a.Path[PackagedApps.PathPrefix.Length..].Contains('!') ||
                              a.Path[PackagedApps.PathPrefix.Length..].Contains('\\')))
        throw new Exception("Packaged app enumeration returned a non-AUMID path");
    if (PackagedApps.TryGetDisplayName(packagedApps[0].Path) is not { Length: > 0 })
        throw new Exception("Packaged app display name resolution failed");
    var packagedIconTarget = packagedApps.FirstOrDefault(a => a.Path.Contains('!'));
    if (packagedIconTarget.Path is not null && !(await icons.GetAsync(packagedIconTarget.Path)).IsFrozen)
        throw new Exception("Packaged app icon must be frozen for UI use");
    var mergedInstalledApps = new InstalledAppsService().GetInstalledApps();
    if (!mergedInstalledApps.Any(a => PackagedApps.IsPackagedPath(a.Path)))
        throw new Exception("Installed app scan did not merge packaged apps");
    if (mergedInstalledApps.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != mergedInstalledApps.Count)
        throw new Exception("Installed app scan returned duplicate names");
    Console.WriteLine($"PASS: Packaged app AUMID detection, enumeration ({packagedApps.Count} apps), display name, icon and installed-app merge");

    var work = new ScreenRect(0, 0, 1920, 1040);
    int unlabeledCapacity = DockLayout.FitPinnedCount(40, 0, 0, false, false, false, work.Width, 46, 1.0);
    if (unlabeledCapacity is < 10 or >= 40)
        throw new Exception($"Dock capacity should expand beyond nine items: {unlabeledCapacity}");
    if (DockLayout.FitPinnedCount(40, 0, 0, false, false, false, 100000, 46, 1.0) != 40)
        throw new Exception("Wide screen must fit all pinned items");
    if (DockLayout.FitPinnedCount(30, 0, 0, false, false, false, 300, 46, 1.0) != 1)
        throw new Exception("Narrow screen must keep at least one pinned slot");
    if (DockLayout.FitPinnedCount(10, 0, 0, false, true, false, work.Width, 46, 1.0) != 10)
        throw new Exception("Ten pinned apps must all remain visible");
    if (DockLayout.FitPinnedCount(10, 3, 0, false, true, false, work.Width, 46, 1.0) != 10)
        throw new Exception("Ten pinned apps plus groups must all remain visible on a 1920px dock");
    int labeledCapacity = DockLayout.FitPinnedCount(40, 0, 0, false, true, false, work.Width, 46, 1.0);
    if (labeledCapacity >= unlabeledCapacity)
        throw new Exception("Icon labels must reduce the number of fitting items");
    var bottom = DockLayout.Fit(work, DockEdge.Bottom, 600, 68, 0, true);
    if (bottom.Y + bottom.Height > work.Y + work.Height) throw new Exception("Bottom dock outside work area");
    if (Math.Abs(bottom.X - (work.Width - 600) / 2) > 0.001) throw new Exception("Bottom dock must be centered");
    var handle = DockLayout.EdgeHandleFor(work, DockEdge.Bottom, bottom);
    if (handle.Height != DockLayout.HandleThickness || handle.Y + handle.Height != work.Y + work.Height) throw new Exception("Bottom handle placement");
    var left = DockLayout.Fit(work, DockEdge.Left, 68, 500, 100, false);
    if (left.X != work.X + DockLayout.DockMargin || left.Y < work.Y) throw new Exception("Left dock placement");
    var locked = DockLayout.Fit(work, DockEdge.Bottom, 600, 68, 200, true);
    if (locked.X != bottom.X) throw new Exception("Locked dock must ignore offset");
    var shifted = DockLayout.Fit(work, DockEdge.Bottom, 600, 68, 200, false);
    if (Math.Abs(shifted.X - bottom.X - 200) > 0.001) throw new Exception("Unlocked dock must apply offset");
    double clamped = DockLayout.ClampEdgeOffset(work, DockEdge.Bottom, 800, 99999);
    double maxOffset = (work.Width - 800 - DockLayout.DockMargin * 2) / 2;
    if (Math.Abs(clamped - maxOffset) > 0.001) throw new Exception("Offset clamp failed");
    var union = bottom.Union(handle);
    if (!union.Contains(bottom.X + 1, handle.Y)) throw new Exception("Hit area must include handle");

    if (!AutoHideLogic.ShouldStayVisible(true, false, false, false)) throw new Exception("Popup should keep visible");
    if (!AutoHideLogic.ShouldStayVisible(false, true, false, false)) throw new Exception("Drag should keep visible");
    if (!AutoHideLogic.ShouldStayVisible(false, false, true, false)) throw new Exception("Dialog should keep visible");
    if (AutoHideLogic.ShouldStayVisible(false, false, false, false)) throw new Exception("Idle should not keep visible");
    if (AutoHideLogic.NextState(AutoHideState.Visible, false, false) != AutoHideState.Visible) throw new Exception("Hide delay not elapsed");
    if (AutoHideLogic.NextState(AutoHideState.Visible, false, true) != AutoHideState.Hidden) throw new Exception("Should hide after delay");
    if (AutoHideLogic.NextState(AutoHideState.Visible, true, true) != AutoHideState.Visible) throw new Exception("Should stay when held");
    if (AutoHideLogic.NextState(AutoHideState.Hidden, true, true) != AutoHideState.Hidden) throw new Exception("Hidden must not reopen without user action");
    if (!AutoHideLogic.ShouldRevealFromEdge(AutoHideState.Hidden, false, true, false)) throw new Exception("Edge cursor should reveal hidden dock");
    if (AutoHideLogic.ShouldRevealFromEdge(AutoHideState.Hidden, true, true, false)) throw new Exception("Suppressed fullscreen must not reveal dock");
    if (AutoHideLogic.ShouldRevealFromEdge(AutoHideState.Hidden, false, true, true)) throw new Exception("Must wait for cursor to exit edge after explicit HideNow");
    if (AutoHideLogic.ShouldRevealFromEdge(AutoHideState.Visible, false, true, false)) throw new Exception("Already visible dock does not need edge reveal");

    // 常驻 + 置顶的类 macOS 最大化自动避让判定
    if (!AutoHideLogic.ShouldUsePersistentAvoidance(DisplayMode.Persistent, true, true, false, true))
        throw new Exception("Persistent topmost dock should avoid maximized foreground window");
    if (AutoHideLogic.ShouldUsePersistentAvoidance(DisplayMode.EdgeAutoHide, true, true, false, true) ||
        AutoHideLogic.ShouldUsePersistentAvoidance(DisplayMode.Hotkey, true, true, false, true) ||
        AutoHideLogic.ShouldUsePersistentAvoidance(DisplayMode.Persistent, false, true, false, true) ||
        AutoHideLogic.ShouldUsePersistentAvoidance(DisplayMode.Persistent, true, false, false, true) ||
        AutoHideLogic.ShouldUsePersistentAvoidance(DisplayMode.Persistent, true, true, true, true) ||
        AutoHideLogic.ShouldUsePersistentAvoidance(DisplayMode.Persistent, true, true, false, false))
        throw new Exception("Persistent avoidance guard conditions failed");

    var primaryMon = new ScreenRect(0, 0, 1920, 1080);
    if (FullscreenWatcher.EvaluateFullscreenState(5, true, primaryMon, "Chrome_WidgetWin_1", false, true, false, false, primaryMon))
        throw new Exception("QUNS_ACCEPTS_NOTIFICATIONS must not suppress");
    if (FullscreenWatcher.EvaluateFullscreenState(2, true, primaryMon, "WorkerW", false, true, false, false, primaryMon))
        throw new Exception("Desktop window must not trigger fullscreen suppression");
    if (FullscreenWatcher.EvaluateFullscreenState(2, true, primaryMon, "Shell_TrayWnd", false, true, false, false, primaryMon))
        throw new Exception("Taskbar window must not trigger fullscreen suppression");
    if (FullscreenWatcher.EvaluateFullscreenState(2, true, primaryMon, "PinDock", true, true, false, false, primaryMon))
        throw new Exception("Own process must not trigger fullscreen suppression");
    if (FullscreenWatcher.EvaluateFullscreenState(2, true, new ScreenRect(1920, 0, 1920, 1080), "Chrome_WidgetWin_1", false, true, false, false, primaryMon))
        throw new Exception("Fullscreen on another monitor must not suppress primary monitor dock");
    if (FullscreenWatcher.EvaluateFullscreenState(2, true, new ScreenRect(0, 0, 1920, 1040), "Chrome_WidgetWin_1", false, true, false, false, primaryMon))
        throw new Exception("Normal maximized work-area window must not suppress dock");
    if (FullscreenWatcher.EvaluateFullscreenState(2, true, primaryMon, "Chrome_WidgetWin_1", false, true, false, true, primaryMon))
        throw new Exception("Cloaked window must not suppress dock");
    if (!FullscreenWatcher.EvaluateFullscreenState(2, true, primaryMon, "Chrome_WidgetWin_1", false, true, false, false, primaryMon))
        throw new Exception("True fullscreen foreground window on target monitor must suppress dock");

    // 全屏软件之上的窗口：小窗口/浮窗不应让 Dock 重新出现，最大化或覆盖大部分显示器的窗口才算遮挡
    if (FullscreenWatcher.IsLargeWindowOverMonitor(primaryMon, new ScreenRect(90, 75, 960, 515), false))
        throw new Exception("Small window over a fullscreen app must not count as occluding it");
    if (!FullscreenWatcher.IsLargeWindowOverMonitor(primaryMon, new ScreenRect(-8, -8, 1936, 1040), true))
        throw new Exception("Maximized window over a fullscreen app must count as occluding it");
    if (!FullscreenWatcher.IsLargeWindowOverMonitor(primaryMon, new ScreenRect(60, 40, 1800, 950), false))
        throw new Exception("Near-fullscreen window over a fullscreen app must count as occluding it");
    if (FullscreenWatcher.IsLargeWindowOverMonitor(primaryMon, new ScreenRect(1920, 0, 1920, 1080), true))
        throw new Exception("Window on another monitor must not occlude a fullscreen app on this monitor");
    if (FullscreenWatcher.IsLargeWindowOverMonitor(primaryMon, new ScreenRect(0, 1032, 1920, 48), false))
        throw new Exception("Taskbar-sized strip must not count as occluding window");

    // 自动隐藏防误触：物理边缘、加宽热区、悬停延时、鼠标按下抑制、推边压力、二次触边、仅快捷键与最大化检测测试
    var triggerBottom = DockLayout.EdgeTriggerFor(work, primaryMon, DockEdge.Bottom, bottom, 1.0);
    if (triggerBottom.Height != DockLayout.TriggerInwardThickness + DockLayout.TriggerOutwardBleed ||
        triggerBottom.Width <= bottom.Width ||
        !triggerBottom.Contains(bottom.X + 10, work.Height - 10) ||
        !triggerBottom.Contains(bottom.X + 10, work.Height + 2))
        throw new Exception("Bottom logical trigger zone sizing or taskbar-border bleed failed");
    var hiDpiHandle = DockLayout.EdgeHandleFor(work, DockEdge.Bottom, bottom, 1.5);
    if (hiDpiHandle.Height <= DockLayout.HandleThickness)
        throw new Exception("Edge handle thickness must scale with DPI");
    var physicalBottom = DockLayout.PhysicalEdgeFor(primaryMon, DockEdge.Bottom, bottom, 1.0);
    if (physicalBottom.Height != DockLayout.PhysicalTriggerThickness ||
        physicalBottom.Y + physicalBottom.Height != primaryMon.Height ||
        physicalBottom.Width <= bottom.Width)
        throw new Exception("Physical bottom edge trigger placement failed");
    if (DockLayout.IsCursorRetreatedFromEdge(bottom.X + 50, primaryMon.Height - 5, physicalBottom))
        throw new Exception("Minor jitter must not count as edge retreat");
    if (!DockLayout.IsCursorRetreatedFromEdge(bottom.X + 50, primaryMon.Height - 30, physicalBottom))
        throw new Exception("Upward movement beyond retreat margin must count as edge retreat");

    if (AutoHideLogic.ComputeOutwardPushDelta(DockEdge.Bottom, 5, 40) != 40)
        throw new Exception("Bottom outward push delta failed");
    if (AutoHideLogic.ComputeOutwardPushDelta(DockEdge.Bottom, 80, 10) != 0)
        throw new Exception("Horizontal slide along bottom edge must be ignored");
    if (AutoHideLogic.ComputeOutwardPushDelta(DockEdge.Bottom, 0, -20) != -20)
        throw new Exception("Inward bottom movement must return negative delta");
    if (AutoHideLogic.ComputeOutwardPushDelta(DockEdge.Top, 0, -35) != 35 ||
        AutoHideLogic.ComputeOutwardPushDelta(DockEdge.Left, -30, 5) != 30 ||
        AutoHideLogic.ComputeOutwardPushDelta(DockEdge.Right, 30, 5) != 30)
        throw new Exception("Top/Left/Right outward push projection failed");

    var revealTracker = new AutoHideRevealTracker();
    // 1) 普通模式悬停延时与鼠标按下抑制
    if (revealTracker.Evaluate(new AutoHideRevealInput(1000, AutoHideState.Hidden, false, false, true, true, false, true, false, false, 200, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("Hover delay must not reveal on first tick");
    if (!revealTracker.IsHoverFeedbackActive)
        throw new Exception("Hover feedback must activate while dwelling");
    if (revealTracker.Evaluate(new AutoHideRevealInput(1150, AutoHideState.Hidden, false, false, true, true, false, true, false, false, 200, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("Hover delay must not reveal before elapsed");
    if (revealTracker.Evaluate(new AutoHideRevealInput(1200, AutoHideState.Hidden, false, false, true, true, false, true, true, false, 200, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("Mouse button pressed must suppress hover reveal");
    if (revealTracker.Evaluate(new AutoHideRevealInput(1250, AutoHideState.Hidden, false, false, true, true, false, true, false, false, 200, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("Mouse button suppression must reset hover timer");
    if (!revealTracker.Evaluate(new AutoHideRevealInput(1450, AutoHideState.Hidden, false, false, true, true, false, true, false, false, 200, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("Hover delay must reveal once elapsed");
    if (!revealTracker.Evaluate(new AutoHideRevealInput(1500, AutoHideState.Hidden, false, false, true, true, false, true, false, false, 0, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("0ms reveal delay must reveal immediately");

    // 2) 最大化推边压力（macOS 风格）+ 可见隐藏条刻意停留兜底
    revealTracker.Reset();
    if (revealTracker.Evaluate(new AutoHideRevealInput(2000, AutoHideState.Hidden, false, false, true, false, false, true, false, true, 200, MaximizedAutoHideMode.EdgePush, 150)))
        throw new Exception("EdgePush must ignore wide work-area edge hover outside visible handle");
    if (revealTracker.Evaluate(new AutoHideRevealInput(2025, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.EdgePush, 250)))
        throw new Exception("EdgePush arrival tick must discard pre-arrival momentum");
    if (!revealTracker.IsEdgePushArmed)
        throw new Exception("EdgePush must arm after reaching physical edge");
    if (revealTracker.Evaluate(new AutoHideRevealInput(2050, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.EdgePush, 35)))
        throw new Exception("EdgePush below threshold must not reveal");
    if (revealTracker.Evaluate(new AutoHideRevealInput(2075, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.EdgePush, -20)))
        throw new Exception("Inward movement must reset EdgePush accumulator");
    if (revealTracker.Evaluate(new AutoHideRevealInput(2100, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.EdgePush, 35)))
        throw new Exception("Post-reset EdgePush below threshold must not reveal");
    if (!revealTracker.Evaluate(new AutoHideRevealInput(2125, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.EdgePush, 30)))
        throw new Exception("EdgePush reaching threshold must reveal");

    // 可见隐藏条上刻意稳停 >= 450ms 也可展开，但短暂划过 200ms 不触发
    revealTracker.Reset();
    if (revealTracker.Evaluate(new AutoHideRevealInput(2500, AutoHideState.Hidden, false, false, true, true, false, true, false, true, 200, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("Maximized visible handle dwell must not trigger immediately");
    if (revealTracker.Evaluate(new AutoHideRevealInput(2700, AutoHideState.Hidden, false, false, true, true, false, true, false, true, 200, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("Maximized visible handle dwell must not trigger at normal 200ms");
    if (!revealTracker.Evaluate(new AutoHideRevealInput(2960, AutoHideState.Hidden, false, false, true, true, false, true, false, true, 200, MaximizedAutoHideMode.EdgePush, 0)))
        throw new Exception("Maximized deliberate dwell on visible handle must reveal after extended delay");

    // 3) 最大化二次触边
    revealTracker.Reset();
    if (revealTracker.Evaluate(new AutoHideRevealInput(3000, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.DoubleTouch, 0)))
        throw new Exception("First touch must not reveal in DoubleTouch mode");
    if (revealTracker.Evaluate(new AutoHideRevealInput(3050, AutoHideState.Hidden, false, false, false, false, false, false, false, true, 200, MaximizedAutoHideMode.DoubleTouch, 0)))
        throw new Exception("Unretreated jitter must not arm second touch");
    if (revealTracker.Evaluate(new AutoHideRevealInput(3100, AutoHideState.Hidden, false, false, false, false, false, true, false, true, 200, MaximizedAutoHideMode.DoubleTouch, 0)))
        throw new Exception("Retreat after first touch must wait for second touch");
    if (!revealTracker.Evaluate(new AutoHideRevealInput(3400, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.DoubleTouch, 0)))
        throw new Exception("Second touch within window must reveal");
    // 超时后不应误触发
    revealTracker.Reset();
    _ = revealTracker.Evaluate(new AutoHideRevealInput(4000, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.DoubleTouch, 0));
    _ = revealTracker.Evaluate(new AutoHideRevealInput(4100, AutoHideState.Hidden, false, false, false, false, false, true, false, true, 200, MaximizedAutoHideMode.DoubleTouch, 0));
    if (revealTracker.Evaluate(new AutoHideRevealInput(5100, AutoHideState.Hidden, false, false, false, false, true, false, false, true, 200, MaximizedAutoHideMode.DoubleTouch, 0)))
        throw new Exception("Expired double-touch window must not reveal");

    // 4) 最大化仅快捷键模式
    revealTracker.Reset();
    if (revealTracker.Evaluate(new AutoHideRevealInput(6000, AutoHideState.Hidden, false, false, true, true, true, false, false, true, 0, MaximizedAutoHideMode.HotkeyOnly, 200)))
        throw new Exception("HotkeyOnly mode must never reveal from edge when maximized");

    // 5) 前台最大化/无边框全屏检测
    if (!FullscreenWatcher.EvaluateMaximizedOrFullscreenState(true, true, new ScreenRect(-8, -8, 1936, 1056), "Chrome_WidgetWin_1", false, true, false, false, primaryMon, work))
        throw new Exception("Maximized foreground window on dock monitor must be detected");
    if (!FullscreenWatcher.EvaluateMaximizedOrFullscreenState(true, false, primaryMon, "Chrome_WidgetWin_1", false, true, false, false, primaryMon, work))
        throw new Exception("Borderless fullscreen covering work area must be detected");
    if (FullscreenWatcher.EvaluateMaximizedOrFullscreenState(true, false, new ScreenRect(0, 0, 960, 1040), "Chrome_WidgetWin_1", false, true, false, false, primaryMon, work))
        throw new Exception("Half-screen snapped window must not count as maximized");
    if (FullscreenWatcher.EvaluateMaximizedOrFullscreenState(true, true, new ScreenRect(1912, -8, 1936, 1056), "Chrome_WidgetWin_1", false, true, false, false, primaryMon, work))
        throw new Exception("Maximized window on another monitor must not affect dock monitor");
    if (FullscreenWatcher.EvaluateMaximizedOrFullscreenState(true, true, primaryMon, "WorkerW", false, true, false, false, primaryMon, work))
        throw new Exception("Desktop shell window must not count as maximized");

    // 6) 标准最大化与任意窗口遮挡判定（排除真正全屏，后者交由 AvoidFullscreen 处理）
    if (!FullscreenWatcher.EvaluateMaximizedState(true, true, new ScreenRect(-8, -8, 1936, 1056), "Chrome_WidgetWin_1", false, true, false, false, primaryMon, work))
        throw new Exception("Standard maximized window on dock monitor must be detected");
    if (FullscreenWatcher.EvaluateMaximizedState(true, false, primaryMon, "Chrome_WidgetWin_1", false, true, false, false, primaryMon, work))
        throw new Exception("Borderless fullscreen covering whole monitor must be left to AvoidFullscreen");
    if (!FullscreenWatcher.EvaluateMaximizedState(true, false, new ScreenRect(0, 0, 1920, 1032), "WorkAreaApp", false, true, false, false, primaryMon, work))
        throw new Exception("Borderless work-area maximized window must be detected");
    if (FullscreenWatcher.EvaluateMaximizedState(true, false, new ScreenRect(0, 0, 960, 1032), "Chrome_WidgetWin_1", false, true, false, false, primaryMon, work))
        throw new Exception("Half-screen snapped window must not count as maximized without dock bounds");
    if (FullscreenWatcher.EvaluateMaximizedState(true, true, new ScreenRect(1912, -8, 1936, 1056), "Chrome_WidgetWin_1", false, true, false, false, primaryMon, work))
        throw new Exception("Maximized window on another monitor must not trigger persistent avoidance");
    if (FullscreenWatcher.EvaluateMaximizedState(true, true, new ScreenRect(-8, -8, 1936, 1056), "Chrome_WidgetWin_1", true, true, false, false, primaryMon, work) ||
        FullscreenWatcher.EvaluateMaximizedState(true, true, new ScreenRect(-8, -8, 1936, 1056), "Chrome_WidgetWin_1", false, true, false, true, primaryMon, work))
        throw new Exception("Own-process or cloaked window must not trigger persistent avoidance");

    // 窗口栈：前台在其他显示器时，本屏仍然最大化的窗口必须继续触发避让
    var otherMonChrome = new FullscreenWatcher.WindowEntry(new ScreenRect(1912, -8, 1936, 1040), true, "Chrome_WidgetWin_1", true);
    var maximizedOrca = new FullscreenWatcher.WindowEntry(new ScreenRect(-8, -8, 1936, 1040), true, "Chrome_WidgetWin_1", false);
    var smallOnTop = new FullscreenWatcher.WindowEntry(new ScreenRect(560, 216, 800, 600), false, "SmallApp", true);
    var trayEntry = new FullscreenWatcher.WindowEntry(new ScreenRect(0, 1032, 1920, 48), false, "Shell_TrayWnd", false);
    var desktopEntry = new FullscreenWatcher.WindowEntry(new ScreenRect(-1920, 0, 3840, 1080), false, "Progman", false);
    var fullscreenBelow = new FullscreenWatcher.WindowEntry(primaryMon, false, "Game", false);
    var dockRect = new ScreenRect(512, 926, 895, 88);
    if (!FullscreenWatcher.ShouldAvoidFromWindowStack(primaryMon, work, dockRect, new[] { otherMonChrome, trayEntry, maximizedOrca, desktopEntry }))
        throw new Exception("Maximized window on dock monitor must avoid even when foreground is on another monitor");
    if (!FullscreenWatcher.ShouldAvoidFromWindowStack(primaryMon, work, dockRect, new[] { smallOnTop, maximizedOrca }))
        throw new Exception("Small window above a maximized window must not hide the maximized window from avoidance");
    if (FullscreenWatcher.ShouldAvoidFromWindowStack(primaryMon, work, dockRect, new[] { otherMonChrome, trayEntry, desktopEntry }))
        throw new Exception("Nothing large on dock monitor must not trigger avoidance");
    if (FullscreenWatcher.ShouldAvoidFromWindowStack(primaryMon, work, dockRect, new[] { fullscreenBelow, maximizedOrca }))
        throw new Exception("Fullscreen window above a maximized window must be left to fullscreen handling");
    if (!FullscreenWatcher.ShouldAvoidFromWindowStack(primaryMon, work, dockRect, new[] { new FullscreenWatcher.WindowEntry(new ScreenRect(500, 800, 600, 200), false, "OverDock", true), desktopEntry }))
        throw new Exception("Foreground window overlapping the Dock must still avoid");
    if (FullscreenWatcher.ShouldAvoidFromWindowStack(primaryMon, work, dockRect, new[] { new FullscreenWatcher.WindowEntry(new ScreenRect(500, 800, 600, 200), false, "OverDockBackground", false), desktopEntry }))
        throw new Exception("Background (non-foreground) small window overlapping the Dock must not avoid");

    // 任意可见前台窗口与 Dock 区域重叠时都应触发避让
    var topDock = new ScreenRect(472, 18, 895, 88);
    if (!FullscreenWatcher.EvaluateMaximizedState(true, false, new ScreenRect(60, 48, 1800, 900), "Qt51514QWindowIcon", false, true, false, false, primaryMon, work, topDock))
        throw new Exception("Near-fullscreen restored window overlapping top Dock must trigger avoidance");
    if (FullscreenWatcher.EvaluateMaximizedState(true, false, new ScreenRect(60, 140, 1800, 850), "BelowDockWindow", false, true, false, false, primaryMon, work, topDock))
        throw new Exception("Large window that does not overlap Dock must not trigger avoidance");
    if (!FullscreenWatcher.EvaluateMaximizedState(true, false, new ScreenRect(900, 60, 200, 200), "SmallWindow", false, true, false, false, primaryMon, work, topDock))
        throw new Exception("Small window overlapping Dock must trigger avoidance");
    if (FullscreenWatcher.EvaluateMaximizedState(true, false, new ScreenRect(100, 200, 200, 200), "SmallWindowAway", false, true, false, false, primaryMon, work, topDock))
        throw new Exception("Small window not overlapping Dock must not trigger avoidance");
    if (!FullscreenWatcher.EvaluateMaximizedState(true, false, new ScreenRect(60, 48, 1800, 600), "WideShortWindow", false, true, false, false, primaryMon, work, topDock))
        throw new Exception("Wide but short window overlapping Dock must trigger avoidance");
    if (!FullscreenWatcher.EvaluateMaximizedState(true, false, new ScreenRect(0, 0, 960, 1032), "HalfScreenOverDock", false, true, false, false, primaryMon, work, topDock))
        throw new Exception("Snapped window overlapping Dock must trigger avoidance");
    if (FullscreenWatcher.EvaluateMaximizedState(true, false, primaryMon, "BorderlessFullscreen", false, true, false, false, primaryMon, work, topDock))
        throw new Exception("True fullscreen overlapping Dock must still be left to AvoidFullscreen");

    // 7) 新设置持久化与边界校验
    var defaultSettings = new AppSettings();
    if (!defaultSettings.AvoidMaximizedWindows || defaultSettings.DesktopLayerOnly)
        throw new Exception("AvoidMaximizedWindows must default to enabled and DesktopLayerOnly to disabled");
    var autoHideSettingsData = new LibraryData
    {
        Items = [new Bookmark { Name = "ok", Path = @"C:\ok" }],
        Settings = new AppSettings
        {
            AutoHideRevealDelayMs = 350,
            MaximizedAutoHideMode = MaximizedAutoHideMode.DoubleTouch,
            AvoidMaximizedWindows = false,
            DesktopLayerOnly = true
        }
    };
    store.Save(autoHideSettingsData);
    store.Save(autoHideSettingsData);
    var loadedAutoHideSettings = store.Load();
    if (loadedAutoHideSettings.Settings.AutoHideRevealDelayMs != 350 ||
        loadedAutoHideSettings.Settings.MaximizedAutoHideMode != MaximizedAutoHideMode.DoubleTouch ||
        loadedAutoHideSettings.Settings.AvoidMaximizedWindows ||
        !loadedAutoHideSettings.Settings.DesktopLayerOnly)
        throw new Exception("Auto-hide anti-misclick settings round trip failed");
    File.WriteAllText(path, JsonSerializer.Serialize(new LibraryData { Settings = new AppSettings { AutoHideRevealDelayMs = 5000 } }));
    var delayRecovered = store.Load();
    if (delayRecovered.Settings.AutoHideRevealDelayMs != 350)
        throw new Exception("Out-of-range AutoHideRevealDelayMs did not recover from backup");
    Console.WriteLine("PASS: Auto-hide hover delay, mouse-button suppression, EdgePush, DoubleTouch, HotkeyOnly and maximized detection");

    var transfer = new LibraryData
    {
        Items =
        [
            new Bookmark { Name = "A", Path = @"C:\A", Group = "开发项目", Pinned = true },
            new Bookmark { Name = "B", Path = @"C:\B", Group = "开发项目" }
        ],
        Groups = ["开发项目"]
    };
    string exportPath = Path.Combine(directory, "export.json");
    LibraryTransfer.Export(transfer, exportPath);
    var target = new LibraryData { Items = [new Bookmark { Name = "A", Path = @"C:\A" }], Groups = [] };
    var (added, skipped) = LibraryTransfer.Import(target, exportPath);
    if (added != 1 || skipped != 1) throw new Exception($"Import counts wrong: {added}/{skipped}");
    if (!target.Groups.Contains("开发项目")) throw new Exception("Import group missing");
    LibraryTransfer.RemoveGroup(target, "开发项目");
    if (target.Items.Any(i => i.Group == "开发项目")) throw new Exception("Group remove did not clear items");
    if (target.Groups.Contains("开发项目")) throw new Exception("Group still listed");

    string settingsExportPath = Path.Combine(directory, "export-settings.json");
    LibraryTransfer.Export(new LibraryData
    {
        Items = [new Bookmark { Name = "S", Path = @"C:\S" }],
        Settings = new AppSettings
        {
            ThemeContrast = 1.25,
            ActiveCustomThemeId = "custom-export",
            CustomThemes =
            [
                new CustomThemeDefinition
                {
                    Id = "custom-export",
                    Name = "ExportTheme",
                    LightPaper = "#112233",
                    LightAccent = "#445566",
                    DarkPaper = "#778899",
                    DarkAccent = "#AABBCC"
                }
            ],
            AutoHideRevealDelayMs = 420,
            MaximizedAutoHideMode = MaximizedAutoHideMode.DoubleTouch,
            DesktopLayerOnly = true,
            EnableAppRecentPreview = false
        }
    }, settingsExportPath);
    var exportedSettings = JsonSerializer.Deserialize<LibraryData>(File.ReadAllText(settingsExportPath))!.Settings;
    if (exportedSettings.ThemeContrast != 1.25 ||
        exportedSettings.ActiveCustomThemeId != "custom-export" ||
        exportedSettings.CustomThemes.Count != 1 ||
        exportedSettings.CustomThemes[0].Name != "ExportTheme" ||
        exportedSettings.CustomThemes[0].DarkAccent != "#AABBCC" ||
        exportedSettings.AutoHideRevealDelayMs != 420 ||
        exportedSettings.MaximizedAutoHideMode != MaximizedAutoHideMode.DoubleTouch ||
        !exportedSettings.DesktopLayerOnly ||
        exportedSettings.EnableAppRecentPreview)
        throw new Exception("Export did not preserve all settings fields");

    // 快捷键清除（不使用）与扩展按键解析测试
    var clearedSettings = new AppSettings { HotkeyModifiers = "", HotkeyKey = "" };
    if (clearedSettings.HasHotkey) throw new Exception("Cleared hotkey must report HasHotkey = false");
    if (HotkeyService.FormatDisplay("", "") != "不使用") throw new Exception("Cleared hotkey display mismatch");
    if (HotkeyService.FormatDisplay("Ctrl+Alt", "F1") != "Ctrl + Alt + F1") throw new Exception("Hotkey display mismatch");
    if (HotkeyService.ParseKey("F1") != 0x70u || HotkeyService.ParseKey("F12") != 0x7Bu || HotkeyService.ParseKey("Space") != 0x20u)
        throw new Exception("Extended hotkey key parse failed");
    store.Save(new LibraryData { Settings = clearedSettings });
    var loadedCleared = store.Load();
    if (loadedCleared.Settings.HasHotkey) throw new Exception("Cleared hotkey round trip failed");

    // 本机已安装应用扫描与过滤测试
    string appDir = Path.Combine(directory, "StartMenuPrograms");
    Directory.CreateDirectory(appDir);
    File.WriteAllText(Path.Combine(appDir, "Visual Studio Code.lnk"), "");
    File.WriteAllText(Path.Combine(appDir, "Uninstall Tool.lnk"), "");
    File.WriteAllText(Path.Combine(appDir, "Add Design Tools or Devices 2023.lnk"), "");
    File.WriteAllText(Path.Combine(appDir, "卸载程序.exe"), "");
    File.WriteAllText(Path.Combine(appDir, "Everything.exe"), "");
    var discovered = InstalledAppsService.DiscoverFromDirectories([appDir]);
    if (discovered.Count != 2 || discovered[0].Name != "Everything" || discovered[1].Name != "Visual Studio Code")
        throw new Exception("InstalledAppsService discovery or filtering failed");

    // 文件夹悬停目录浏览、系统目录过滤与多维排序测试
    string browseRoot = Path.Combine(directory, "DriveRoot");
    Directory.CreateDirectory(Path.Combine(browseRoot, "Project10"));
    Directory.CreateDirectory(Path.Combine(browseRoot, "Project2"));
    Directory.CreateDirectory(Path.Combine(browseRoot, "$RECYCLE.BIN"));
    Directory.CreateDirectory(Path.Combine(browseRoot, "System Volume Information"));
    File.WriteAllText(Path.Combine(browseRoot, "readme.md"), "ok");
    File.WriteAllText(Path.Combine(browseRoot, "pagefile.sys"), "sys");
    Directory.SetLastWriteTime(Path.Combine(browseRoot, "Project2"), new DateTime(2025, 1, 1));
    Directory.SetLastWriteTime(Path.Combine(browseRoot, "Project10"), new DateTime(2026, 10, 29));
    var browseEntries = DirectoryBrowserService.ListEntries(browseRoot, DirectorySortMode.NameAsc);
    if (browseEntries.Count != 3 ||
        !browseEntries[0].IsDirectory || browseEntries[0].Name != "Project2" ||
        !browseEntries[1].IsDirectory || browseEntries[1].Name != "Project10" ||
        browseEntries[2].IsDirectory || browseEntries[2].Name != "readme.md" ||
        browseEntries[2].FileSize != 2)
    {
        throw new Exception("DirectoryBrowserService natural name sorting or file size failed");
    }
    var cachedBrowseEntries = DirectoryBrowserService.ListEntries(browseRoot, DirectorySortMode.NameAsc);
    if (!ReferenceEquals(browseEntries, cachedBrowseEntries))
        throw new Exception("DirectoryBrowserService listing cache did not reuse cached list");
    DirectoryBrowserService.InvalidateCache(browseRoot);
    if (DirectoryBrowserService.FormatFileSize(512) != "512 B" ||
        DirectoryBrowserService.FormatFileSize(2048) != "2.0 KB")
        throw new Exception("DirectoryBrowserService FormatFileSize failed");
    var byModified = DirectoryBrowserService.ListEntries(browseRoot, DirectorySortMode.ModifiedDesc);
    if (byModified[0].Name != "Project10" || byModified[1].Name != "Project2")
        throw new Exception("DirectoryBrowserService ModifiedDesc sorting failed");

    // 扩展名级别图标共享缓存与同步直取测试
    string secondTextFile = Path.Combine(directory, "另一个文档.txt");
    File.WriteAllText(secondTextFile, "PinDock2");
    var fileIconByExt = await icons.GetFileIconAsync(textFile);
    var cachedSecondTxtIcon = icons.TryGetCachedFileIcon(secondTextFile);
    if (cachedSecondTxtIcon is null || !ReferenceEquals(fileIconByExt, cachedSecondTxtIcon))
        throw new Exception("ShellIconService extension-level icon cache sharing failed");

    // 资源管理器右键命令与参数提取测试
    if (ExplorerMenuService.TryExtractAddPath(["--add", @"D:\Work\ProjectA"]) != @"D:\Work\ProjectA")
        throw new Exception("Explorer --add argument parse failed");
    if (ExplorerMenuService.TryExtractAddPath(["--add", "E:\\ "]) != @"E:\")
        throw new Exception("Explorer root drive trailing space argument parse failed");
    if (ExplorerMenuService.TryExtractAddPath(["--add", "E:\""]) != @"E:\")
        throw new Exception("Explorer root drive escaped quote argument parse failed");
    if (!ExplorerMenuService.BuildCommand(@"C:\App\PinDock.exe").Contains("--add \"%1 \""))
        throw new Exception("Explorer command build failed");

    // 名称推断与全色板解析测试
    if (BookmarkEditor.SuggestDisplayName(@"C:\Apps\WeChat.lnk") != "WeChat")
        throw new Exception("Shortcut display name suggestion failed");
    if (BookmarkEditor.SuggestDisplayName(directory) != Path.GetFileName(directory))
        throw new Exception("Directory display name suggestion failed");
    foreach (Palette p in Enum.GetValues<Palette>())
    {
        var light = Palettes.Resolve(p, false);
        var dark = Palettes.Resolve(p, true);
        if (light.Paper == dark.Paper || light.GlassBorder == dark.GlassBorder)
            throw new Exception($"Palette {p} light/dark differentiation failed");
    }

    // 自定义主题派生、Hex 归一化、对比度调节与配置持久化测试
    if (!Palettes.TryNormalizeHex("0af", out string normHex) || normHex != "#00AAFF")
        throw new Exception("Short hex normalization failed");
    if (Palettes.TryNormalizeHex("#ZZZZZZ", out _))
        throw new Exception("Invalid hex must be rejected");
    var customTheme = new CustomThemeDefinition
    {
        Id = "custom-test",
        Name = "Midnight Mint",
        LightPaper = "#F6FBF9",
        LightAccent = "#0D9488",
        DarkPaper = "#111918",
        DarkAccent = "#2DD4BF"
    };
    var customLight = Palettes.ResolveCustom(customTheme, false);
    var customDark = Palettes.ResolveCustom(customTheme, true);
    if (customLight.Paper == customDark.Paper || customDark.Accent.R != 0x2D)
        throw new Exception("Custom theme resolution failed");
    var hiContrast = Palettes.ApplyContrast(customDark, true, 1.35);
    var loContrast = Palettes.ApplyContrast(customDark, true, 0.70);
    if (hiContrast.Line == customDark.Line || hiContrast.GlassBorder.A <= loContrast.GlassBorder.A)
        throw new Exception("ThemeContrast scaling failed");
    var customThemeSettings = new AppSettings
    {
        ThemeContrast = 1.2,
        ActiveCustomThemeId = customTheme.Id,
        CustomThemes = [customTheme]
    };
    if (Palettes.ResolveEffective(customThemeSettings, true).Accent != customDark.Accent)
        throw new Exception("ResolveEffective did not select active custom theme");
    store.Save(new LibraryData { Items = [new Bookmark { Name = "ok", Path = @"C:\ok" }], Settings = customThemeSettings });
    var reloadedThemeData = store.Load();
    if (Math.Abs(reloadedThemeData.Settings.ThemeContrast - 1.2) > 0.001 ||
        reloadedThemeData.Settings.ActiveCustomThemeId != customTheme.Id ||
        reloadedThemeData.Settings.CustomThemes.Count != 1)
        throw new Exception("Custom theme & contrast round trip failed");

    // 1. 分组自定义图标配置、预设与导入导出测试
    if (string.IsNullOrWhiteSpace(GroupIconPresets.FindPathData("code")))
        throw new Exception("GroupIconPresets lookup failed");
    var customGroupData = new LibraryData
    {
        Items =
        [
            new Bookmark { Name = "App1", Path = Environment.ProcessPath!, Group = "开发工具", Pinned = true, IconKind = BookmarkIconKind.TextBadge, IconValue = "A1" },
            new Bookmark { Name = "Folder1", Path = directory, Group = "", Pinned = true, IconKind = BookmarkIconKind.CustomFile, IconValue = Environment.ProcessPath! }
        ],
        Groups = ["开发工具"],
        GroupIcons = new Dictionary<string, GroupIconConfig>
        {
            ["开发工具"] = new GroupIconConfig { Kind = GroupIconKind.Preset, Value = "code" }
        },
        Settings = new AppSettings
        {
            Language = "en-US",
            ShowIconLabels = true,
            UtilityCollapsed = true,
            ShowLibraryButton = false,
            ShowAddButton = true,
            ShowSettingsButton = false,
            AutoHideUtilityButtons = true,
            LaunchAtStartup = true,
            ClosePanelBehavior = CloseAction.ExitApplication,
            ConfirmBeforeExit = true,
            UseGithubMirror = true,
            GithubMirrorUrl = "https://gh-proxy.com/"
        }
    };
    customGroupData.SetFolderHidden(@"E:\W-STM32IDE\", true);
    customGroupData.SetFolderSortMode(@"E:\", DirectorySortMode.ModifiedDesc);
    if (!customGroupData.IsFolderHidden(@"e:\w-stm32ide"))
        throw new Exception("HiddenFolderPaths case-insensitive check failed");

    // 2. Dock 排序与自动按类型分隔测试
    customGroupData.AutoSeparateByKind();
    if (!customGroupData.DockOrder.Any(t => t.StartsWith("sep:", StringComparison.Ordinal)) ||
        customGroupData.DockOrder.Count < 4)
        throw new Exception("AutoSeparateByKind did not insert separators between apps, folders and groups");

    store.Save(customGroupData);
    var reloadedCustom = store.Load();
    if (!reloadedCustom.GroupIcons.TryGetValue("开发工具", out var loadedIconCfg) ||
        loadedIconCfg.Kind != GroupIconKind.Preset || loadedIconCfg.Value != "code")
        throw new Exception("GroupIcons round trip failed");
    if (reloadedCustom.Items[0].IconKind != BookmarkIconKind.TextBadge || reloadedCustom.Items[0].IconValue != "A1" ||
        GroupIconPresets.NormalizeBadgeText("  stm32 ") != "STM" ||
        reloadedCustom.Items[1].IconKind != BookmarkIconKind.CustomFile)
        throw new Exception("Bookmark custom icon round trip failed");
    if (reloadedCustom.GetFolderSortMode(@"e:") != DirectorySortMode.ModifiedDesc)
        throw new Exception("FolderSortModes round trip failed");
    if (!reloadedCustom.IsFolderHidden(@"E:\W-STM32IDE"))
        throw new Exception("HiddenFolderPaths round trip failed");
    reloadedCustom.SetFolderHidden(@"E:\W-STM32IDE", false);
    if (reloadedCustom.IsFolderHidden(@"E:\W-STM32IDE"))
        throw new Exception("Unhide folder failed");

    if (reloadedCustom.Settings.ShowLibraryButton ||
        !reloadedCustom.Settings.ShowIconLabels ||
        !reloadedCustom.Settings.UtilityCollapsed ||
        !reloadedCustom.Settings.IsEnglish ||
        I18n.T(reloadedCustom.Settings, "中文", "English") != "English" ||
        !reloadedCustom.Settings.AutoHideUtilityButtons ||
        reloadedCustom.Settings.ClosePanelBehavior != CloseAction.ExitApplication ||
        !reloadedCustom.Settings.ConfirmBeforeExit ||
        reloadedCustom.Settings.GithubMirrorUrl != "https://gh-proxy.com/")
        throw new Exception("Extended settings round trip failed");

    LibraryTransfer.RenameGroup(reloadedCustom, "开发工具", "核心研发");
    if (!reloadedCustom.GroupIcons.ContainsKey("核心研发") ||
        !reloadedCustom.DockOrder.Contains("grp:核心研发"))
        throw new Exception("RenameGroup did not update GroupIcons or DockOrder");

    // 3. 版本号、GitHub 版本比较、国内镜像 URL 拼接与开机启动命令测试
    if (UpdateService.GetCurrentVersion() != "0.1.30")
        throw new Exception($"Expected version 0.1.30, got {UpdateService.GetCurrentVersion()}");
    if (!UpdateService.IsNewerVersion("0.1.8", "v0.1.9") ||
        !UpdateService.IsNewerVersion("0.1.7", "0.2.0") ||
        UpdateService.IsNewerVersion("0.1.7", "v0.1.7"))
        throw new Exception("UpdateService version comparison failed");

    string rawReleaseAssetUrl = "https://github.com/flylink-code/PinDock/releases/download/v0.2.0/PinDock-Setup-0.2.0.exe";
    string mirroredUrl = UpdateService.ApplyMirror(rawReleaseAssetUrl, true, "https://ghfast.top");
    if (mirroredUrl != "https://ghfast.top/" + rawReleaseAssetUrl)
        throw new Exception($"Mirror URL rewrite failed: {mirroredUrl}");
    if (UpdateService.ApplyMirror(rawReleaseAssetUrl, false, "https://ghfast.top") != rawReleaseAssetUrl)
        throw new Exception("Disabled mirror should keep raw URL");
    if (UpdateService.ApplyMirror(mirroredUrl, false, "https://ghfast.top") != rawReleaseAssetUrl)
        throw new Exception("Disabled mirror should strip existing mirror prefix");
    if (UpdateService.ApplyMirror(mirroredUrl, true, "https://gh-proxy.com") != "https://gh-proxy.com/" + rawReleaseAssetUrl)
        throw new Exception("Switching mirror should replace existing mirror prefix without double-prefixing");
    if (!UpdateService.TryExtractTagFromReleaseUrl("/https://github.com/flylink-code/PinDock/releases/tag/v0.1.6", out string extractedTag) ||
        extractedTag != "v0.1.6")
        throw new Exception("TryExtractTagFromReleaseUrl failed on mirrored redirect location");
    string sampleAtom = """
        <feed><entry>
          <id>tag:github.com,2008:Repository/1/v0.1.6</id>
          <link rel="alternate" type="text/html" href="https://github.com/flylink-code/PinDock/releases/tag/v0.1.6"/>
          <content type="html">&lt;p&gt;Fix updater rate limit&lt;/p&gt;</content>
        </entry></feed>
        """;
    if (!UpdateService.TryParseLatestFromAtomXml(sampleAtom, out string atomTag, out string atomNotes) ||
        atomTag != "v0.1.6" || !atomNotes.Contains("Fix updater rate limit"))
        throw new Exception("TryParseLatestFromAtomXml failed");
    string sampleChangelog = "# Changelog\n\n## [0.1.6] - 2026-10-30\n- Fixed 403\n\n---\n\n## [0.1.5] - 2026-10-29\n- Old\n";
    if (!UpdateService.TryParseLatestFromChangelog(sampleChangelog, out string clVer, out string clNotes) ||
        clVer != "0.1.6" || !clNotes.Contains("Fixed 403"))
        throw new Exception("TryParseLatestFromChangelog failed");
    var builtRes = UpdateService.BuildReleaseResult("0.1.5", "v0.1.6", clNotes, true, "https://ghfast.top/");
    if (!builtRes.HasUpdate || builtRes.LatestVersion != "0.1.6" ||
        builtRes.DownloadUrl != "https://ghfast.top/https://github.com/flylink-code/PinDock/releases/download/v0.1.6/PinDock-Setup-0.1.6.exe")
        throw new Exception("BuildReleaseResult failed");
    var candidates = UpdateService.BuildDownloadCandidateUrls(builtRes.DownloadUrl!, true, "https://ghfast.top/");
    if (candidates.Count < 3 || candidates[^1] != "https://github.com/flylink-code/PinDock/releases/download/v0.1.6/PinDock-Setup-0.1.6.exe")
        throw new Exception("BuildDownloadCandidateUrls failed");
    string sampleHash = "5B252A2CF0D1F5C7BDB0E4EBD02A67E6BF5B60A4BD36E8CFD799ADC3D5F547F2";
    if (!UpdateService.TryParseSha256($"- 安装包：`PinDock-Setup-0.1.23.exe`（SHA256：`{sampleHash}`）", out string parsedHash) ||
        parsedHash != sampleHash.ToLowerInvariant() ||
        UpdateService.TryParseSha256("no hash here", out _))
        throw new Exception("TryParseSha256 failed");
    if (UpdateService.SelectInstallerAssetName(["portable.exe", "PinDock-Setup-0.1.23.exe", "PinDock-Setup-0.1.24.exe"], "v0.1.24") != "PinDock-Setup-0.1.24.exe" ||
        UpdateService.SelectInstallerAssetName(["portable.exe"], "v0.1.24") is not null)
        throw new Exception("SelectInstallerAssetName failed");
    var hashedRes = UpdateService.BuildReleaseResult("0.1.23", "v0.1.24", $"安装包：`PinDock-Setup-0.1.24.exe`（SHA256：`{sampleHash}`）", false, null);
    var digestRes = UpdateService.BuildReleaseResult("0.1.23", "v0.1.24", "", false, null, "PinDock-Setup-0.1.24.exe", null, null, "sha256:" + sampleHash);
    if (hashedRes.AssetSha256 != sampleHash.ToLowerInvariant() || digestRes.AssetSha256 != sampleHash.ToLowerInvariant())
        throw new Exception("BuildReleaseResult did not preserve SHA256");
    bool rejectedMissingHash = false;
    try
    {
        UpdateService.DownloadInstallerAsync("https://example.invalid/PinDock-Setup-0.1.24.exe", "PinDock-Setup-0.1.24.exe").GetAwaiter().GetResult();
    }
    catch (InvalidDataException)
    {
        rejectedMissingHash = true;
    }
    if (!rejectedMissingHash)
        throw new Exception("Updater must reject installer download without SHA256");
    if (StartupService.BuildCommand(@"C:\App\PinDock.exe") != "\"C:\\App\\PinDock.exe\"")
        throw new Exception("StartupService BuildCommand failed");

    // 4. 应用最近打开服务 (AppRecentService) 与跨应用适配测试
    if (JumpListRecentProvider.ComputeJumpListHash("Microsoft.VisualStudioCode") != "1ced32d74a95c7bc" ||
        JumpListRecentProvider.ComputeJumpListHash("Microsoft.Windows.Explorer") != "f01b4d95cf55d32a")
        throw new Exception("JumpList CRC64 hash calculation failed");

    // 畸形/截断的 LinkTargetIDList 必须在交给 shell32 之前被拒绝，否则会越界解码并终止进程。
    byte[] malformedLnk = new byte[300];
    new byte[] { 0x4C, 0x00, 0x00, 0x00, 0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 }
        .CopyTo(malformedLnk, 0);
    BitConverter.TryWriteBytes(malformedLnk.AsSpan(20), 0x01u);            // HasLinkTargetIDList
    BitConverter.TryWriteBytes(malformedLnk.AsSpan(76), (ushort)200);      // IDListSize
    BitConverter.TryWriteBytes(malformedLnk.AsSpan(78), (ushort)0xFE00);   // 单项长度越过声明范围
    if (ShellLinkParser.ParseEmbeddedLinks(malformedLnk).Count != 0)
        throw new Exception("Malformed IDList was not rejected");

    var resolvedLnk = AppRecentService.ResolveAppTarget(Path.Combine(directory, "快捷方式.lnk"));
    if (!string.Equals(resolvedLnk.ExecutablePath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        throw new Exception($"Shortcut target resolution failed: {resolvedLnk.ExecutablePath}");

    string sampleProjectDir = Path.Combine(directory, "SampleRepo");
    Directory.CreateDirectory(sampleProjectDir);
    string sampleWorkspaceFile = Path.Combine(sampleProjectDir, "demo.code-workspace");
    File.WriteAllText(sampleWorkspaceFile, "{}");

    string folderFileUri = new Uri(sampleProjectDir).AbsoluteUri;
    string wsFileUri = new Uri(sampleWorkspaceFile).AbsoluteUri;
    if (!VsCodeFamilyRecentProvider.TryParseVsCodeUri(folderFileUri, out var parsedFolderItem) ||
        parsedFolderItem.Kind != AppRecentItemKind.Folder ||
        !string.Equals(parsedFolderItem.FullPath, sampleProjectDir, StringComparison.OrdinalIgnoreCase) ||
        !parsedFolderItem.CanBrowseDirectory)
        throw new Exception("TryParseVsCodeUri folder failed");

    if (!VsCodeFamilyRecentProvider.TryParseVsCodeUri(wsFileUri, out var parsedWsItem) ||
        parsedWsItem.Kind != AppRecentItemKind.Workspace ||
        parsedWsItem.Name != "demo" ||
        !parsedWsItem.CanBrowseDirectory ||
        !string.Equals(parsedWsItem.BrowsableDirectoryPath, sampleProjectDir, StringComparison.OrdinalIgnoreCase))
        throw new Exception("TryParseVsCodeUri workspace failed");

    string remoteSshUri = "vscode-remote://ssh-remote%2B7b22686f73744e616d65223a225562756e74753232227d/home/dev/firmware";
    if (!VsCodeFamilyRecentProvider.TryParseVsCodeUri(remoteSshUri, out var parsedRemoteItem) ||
        parsedRemoteItem.Kind != AppRecentItemKind.Remote ||
        !parsedRemoteItem.Name.Contains("SSH: Ubuntu22", StringComparison.Ordinal) ||
        !parsedRemoteItem.LaunchArguments.Contains("--folder-uri", StringComparison.Ordinal))
        throw new Exception($"TryParseVsCodeUri remote SSH failed: {parsedRemoteItem.Name}");

    string fakeRoaming = Path.Combine(directory, "FakeRoaming");
    string fakeCodeUser = Path.Combine(fakeRoaming, "Code", "User");
    string fakeGlobalStorage = Path.Combine(fakeCodeUser, "globalStorage");
    string fakeWsHashDir = Path.Combine(fakeCodeUser, "workspaceStorage", "hash123");
    Directory.CreateDirectory(fakeGlobalStorage);
    Directory.CreateDirectory(fakeWsHashDir);
    File.WriteAllText(Path.Combine(fakeWsHashDir, "workspace.json"), JsonSerializer.Serialize(new { folder = folderFileUri }));
    File.WriteAllText(Path.Combine(fakeGlobalStorage, "storage.json"), JsonSerializer.Serialize(new
    {
        windowsState = new
        {
            lastActiveWindow = new
            {
                workspaceIdentifier = new { id = "w1", configURIPath = wsFileUri }
            }
        },
        profileAssociations = new
        {
            workspaces = new Dictionary<string, string>
            {
                [remoteSshUri] = "__default__profile__"
            }
        }
    }));

    var vsCodeBookmark = new Bookmark { Name = "VS Code", Path = @"C:\Program Files\Microsoft VS Code\Code.exe" };
    var vsCodeRecents = AppRecentService.ListRecentItems(vsCodeBookmark, reloadedCustom, customAppDataRoot: fakeRoaming);
    if (vsCodeRecents.Count < 3 ||
        !vsCodeRecents.Any(r => r.Kind == AppRecentItemKind.Workspace && r.IsCurrentlyOpen) ||
        !vsCodeRecents.Any(r => r.Kind == AppRecentItemKind.Folder && string.Equals(r.FullPath, sampleProjectDir, StringComparison.OrdinalIgnoreCase)) ||
        !vsCodeRecents.Any(r => r.Kind == AppRecentItemKind.Remote))
        throw new Exception($"VS Code recent items discovery failed (count={vsCodeRecents.Count})");

    // JetBrains recentProjects.xml 测试
    string fakeClionOpts = Path.Combine(fakeRoaming, "JetBrains", "CLion2025.1", "options");
    Directory.CreateDirectory(fakeClionOpts);
    File.WriteAllText(Path.Combine(fakeClionOpts, "recentProjects.xml"), $"""
        <application>
          <component name="RecentProjectsManager">
            <option name="additionalInfo">
              <map>
                <entry key="{sampleProjectDir.Replace('\\', '/')}">
                  <value>
                    <RecentProjectMetaInfo displayName="STM32_Firmware">
                      <option name="projectOpenTimestamp" value="1760000000000" />
                    </RecentProjectMetaInfo>
                  </value>
                </entry>
              </map>
            </option>
          </component>
        </application>
        """);
    var clionRecents = AppRecentService.ListRecentItems(
        new Bookmark { Name = "CLion", Path = @"C:\JetBrains\CLion\bin\clion64.exe" },
        reloadedCustom,
        customAppDataRoot: fakeRoaming);
    if (clionRecents.Count != 1 || clionRecents[0].Name != "STM32_Firmware")
        throw new Exception("JetBrains recentProjects.xml discovery failed");

    // 自定义应用关联项目持久化测试
    reloadedCustom.UpsertAppRecentRecord(@"C:\CustomTool\tool.exe", sampleProjectDir, "自定义工程", AppRecentItemKind.Folder, pinnedByUser: true);
    store.Save(reloadedCustom);
    var reloadedWithAppRecents = store.Load();
    var customToolRecents = AppRecentService.ListRecentItems(
        new Bookmark { Name = "CustomTool", Path = @"C:\CustomTool\tool.exe" },
        reloadedWithAppRecents,
        customAppDataRoot: fakeRoaming);
    if (customToolRecents.Count != 1 || !customToolRecents[0].PinnedByUser || customToolRecents[0].Name != "自定义工程")
        throw new Exception("Custom app recent records round-trip failed");

    // 其余应用适配的特征测试：Sublime / Obsidian / Notepad++ / Typora / Visual Studio
    string sampleSublimeWorkspace = Path.Combine(sampleProjectDir, "sample.sublime-workspace");
    File.WriteAllText(sampleSublimeWorkspace, "{}");
    string fakeSublimeLocal = Path.Combine(fakeRoaming, "Sublime Text", "Local");
    Directory.CreateDirectory(fakeSublimeLocal);
    File.WriteAllText(Path.Combine(fakeSublimeLocal, "Session.sublime_session"), JsonSerializer.Serialize(new
    {
        workspaces = new { recent_workspaces = new[] { sampleSublimeWorkspace.Replace('\\', '/') } },
        folder_history = new[] { sampleProjectDir.Replace('\\', '/') }
    }));
    var sublimeRecents = AppRecentService.ListRecentItems(
        new Bookmark { Name = "Sublime", Path = @"C:\Sublime\sublime_text.exe" },
        customAppDataRoot: fakeRoaming);
    if (sublimeRecents.Count != 2 ||
        !sublimeRecents.Any(r => r.Kind == AppRecentItemKind.Workspace && r.Name == "sample") ||
        !sublimeRecents.Any(r => r.Kind == AppRecentItemKind.Folder && r.Name == "SampleRepo"))
        throw new Exception("Sublime recent items discovery failed");

    string fakeObsidianDir = Path.Combine(fakeRoaming, "obsidian");
    Directory.CreateDirectory(fakeObsidianDir);
    File.WriteAllText(Path.Combine(fakeObsidianDir, "obsidian.json"), JsonSerializer.Serialize(new
    {
        vaults = new Dictionary<string, object>
        {
            ["abc123"] = new { path = sampleProjectDir, ts = 1760000000000L, open = true }
        }
    }));
    var obsidianRecents = AppRecentService.ListRecentItems(
        new Bookmark { Name = "Obsidian", Path = @"C:\Obsidian\Obsidian.exe" },
        customAppDataRoot: fakeRoaming);
    if (obsidianRecents.Count != 1 ||
        obsidianRecents[0].Kind != AppRecentItemKind.Folder ||
        obsidianRecents[0].LaunchUri != "obsidian://open?vault=abc123" ||
        !obsidianRecents[0].IsCurrentlyOpen)
        throw new Exception("Obsidian recent items discovery failed");

    string fakeNppDir = Path.Combine(fakeRoaming, "Notepad++");
    Directory.CreateDirectory(fakeNppDir);
    File.WriteAllText(Path.Combine(fakeNppDir, "config.xml"),
        new System.Xml.Linq.XElement("NotepadPlus",
            new System.Xml.Linq.XElement("History",
                new System.Xml.Linq.XElement("File", new System.Xml.Linq.XAttribute("filename", sampleWorkspaceFile)))).ToString());
    var nppRecents = AppRecentService.ListRecentItems(
        new Bookmark { Name = "Notepad++", Path = @"C:\Notepad++\notepad++.exe" },
        customAppDataRoot: fakeRoaming);
    if (nppRecents.Count != 1 ||
        nppRecents[0].Kind != AppRecentItemKind.File ||
        nppRecents[0].Name != "demo.code-workspace")
        throw new Exception("Notepad++ recent items discovery failed");

    string fakeTyporaDir = Path.Combine(fakeRoaming, "Typora");
    Directory.CreateDirectory(fakeTyporaDir);
    File.WriteAllText(Path.Combine(fakeTyporaDir, "history.data"), JsonSerializer.Serialize(new
    {
        recentFolder = new[] { new { path = sampleProjectDir } },
        recentDocument = new[] { new { path = sampleWorkspaceFile } }
    }));
    var typoraRecents = AppRecentService.ListRecentItems(
        new Bookmark { Name = "Typora", Path = @"C:\Typora\Typora.exe" },
        customAppDataRoot: fakeRoaming);
    if (typoraRecents.Count != 2 ||
        !typoraRecents.Any(r => r.Kind == AppRecentItemKind.Folder && r.Name == "SampleRepo") ||
        !typoraRecents.Any(r => r.Kind == AppRecentItemKind.File && r.Name == "demo.code-workspace"))
        throw new Exception("Typora recent items discovery failed");

    string fakeLocal = Path.Combine(directory, "FakeLocal");
    string fakeVsDir = Path.Combine(fakeLocal, "Microsoft", "VisualStudio", "17.0_test");
    Directory.CreateDirectory(fakeVsDir);
    string vsContainersJson = JsonSerializer.Serialize(new[]
    {
        new { Key = sampleProjectDir, Value = new { LastAccessed = "2025-10-01T10:00:00+00:00", IsFavorite = true } }
    });
    File.WriteAllText(Path.Combine(fakeVsDir, "ApplicationPrivateSettings.xml"),
        new System.Xml.Linq.XElement("content",
            new System.Xml.Linq.XElement("collection",
                new System.Xml.Linq.XAttribute("name", "CodeContainers.Offline"),
                new System.Xml.Linq.XElement("value", vsContainersJson))).ToString());
    var vsRecents = AppRecentService.ListRecentItems(
        new Bookmark { Name = "Visual Studio", Path = @"C:\VS\Common7\IDE\devenv.exe" },
        customAppDataRoot: fakeRoaming,
        customLocalAppDataRoot: fakeLocal);
    if (vsRecents.Count != 1 ||
        vsRecents[0].Kind != AppRecentItemKind.Folder ||
        vsRecents[0].Name != "SampleRepo" ||
        !vsRecents[0].PinnedByUser)
        throw new Exception("Visual Studio recent items discovery failed");

    // 用户自定义声明式 Provider：合法描述生效；非法描述被拒绝并记录原因，且不影响合法描述
    string descriptorDir = DeclarativeRecentProvider.UserDirectory(fakeLocal);
    Directory.CreateDirectory(descriptorDir);
    File.WriteAllText(Path.Combine(descriptorDir, "mytool.json"), """
        { "exes": ["mytool.exe"], "sourceFile": "MyTool/recent.json",
          "sources": [ { "collection": "projects", "kind": "Folder" } ] }
        """);
    File.WriteAllText(Path.Combine(descriptorDir, "bad-traversal.json"), """
        { "exes": ["evil.exe"], "sourceFile": "..\..\Windows\win.ini",
          "sources": [ { "collection": "x", "kind": "File" } ] }
        """);
    File.WriteAllText(Path.Combine(descriptorDir, "bad-typo.json"), """
        { "exes": ["typo.exe"], "sourceFile": "T/r.json",
          "sources": [ { "colection": "x", "kind": "File" } ] }
        """);
    File.WriteAllText(Path.Combine(descriptorDir, "bad-kind.json"), """
        { "exes": ["kind.exe"], "sourceFile": "K/r.json",
          "sources": [ { "collection": "x", "kind": "Remote" } ] }
        """);
    Directory.CreateDirectory(Path.Combine(fakeRoaming, "MyTool"));
    File.WriteAllText(Path.Combine(fakeRoaming, "MyTool", "recent.json"), JsonSerializer.Serialize(new
    {
        projects = new[] { sampleProjectDir, Path.Combine(directory, "MissingProject") }
    }));
    var myToolRecents = AppRecentService.ListRecentItems(
        new Bookmark { Name = "MyTool", Path = @"C:\MyTool\mytool.exe" },
        customAppDataRoot: fakeRoaming,
        customLocalAppDataRoot: fakeLocal);
    if (myToolRecents.Count != 1 ||
        myToolRecents[0].Kind != AppRecentItemKind.Folder ||
        myToolRecents[0].Name != "SampleRepo")
        throw new Exception("User declarative provider discovery failed");

    var descriptorErrors = DeclarativeRecentProvider.DescriptorErrors;
    foreach (string bad in new[] { "bad-traversal.json", "bad-typo.json", "bad-kind.json" })
    {
        string badPath = Path.Combine(descriptorDir, bad);
        if (!descriptorErrors.TryGetValue(badPath, out string? reason) || reason.Length == 0)
            throw new Exception($"Invalid descriptor was not rejected with a reason: {bad}");
    }
    if (descriptorErrors.ContainsKey(Path.Combine(descriptorDir, "mytool.json")))
        throw new Exception("Valid descriptor was reported as an error");

    // 桌面盒子存储（往返保存、边界规范化、备份恢复）
    string desktopStoreDir = Path.Combine(directory, "desktop-store");
    var desktopStore = new DesktopBoxStore(desktopStoreDir);
    var desktopWorkspace = new DesktopWorkspaceData
    {
        DesktopModeEnabled = true,
        HideNativeDesktopIcons = false,
        Boxes =
        [
            new DesktopBoxConfig
            {
                Title = "工作目录",
                Kind = DesktopBoxKind.FolderPortal,
                FolderPath = directory,
                X = 120,
                Y = 90,
                Width = 100, // 低于最小值，应规范化
                Height = 80,
                Opacity = 0.10 // 低于最小值，应规范化
            },
            new DesktopBoxConfig
            {
                Title = "常用工具",
                Kind = DesktopBoxKind.Collection,
                Items =
                [
                    new DesktopBoxItem { Name = "文档", Path = textFile },
                    new DesktopBoxItem { Name = "空条目", Path = "   " }
                ]
            }
        ]
    };
    desktopStore.Save(desktopWorkspace);
    var loadedDesktop = desktopStore.Load();
    if (!loadedDesktop.DesktopModeEnabled || loadedDesktop.Boxes.Count != 2)
        throw new Exception("DesktopBoxStore round trip failed");
    if (loadedDesktop.Boxes[0].Width < DesktopBoxConfig.MinWidth ||
        loadedDesktop.Boxes[0].Height < DesktopBoxConfig.MinHeight ||
        loadedDesktop.Boxes[0].Opacity < DesktopBoxConfig.MinOpacity)
        throw new Exception("DesktopBoxStore normalization failed");
    if (loadedDesktop.Boxes[1].Items.Count != 1)
        throw new Exception("DesktopBoxStore did not strip blank items");

    // 再保存一次产生 .bak，然后破坏主文件验证自动备份恢复
    loadedDesktop.Boxes.Add(new DesktopBoxConfig { Title = "Extra", Kind = DesktopBoxKind.Collection });
    desktopStore.Save(loadedDesktop);
    File.WriteAllText(Path.Combine(desktopStoreDir, "desktop-boxes.json"), "{broken json");
    var recoveredDesktop = desktopStore.Load();
    if (recoveredDesktop.Boxes.Count != 2)
        throw new Exception("DesktopBoxStore backup recovery failed");

    // 方案 A 一键整理桌面：扫描合并、分类规则、布局生成且绝不移动原文件
    string fakeUserDesktop = Path.Combine(directory, "fake-user-desktop");
    string fakeCommonDesktop = Path.Combine(directory, "fake-common-desktop");
    Directory.CreateDirectory(fakeUserDesktop);
    Directory.CreateDirectory(fakeCommonDesktop);
    string fakeProjectDir = Path.Combine(fakeUserDesktop, "项目文件夹");
    Directory.CreateDirectory(fakeProjectDir);
    string fakeShortcut = Path.Combine(fakeCommonDesktop, "工具.lnk");
    string fakeDoc = Path.Combine(fakeUserDesktop, "需求说明.pdf");
    string fakeImg = Path.Combine(fakeUserDesktop, "截图.png");
    string fakeArchive = Path.Combine(fakeUserDesktop, "备份.zip");
    File.WriteAllText(fakeShortcut, "stub");
    File.WriteAllText(fakeDoc, "stub");
    File.WriteAllText(fakeImg, "stub");
    File.WriteAllText(fakeArchive, "stub");

    var desktopEntries = DesktopOrganizerService.ScanDesktopEntries([fakeUserDesktop, fakeCommonDesktop]);
    if (desktopEntries.Count != 5)
        throw new Exception($"Expected 5 desktop entries, got {desktopEntries.Count}");
    var organizePreview = DesktopOrganizerService.BuildPreview(desktopEntries, isEnglish: false, smartAppCategorization: false);
    if (organizePreview.TotalItemCount != 5 || organizePreview.Buckets.Count != 5)
        throw new Exception($"Expected 5 category buckets in simple mode, got {organizePreview.Buckets.Count}");

    // 智能软件用途自动分类规则验证
    (string FileName, DesktopCategoryKind Expected)[] smartCases =
    [
        ("Visual Studio Code.lnk", DesktopCategoryKind.DevTools),
        ("Vivado 2023.1.lnk", DesktopCategoryKind.HardwareEda),
        ("Keil uVision5.lnk", DesktopCategoryKind.HardwareEda),
        ("Obsidian.lnk", DesktopCategoryKind.AiProductivity),
        ("微信.lnk", DesktopCategoryKind.Communication),
        ("Google Chrome.lnk", DesktopCategoryKind.NetworkBrowser),
        ("PotPlayer 64 bit.lnk", DesktopCategoryKind.MediaDesign),
        ("CrystalDiskInfo.lnk", DesktopCategoryKind.SystemUtilities),
        ("未知独立软件.lnk", DesktopCategoryKind.Applications)
    ];
    foreach (var (fileName, expectedCat) in smartCases)
    {
        var sample = new DirectoryEntryItem(fileName, Path.Combine(fakeUserDesktop, fileName), IsDirectory: false, DateTime.UtcNow, DateTime.UtcNow);
        var actualSmart = DesktopOrganizerService.Classify(sample, smartAppCategorization: true);
        if (actualSmart != expectedCat)
            throw new Exception($"Smart categorize mismatch for {fileName}: expected {expectedCat}, got {actualSmart}");
        if (DesktopOrganizerService.Classify(sample, smartAppCategorization: false) != DesktopCategoryKind.Applications)
            throw new Exception($"Simple categorize must keep {fileName} in Applications");
    }

    var generatedBoxes = DesktopOrganizerService.CreateCategoryBoxes(organizePreview, work, "DISPLAY1", reserveLeftSystemIconColumn: true);
    if (generatedBoxes.Count != 5)
        throw new Exception("Generated desktop category box count mismatch");
    foreach (var box in generatedBoxes)
    {
        if (box.X < work.X + 114 || box.Y < work.Y || box.X + box.Width > work.X + work.Width || box.Y + box.Height > work.Y + work.Height)
            throw new Exception($"Generated desktop box out of safe work area: {box.Title} ({box.X},{box.Y})");
    }
    if (!File.Exists(fakeShortcut) || !File.Exists(fakeDoc) || !File.Exists(fakeImg) || !File.Exists(fakeArchive) || !Directory.Exists(fakeProjectDir))
        throw new Exception("Plan A desktop organize must never move original files");

    var clampedBox = DesktopOrganizerService.ClampBoxBounds(
        x: 5000, y: 3000, width: 340, height: 290,
        monitors: [new MonitorInfo { DeviceName = "DISPLAY1", DisplayName = "Primary", Bounds = work, WorkingArea = work, IsPrimary = true }],
        preferredDeviceName: "DISCONNECTED");
    if (clampedBox.X + clampedBox.Width > work.X + work.Width || clampedBox.Y + clampedBox.Height > work.Y + work.Height)
        throw new Exception("Desktop box bounds clamp failed");

    TestDesktopMonitorRestore();

    var shellHandles = DesktopHostService.FindDesktopShellHandles();
    if (shellHandles.HostWindow == IntPtr.Zero || shellHandles.DefView == IntPtr.Zero)
        Console.WriteLine("INFO: Desktop shell handles not present in current non-interactive session");
    else
        Console.WriteLine($"PASS: Desktop shell handles located (native icons visible: {DesktopHostService.AreNativeDesktopIconsVisible()})");

    // 桌面右键命令行参数解析验证
    if (ExplorerMenuService.TryExtractDesktopAction(["--desktop-organize"]) != ExplorerMenuService.CmdDesktopOrganize)
        throw new Exception("Failed to parse --desktop-organize action");
    if (ExplorerMenuService.TryExtractDesktopAction(["--DESKTOP-TOGGLE"]) != ExplorerMenuService.CmdDesktopToggle)
        throw new Exception("Failed to parse --desktop-toggle action");
    if (ExplorerMenuService.TryExtractDesktopAction(["--add", @"C:\Test"]) is not null)
        throw new Exception("--add must not be misidentified as a desktop action");

    // 系统桌面图标保留配置往返与原生系统图标提取验证
    var sysIconWorkspace = new DesktopWorkspaceData
    {
        DesktopModeEnabled = true,
        HideNativeDesktopIcons = true,
        KeepSystemIconsOnDesktop = true,
        KeptSystemIcons = [SystemDesktopIconKind.ThisPc, SystemDesktopIconKind.RecycleBin, SystemDesktopIconKind.ThisPc],
        SystemIconPositions =
        {
            [SystemDesktopIconKind.ThisPc] = new DesktopIconPosition { X = 20, Y = 30 },
            [SystemDesktopIconKind.RecycleBin] = new DesktopIconPosition { X = 20, Y = 132 }
        }
    };
    desktopStore.Save(sysIconWorkspace);
    var loadedSysIcons = desktopStore.Load();
    if (!loadedSysIcons.KeepSystemIconsOnDesktop ||
        loadedSysIcons.KeptSystemIcons.Count != 2 ||
        loadedSysIcons.SystemIconPositions[SystemDesktopIconKind.RecycleBin].Y != 132)
        throw new Exception("System desktop icons persistence or deduplication failed");

    var thisPcImg = DesktopSystemIconsService.LoadSystemIcon(SystemDesktopIconKind.ThisPc);
    var recycleImg = DesktopSystemIconsService.LoadSystemIcon(SystemDesktopIconKind.RecycleBin);
    var recycleEmptyImg = DesktopSystemIconsService.LoadRecycleBinIcon(hasItems: false);
    var recycleFullImg = DesktopSystemIconsService.LoadRecycleBinIcon(hasItems: true);
    if (thisPcImg is null || !thisPcImg.IsFrozen || recycleImg is null || !recycleImg.IsFrozen ||
        recycleEmptyImg is null || !recycleEmptyImg.IsFrozen || recycleFullImg is null || !recycleFullImg.IsFrozen)
        throw new Exception("Failed to load frozen native system desktop icons (This PC / Recycle Bin)");
    if (string.IsNullOrWhiteSpace(DesktopSystemIconsService.GetDisplayName(SystemDesktopIconKind.ThisPc, isEnglish: false)))
        throw new Exception("System icon display name resolution failed");

    // 回收站非侵入式目录枚举检测验证：仅凭目录项判定，不打开 $I*.py 文件内容（即使独占锁定时也能检测）
    string fakeRecycleDir = Path.Combine(directory, "fake-recycle");
    Directory.CreateDirectory(fakeRecycleDir);
    File.WriteAllText(Path.Combine(fakeRecycleDir, "desktop.ini"), "[.ShellClassInfo]");
    if (DesktopSystemIconsService.HasRecycleBinItemsInDirectories([fakeRecycleDir]))
        throw new Exception("Recycle bin directory containing only desktop.ini must be treated as empty");
    string lockedMetaFile = Path.Combine(fakeRecycleDir, "$IABC123.py");
    using (var lockedMetaStream = new FileStream(lockedMetaFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
    {
        File.SetAttributes(lockedMetaFile, FileAttributes.Hidden | FileAttributes.System);
        if (!DesktopSystemIconsService.HasRecycleBinItemsInDirectories([fakeRecycleDir]))
            throw new Exception("Hidden/system locked $I*.py metadata entry must be detected without opening file content");
    }
    File.SetAttributes(lockedMetaFile, FileAttributes.Normal);
    _ = DesktopSystemIconsService.HasRecycleBinItems();

    // 后台 STA 线程调度验证：确保清空/移入回收站等 Shell 对话框操作在独立后台 STA 线程运行，不阻塞 UI 线程
    int callerThreadId = Environment.CurrentManagedThreadId;
    var staInfo = await DesktopSystemIconsService.RunOnStaThreadAsync(() =>
        (ThreadId: Environment.CurrentManagedThreadId,
         Apartment: Thread.CurrentThread.GetApartmentState(),
         IsBackground: Thread.CurrentThread.IsBackground));
    if (staInfo.ThreadId == callerThreadId || staInfo.Apartment != ApartmentState.STA || !staInfo.IsBackground)
        throw new Exception($"RunOnStaThreadAsync must execute on a separate background STA thread (got id={staInfo.ThreadId}, apt={staInfo.Apartment}, bg={staInfo.IsBackground})");

    // 手机文件夹图标形态 + 拖出独立桌面项（放弃整理）验证
    var excludedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fakeShortcut };
    var previewWithoutDetached = DesktopOrganizerService.BuildPreview(desktopEntries, isEnglish: false, smartAppCategorization: false, excludedPaths: excludedSet);
    if (previewWithoutDetached.TotalItemCount != 4 || previewWithoutDetached.Buckets.Any(b => b.Items.Any(i => string.Equals(i.FullPath, fakeShortcut, StringComparison.OrdinalIgnoreCase))))
        throw new Exception("Detached desktop item must be excluded from organize preview");

    var folderIconBoxes = DesktopOrganizerService.CreateCategoryBoxes(
        previewWithoutDetached, work, "DISPLAY1",
        reserveLeftSystemIconColumn: true,
        displayStyle: DesktopBoxDisplayStyle.FolderIcon,
        effectiveAnchor: DesktopFolderAnchor.Right);
    if (folderIconBoxes.Count != 4 || folderIconBoxes.Any(b => b.DisplayStyle != DesktopBoxDisplayStyle.FolderIcon))
        throw new Exception("FolderIcon display style generation failed");
    if (folderIconBoxes.Any(b => b.IconX < work.X + work.Width - 150))
        throw new Exception("Right-anchored folder icons must dock along the right edge");
    if (folderIconBoxes.Select(b => (b.IconX, b.IconY)).Distinct().Count() != folderIconBoxes.Count)
        throw new Exception("FolderIcon coordinates must not overlap");

    // 停靠边缘互斥与 Dock 安全禁区校验
    if (DesktopOrganizerService.ResolveEffectiveFolderAnchor(DesktopFolderAnchor.Right, DockEdge.Right) != DesktopFolderAnchor.Top ||
        DesktopOrganizerService.ResolveEffectiveFolderAnchor(DesktopFolderAnchor.Top, DockEdge.Top) != DesktopFolderAnchor.Right ||
        DesktopOrganizerService.ResolveEffectiveFolderAnchor(DesktopFolderAnchor.Bottom, DockEdge.Bottom) != DesktopFolderAnchor.Right ||
        DesktopOrganizerService.ResolveEffectiveFolderAnchor(DesktopFolderAnchor.Bottom, DockEdge.Top) != DesktopFolderAnchor.Bottom ||
        DesktopOrganizerService.ResolveEffectiveFolderAnchor(DesktopFolderAnchor.Left, DockEdge.Left) != DesktopFolderAnchor.Right ||
        DesktopOrganizerService.ResolveEffectiveFolderAnchor(DesktopFolderAnchor.Free, DockEdge.Right) != DesktopFolderAnchor.Free)
        throw new Exception("Folder anchor mutual exclusion with DockEdge failed");

    var bottomDockSafe = DesktopOrganizerService.GetSafeDesktopWorkArea(
        work, new AppSettings { DockEdge = DockEdge.Bottom, DisplayMode = DisplayMode.Persistent, IconSize = IconSize.Standard });
    if (bottomDockSafe.Height >= work.Height - 60)
        throw new Exception("Bottom persistent Dock safe area reservation failed");

    var (top0X, top0Y) = DesktopOrganizerService.ComputeAnchoredFolderSlot(bottomDockSafe, DesktopFolderAnchor.Top, 0, 4);
    var (top3X, top3Y) = DesktopOrganizerService.ComputeAnchoredFolderSlot(bottomDockSafe, DesktopFolderAnchor.Top, 3, 4);
    if (top0Y != top3Y || top3X <= top0X)
        throw new Exception("Top-centered folder icons must align horizontally in row 0");
    var (bot0X, bot0Y) = DesktopOrganizerService.ComputeAnchoredFolderSlot(work, DesktopFolderAnchor.Bottom, 0, 4);
    var (bot3X, bot3Y) = DesktopOrganizerService.ComputeAnchoredFolderSlot(work, DesktopFolderAnchor.Bottom, 3, 4);
    if (bot0Y != bot3Y || bot3X <= bot0X || bot0Y < work.Y + work.Height - 150)
        throw new Exception("Bottom-centered folder icons must align horizontally near bottom edge");
    var (left0X, _) = DesktopOrganizerService.ComputeAnchoredFolderSlot(bottomDockSafe, DesktopFolderAnchor.Left, 0, 4, reserveLeftSystemColumn: true);
    if (left0X < bottomDockSafe.X + 110)
        throw new Exception("Left-anchored folder icons must reserve column 1 for system icons");

    if (ExplorerMenuService.TryExtractDesktopAction(["--desktop-anchor-right"]) != ExplorerMenuService.CmdDesktopAnchorRight ||
        ExplorerMenuService.TryExtractDesktopAction(["--desktop-anchor-top"]) != ExplorerMenuService.CmdDesktopAnchorTop ||
        ExplorerMenuService.TryExtractDesktopAction(["--desktop-anchor-bottom"]) != ExplorerMenuService.CmdDesktopAnchorBottom ||
        ExplorerMenuService.TryExtractDesktopAction(["--desktop-anchor-left"]) != ExplorerMenuService.CmdDesktopAnchorLeft ||
        ExplorerMenuService.TryExtractDesktopAction(["--desktop-arrange"]) != ExplorerMenuService.CmdDesktopArrange)
        throw new Exception("Failed to parse desktop anchor/arrange CLI actions");

    // 桌面拖框全选矩形计算与相交判定测试
    var marqueeRect = DesktopMarqueeSelector.BuildSelectionRect((400, 300), (100, 120));
    if (marqueeRect.X != 100 || marqueeRect.Y != 120 || marqueeRect.Width != 300 || marqueeRect.Height != 180)
        throw new Exception("DesktopMarqueeSelector.BuildSelectionRect failed");
    if (!DesktopMarqueeSelector.RectsIntersect(marqueeRect, new ScreenRect(80, 100, 94, 108)) ||
        DesktopMarqueeSelector.RectsIntersect(marqueeRect, new ScreenRect(500, 500, 94, 108)))
        throw new Exception("DesktopMarqueeSelector.RectsIntersect failed");

    var folderWorkspace = new DesktopWorkspaceData
    {
        DesktopModeEnabled = true,
        OrganizeAsFolderIcons = true,
        FolderAnchor = DesktopFolderAnchor.Top,
        Boxes = folderIconBoxes,
        DetachedDesktopItems =
        [
            new DetachedDesktopItem { Path = fakeShortcut, Name = "工具", X = 420, Y = 260 },
            new DetachedDesktopItem { Path = fakeShortcut.ToUpperInvariant(), Name = "重复项", X = 999, Y = 999 }
        ],
        CategoryOverrides = new Dictionary<string, DesktopCategoryKind>(StringComparer.OrdinalIgnoreCase)
        {
            [fakeShortcut] = DesktopCategoryKind.HardwareEda
        }
    };
    desktopStore.Save(folderWorkspace);
    var loadedFolderWs = desktopStore.Load();
    if (!loadedFolderWs.OrganizeAsFolderIcons ||
        loadedFolderWs.FolderAnchor != DesktopFolderAnchor.Top ||
        loadedFolderWs.DetachedDesktopItems.Count != 1 ||
        loadedFolderWs.DetachedDesktopItems[0].X != 420 ||
        !loadedFolderWs.CategoryOverrides.TryGetValue(fakeShortcut.ToUpperInvariant(), out var loadedOverride) ||
        loadedOverride != DesktopCategoryKind.HardwareEda ||
        loadedFolderWs.Boxes.Any(b => b.DisplayStyle != DesktopBoxDisplayStyle.FolderIcon))
        throw new Exception("FolderIcon, FolderAnchor, DetachedDesktopItems & CategoryOverrides persistence/dedup failed");

    // 未纳入可见分类盒子的桌面项目自动识别与独立图标持久化验证
    var wechatShortcut = new DirectoryEntryItem("微信.lnk", Path.Combine(fakeUserDesktop, "微信.lnk"), IsDirectory: false, DateTime.UtcNow, DateTime.UtcNow);
    var reportDoc = new DirectoryEntryItem("周报.docx", Path.Combine(fakeUserDesktop, "周报.docx"), IsDirectory: false, DateTime.UtcNow, DateTime.UtcNow);
    var newFolder = new DirectoryEntryItem("临时资料", Path.Combine(fakeUserDesktop, "临时资料"), IsDirectory: true, DateTime.UtcNow, DateTime.UtcNow);
    var unknownApp = new DirectoryEntryItem("未知独立软件.lnk", Path.Combine(fakeUserDesktop, "未知独立软件.lnk"), IsDirectory: false, DateTime.UtcNow, DateTime.UtcNow);
    var unmanagedCandidates = new List<DirectoryEntryItem> { wechatShortcut, reportDoc, newFolder, unknownApp };
    var communicationOnly = new HashSet<DesktopCategoryKind> { DesktopCategoryKind.Communication };
    var unmanagedPaths = DesktopOrganizerService.FindUnmanagedDesktopPaths(
        unmanagedCandidates, communicationOnly, smartAppCategorization: true);
    if (unmanagedPaths.Contains(wechatShortcut.FullPath) ||
        !unmanagedPaths.Contains(reportDoc.FullPath) ||
        !unmanagedPaths.Contains(newFolder.FullPath) ||
        !unmanagedPaths.Contains(unknownApp.FullPath))
        throw new Exception("FindUnmanagedDesktopPaths did not separate covered and uncovered desktop items");
    var overrideToCommunication = new Dictionary<string, DesktopCategoryKind>(StringComparer.OrdinalIgnoreCase)
    {
        [reportDoc.FullPath] = DesktopCategoryKind.Communication
    };
    if (DesktopOrganizerService.FindUnmanagedDesktopPaths(
            unmanagedCandidates, communicationOnly, smartAppCategorization: true,
            categoryOverrides: overrideToCommunication).Contains(reportDoc.FullPath))
        throw new Exception("FindUnmanagedDesktopPaths ignored category overrides");
    if (DesktopOrganizerService.FindUnmanagedDesktopPaths(
            unmanagedCandidates, communicationOnly, smartAppCategorization: true,
            excludedPaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { reportDoc.FullPath }).Contains(reportDoc.FullPath))
        throw new Exception("FindUnmanagedDesktopPaths must skip explicitly excluded paths");

    // 原生桌面混合模式：找出被可见分类盒子接管的桌面路径（其余项目由原生桌面继续显示与排序）
    var managedPaths = DesktopOrganizerService.FindManagedDesktopPaths(
        unmanagedCandidates, communicationOnly, smartAppCategorization: true);
    if (!managedPaths.Contains(wechatShortcut.FullPath) ||
        managedPaths.Contains(reportDoc.FullPath) ||
        managedPaths.Contains(newFolder.FullPath) ||
        managedPaths.Contains(unknownApp.FullPath))
        throw new Exception("FindManagedDesktopPaths did not separate covered and uncovered desktop items");
    if (!DesktopOrganizerService.FindManagedDesktopPaths(
            unmanagedCandidates, communicationOnly, smartAppCategorization: true,
            categoryOverrides: overrideToCommunication).Contains(reportDoc.FullPath))
        throw new Exception("FindManagedDesktopPaths ignored category overrides");
    if (DesktopOrganizerService.FindManagedDesktopPaths(
            unmanagedCandidates, communicationOnly, smartAppCategorization: true,
            excludedPaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { wechatShortcut.FullPath }).Contains(wechatShortcut.FullPath))
        throw new Exception("FindManagedDesktopPaths must skip explicitly excluded paths");
    if (DesktopOrganizerService.IsOnDesktop(reportDoc.FullPath))
        throw new Exception("IsOnDesktop must reject paths outside desktop directories");
    var realDesktop = DesktopOrganizerService.GetSystemDesktopDirectories().FirstOrDefault();
    if (realDesktop is not null && !DesktopOrganizerService.IsOnDesktop(Path.Combine(realDesktop, "PinDock-probe.txt")))
        throw new Exception("IsOnDesktop did not recognize a direct desktop child path");
    if (!DesktopNativeIconService.IsParked((DesktopNativeIconService.ParkX, DesktopNativeIconService.ParkY)) ||
        DesktopNativeIconService.IsParked((1934, 102)))
        throw new Exception("Native icon parked-position threshold check failed");

    TestNativeSortCompaction();
    var shellPositions = new Dictionary<string, (int X, int Y)>(StringComparer.OrdinalIgnoreCase)
    {
        [fakeShortcut] = (30000, 30000), ["Unmanaged.txt"] = (30, 60)
    };
    var recoveredEntries = DesktopBoxManager.IncludeMissingParkedEntries(
        Array.Empty<DirectoryEntryItem>(), new[] { fakeShortcut, "Deleted.lnk" }, shellPositions);
    if (recoveredEntries.Count != 1 || recoveredEntries[0].FullPath != fakeShortcut ||
        DesktopOrganizerService.FindManagedDesktopPaths(recoveredEntries,
            new HashSet<DesktopCategoryKind> { DesktopCategoryKind.Applications }, false).Count != 1 ||
        DesktopOrganizerService.FindManagedDesktopPaths(recoveredEntries,
            new HashSet<DesktopCategoryKind>(), false).Count != 0)
        throw new Exception("Partial scans must preserve parked items without claiming others or ignoring category removal");

    var newHybridWorkspace = new DesktopWorkspaceData();
    if (!newHybridWorkspace.NativeHybridMode || newHybridWorkspace.ParkedNativeIcons.Count != 0 ||
        newHybridWorkspace.HasSavedDesktopFolderFlags)
        throw new Exception("Native hybrid defaults are unexpected");
    // 排序回收只处理已记录原位置的图标，拖出时即使旧记录尚未清除也不能重新接管。
    newHybridWorkspace.ParkedNativeIcons[fakeShortcut] = new DesktopIconPosition { X = 42, Y = 70 };
    newHybridWorkspace.ParkedNativeIcons["Released.lnk"] = new DesktopIconPosition { X = 220, Y = 70 };
    newHybridWorkspace.DetachedDesktopItems.Add(new DetachedDesktopItem { Path = "released.LNK" });
    if (!DesktopBoxManager.GetReparkCandidates(newHybridWorkspace).SequenceEqual(new[] { fakeShortcut }) ||
        newHybridWorkspace.ParkedNativeIcons.Count != 2 || newHybridWorkspace.ParkedNativeIcons[fakeShortcut].X != 42)
        throw new Exception("Reparking must exclude detached icons and preserve restore coordinates");
    desktopStore.Save(new DesktopWorkspaceData
    {
        NativeHybridMode = false,
        ParkedNativeIcons = new Dictionary<string, DesktopIconPosition>(StringComparer.OrdinalIgnoreCase)
        {
            [fakeShortcut] = new DesktopIconPosition { X = 30000, Y = 30000 },
            ["   "] = new DesktopIconPosition { X = 1, Y = 2 }
        },
        HasSavedDesktopFolderFlags = true,
        SavedDesktopFolderFlags = 0x4
    });
    var loadedHybridState = desktopStore.Load();
    if (loadedHybridState.NativeHybridMode ||
        loadedHybridState.ParkedNativeIcons.Count != 1 ||
        !loadedHybridState.ParkedNativeIcons.TryGetValue(fakeShortcut.ToUpperInvariant(), out var parkedPos) ||
        parkedPos.X != 30000 || parkedPos.Y != 30000 ||
        !loadedHybridState.HasSavedDesktopFolderFlags ||
        loadedHybridState.SavedDesktopFolderFlags != 0x4)
        throw new Exception("Native hybrid parked positions or saved folder flags did not survive round trip");

    desktopStore.Save(new DesktopWorkspaceData
    {
        DetachedDesktopItems =
        [
            new DetachedDesktopItem { Path = fakeShortcut, Name = "工具", AutoUnmanaged = true },
            new DetachedDesktopItem { Path = fakeShortcut.ToUpperInvariant(), Name = "工具", AutoUnmanaged = false }
        ]
    });
    var loadedAutoDedup = desktopStore.Load();
    if (loadedAutoDedup.DetachedDesktopItems.Count != 1 || loadedAutoDedup.DetachedDesktopItems[0].AutoUnmanaged)
        throw new Exception("AutoUnmanaged duplicate normalization must keep the explicit detached item");
    desktopStore.Save(new DesktopWorkspaceData
    {
        DetachedDesktopItems =
        [
            new DetachedDesktopItem { Path = fakeDoc, Name = "需求说明.pdf", AutoUnmanaged = true }
        ]
    });
    if (!desktopStore.Load().DetachedDesktopItems.Single().AutoUnmanaged)
        throw new Exception("AutoUnmanaged flag did not survive workspace round trip");

    // 拖回分类覆盖（CategoryOverrides）与桌面图标防重叠定位测试
    var overriddenPreview = DesktopOrganizerService.BuildPreview(
        desktopEntries, isEnglish: false, smartAppCategorization: true, categoryOverrides: loadedFolderWs.CategoryOverrides);
    var hwBucket = overriddenPreview.Buckets.FirstOrDefault(b => b.Category == DesktopCategoryKind.HardwareEda);
    if (hwBucket is null || !hwBucket.Items.Any(i => string.Equals(i.FullPath, fakeShortcut, StringComparison.OrdinalIgnoreCase)))
        throw new Exception("CategoryOverrides did not route item to target category bucket");

    var occupiedIcons = new List<ScreenRect>
    {
        new(520, 16, 94, 108),
        new(622, 16, 94, 108),
        new(418, 16, 94, 108)
    };
    var (freeX, freeY) = DesktopOrganizerService.ResolveNonOverlappingPosition(
        desiredX: 525, desiredY: 20, itemWidth: 84, itemHeight: 94, safeWorkArea: work, occupiedRects: occupiedIcons);
    var resolvedRect = new ScreenRect(freeX, freeY, 84, 94);
    if (occupiedIcons.Any(occ => DesktopOrganizerService.RectsOverlap(resolvedRect, occ)))
        throw new Exception($"ResolveNonOverlappingPosition returned overlapping rect ({freeX}, {freeY})");
    var (exactX, exactY) = DesktopOrganizerService.ResolveNonOverlappingPosition(
        desiredX: 200, desiredY: 300, itemWidth: 84, itemHeight: 94, safeWorkArea: work, occupiedRects: occupiedIcons);
    if (exactX != 200 || exactY != 300)
        throw new Exception("ResolveNonOverlappingPosition must preserve non-overlapping desired coordinates");

    // 多选图标一键靠右/靠上/横向/纵向排列与避让未选图标测试
    var multiSelected = new List<ScreenRect>
    {
        new(180, 260, 94, 108),
        new(420, 310, 94, 108),
        new(660, 220, 94, 108)
    };
    var rightArranged = DesktopOrganizerService.ComputeSelectionArrangement(
        multiSelected, DesktopSelectionAlignMode.DockRight, work, unselectedOccupiedRects: occupiedIcons);
    if (rightArranged.Count != 3 || rightArranged.Any(p => p.X < work.X + work.Width - 150))
        throw new Exception("ComputeSelectionArrangement DockRight failed");
    var topArranged = DesktopOrganizerService.ComputeSelectionArrangement(
        multiSelected, DesktopSelectionAlignMode.DockTop, work, unselectedOccupiedRects: []);
    if (topArranged.Count != 3 || topArranged[0].Y != topArranged[1].Y || topArranged[1].X <= topArranged[0].X)
        throw new Exception("ComputeSelectionArrangement DockTop must align horizontally");
    var rowArranged = DesktopOrganizerService.ComputeSelectionArrangement(
        multiSelected, DesktopSelectionAlignMode.HorizontalRow, work, unselectedOccupiedRects: occupiedIcons);
    if (rowArranged.Count != 3 || rowArranged[0].Y != rowArranged[1].Y || rowArranged[1].X <= rowArranged[0].X)
        throw new Exception("ComputeSelectionArrangement HorizontalRow failed");
    var colArranged = DesktopOrganizerService.ComputeSelectionArrangement(
        multiSelected, DesktopSelectionAlignMode.VerticalColumn, work, unselectedOccupiedRects: []);
    if (colArranged.Count != 3 || colArranged[0].X != colArranged[1].X || colArranged[1].Y <= colArranged[0].Y)
        throw new Exception("ComputeSelectionArrangement VerticalColumn failed");

    Console.WriteLine("PASS: round trip, duplicates, backup recovery, v1 migration, opacity, DockLayout, auto-hide logic, import/export, groups, custom group icons, dock separators, utility hide, startup/close, updater mirror, palettes, AppRecentService, DesktopOrganizer");
}
finally
{
    if (Directory.Exists(directory)) Directory.Delete(directory, true);
}

static async Task CheckLaunch(string output, string workingDirectory, string argument)
{
    for (int i = 0; i < 100 && !File.Exists(output); i++) await Task.Delay(100);
    if (!File.Exists(output)) throw new Exception("Launch probe did not produce output");
    using var result = JsonDocument.Parse(await File.ReadAllTextAsync(output));
    if (result.RootElement.GetProperty("Argument").GetString() != argument ||
        !string.Equals(result.RootElement.GetProperty("WorkingDirectory").GetString(), workingDirectory, StringComparison.OrdinalIgnoreCase))
        throw new Exception("Launch arguments or working directory did not match");
}
