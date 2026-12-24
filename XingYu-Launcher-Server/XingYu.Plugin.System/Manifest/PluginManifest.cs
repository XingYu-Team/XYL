// 用途：插件 manifest.json 的数据模型、解析与校验（id/name/version/tier/depends/entry/sha256）。
using System.Text.Json;
using System.Text.RegularExpressions;

namespace XingYu.PluginSystem;

/// <summary>插件 manifest 的只读模型。形态 2/3 来自独立 manifest.json，形态 1 来自程序集内嵌 Attribute。</summary>
public sealed class PluginManifest
{
    /// <summary>插件 id：小写字母/数字/点/连字符/下划线，且不得以点或连字符开头（避免路径问题）。</summary>
    private static readonly Regex IdRegex = new(@"^[a-z][a-z0-9_-]*(\.[a-z0-9_-]+)*$", RegexOptions.Compiled);
    private static readonly Regex ShaRegex = new(@"^[0-9a-f]{64}$", RegexOptions.Compiled);

    /// <summary>插件 id（全局唯一）。</summary>
    public string Id { get; set; } = "";

    /// <summary>展示名。</summary>
    public string Name { get; set; } = "";

    /// <summary>语义版本字符串（如 0.2.0）；热重载比对与状态记账用。</summary>
    public string Version { get; set; } = "";

    /// <summary>1=platform · 2=panelcore · 3=feature。</summary>
    public int Tier { get; set; }

    /// <summary>依赖插件 id 列表（宿主做拓扑排序）。</summary>
    public List<string> Depends { get; set; } = new();

    /// <summary>入口：程序集名 + IWebPlugin 实现类型全名。统一程序集名 Main，实际按类型全名查找。</summary>
    public string Entry { get; set; } = "";

    /// <summary>Main.dll（形态 2/3）的 sha256 小写 hex；形态 1 内嵌时不可自校验。</summary>
    public string Sha256 { get; set; } = "";

    /// <summary>entry 中的类型全名（去掉可选的 ", 程序集名" 后缀）。</summary>
    public string EntryTypeName
    {
        get
        {
            var entry = (Entry ?? "").Trim();
            var comma = entry.IndexOf(',');
            return (comma >= 0 ? entry[..comma] : entry).Trim();
        }
    }

    /// <summary>entry 中显式写出的程序集名（没有则为空；实际装载只认 Main.dll）。</summary>
    public string EntryAssemblyName
    {
        get
        {
            var entry = (Entry ?? "").Trim();
            var comma = entry.IndexOf(',');
            return comma >= 0 ? entry[(comma + 1)..].Trim() : "";
        }
    }

    /// <summary>校验 manifest 字段；返回空列表表示通过。</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Id)) errors.Add("manifest.id 为空");
        else if (!IdRegex.IsMatch(Id)) errors.Add($"manifest.id 非法（需小写字母开头，仅含小写字母/数字/点/连字符/下划线）：{Id}");
        if (string.IsNullOrWhiteSpace(Name)) errors.Add("manifest.name 为空");
        if (string.IsNullOrWhiteSpace(Version)) errors.Add("manifest.version 为空");
        if (Tier < 1 || Tier > 3) errors.Add($"manifest.tier 非法（应为 1/2/3）：{Tier}");
        if (string.IsNullOrWhiteSpace(Entry)) errors.Add("manifest.entry 为空");
        else if (EntryTypeName.Length == 0) errors.Add("manifest.entry 类型名为空");
        if (Sha256.Length > 0 && !ShaRegex.IsMatch(Sha256)) errors.Add("manifest.sha256 不是 64 位小写 hex");
        if (Depends is null) Depends = new List<string>();
        foreach (var d in Depends)
        {
            if (string.IsNullOrWhiteSpace(d)) errors.Add("manifest.depends 含空项");
            else if (d == Id) errors.Add($"manifest.depends 含自身：{d}");
        }
        return errors;
    }

    /// <summary>从 JSON 文本解析 manifest。解析失败时 errors 非空并返回 null。</summary>
    public static PluginManifest? Parse(string json, out List<string> errors)
    {
        errors = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            errors.Add("manifest 内容为空");
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errors.Add("manifest 根节点必须是对象");
                return null;
            }
            var root = doc.RootElement;
            var m = new PluginManifest
            {
                Id = GetString(root, "id"),
                Name = GetString(root, "name"),
                Version = GetString(root, "version"),
                Tier = GetInt(root, "tier"),
                Entry = GetString(root, "entry"),
                Sha256 = NormalizeSha(GetString(root, "sha256")),
            };
            if (root.TryGetProperty("depends", out var dep) && dep.ValueKind != JsonValueKind.Null)
            {
                if (dep.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in dep.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String) m.Depends.Add(item.GetString() ?? "");
                        else errors.Add("manifest.depends 只能包含字符串");
                    }
                }
                else
                {
                    errors.Add("manifest.depends 必须是数组");
                }
            }
            errors.AddRange(m.Validate());
            return errors.Count == 0 ? m : m;
        }
        catch (JsonException ex)
        {
            errors.Add("manifest JSON 解析失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>序列化为 manifest.json 文本（缩进、UTF-8 无 BOM 写出由调用方负责）。</summary>
    public string ToJson()
    {
        var obj = new
        {
            id = Id,
            name = Name,
            version = Version,
            tier = Tier,
            depends = Depends,
            entry = Entry,
            sha256 = Sha256,
        };
        return JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string GetString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return "";
        return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : v.GetRawText();
    }

    private static int GetInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return 0;
    }

    /// <summary>sha256 归一化为小写并去掉空白/连字符。</summary>
    public static string NormalizeSha(string? sha)
    {
        if (string.IsNullOrWhiteSpace(sha)) return "";
        return sha.Trim().ToLowerInvariant().Replace("-", "");
    }
}
