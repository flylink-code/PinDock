using System.Collections.Concurrent;
using System.IO;

namespace PinDock.Desktop;

public sealed record DesktopOrganizePreview(
    IReadOnlyList<DesktopCategoryBucket> Buckets,
    int TotalItemCount);

public sealed record DesktopCategoryBucket(
    DesktopCategoryKind Category,
    string Title,
    IReadOnlyList<DirectoryEntryItem> Items);

/// <summary>
/// 方案 A 桌面分类引擎：纯逻辑扫描用户桌面与公共桌面，不移动任何真实文件。
/// 支持「按软件用途智能细分」（开发编程、硬件与EDA、AI与效率、社交协作、网络浏览、影音设计、系统工具）
/// 以及「极简分类」（应用、文件夹、文档、媒体、其他）。
/// </summary>
public static class DesktopOrganizerService
{
    private static readonly DesktopCategoryKind[] SmartCategoryOrder =
    [
        DesktopCategoryKind.DevTools,
        DesktopCategoryKind.HardwareEda,
        DesktopCategoryKind.AiProductivity,
        DesktopCategoryKind.Communication,
        DesktopCategoryKind.NetworkBrowser,
        DesktopCategoryKind.MediaDesign,
        DesktopCategoryKind.SystemUtilities,
        DesktopCategoryKind.Applications,
        DesktopCategoryKind.Folders,
        DesktopCategoryKind.Documents,
        DesktopCategoryKind.Media,
        DesktopCategoryKind.Others
    ];

    private static readonly DesktopCategoryKind[] SimpleCategoryOrder =
    [
        DesktopCategoryKind.Applications,
        DesktopCategoryKind.Folders,
        DesktopCategoryKind.Documents,
        DesktopCategoryKind.Media,
        DesktopCategoryKind.Others
    ];

