// 用途：plugins-state.json 记账（各插件加载版本/时间戳/启用态；纯记账，删了 = 重扫目录重建）。
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XingYu.PluginSystem;

/// <summary>单个插件的记账项。</summary>
public sealed class PluginStateEntry
{
    public string Version { get; set; } = "";

    /// <summary>展示名（additive，便于管理面/排障）。</summary>
    public string Name { get; set; } = "";

    public int Tier { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>装载来源目录（展示/排查用）。</summary>
    public string RootDirectory { get; set; } = "";

    /// <summary>已装载包的形态（Directory/SingleFile/Archive）。</summary>
    public string PackageKind { get; set; } = "";

    /// <summary>展示名（目录名/包名/dll 名）。</summary>
    public string PackageName { get; set; } = "";

    /// <summary>装载时校验通过的 Main.dll sha256。</summary>
    public string Sha256 { get; set; } = "";

    /// <summary>最近一次装载时间（UTC ISO 8601）。</summary>
    public string LoadedAt { get; set; } = "";

    /// <summary>最近一次错误（跳过/加载失败原因）；成功时为空。</summary>
    public string LastError { get; set; } = "";
}

/// <summary>plugins-state.json 的根模型。</summary>
public sealed class PluginStateFile
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("plugins")]
    public Dictionary<string, PluginStateEntry> Plugins { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>plugins-state.json 原子读写。</summary>
public sealed class PluginStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly string _path;

    public PluginStateStore(string path)
    {
        _path = Path.GetFullPath(path);
    }

    public string FilePath => _path;

    /// <summary>读取记账文件；不存在或损坏时返回空记账并给出 warning（不阻断启动）。</summary>
    public PluginStateFile Load(out string? warning)
    {
        warning = null;
        try
        {
            if (!File.Exists(_path)) return new PluginStateFile();
            var json = File.ReadAllText(_path);
            var state = JsonSerializer.Deserialize<PluginStateFile>(json, JsonOptions);
            if (state is null)
            {
                warning = "plugins-state.json 内容为空，按空记账重建";
                return new PluginStateFile();
            }
            state.Plugins ??= new Dictionary<string, PluginStateEntry>(StringComparer.Ordinal);
            return state;
        }
        catch (Exception ex)
        {
            warning = "plugins-state.json 读取失败（按空记账重建）：" + ex.Message;
            return new PluginStateFile();
        }
    }

    /// <summary>原子写：写临时文件后替换。</summary>
    public void Save(PluginStateFile state)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        var json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(tmp, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* 忽略 */ }
            throw;
        }
    }

    /// <summary>把内存中的记账（来自宿主状态）同步到文件；不删除未知 id 的旧项以外的任何内容。</summary>
    public void Write(IReadOnlyDictionary<string, PluginStateEntry> entries)
    {
        var file = new PluginStateFile();
        foreach (var (id, entry) in entries) file.Plugins[id] = entry;
        Save(file);
    }
}