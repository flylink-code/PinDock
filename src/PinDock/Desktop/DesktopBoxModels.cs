using System.Text.Json.Serialization;

namespace PinDock.Desktop;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DesktopBoxKind
{
    FolderPortal,
    Collection,
    DesktopCategory
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DesktopCategoryKind
{
    Applications,
    DevTools,
    HardwareEda,
    AiProductivity,
    Communication,
    NetworkBrowser,
    MediaDesign,
    SystemUtilities,
    Folders,
    Documents,
    Media,
    Others
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DesktopBoxViewMode
{
    Grid,
    List
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DesktopBoxDisplayStyle
{
    ExpandedBox,
    FolderIcon
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DesktopIconSortMode
{
    Default,
    NameAsc,
    NameDesc,
    ItemCountDesc
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DesktopFolderAnchor
{
    Right,
    Top,
    Bottom,
    Left,
    Free
}

public enum DesktopSelectionAlignMode
{
    DockRight,
    DockTop,
    DockBottom,
    DockLeft,
    HorizontalRow,
    VerticalColumn
}

public sealed class DetachedDesktopItem
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public double X { get; set; } = 120;
    public double Y { get; set; } = 120;

    // 由桌面监听自动补出的未整理图标（例如新复制到桌面、尚未进入任何可见分类盒子的文件）。
    // 用户明确拖出/放弃整理的图标保持 false，两者共用同一套独立桌面图标窗口与拖拽收纳流程。
    public bool AutoUnmanaged { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SystemDesktopIconKind
{
    ThisPc,
    RecycleBin,
    UserFiles,
    ControlPanel,
    Network
}

public sealed class DesktopIconPosition
{
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class DesktopBoxItem
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class DesktopBoxConfig
{
    public const double MinWidth = 220;
    public const double MinHeight = 140;
    public const double DefaultWidth = 340;
    public const double DefaultHeight = 290;
    public const double MinOpacity = 0.35;
    public const double MaxOpacity = 1.0;
    public const double DefaultOpacity = 0.90;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public DesktopBoxKind Kind { get; set; } = DesktopBoxKind.FolderPortal;
    public string FolderPath { get; set; } = "";
    public string LinkedGroupName { get; set; } = "";
    public DesktopCategoryKind Category { get; set; } = DesktopCategoryKind.Others;
    public List<DesktopBoxItem> Items { get; set; } = [];
    public DesktopBoxViewMode ViewMode { get; set; } = DesktopBoxViewMode.Grid;
    public DesktopBoxDisplayStyle DisplayStyle { get; set; } = DesktopBoxDisplayStyle.ExpandedBox;
    public DirectorySortMode SortMode { get; set; } = DirectorySortMode.NameAsc;

    // 使用与 NativeWindow / MonitorInfo 一致的物理像素坐标，确保 PerMonitorV2 多屏下位置稳定
    public double X { get; set; } = 60;
    public double Y { get; set; } = 60;
    public double Width { get; set; } = DefaultWidth;
    public double Height { get; set; } = DefaultHeight;
    public double IconX { get; set; } = 116;
    public double IconY { get; set; } = 14;
    public string? MonitorDeviceName { get; set; }

    public bool Collapsed { get; set; }
    public bool Locked { get; set; }
    public double Opacity { get; set; } = DefaultOpacity;
    public bool Visible { get; set; } = true;
}

public sealed class DesktopWorkspaceData
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public bool DesktopModeEnabled { get; set; }
    public bool HideNativeDesktopIcons { get; set; }
    public bool NativeIconsHiddenByPinDock { get; set; }
    // 原生桌面混合模式：保留 Explorer 原生桌面（未接管文件保持原生图标与排序），
    // 仅把已归入可见分类盒子的桌面图标通过 IFolderView 移到屏外；关闭时退回旧版“隐藏原生图标 + 桌面图标窗口模拟”。
    public bool NativeHybridMode { get; set; } = true;
    // 被移到屏外的原生桌面图标路径 → 接管前的原始视图坐标（用于退出/崩溃后恢复）
    public Dictionary<string, DesktopIconPosition> ParkedNativeIcons { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // 接管屏外图标期间临时关闭的桌面视图标志（自动排列/对齐网格）
    public bool HasSavedDesktopFolderFlags { get; set; }
    public uint SavedDesktopFolderFlags { get; set; }
    public bool SmartAppCategorization { get; set; } = true;
    public bool OrganizeAsFolderIcons { get; set; } = true;
    public DesktopFolderAnchor FolderAnchor { get; set; } = DesktopFolderAnchor.Right;
    public bool KeepSystemIconsOnDesktop { get; set; } = true;
    public List<SystemDesktopIconKind> KeptSystemIcons { get; set; } =
    [
        SystemDesktopIconKind.ThisPc,
        SystemDesktopIconKind.RecycleBin
    ];
    public Dictionary<SystemDesktopIconKind, DesktopIconPosition> SystemIconPositions { get; set; } = [];
    public List<DetachedDesktopItem> DetachedDesktopItems { get; set; } = [];
    public Dictionary<string, DesktopCategoryKind> CategoryOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<DesktopBoxConfig> Boxes { get; set; } = [];
}
