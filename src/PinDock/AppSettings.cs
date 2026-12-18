namespace PinDock;

public enum DockEdge { Bottom, Top, Left, Right }
public enum DisplayMode { Persistent, Hotkey, EdgeAutoHide }
public enum ThemeMode { Light, Dark, System }
public enum Palette
{
    Forest, Ocean, Sand, Clay, Graphite,
    MacBlue, MacPurple, MacPink, MacOrange, MacGreen, MacGraphite,
    Catppuccin, TokyoNight, Nord, Linear, RosePine, Dracula
}
public enum MonitorPolicy { Fixed, Primary, FollowCursor }
public enum IconSize { Compact = 38, Standard = 46, Comfortable = 56 }
public enum CloseAction { MinimizeToTray, ExitApplication }
public enum MaximizedAutoHideMode { Normal, EdgePush, DoubleTouch, HotkeyOnly }

public sealed class CustomThemeDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string LightPaper { get; set; } = "#F8FAFC";
    public string LightAccent { get; set; } = "#007AFF";
    public string DarkPaper { get; set; } = "#151821";
    public string DarkAccent { get; set; } = "#60A5FA";
}

public sealed class AppSettings
{
    public const double MinOpacity = 0.4;
    public const double MaxOpacity = 1.0;
    public const double DefaultOpacity = 0.94;
    public const double MinThemeContrast = 0.6;
    public const double MaxThemeContrast = 1.4;
    public const double DefaultThemeContrast = 1.0;
    public const int MinAutoHideRevealDelayMs = 0;
    public const int MaxAutoHideRevealDelayMs = 1000;
    public const int DefaultAutoHideRevealDelayMs = 200;
    public const string DefaultGithubMirror = "https://ghfast.top/";

    public DisplayMode DisplayMode { get; set; } = DisplayMode.Persistent;
    public DockEdge DockEdge { get; set; } = DockEdge.Bottom;
    public ThemeMode ThemeMode { get; set; } = ThemeMode.Light;
    public Palette Palette { get; set; } = Palette.Forest;
    public MonitorPolicy MonitorPolicy { get; set; } = MonitorPolicy.Primary;
    public IconSize IconSize { get; set; } = IconSize.Standard;
    public double Opacity { get; set; } = DefaultOpacity;
    public double ThemeContrast { get; set; } = DefaultThemeContrast;
    public string? ActiveCustomThemeId { get; set; }
    public List<CustomThemeDefinition> CustomThemes { get; set; } = [];
    public bool Topmost { get; set; } = true;
    public bool AvoidFullscreen { get; set; } = true;
    // 类 macOS 行为：常驻 + 置顶时，若前台窗口在 Dock 所在显示器与 Dock 区域重叠，则临时收起到边缘（贴边/悬停呼出），移开后恢复常驻。
    public bool AvoidMaximizedWindows { get; set; } = true;
    // 常驻显示子选项：默认只作为桌面层显示，普通窗口可自然覆盖；快捷键或托盘临时呼出到最顶层，再次按下/失焦/启动后回到桌面层。
    public bool DesktopLayerOnly { get; set; }
    public bool LockPosition { get; set; }
    public bool CollapseAfterLaunch { get; set; } = true;
    public int AutoHideRevealDelayMs { get; set; } = DefaultAutoHideRevealDelayMs;
    public MaximizedAutoHideMode MaximizedAutoHideMode { get; set; } = MaximizedAutoHideMode.EdgePush;
    public bool EnableAppRecentPreview { get; set; } = true;
    public double EdgeOffset { get; set; }
    public string? MonitorDeviceName { get; set; }
    public bool ExplorerContextMenu { get; set; }
    public string HotkeyModifiers { get; set; } = "Alt+Shift";
    public string HotkeyKey { get; set; } = "P";

    // 语言设置 (zh-CN / en-US)
    public string Language { get; set; } = "zh-CN";

    // Dock 图标样式：false = 纯图标，true = 图标 + 文字（手机桌面式）
    public bool ShowIconLabels { get; set; }

    // Dock 功能按钮折叠开关（右侧/底部展开折叠抽屉）
    public bool UtilityCollapsed { get; set; }
    public bool ShowLibraryButton { get; set; } = true;
    public bool ShowAddButton { get; set; } = true;
    public bool ShowSettingsButton { get; set; } = true;
    public bool AutoHideUtilityButtons { get; set; }

    // Windows 11 一级右键菜单直显
    public bool Win11ClassicMenu { get; set; }

    // 开机自启与关闭/退出策略
    public bool LaunchAtStartup { get; set; }
    public CloseAction ClosePanelBehavior { get; set; } = CloseAction.MinimizeToTray;
    public bool ConfirmBeforeExit { get; set; }

    // GitHub 升级与国内镜像设置
    public bool UseGithubMirror { get; set; } = true;
    public string GithubMirrorUrl { get; set; } = DefaultGithubMirror;

    public bool HasHotkey => !string.IsNullOrWhiteSpace(HotkeyModifiers) && !string.IsNullOrWhiteSpace(HotkeyKey);
    public bool IsEnglish => string.Equals(Language, "en-US", StringComparison.OrdinalIgnoreCase);
}

public enum BookmarkKind { Application, Folder, File }
