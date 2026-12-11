using System.IO;
using System.Text.Json;

namespace PinDock;

public enum GroupIconKind { DefaultGrid, MemberPreview, Preset, TextBadge, CustomFile }
public enum BookmarkIconKind { Default, Preset, TextBadge, CustomFile }
public enum DirectorySortMode { NameAsc, NameDesc, ModifiedDesc, ModifiedAsc, CreatedDesc }
public enum AppRecentItemKind { Folder, Workspace, File, Remote }

public sealed class AppRecentEntryRecord
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
    public AppRecentItemKind Kind { get; set; } = AppRecentItemKind.Folder;
    public long LastOpenedTicks { get; set; }
    public bool PinnedByUser { get; set; }
}

public sealed class GroupIconConfig
{
    public GroupIconKind Kind { get; set; } = GroupIconKind.DefaultGrid;
    public string Value { get; set; } = "";
}

public sealed class Bookmark
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string Group { get; set; } = "";
    public bool Pinned { get; set; }
    public BookmarkIconKind IconKind { get; set; } = BookmarkIconKind.Default;
    public string IconValue { get; set; } = "";
    public long LastLaunchedTicks { get; set; }
    public int LaunchCount { get; set; }
}

public sealed class LibraryData
{
    public int Version { get; set; } = 2;
    public List<Bookmark> Items { get; set; } = [];
    public List<string> Groups { get; set; } = [];
    public Dictionary<string, GroupIconConfig> GroupIcons { get; set; } = new(StringComparer.Ordinal);
    public List<string> DockOrder { get; set; } = [];
    public List<string> HiddenFolderPaths { get; set; } = [];
    public Dictionary<string, DirectorySortMode> FolderSortModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<AppRecentEntryRecord>> AppRecentItems { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public AppSettings Settings { get; set; } = new();

    public IReadOnlyList<AppRecentEntryRecord> GetAppRecentRecords(string appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey) || AppRecentItems is null)
            return [];
        string normKey = NormalizePathKey(appKey);
        if (AppRecentItems.TryGetValue(normKey, out var direct) && direct is not null)
            return direct;
        foreach (var kv in AppRecentItems)
        {
            if (string.Equals(NormalizePathKey(kv.Key), normKey, StringComparison.OrdinalIgnoreCase) && kv.Value is not null)
                return kv.Value;
        }
        return [];
    }

    public void UpsertAppRecentRecord(
        string appKey,
        string targetPath,
        string name = "",
        AppRecentItemKind? kind = null,
        string arguments = "",
        bool? pinnedByUser = null,
        bool touchTimestamp = true)
    {
        if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(targetPath))
            return;
        AppRecentItems ??= new(StringComparer.OrdinalIgnoreCase);
        string normApp = NormalizePathKey(appKey);
        string normTarget = NormalizePathKey(targetPath);

        List<AppRecentEntryRecord>? list = null;
        string? matchedKey = AppRecentItems.Keys.FirstOrDefault(k => string.Equals(NormalizePathKey(k), normApp, StringComparison.OrdinalIgnoreCase));
        if (matchedKey is not null)
            list = AppRecentItems[matchedKey];
        if (list is null)
        {
            list = [];
            AppRecentItems[normApp] = list;
        }

        var existing = list.FirstOrDefault(r => string.Equals(NormalizePathKey(r.Path), normTarget, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            var resolvedKind = kind ?? (normTarget.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase) ||
                                        normTarget.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                                        normTarget.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                ? AppRecentItemKind.Workspace
                : Directory.Exists(normTarget)
                    ? AppRecentItemKind.Folder
                    : AppRecentItemKind.File);
            string resolvedName = !string.IsNullOrWhiteSpace(name)
                ? name
                : Path.GetFileName(normTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(resolvedName))
                resolvedName = normTarget;

            existing = new AppRecentEntryRecord
            {
                Path = normTarget,
                Name = resolvedName,
                Arguments = arguments ?? "",
                Kind = resolvedKind,
                LastOpenedTicks = DateTime.UtcNow.Ticks,
                PinnedByUser = pinnedByUser ?? false
            };
            list.Insert(0, existing);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(name))
                existing.Name = name;
            if (kind.HasValue)
                existing.Kind = kind.Value;
            if (!string.IsNullOrWhiteSpace(arguments))
                existing.Arguments = arguments;
            if (pinnedByUser.HasValue)
                existing.PinnedByUser = pinnedByUser.Value;
            if (touchTimestamp)
                existing.LastOpenedTicks = DateTime.UtcNow.Ticks;
        }
    }

    public void RemoveAppRecentRecord(string appKey, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(targetPath) || AppRecentItems is null)
            return;
        string normApp = NormalizePathKey(appKey);
        string normTarget = NormalizePathKey(targetPath);
        foreach (var kv in AppRecentItems.Where(kv => string.Equals(NormalizePathKey(kv.Key), normApp, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            kv.Value?.RemoveAll(r => string.Equals(NormalizePathKey(r.Path), normTarget, StringComparison.OrdinalIgnoreCase));
        }
    }

    public DirectorySortMode GetFolderSortMode(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || FolderSortModes is null)
            return DirectorySortMode.NameAsc;
        string key = NormalizePathKey(directoryPath);
        if (FolderSortModes.TryGetValue(key, out var mode) && Enum.IsDefined(mode))
            return mode;
        foreach (var kv in FolderSortModes)
        {
            if (string.Equals(NormalizePathKey(kv.Key), key, StringComparison.OrdinalIgnoreCase) && Enum.IsDefined(kv.Value))
                return kv.Value;
        }
        return DirectorySortMode.NameAsc;
    }

    public void SetFolderSortMode(string directoryPath, DirectorySortMode mode)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return;
        FolderSortModes ??= new(StringComparer.OrdinalIgnoreCase);
        string key = NormalizePathKey(directoryPath);
        foreach (string existing in FolderSortModes.Keys.Where(k => string.Equals(NormalizePathKey(k), key, StringComparison.OrdinalIgnoreCase)).ToList())
            FolderSortModes.Remove(existing);
        FolderSortModes[key] = mode;
    }

    public bool IsFolderHidden(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || HiddenFolderPaths is null) return false;
        string normalized = NormalizePathKey(fullPath);
        return HiddenFolderPaths.Any(p => string.Equals(NormalizePathKey(p), normalized, StringComparison.OrdinalIgnoreCase));
    }

    public void SetFolderHidden(string fullPath, bool hidden)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        HiddenFolderPaths ??= [];
        string normalized = NormalizePathKey(fullPath);
        HiddenFolderPaths.RemoveAll(p => string.Equals(NormalizePathKey(p), normalized, StringComparison.OrdinalIgnoreCase));
        if (hidden)
            HiddenFolderPaths.Add(normalized);
    }

    private static string NormalizePathKey(string path) =>
        path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public void NormalizeDockOrder()
    {
        DockOrder ??= [];
        GroupIcons ??= new(StringComparer.Ordinal);
        HiddenFolderPaths ??= [];
        FolderSortModes ??= new(StringComparer.OrdinalIgnoreCase);
        AppRecentItems ??= new(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Items)
            item.IconValue ??= "";

        var pinnedIds = Items.Where(i => i.Pinned).Select(i => "bm:" + i.Id.ToString("D")).ToList();
        var pinnedSet = new HashSet<string>(pinnedIds, StringComparer.OrdinalIgnoreCase);

        var activeGroups = Groups
            .Where(g => Items.Any(i => string.Equals(i.Group, g, StringComparison.Ordinal)))
            .Select(g => "grp:" + g)
            .ToList();
        var groupSet = new HashSet<string>(activeGroups, StringComparer.Ordinal);

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (string raw in DockOrder)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (raw.StartsWith("bm:", StringComparison.OrdinalIgnoreCase))
            {
                string key = "bm:" + raw[3..].ToLowerInvariant();
                if (pinnedSet.Contains(key) && seen.Add(key))
                    normalized.Add(key);
            }
            else if (raw.StartsWith("grp:", StringComparison.Ordinal))
            {
                if (groupSet.Contains(raw) && seen.Add(raw))
                    normalized.Add(raw);
            }
            else if (raw.StartsWith("sep:", StringComparison.OrdinalIgnoreCase))
            {
                if (seen.Add(raw))
                    normalized.Add(raw);
            }
        }

        // 若此前还没有分组但现在有了分组，且在固定项与分组之间没有自定义分隔符，则在首次追加分组前可保持连贯顺序
        foreach (string pid in pinnedIds)
        {
            if (seen.Add(pid))
                normalized.Add(pid);
        }
        foreach (string gid in activeGroups)
        {
            if (seen.Add(gid))
                normalized.Add(gid);
        }

        DockOrder = normalized;
    }

    public void AutoSeparateByKind()
    {
        NormalizeDockOrder();
        var pinned = Items.Where(i => i.Pinned).ToList();
        var apps = pinned.Where(i => BookmarkKindHelper.FromPath(i.Path) == BookmarkKind.Application).ToList();
        var folders = pinned.Where(i => BookmarkKindHelper.FromPath(i.Path) == BookmarkKind.Folder).ToList();
        var files = pinned.Where(i => BookmarkKindHelper.FromPath(i.Path) == BookmarkKind.File).ToList();
        var activeGroups = Groups.Where(g => Items.Any(i => string.Equals(i.Group, g, StringComparison.Ordinal))).ToList();

        var order = new List<string>();
        void AppendSection(IEnumerable<string> tokens)
        {
            var list = tokens.ToList();
            if (list.Count == 0) return;
            if (order.Count > 0) order.Add("sep:" + Guid.NewGuid().ToString("N")[..8]);
            order.AddRange(list);
        }

        AppendSection(apps.Select(i => "bm:" + i.Id.ToString("D")));
        AppendSection(folders.Select(i => "bm:" + i.Id.ToString("D")));
        AppendSection(files.Select(i => "bm:" + i.Id.ToString("D")));
        AppendSection(activeGroups.Select(g => "grp:" + g));

        DockOrder = order;
    }
}