    private static readonly HashSet<string> ApplicationExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lnk", ".url", ".exe", ".bat", ".cmd", ".msi", ".appref-ms", ".msc"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".csv", ".rtf", ".wps", ".et", ".dps", ".json", ".xml", ".yaml", ".yml",
        ".log", ".epub", ".xmind", ".one", ".odt", ".ods", ".odp"
    };

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg", ".ico", ".tif", ".tiff",
        ".psd", ".ai", ".fig", ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm",
        ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg"
    };

    private static readonly (DesktopCategoryKind Category, string[] Keywords)[] SmartAppRules =
    [
        // 优先匹配硬件与嵌入式 / EDA，避免含 Studio/IDE/Composer 的硬件工具被泛匹配到通用开发
        (DesktopCategoryKind.HardwareEda,
        [
            "vivado", "vitis", "xilinx", "quartus", "pango", "diamond", "modelsim", "model composer",
            "system generator", "keil", "uvision", "code composer", "ccs ", "stm32", "st-link", "stlink",
            "嘉立创", "立创eda", "altium", "kicad", "cad", "freecad", "solidworks", "autocad",
            "dsview", "vofa", "gcan", "virtual serial", "serial port", "blackhawk", "bh560",
            "battery management", "anritsu", "traceview", "pin mux", "sigmawin", "galaxy viewer",
            "gige", "docnav", "rtt_t2", "生产解决方案", "jlink", "j-link", "segger", "logic", "saleae",
            "oscilloscope", "multisim", "proteus", "orcad", "allegro", "lceda"
        ]),
        (DesktopCategoryKind.DevTools,
        [
            "visual studio", "vscode", "vs code", "cursor", "windsurf", "kiro", "trae", "orca",
            "antigravity", "t3 code", "jetbrains", "intellij", "pycharm", "clion", "webstorm",
            "goland", "rider", "datagrip", "android studio", "eclipse", "sublime", "notepad++",
            "git", "github", "gitlab", "docker", "vmware", "virtualbox", "wsl", "powershell",
            "windows terminal", "conemu", "mobaxterm", "xshell", "finalshell", "putty",
            "esp-idf", "idf_", "rt-thread", "canmv", "autoboard", "gui-guider", "touchgfx",
            "visualtft", "xmlspy", "postman", "apifox", "insomnia", "dbeaver", "navicat",
            "python", "node", "kaf-cli", "magpie", "pindock", "wireshark", "fiddler"
        ]),
        (DesktopCategoryKind.AiProductivity,
        [
            "豆包", "元宝", "kimi", "deepseek", "chatgpt", "claude", "gemini", "copilot", "ollama",
            "obsidian", "typora", "marktext", "notion", "logseq", "语雀", "腾讯文档", "飞书文档",
            "滴答清单", "ticktick", "todo", "xmind", "mindmaster", "zotero", "mendeley", "endnote",
            "updf", "acrobat", "foxit", "calibre", "tomarkdown", "stranslate", "deepl", "bob",
            "utools", "axure", "figma", "wps", "word", "excel", "powerpoint", "onenote", "office"
        ]),
        (DesktopCategoryKind.Communication,
        [
            "微信", "wechat", "企业微信", "wxwork", "qq", "tim", "腾讯会议", "voov", "zoom", "teams",
            "飞书", "feishu", "lark", "钉钉", "dingtalk", "slack", "discord", "telegram", "whatsapp",
            "foxmail", "outlook", "thunderbird", "wemail", "oa-client", "向日葵", "sunlogin",
            "todesk", "uu远程", "teamviewer", "anydesk", "rustdesk", "localsend"
        ]),
        (DesktopCategoryKind.NetworkBrowser,
        [
            "chrome", "edge", "firefox", "brave", "opera", "vivaldi", "arc", "夸克", "比特浏览器",
            "浏览器", "browser", "clash", "v2ray", "proxifier", "proxybridge", "shadowsocks",
            "sing-box", "flclash", "nekoray", "free download", "idm", "motrix", "qbittorrent",
            "迅雷", "网盘", "城通", "百度网盘", "阿里云盘", "onedrive", "dropbox", "隐云",
            "ip scanner", "advanced ip", "filezilla", "winscp", "tailscale", "zerotier"
        ]),
        (DesktopCategoryKind.MediaDesign,
        [
            "potplayer", "vlc", "mpv", "iina", "格式播放器", "格式工厂", "format factory",
            "qq音乐", "网易云音乐", "酷狗", "spotify", "foobar", "obs", "bandicam", "snipaste",
            "pixpin", "sharex", "audacity", "cool edit", "adobe", "photoshop", "premiere",
            "after effects", "illustrator", "lightroom", "blender", "cinema 4d", "davinci",
            "剪映", "capcut", "bandiview", "honeyview", "irfanview", "faststone", "wallpaper",
            "壁纸", "gimp", "inkscape", "krita"
        ]),
        (DesktopCategoryKind.SystemUtilities,
        [
            "crystaldisk", "wiztree", "spacesniffer", "mem reduct", "wise disk", "ccleaner",
            "dism++", "geek", "bcuninstaller", "分区助手", "diskgenius", "aomei", "电脑管家",
            "火绒", "360", "directory opus", "everything", "listary", "powertoys", "quicklook",
            "ryzen", "amd privacy", "amd software", "nvidia", "geforce", "lenovo utilities",
            "logi options", "g hub", "razer", "mumu", "模拟器", "雷电", "bluestacks", "云手机",
            "cage", "7-zip", "winrar", "bandizip", "nanazip", "cpu-z", "gpu-z", "hwinfo",
            "aida64", "rufus", "ventoy", "process explorer", "process hacker"
        ])
    ];

    private static readonly ConcurrentDictionary<string, string> ShortcutTargetCache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> GetSystemDesktopDirectories()
    {
        var dirs = new List<string>(2);
        string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(userDesktop) && Directory.Exists(userDesktop))
            dirs.Add(userDesktop);

        string commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.IsNullOrWhiteSpace(commonDesktop) &&
            Directory.Exists(commonDesktop) &&
            !dirs.Any(d => string.Equals(d, commonDesktop, StringComparison.OrdinalIgnoreCase)))
        {
            dirs.Add(commonDesktop);
        }

        return dirs;
    }

    public static bool IsOnDesktop(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path.Trim());
            string? dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir)) return false;
            string normalizedDir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (string root in GetSystemDesktopDirectories())
            {
                string normalizedRoot = Path.GetFullPath(root)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(normalizedDir, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        return false;
    }

    public static IReadOnlyList<DirectoryEntryItem> ScanDesktopEntries(
        IEnumerable<string>? directories = null,
        DirectorySortMode sortMode = DirectorySortMode.NameAsc)
    {
        var roots = directories ?? GetSystemDesktopDirectories();
        var merged = new List<DirectoryEntryItem>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string dir in roots)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            var entries = DirectoryBrowserService.ListEntries(dir, sortMode, maxEntries: 500);
            foreach (var entry in entries)
            {
                if (seenPaths.Add(entry.FullPath))
                    merged.Add(entry);
            }
        }

        return merged;
    }

    public static DesktopCategoryKind Classify(DirectoryEntryItem entry, bool smartAppCategorization = true)
    {
        if (entry.IsDirectory)
            return DesktopCategoryKind.Folders;

        string ext = Path.GetExtension(entry.Name);
        if (string.IsNullOrEmpty(ext))
            return DesktopCategoryKind.Others;

        if (ApplicationExtensions.Contains(ext))
        {
            if (!smartAppCategorization)
                return DesktopCategoryKind.Applications;
            return ClassifyApplication(entry);
        }
        if (DocumentExtensions.Contains(ext))
            return DesktopCategoryKind.Documents;
        if (MediaExtensions.Contains(ext))
            return DesktopCategoryKind.Media;

        return DesktopCategoryKind.Others;
    }

    public static DesktopCategoryKind ClassifyApplication(DirectoryEntryItem entry)
    {
        string baseName = Path.GetFileNameWithoutExtension(entry.Name);
        if (TryMatchSmartRule(baseName, out var byName))
            return byName;

        // 名称未命中时，轻量解析 .lnk 目标路径再匹配一次（如快捷方式叫“生产工具”但目标路径含 Keil/STM32 等）
        if (entry.FullPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            string target = GetCachedShortcutTarget(entry.FullPath);
            if (!string.IsNullOrEmpty(target) && TryMatchSmartRule(target, out var byTarget))
                return byTarget;
        }

        return DesktopCategoryKind.Applications;
    }

    private static bool TryMatchSmartRule(string text, out DesktopCategoryKind category)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            foreach (var (cat, keywords) in SmartAppRules)
            {
                foreach (string kw in keywords)
                {
                    if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        category = cat;
                        return true;
                    }
                }
            }
        }

        category = DesktopCategoryKind.Applications;
        return false;
    }

    private static string GetCachedShortcutTarget(string lnkPath)
    {
        return ShortcutTargetCache.GetOrAdd(lnkPath, static path =>
        {
            try
            {
                if (!File.Exists(path)) return "";
                byte[] bytes = File.ReadAllBytes(path);
                var links = ShellLinkParser.ParseEmbeddedLinks(bytes);
                if (links.Count > 0 && !string.IsNullOrWhiteSpace(links[0].TargetPath))
                    return links[0].TargetPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            return "";
        });
    }

    public static IReadOnlyList<DirectoryEntryItem> FilterByCategory(
        IReadOnlyList<DirectoryEntryItem> entries,
        DesktopCategoryKind category,
        bool smartAppCategorization = true,
        IReadOnlySet<string>? excludedPaths = null,
        IReadOnlyDictionary<string, DesktopCategoryKind>? categoryOverrides = null)
    {
        var list = new List<DirectoryEntryItem>();
        foreach (var entry in entries)
        {
            if (excludedPaths is not null && excludedPaths.Contains(entry.FullPath))
                continue;
            var effective = categoryOverrides is not null && categoryOverrides.TryGetValue(entry.FullPath, out var overridden)
                ? overridden
                : Classify(entry, smartAppCategorization);
            if (effective == category)
                list.Add(entry);
        }
        return list;
    }

    /// <summary>
    /// 找出当前不属于任何可见分类盒子管理的桌面项目路径。
    /// 隐藏原生桌面图标时，这些项目（新复制/拖入的桌面文件、未生成分类盒子的文档/图片等）需要以桌面独立图标显示，避免不可见。
    /// </summary>
    public static HashSet<string> FindUnmanagedDesktopPaths(
        IReadOnlyList<DirectoryEntryItem> entries,
        IReadOnlySet<DesktopCategoryKind> managedCategories,
        bool smartAppCategorization = true,
        IReadOnlySet<string>? excludedPaths = null,
        IReadOnlyDictionary<string, DesktopCategoryKind>? categoryOverrides = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (excludedPaths is not null && excludedPaths.Contains(entry.FullPath))
                continue;
            var effective = categoryOverrides is not null && categoryOverrides.TryGetValue(entry.FullPath, out var overridden)
                ? overridden
                : Classify(entry, smartAppCategorization);
            if (!managedCategories.Contains(effective))
                result.Add(entry.FullPath);
        }
        return result;
    }

    /// <summary>
    /// 找出当前由可见分类盒子接管的桌面项目路径。原生混合模式下这些项目会从 Explorer 视图移到屏外，
    /// 其余桌面项目继续由原生桌面显示、排序和拖放。
    /// </summary>
    public static HashSet<string> FindManagedDesktopPaths(
        IReadOnlyList<DirectoryEntryItem> entries,
        IReadOnlySet<DesktopCategoryKind> managedCategories,
        bool smartAppCategorization = true,
        IReadOnlySet<string>? excludedPaths = null,
        IReadOnlyDictionary<string, DesktopCategoryKind>? categoryOverrides = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (excludedPaths is not null && excludedPaths.Contains(entry.FullPath))
                continue;
            var effective = categoryOverrides is not null && categoryOverrides.TryGetValue(entry.FullPath, out var overridden)
                ? overridden
                : Classify(entry, smartAppCategorization);
            if (managedCategories.Contains(effective))
                result.Add(entry.FullPath);
        }
        return result;
    }

    public static string GetCategoryTitle(DesktopCategoryKind category, bool isEnglish, bool smartAppCategorization = true) => category switch
    {
        DesktopCategoryKind.DevTools => isEnglish ? "Development" : "开发与编程",
        DesktopCategoryKind.HardwareEda => isEnglish ? "Hardware & EDA" : "硬件与嵌入式",
        DesktopCategoryKind.AiProductivity => isEnglish ? "AI & Productivity" : "AI 与效率",
        DesktopCategoryKind.Communication => isEnglish ? "Chat & Remote" : "社交与协作",
        DesktopCategoryKind.NetworkBrowser => isEnglish ? "Browser & Network" : "网络与浏览器",
        DesktopCategoryKind.MediaDesign => isEnglish ? "Media & Design" : "影音与设计",
        DesktopCategoryKind.SystemUtilities => isEnglish ? "System Tools" : "系统与工具",
        DesktopCategoryKind.Applications => smartAppCategorization
            ? (isEnglish ? "Other Apps" : "其他应用")
            : (isEnglish ? "Apps & Shortcuts" : "应用与快捷方式"),
        DesktopCategoryKind.Folders => isEnglish ? "Folders" : "文件夹",
        DesktopCategoryKind.Documents => isEnglish ? "Documents" : "文档资料",
        DesktopCategoryKind.Media => isEnglish ? "Images & Media" : "图片与媒体",
        _ => isEnglish ? "Other Files" : "其他文件"
    };

    public static DesktopOrganizePreview BuildPreview(
        IReadOnlyList<DirectoryEntryItem> entries,
        bool isEnglish,
        bool smartAppCategorization = true,
        IReadOnlySet<string>? excludedPaths = null,
        IReadOnlyDictionary<string, DesktopCategoryKind>? categoryOverrides = null)
    {
        var order = smartAppCategorization ? SmartCategoryOrder : SimpleCategoryOrder;
        var buckets = new List<DesktopCategoryBucket>();
        int totalIncluded = 0;
        foreach (var cat in order)
        {
            var matched = FilterByCategory(entries, cat, smartAppCategorization, excludedPaths, categoryOverrides);
            if (matched.Count > 0)
            {
                buckets.Add(new DesktopCategoryBucket(cat, GetCategoryTitle(cat, isEnglish, smartAppCategorization), matched));
                totalIncluded += matched.Count;
            }
        }

        return new DesktopOrganizePreview(buckets, totalIncluded);
    }

    /// <summary>
    /// 与 PinDock 悬浮栏（DockEdge）自动互斥：若用户选择的收纳文件夹停靠边正好被 PinDock 占用，
    /// 则自动避让到不冲突的最佳边缘（优先右侧，右侧被占则顶部居中）。
    /// </summary>
    public static DesktopFolderAnchor ResolveEffectiveFolderAnchor(DesktopFolderAnchor preferred, DockEdge dockEdge)
    {
        if (preferred == DesktopFolderAnchor.Free)
            return DesktopFolderAnchor.Free;

        bool conflicts = (preferred == DesktopFolderAnchor.Right && dockEdge == DockEdge.Right) ||
                         (preferred == DesktopFolderAnchor.Top && dockEdge == DockEdge.Top) ||
                         (preferred == DesktopFolderAnchor.Bottom && dockEdge == DockEdge.Bottom) ||
                         (preferred == DesktopFolderAnchor.Left && dockEdge == DockEdge.Left);
        if (!conflicts)
            return preferred;

        return dockEdge == DockEdge.Right
            ? DesktopFolderAnchor.Top
            : DesktopFolderAnchor.Right;
    }

    public static bool IsAnchorOccupiedByDock(DesktopFolderAnchor anchor, DockEdge dockEdge) =>
        (anchor == DesktopFolderAnchor.Right && dockEdge == DockEdge.Right) ||
        (anchor == DesktopFolderAnchor.Top && dockEdge == DockEdge.Top) ||
        (anchor == DesktopFolderAnchor.Bottom && dockEdge == DockEdge.Bottom) ||
        (anchor == DesktopFolderAnchor.Left && dockEdge == DockEdge.Left);

    /// <summary>
    /// 在显示器工作区基础上扣除 PinDock 悬浮栏所占用的安全禁区（常驻模式扣除栏厚+间距；自动隐藏模式扣除边缘触发热区），
    /// 确保桌面文件夹图标、盒子与展开浮窗均不与 PinDock 重叠或误触唤出。
    /// </summary>
    public static ScreenRect GetSafeDesktopWorkArea(
        ScreenRect workArea,
        AppSettings settings,
        double dpiScaleX = 1.0,
        double dpiScaleY = 1.0)
    {
        double sx = Math.Max(0.75, dpiScaleX);
        double sy = Math.Max(0.75, dpiScaleY);
        double dipMargin = settings.DisplayMode switch
        {
            DisplayMode.Persistent => (int)settings.IconSize + 46,
            DisplayMode.EdgeAutoHide => 24,
            _ => 0
        };
        if (dipMargin <= 0)
            return workArea;

        double left = workArea.X;
        double top = workArea.Y;
        double width = workArea.Width;
        double height = workArea.Height;

        switch (settings.DockEdge)
        {
            case DockEdge.Bottom:
                height = Math.Max(240, height - Math.Round(dipMargin * sy));
                break;
            case DockEdge.Top:
            {
                double cut = Math.Round(dipMargin * sy);
                top += cut;
                height = Math.Max(240, height - cut);
                break;
            }
            case DockEdge.Left:
            {
                double cut = Math.Round(dipMargin * sx);
                left += cut;
                width = Math.Max(320, width - cut);
                break;
            }
            case DockEdge.Right:
                width = Math.Max(320, width - Math.Round(dipMargin * sx));
                break;
        }

        return new ScreenRect(Math.Round(left), Math.Round(top), Math.Round(width), Math.Round(height));
    }

    /// <summary>
    /// 按收纳组件停靠边缘（右侧纵排 / 顶部居中横排 / 左侧独立列）计算第 index 个手机文件夹图标的物理像素坐标。
    /// 与原生系统图标彻底分区，中间大片壁纸保持留白。
    /// </summary>
    public static (double X, double Y) ComputeAnchoredFolderSlot(
        ScreenRect safeWorkArea,
        DesktopFolderAnchor effectiveAnchor,
        int index,
        int totalCount,
        bool reserveLeftSystemColumn = false,
        double dpiScaleX = 1.0,
        double dpiScaleY = 1.0)
    {
        double sx = Math.Max(0.75, dpiScaleX);
        double sy = Math.Max(0.75, dpiScaleY);
        double cellW = Math.Round(102 * sx);
        double cellH = Math.Round(114 * sy);
        double iconW = Math.Round(94 * sx);
        double iconH = Math.Round(108 * sy);
        double marginX = Math.Round(16 * sx);
        double marginY = Math.Round(16 * sy);

        int idx = Math.Max(0, index);
        int count = Math.Max(1, totalCount);
        double x, y;

        switch (effectiveAnchor)
        {
            case DesktopFolderAnchor.Top:
            {
                double usableW = Math.Max(cellW, safeWorkArea.Width - marginX * 2);
                int colsPerRow = Math.Max(1, (int)Math.Floor((usableW + (cellW - iconW)) / cellW));
                int row = idx / colsPerRow;
                int col = idx % colsPerRow;
                int itemsInRow = Math.Min(colsPerRow, count - row * colsPerRow);
                double rowPixelW = itemsInRow * cellW - (cellW - iconW);
                double startX = safeWorkArea.X + Math.Round((safeWorkArea.Width - rowPixelW) / 2.0);
                x = startX + col * cellW;
                y = safeWorkArea.Y + marginY + row * cellH;
                break;
            }

            case DesktopFolderAnchor.Bottom:
            {
                double usableW = Math.Max(cellW, safeWorkArea.Width - marginX * 2);
                int colsPerRow = Math.Max(1, (int)Math.Floor((usableW + (cellW - iconW)) / cellW));
                int row = idx / colsPerRow;
                int col = idx % colsPerRow;
                int itemsInRow = Math.Min(colsPerRow, count - row * colsPerRow);
                double rowPixelW = itemsInRow * cellW - (cellW - iconW);
                double startX = safeWorkArea.X + Math.Round((safeWorkArea.Width - rowPixelW) / 2.0);
                x = startX + col * cellW;
                y = safeWorkArea.Y + safeWorkArea.Height - marginY - iconH - row * cellH;
                break;
            }

            case DesktopFolderAnchor.Left:
            {
                double usableH = Math.Max(cellH, safeWorkArea.Height - marginY * 2);
                int rowsPerCol = Math.Max(1, (int)Math.Floor((usableH + (cellH - iconH)) / cellH));
                int col = idx / rowsPerCol;
                int row = idx % rowsPerCol;
                double leftStart = reserveLeftSystemColumn
                    ? safeWorkArea.X + Math.Round(116 * sx)
                    : safeWorkArea.X + marginX;
                x = leftStart + col * cellW;
                y = safeWorkArea.Y + marginY + row * cellH;
                break;
            }

            case DesktopFolderAnchor.Right:
            default:
            {
                double usableH = Math.Max(cellH, safeWorkArea.Height - marginY * 2);
                int rowsPerCol = Math.Max(1, (int)Math.Floor((usableH + (cellH - iconH)) / cellH));
                int col = idx / rowsPerCol;
                int row = idx % rowsPerCol;
                double rightStart = safeWorkArea.X + safeWorkArea.Width - marginX - iconW;
                x = rightStart - col * cellW;
                y = safeWorkArea.Y + marginY + row * cellH;
                break;
            }
        }

        x = Math.Clamp(x, safeWorkArea.X + 4, Math.Max(safeWorkArea.X + 4, safeWorkArea.X + safeWorkArea.Width - iconW - 4));
        y = Math.Clamp(y, safeWorkArea.Y + 4, Math.Max(safeWorkArea.Y + 4, safeWorkArea.Y + safeWorkArea.Height - iconH - 4));
        return (Math.Round(x), Math.Round(y));
    }

    /// <summary>
    /// 按 Windows 原生左上角网格规则计算系统图标 / 独立脱管图标的槽位（与收纳文件夹区互不混排）。
    /// </summary>
    public static (double X, double Y) ComputeDesktopIconSlot(
        ScreenRect workArea,
        int slotIndex,
        double dpiScaleX = 1.0,
        double dpiScaleY = 1.0,
        double itemDipWidth = 84,
        double itemDipHeight = 94)
    {
        double sx = Math.Max(0.75, dpiScaleX);
        double sy = Math.Max(0.75, dpiScaleY);
        double cellW = Math.Round(96 * sx);
        double cellH = Math.Round(106 * sy);
        double marginX = Math.Round(14 * sx);
        double marginY = Math.Round(14 * sy);

        double usableH = Math.Max(cellH, workArea.Height - marginY * 2);
        int rowsPerCol = Math.Max(1, (int)Math.Floor(usableH / cellH));

        int idx = Math.Max(0, slotIndex);
        int col = idx / rowsPerCol;
        int row = idx % rowsPerCol;

        double itemPixelW = Math.Round(itemDipWidth * sx);
        double itemPixelH = Math.Round(itemDipHeight * sy);

        double x = workArea.X + marginX + col * cellW;
        double y = workArea.Y + marginY + row * cellH;

        x = Math.Clamp(x, workArea.X + 4, Math.Max(workArea.X + 4, workArea.X + workArea.Width - itemPixelW - 4));
        y = Math.Clamp(y, workArea.Y + 4, Math.Max(workArea.Y + 4, workArea.Y + workArea.Height - itemPixelH - 4));
        return (Math.Round(x), Math.Round(y));
    }

    public static bool RectsOverlap(ScreenRect a, ScreenRect b) =>
        a.X < b.X + b.Width && a.X + a.Width > b.X &&
        a.Y < b.Y + b.Height && a.Y + a.Height > b.Y;

    /// <summary>
    /// 给定目标图标期望坐标与其它已占用桌面图标矩形，若发生重叠则在安全工作区内寻找距离目标位置最近的无重叠空位。
    /// 优先检查碰撞图标四周紧邻位置及标准网格槽位，确保任意两个桌面图标不会互相遮挡。
    /// </summary>
    public static (double X, double Y) ResolveNonOverlappingPosition(
        double desiredX,
        double desiredY,
        double itemWidth,
        double itemHeight,
        ScreenRect safeWorkArea,
        IReadOnlyList<ScreenRect> occupiedRects,
        double dpiScaleX = 1.0,
        double dpiScaleY = 1.0)
    {
        double w = Math.Max(1, Math.Round(itemWidth));
        double h = Math.Max(1, Math.Round(itemHeight));
        double minX = safeWorkArea.X + 4;
        double minY = safeWorkArea.Y + 4;
        double maxX = Math.Max(minX, safeWorkArea.X + safeWorkArea.Width - w - 4);
        double maxY = Math.Max(minY, safeWorkArea.Y + safeWorkArea.Height - h - 4);

        double cx = Math.Round(Math.Clamp(desiredX, minX, maxX));
        double cy = Math.Round(Math.Clamp(desiredY, minY, maxY));

        if (occupiedRects.Count == 0 || !OverlapsAny(new ScreenRect(cx, cy, w, h), occupiedRects))
            return (cx, cy);

        double sx = Math.Max(0.75, dpiScaleX);
        double sy = Math.Max(0.75, dpiScaleY);
        double gapX = Math.Round(10 * sx);
        double gapY = Math.Round(10 * sy);
        double stepX = Math.Max(w + gapX, Math.Round(102 * sx));
        double stepY = Math.Max(h + gapY, Math.Round(114 * sy));
        double marginX = Math.Round(14 * sx);
        double marginY = Math.Round(14 * sy);

        double bestX = cx;
        double bestY = cy;
        double bestDistSq = double.PositiveInfinity;
        bool found = false;

        void Consider(double candX, double candY)
        {
            double nx = Math.Round(Math.Clamp(candX, minX, maxX));
            double ny = Math.Round(Math.Clamp(candY, minY, maxY));
            if (OverlapsAny(new ScreenRect(nx, ny, w, h), occupiedRects))
                return;

            double dx = nx - cx;
            double dy = ny - cy;
            double distSq = dx * dx + dy * dy;
            if (!found || distSq < bestDistSq)
            {
                found = true;
                bestDistSq = distSq;
                bestX = nx;
                bestY = ny;
            }
        }

        // 1. 优先尝试紧邻重叠目标的四方向落点（手感最自然，松手即轻推到旁边）
        foreach (var occ in occupiedRects)
        {
            if (!RectsOverlap(new ScreenRect(cx, cy, w, h), occ))
                continue;
            Consider(occ.X - w - gapX, cy);
            Consider(occ.X + occ.Width + gapX, cy);
            Consider(cx, occ.Y + occ.Height + gapY);
            Consider(cx, occ.Y - h - gapY);
            Consider(occ.X - w - gapX, occ.Y);
            Consider(occ.X + occ.Width + gapX, occ.Y);
            Consider(occ.X, occ.Y + occ.Height + gapY);
            Consider(occ.X, occ.Y - h - gapY);
        }

        // 2. 全工作区标准网格槽位扫查，确保无论图标多密集都能找到全局最近空位
        double startX = safeWorkArea.X + marginX;
        double startY = safeWorkArea.Y + marginY;
        int cols = Math.Max(1, (int)Math.Floor((maxX - startX) / stepX) + 1);
        int rows = Math.Max(1, (int)Math.Floor((maxY - startY) / stepY) + 1);
        for (int col = 0; col < cols; col++)
        {
            double gx = startX + col * stepX;
            for (int row = 0; row < rows; row++)
            {
                Consider(gx, startY + row * stepY);
            }
        }

        return found ? (bestX, bestY) : (cx, cy);
    }

    private static bool OverlapsAny(ScreenRect candidate, IReadOnlyList<ScreenRect> occupiedRects)
    {
        for (int i = 0; i < occupiedRects.Count; i++)
        {
            if (RectsOverlap(candidate, occupiedRects[i]))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 将一组多选的桌面图标按指定排列模式（靠右 / 靠上居中 / 靠左 / 横向一行 / 纵向一列）批量计算无重叠目标位置。
    /// 自动避开 PinDock 安全禁区与未选中的其他桌面图标。
    /// </summary>
    public static List<(double X, double Y)> ComputeSelectionArrangement(
        IReadOnlyList<ScreenRect> selectedBounds,
        DesktopSelectionAlignMode mode,
        ScreenRect safeWorkArea,
        IReadOnlyList<ScreenRect> unselectedOccupiedRects,
        bool reserveLeftSystemColumn = false,
        double dpiScaleX = 1.0,
        double dpiScaleY = 1.0)
    {
        var results = new List<(double X, double Y)>(selectedBounds.Count);
        if (selectedBounds.Count == 0)
            return results;

        double sx = Math.Max(0.75, dpiScaleX);
        double sy = Math.Max(0.75, dpiScaleY);
        double stepX = Math.Round(102 * sx);
        double stepY = Math.Round(114 * sy);
        double cellW = Math.Round(94 * sx);

        var occupied = new List<ScreenRect>(unselectedOccupiedRects.Count + selectedBounds.Count);
        occupied.AddRange(unselectedOccupiedRects);

        if (mode is DesktopSelectionAlignMode.DockRight or DesktopSelectionAlignMode.DockTop or DesktopSelectionAlignMode.DockBottom or DesktopSelectionAlignMode.DockLeft)
        {
            var anchor = mode switch
            {
                DesktopSelectionAlignMode.DockTop => DesktopFolderAnchor.Top,
                DesktopSelectionAlignMode.DockBottom => DesktopFolderAnchor.Bottom,
                DesktopSelectionAlignMode.DockLeft => DesktopFolderAnchor.Left,
                _ => DesktopFolderAnchor.Right
            };

            for (int i = 0; i < selectedBounds.Count; i++)
            {
                var b = selectedBounds[i];
                double w = b.Width > 0 ? b.Width : cellW;
                double h = b.Height > 0 ? b.Height : Math.Round(108 * sy);
                var (slotX, slotY) = ComputeAnchoredFolderSlot(
                    safeWorkArea, anchor, i, selectedBounds.Count, reserveLeftSystemColumn, sx, sy);
                double desiredX = slotX + Math.Round((cellW - w) / 2.0);
                var (rx, ry) = ResolveNonOverlappingPosition(desiredX, slotY, w, h, safeWorkArea, occupied, sx, sy);
                results.Add((rx, ry));
                occupied.Add(new ScreenRect(rx, ry, w, h));
            }

            return results;
        }

        if (mode == DesktopSelectionAlignMode.HorizontalRow)
        {
            double startX = selectedBounds.Min(b => b.X);
            double rowY = Math.Round(selectedBounds.Average(b => b.Y));
            double curX = startX;
            double curY = rowY;
            double maxRight = safeWorkArea.X + safeWorkArea.Width - 4;

            for (int i = 0; i < selectedBounds.Count; i++)
            {
                var b = selectedBounds[i];
                double w = b.Width > 0 ? b.Width : cellW;
                double h = b.Height > 0 ? b.Height : Math.Round(108 * sy);
                if (i > 0 && curX + w > maxRight)
                {
                    curX = safeWorkArea.X + Math.Round(16 * sx);
                    curY += stepY;
                }
                var (rx, ry) = ResolveNonOverlappingPosition(curX, curY, w, h, safeWorkArea, occupied, sx, sy);
                results.Add((rx, ry));
                occupied.Add(new ScreenRect(rx, ry, w, h));
                curX = rx + Math.Max(w + Math.Round(10 * sx), stepX);
                curY = ry;
            }

            return results;
        }

        // VerticalColumn
        {
            double colX = Math.Round(selectedBounds.Average(b => b.X));
            double startY = selectedBounds.Min(b => b.Y);
            double curX = colX;
            double curY = startY;
            double maxBottom = safeWorkArea.Y + safeWorkArea.Height - 4;

            for (int i = 0; i < selectedBounds.Count; i++)
            {
                var b = selectedBounds[i];
                double w = b.Width > 0 ? b.Width : cellW;
                double h = b.Height > 0 ? b.Height : Math.Round(108 * sy);
                if (i > 0 && curY + h > maxBottom)
                {
                    curX += stepX;
                    curY = safeWorkArea.Y + Math.Round(16 * sy);
                }
                var (rx, ry) = ResolveNonOverlappingPosition(curX, curY, w, h, safeWorkArea, occupied, sx, sy);
                results.Add((rx, ry));
                occupied.Add(new ScreenRect(rx, ry, w, h));
                curX = rx;
                curY = ry + Math.Max(h + Math.Round(10 * sy), stepY);
            }

            return results;
        }
    }

    public static List<DesktopBoxConfig> CreateCategoryBoxes(
        DesktopOrganizePreview preview,
        ScreenRect workArea,
        string? monitorDeviceName,
        bool reserveLeftSystemIconColumn = false,
        DesktopBoxDisplayStyle displayStyle = DesktopBoxDisplayStyle.ExpandedBox,
        DesktopFolderAnchor effectiveAnchor = DesktopFolderAnchor.Right,
        double dpiScaleX = 1.0,
        double dpiScaleY = 1.0)
    {
        var result = new List<DesktopBoxConfig>(preview.Buckets.Count);
        if (preview.Buckets.Count == 0)
            return result;

        double leftMargin = reserveLeftSystemIconColumn ? 114 : 24;
        const double rightMargin = 24;
        const double topMargin = 20;
        const double bottomMargin = 20;
        const double gap = 14;

        double usableWidth = Math.Max(DesktopBoxConfig.MinWidth, workArea.Width - leftMargin - rightMargin);
        double usableHeight = Math.Max(DesktopBoxConfig.MinHeight, workArea.Height - topMargin - bottomMargin);

        int count = preview.Buckets.Count;
        int maxColsByWidth = Math.Max(1, (int)Math.Floor((usableWidth + gap) / (280 + gap)));
        int columns = count <= 3
            ? Math.Min(count, maxColsByWidth)
            : Math.Clamp(maxColsByWidth, 1, Math.Min(4, count));
        int rows = (int)Math.Ceiling(count / (double)columns);

        double boxWidth = Math.Max(DesktopBoxConfig.MinWidth, (usableWidth - gap * (columns - 1)) / columns);
        double boxHeight = Math.Max(DesktopBoxConfig.MinHeight, (usableHeight - gap * (rows - 1)) / rows);

        var anchorForLayout = effectiveAnchor == DesktopFolderAnchor.Free ? DesktopFolderAnchor.Right : effectiveAnchor;

        for (int i = 0; i < count; i++)
        {
            var bucket = preview.Buckets[i];
            int col = i % columns;
            int row = i / columns;

            double x = workArea.X + leftMargin + col * (boxWidth + gap);
            double y = workArea.Y + topMargin + row * (boxHeight + gap);

            var (iconX, iconY) = ComputeAnchoredFolderSlot(
                workArea,
                anchorForLayout,
                i,
                count,
                reserveLeftSystemIconColumn,
                dpiScaleX,
                dpiScaleY);

            result.Add(new DesktopBoxConfig
            {
                Id = Guid.NewGuid(),
                Title = bucket.Title,
                Kind = DesktopBoxKind.DesktopCategory,
                Category = bucket.Category,
                ViewMode = DesktopBoxViewMode.Grid,
                DisplayStyle = displayStyle,
                SortMode = DirectorySortMode.NameAsc,
                X = Math.Round(x),
                Y = Math.Round(y),
                Width = Math.Round(boxWidth),
                Height = Math.Round(boxHeight),
                IconX = iconX,
                IconY = iconY,
                MonitorDeviceName = monitorDeviceName,
                Opacity = DesktopBoxConfig.DefaultOpacity,
                Visible = true
            });
        }

        return result;
    }

    private static ScreenRect ResolveDesktopWorkArea(ScreenRect bounds, IReadOnlyList<MonitorInfo> monitors, string? preferredDeviceName)
    {
        // 多屏重新枚举后 DISPLAY 编号可能指向另一块屏幕，优先保留仍在桌面内的绝对坐标。
        var target = monitors.FirstOrDefault(m => m.Bounds.Contains(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2))
                     ?? monitors.FirstOrDefault(m => string.Equals(m.DeviceName, preferredDeviceName, StringComparison.OrdinalIgnoreCase))
                     ?? monitors.FirstOrDefault(m => m.IsPrimary)
                     ?? monitors[0];
        return target.WorkingArea;
    }

    public static (double X, double Y) ResolveFolderIconPosition(ScreenRect bounds, IReadOnlyList<MonitorInfo> monitors, string? preferredDeviceName)
    {
        var work = ResolveDesktopWorkArea(bounds, monitors, preferredDeviceName);
        double x = Math.Clamp(bounds.X, work.X + 4, Math.Max(work.X + 4, work.X + work.Width - bounds.Width - 4));
        double y = Math.Clamp(bounds.Y, work.Y + 4, Math.Max(work.Y + 4, work.Y + work.Height - bounds.Height - 4));
        return (Math.Round(x), Math.Round(y));
    }

    public static ScreenRect ClampBoxBounds(double x, double y, double width, double height, IReadOnlyList<MonitorInfo> monitors, string? preferredDeviceName)
    {
        var work = ResolveDesktopWorkArea(new ScreenRect(x, y, width, height), monitors, preferredDeviceName);
        double clampedW = Math.Clamp(width, DesktopBoxConfig.MinWidth, Math.Max(DesktopBoxConfig.MinWidth, work.Width - 16));
        double clampedH = Math.Clamp(height, DesktopBoxConfig.MinHeight, Math.Max(DesktopBoxConfig.MinHeight, work.Height - 16));
        double clampedX = Math.Clamp(x, work.X + 8, Math.Max(work.X + 8, work.X + work.Width - clampedW - 8));
        double clampedY = Math.Clamp(y, work.Y + 8, Math.Max(work.Y + 8, work.Y + work.Height - clampedH - 8));
        return new ScreenRect(Math.Round(clampedX), Math.Round(clampedY), Math.Round(clampedW), Math.Round(clampedH));
    }
}
