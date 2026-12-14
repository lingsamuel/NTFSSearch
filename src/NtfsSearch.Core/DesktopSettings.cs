using System.Text.Json;

namespace NtfsSearch.Core;

internal sealed record ExplorerCommandSetting(string Label, bool Enabled);

// 旧设置没有 HTTP 开关，正式桌面与隔离演示可各自决定启动默认值。
internal sealed record DesktopSettings(bool SkipExitIndexSave = false, bool? SearchServiceEnabled = null,
    int SearchServicePort = LocalSearchEndpoint.DefaultPort, bool SearchDirectorySizes = true,
    bool PrecomputeSort = true, bool IndexCreationTime = false, bool IndexModifiedTime = true, bool IndexFileSize = true,
    bool ShowSpaceVolumeCapacity = true, bool SpaceVolumeShowFree = false, bool SpaceVolumeCapacityBar = true,
    string Language = DesktopSettings.AutomaticLanguage)
{
    public GrowthSettings Growth { get; init; } = new();
    public bool ShowDefaultApp { get; init; } = true;
    public bool ShowExplorerCommands { get; init; } = true;
    public bool ShowMenuIcons { get; init; } = true;
    public Dictionary<string, ExplorerCommandSetting>? ExplorerCommands { get; init; }
    internal const string FileName = "settings.json";
    internal const string AutomaticLanguage = "auto";

    internal IndexMetadata Metadata =>
        (IndexCreationTime ? IndexMetadata.CreationTime : IndexMetadata.None)
        | (IndexModifiedTime ? IndexMetadata.ModifiedTime : IndexMetadata.None)
        | (IndexFileSize ? IndexMetadata.FileSize : IndexMetadata.None);

    // 枚举发现和用户勾选都只提交变化的命令。合并时保留已发布给界面的旧设置快照。
    internal DesktopSettings WithExplorerCommands(Dictionary<string, ExplorerCommandSetting>? changes)
    {
        if (changes is not { Count: > 0 }) return this;
        Dictionary<string, ExplorerCommandSetting> commands = ExplorerCommands is null ? new() : new(ExplorerCommands);
        foreach (var (id, command) in changes) commands[id] = command;
        return this with { ExplorerCommands = commands };
    }

    internal static DesktopSettings Load(string directory)
    {
        string path = Path.Combine(directory, FileName);
        if (!AtomicFile.ExistsWithReplaceGrace(path)) return new();
        var saved = JsonSerializer.Deserialize<DesktopSettings>(AtomicJson.ReadText(path))
            ?? throw new JsonException("应用设置为空。");
        return saved with { Growth = saved.Growth?.Normalize() ?? new() };
    }

    internal void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        AtomicJson.Write(Path.Combine(directory, FileName), this);
    }
}