public sealed class UnsupportedLibraryVersionException : Exception
{
    public UnsupportedLibraryVersionException(int version) : base($"Unsupported library version: {version}") { }
}

public sealed class LibraryStore(string directory)
{
    private readonly string path = Path.Combine(directory, "library.json");
    private bool recoveredFromBackup;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public LibraryData Load()
    {
        if (!File.Exists(path)) return new();
        try { return Read(path); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            if (!File.Exists(path + ".bak")) throw;
            var backup = Read(path + ".bak");
            recoveredFromBackup = true;
            return backup;
        }
    }

    private static LibraryData Read(string file)
    {
        var data = JsonSerializer.Deserialize<LibraryData>(File.ReadAllText(file), Options) ?? throw new InvalidDataException("Empty library");
        if (data.Version is not (1 or 2)) throw new UnsupportedLibraryVersionException(data.Version);
        if (data.Items is null || data.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Path) || item.Name is null || item.Arguments is null || item.WorkingDirectory is null || item.Group is null))
            throw new InvalidDataException("Invalid library items");
        data.Groups ??= [];
        data.GroupIcons ??= new(StringComparer.Ordinal);
        data.DockOrder ??= [];
        data.HiddenFolderPaths ??= [];
        data.Settings ??= new();
        ValidateSettings(data.Settings);
        if (data.Version == 1)
        {
            data.Version = 2;
            foreach (var item in data.Items)
                item.Group ??= "";
        }
        data.NormalizeDockOrder();
        return data;
    }

    private static void ValidateSettings(AppSettings settings)
    {
        if (settings.Opacity < AppSettings.MinOpacity || settings.Opacity > AppSettings.MaxOpacity)
            throw new InvalidDataException($"Opacity out of range: {settings.Opacity}");
        if (settings.ThemeContrast < AppSettings.MinThemeContrast || settings.ThemeContrast > AppSettings.MaxThemeContrast)
            throw new InvalidDataException($"ThemeContrast out of range: {settings.ThemeContrast}");
        if (settings.AutoHideRevealDelayMs < AppSettings.MinAutoHideRevealDelayMs || settings.AutoHideRevealDelayMs > AppSettings.MaxAutoHideRevealDelayMs)
            throw new InvalidDataException($"AutoHideRevealDelayMs out of range: {settings.AutoHideRevealDelayMs}");
        if (!Enum.IsDefined(settings.DisplayMode) || !Enum.IsDefined(settings.DockEdge) || !Enum.IsDefined(settings.ThemeMode) ||
            !Enum.IsDefined(settings.Palette) || !Enum.IsDefined(settings.MonitorPolicy) || !Enum.IsDefined(settings.IconSize) ||
            !Enum.IsDefined(settings.ClosePanelBehavior) || !Enum.IsDefined(settings.MaximizedAutoHideMode))
            throw new InvalidDataException("Invalid settings enum value");
        if (settings.HotkeyModifiers is null || settings.HotkeyKey is null)
            throw new InvalidDataException("Hotkey settings missing");
        settings.CustomThemes ??= [];
        settings.CustomThemes.RemoveAll(t => t is null || string.IsNullOrWhiteSpace(t.Id) || string.IsNullOrWhiteSpace(t.Name));
        if (!string.IsNullOrWhiteSpace(settings.ActiveCustomThemeId) &&
            !settings.CustomThemes.Any(t => string.Equals(t.Id, settings.ActiveCustomThemeId, StringComparison.OrdinalIgnoreCase)))
        {
            settings.ActiveCustomThemeId = null;
        }
        settings.GithubMirrorUrl ??= AppSettings.DefaultGithubMirror;
        settings.Language = string.IsNullOrWhiteSpace(settings.Language) ? "zh-CN" : settings.Language;
    }

    public void Save(LibraryData data)
    {
        data.Version = 2;
        Directory.CreateDirectory(directory);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(data, Options));
        if (File.Exists(path) && recoveredFromBackup) File.Move(temp, path, true);
        else if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
        else File.Move(temp, path);
        recoveredFromBackup = false;
    }

    public static bool IsDuplicate(IEnumerable<Bookmark> items, Bookmark item) => items.Any(x =>
        string.Equals(x.Path.Trim(), item.Path.Trim(), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.Arguments, item.Arguments, StringComparison.Ordinal) &&
        string.Equals(x.WorkingDirectory.Trim(), item.WorkingDirectory.Trim(), StringComparison.OrdinalIgnoreCase));
}
