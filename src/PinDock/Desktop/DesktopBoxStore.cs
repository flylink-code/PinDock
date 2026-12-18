using System.IO;
using System.Text.Json;

namespace PinDock.Desktop;

public sealed class DesktopBoxStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string directory;
    private readonly string filePath;
    private readonly string backupPath;

    public DesktopBoxStore(string directory)
    {
        this.directory = directory;
        filePath = Path.Combine(directory, "desktop-boxes.json");
        backupPath = Path.Combine(directory, "desktop-boxes.json.bak");
    }

    public DesktopWorkspaceData Load()
    {
        if (!File.Exists(filePath))
            return new DesktopWorkspaceData();

        try
        {
            return DeserializeAndNormalize(File.ReadAllText(filePath));
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            if (File.Exists(backupPath))
            {
                try
                {
                    return DeserializeAndNormalize(File.ReadAllText(backupPath));
                }
                catch (Exception bakEx) when (bakEx is IOException or JsonException or InvalidDataException)
                {
                    throw new InvalidDataException($"桌面盒子配置与备份均损坏：{filePath}", bakEx);
                }
            }
            throw;
        }
    }

    public void Save(DesktopWorkspaceData data)
    {
        Directory.CreateDirectory(directory);
        Normalize(data);

        string json = JsonSerializer.Serialize(data, JsonOptions);
        string tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, json);

        if (File.Exists(filePath))
        {
            File.Replace(tempPath, filePath, backupPath, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tempPath, filePath);
        }
    }

    private static DesktopWorkspaceData DeserializeAndNormalize(string json)
    {
        var data = JsonSerializer.Deserialize<DesktopWorkspaceData>(json, JsonOptions)
                   ?? throw new InvalidDataException("桌面盒子配置为空");
        Normalize(data);
        return data;
    }

    public static void Normalize(DesktopWorkspaceData data)
    {
        data.Version = DesktopWorkspaceData.CurrentVersion;
        if (!Enum.IsDefined(data.FolderAnchor))
            data.FolderAnchor = DesktopFolderAnchor.Right;
        data.Boxes ??= [];
        data.KeptSystemIcons ??= [SystemDesktopIconKind.ThisPc, SystemDesktopIconKind.RecycleBin];
        data.KeptSystemIcons = data.KeptSystemIcons
            .Where(Enum.IsDefined)
            .Distinct()
            .ToList();
        data.SystemIconPositions ??= [];
        foreach (var key in data.SystemIconPositions.Keys.ToList())
        {
            var pos = data.SystemIconPositions[key];
            if (!Enum.IsDefined(key) || pos is null || !double.IsFinite(pos.X) || !double.IsFinite(pos.Y))
                data.SystemIconPositions.Remove(key);
        }

        data.DetachedDesktopItems ??= [];
        var detachedIndexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var cleanedDetached = new List<DetachedDesktopItem>(data.DetachedDesktopItems.Count);
        foreach (var det in data.DetachedDesktopItems)
        {
            if (det is null || string.IsNullOrWhiteSpace(det.Path)) continue;
            det.Path = det.Path.Trim();
            det.Name = string.IsNullOrWhiteSpace(det.Name)
                ? BookmarkEditor.SuggestDisplayName(det.Path)
                : det.Name.Trim();
            det.X = double.IsFinite(det.X) ? det.X : 120;
            det.Y = double.IsFinite(det.Y) ? det.Y : 120;

            if (detachedIndexByPath.TryGetValue(det.Path, out int existingIndex))
            {
                // 同一路径同时存在自动补出与用户手动拖出的记录时，保留用户明确拖出的语义。
                if (cleanedDetached[existingIndex].AutoUnmanaged && !det.AutoUnmanaged)
                    cleanedDetached[existingIndex] = det;
                continue;
            }

            detachedIndexByPath[det.Path] = cleanedDetached.Count;
            cleanedDetached.Add(det);
        }
        data.DetachedDesktopItems = cleanedDetached;

        var cleanedOverrides = new Dictionary<string, DesktopCategoryKind>(StringComparer.OrdinalIgnoreCase);
        if (data.CategoryOverrides is not null)
        {
            foreach (var kv in data.CategoryOverrides)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || !Enum.IsDefined(kv.Value))
                    continue;
                cleanedOverrides[kv.Key.Trim()] = kv.Value;
            }
        }
        data.CategoryOverrides = cleanedOverrides;

        var cleanedParked = new Dictionary<string, DesktopIconPosition>(StringComparer.OrdinalIgnoreCase);
        if (data.ParkedNativeIcons is not null)
        {
            foreach (var kv in data.ParkedNativeIcons)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null ||
                    !double.IsFinite(kv.Value.X) || !double.IsFinite(kv.Value.Y))
                    continue;
                cleanedParked[kv.Key.Trim()] = kv.Value;
            }
        }
        data.ParkedNativeIcons = cleanedParked;
        if (!data.HasSavedDesktopFolderFlags)
            data.SavedDesktopFolderFlags = 0;

        var seen = new HashSet<Guid>();
        var cleaned = new List<DesktopBoxConfig>(data.Boxes.Count);
        foreach (var box in data.Boxes)
        {
            if (box is null) continue;
            if (box.Id == Guid.Empty || !seen.Add(box.Id))
                box.Id = Guid.NewGuid();

            box.Title = (box.Title ?? "").Trim();
            box.FolderPath = (box.FolderPath ?? "").Trim();
            box.LinkedGroupName = (box.LinkedGroupName ?? "").Trim();
            box.Items ??= [];
            box.Items.RemoveAll(i => i is null || string.IsNullOrWhiteSpace(i.Path));
            foreach (var item in box.Items)
            {
                item.Path = item.Path.Trim();
                item.Name = string.IsNullOrWhiteSpace(item.Name)
                    ? BookmarkEditor.SuggestDisplayName(item.Path)
                    : item.Name.Trim();
            }

            if (!Enum.IsDefined(box.Kind)) box.Kind = DesktopBoxKind.FolderPortal;
            if (!Enum.IsDefined(box.Category)) box.Category = DesktopCategoryKind.Others;
            if (!Enum.IsDefined(box.ViewMode)) box.ViewMode = DesktopBoxViewMode.Grid;
            if (!Enum.IsDefined(box.DisplayStyle)) box.DisplayStyle = DesktopBoxDisplayStyle.ExpandedBox;
            if (!Enum.IsDefined(box.SortMode)) box.SortMode = DirectorySortMode.NameAsc;

            box.Width = Math.Max(DesktopBoxConfig.MinWidth, double.IsFinite(box.Width) ? box.Width : DesktopBoxConfig.DefaultWidth);
            box.Height = Math.Max(DesktopBoxConfig.MinHeight, double.IsFinite(box.Height) ? box.Height : DesktopBoxConfig.DefaultHeight);
            box.X = double.IsFinite(box.X) ? box.X : 60;
            box.Y = double.IsFinite(box.Y) ? box.Y : 60;
            box.IconX = double.IsFinite(box.IconX) ? box.IconX : 116;
            box.IconY = double.IsFinite(box.IconY) ? box.IconY : 14;
            box.Opacity = double.IsFinite(box.Opacity)
                ? Math.Clamp(box.Opacity, DesktopBoxConfig.MinOpacity, DesktopBoxConfig.MaxOpacity)
                : DesktopBoxConfig.DefaultOpacity;

            cleaned.Add(box);
        }

        data.Boxes = cleaned;
    }
}
