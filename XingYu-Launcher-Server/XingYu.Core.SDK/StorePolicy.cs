// StorePolicy.cs —— 插件文件 allow-list：路径规范化 + 按插件 id 的读/写授权。
// 默认授权表按 04 §2 归属表与 02 §4 跨插件只读特例内置；宿主可注入覆盖。
using System.Text.RegularExpressions;

namespace XingYu.Core.Sdk;

/// <summary>一条 allow-list 授权：相对数据根目录的模式（支持 * 与 **），及读/写位。</summary>
public sealed record StoreGrant(string Pattern, bool Read, bool Write);

/// <summary>allow-list 策略契约（FileStore 与宿主共用；可被宿主替换）。</summary>
public interface IStorePolicy
{
    /// <summary>判断某插件对相对路径是否有读/写权限。</summary>
    bool IsAllowed(string pluginId, string relativePath, bool write);

    /// <summary>列出某插件的全部授权（诊断/面板展示用）。</summary>
    IReadOnlyList<StoreGrant> GetGrants(string pluginId);
}

/// <summary>
/// 默认文件授权策略。模式：<c>skins/*</c> 只匹配一级、<c>cache/**</c> 匹配任意层级；
/// 路径一律用 '/' 分隔且不得为绝对路径或含 '..'。
/// </summary>
public sealed class StorePolicy : IStorePolicy
{
    private readonly Dictionary<string, List<StoreGrant>> _grants =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _denies =
        new(StringComparer.OrdinalIgnoreCase);

    public StorePolicy()
    {
        foreach (var kv in CreateDefaultTable())
            _grants[kv.Key] = new List<StoreGrant>(kv.Value);
        foreach (var kv in CreateDefaultDenyTable())
            _denies[kv.Key] = new List<string>(kv.Value);
    }

    public StorePolicy(IEnumerable<KeyValuePair<string, IEnumerable<StoreGrant>>> grants)
    {
        foreach (var kv in grants)
            _grants[kv.Key] = new List<StoreGrant>(kv.Value ?? Array.Empty<StoreGrant>());
    }

    /// <summary>默认策略：04 §2 归属表 + 02 §4 只读跨查特例。</summary>
    public static StorePolicy Default { get; } = new();

    public bool IsAllowed(string pluginId, string relativePath, bool write)
    {
        if (string.IsNullOrEmpty(pluginId)) return false;
        var path = StorePath.Normalize(relativePath);
        if (path is null) return false;
        // 显式拒绝优先：如 feat.data 不得读取 *.corrupt-* 隔离产物。
        if (_denies.TryGetValue(pluginId, out var denies))
        {
            foreach (var d in denies)
                if (Match(d, path)) return false;
        }
        if (!_grants.TryGetValue(pluginId, out var list) || list.Count == 0) return false;
        foreach (var g in list)
        {
            if (write && !g.Write) continue;
            if (!write && !g.Read) continue;
            if (Match(g.Pattern, path)) return true;
        }
        return false;
    }

    public IReadOnlyList<StoreGrant> GetGrants(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return Array.Empty<StoreGrant>();
        return _grants.TryGetValue(pluginId, out var list) ? list.ToArray() : Array.Empty<StoreGrant>();
    }

    /// <summary>复制一份并追加授权（宿主注入用；不修改静态 Default）。</summary>
    public StorePolicy WithGrant(string pluginId, string pattern, bool read, bool write)
    {
        var copy = Clone();
        if (!copy._grants.TryGetValue(pluginId, out var list))
            copy._grants[pluginId] = list = new List<StoreGrant>();
        list.Add(new StoreGrant(pattern, read, write));
        return copy;
    }

    /// <summary>复制一份并追加一条显式拒绝（优先于任何授权；宿主注入用）。</summary>
    public StorePolicy WithDeny(string pluginId, string pattern)
    {
        var copy = Clone();
        if (!copy._denies.TryGetValue(pluginId, out var list))
            copy._denies[pluginId] = list = new List<string>();
        list.Add(pattern);
        return copy;
    }

    private StorePolicy Clone()
    {
        var copy = new StorePolicy(_grants.Select(kv =>
            new KeyValuePair<string, IEnumerable<StoreGrant>>(kv.Key, kv.Value)));
        foreach (var kv in _denies)
            copy._denies[kv.Key] = new List<string>(kv.Value);
        return copy;
    }

    /// <summary>内置显式拒绝表：feat.data 排除隔离产物 *.corrupt-*（其余敏感文件由只读清单不含它们来排除）。</summary>
    public static Dictionary<string, List<string>> CreateDefaultDenyTable() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["feat.data"] = new() { "**/*.corrupt-*" },
        };

    /// <summary>内置默认授权表（按 04 §2 归属：host 全权；插件只碰自己名下文件）。</summary>
    public static Dictionary<string, List<StoreGrant>> CreateDefaultTable()
    {
        static StoreGrant R(string p) => new(p, true, false);
        static StoreGrant RW(string p) => new(p, true, true);

        return new Dictionary<string, List<StoreGrant>>(StringComparer.OrdinalIgnoreCase)
        {
            // host：宿主自身（日志总线、插件宿主记账等）不受插件 allow-list 限制。
            ["host"] = new() { RW("**") },

            // platform（accounts/yggdrasil/meta/skins）：账号库、皮肤、版本元数据缓存。
            ["platform"] = new()
            {
                RW("users.json"), RW("skins.json"), RW("skins/*"), RW("cache/**"),
                R("server.json"), R("admin.password"),
            },

            // panelcore：无数据文件（页面模板在插件包内）。
            ["panelcore"] = new(),

            // feat.admin（bans/messages/access/skinupload）：写归自己；用户库经 IAccountStore，只读兜底。
            ["feat.admin"] = new()
            {
                RW("bans.json"), RW("messages.json"), RW("access.json"), RW("skinupload.json"),
                R("users.json"), R("server.json"),
            },

            // feat.security：只读 server.json / users.json；限流阈值落盘。
            ["feat.security"] = new()
            {
                R("server.json"), R("users.json"), RW("ratelimit.json"),
            },

            // feat.data（backup/backupdiff/trash/export/doctor/storage）：只读多文件（02 §4），
            // 按 lead 2026-12-24 收窄：不含 server.json/admin.password/cert.pfx/plugins-state.json 等敏感文件；
            // backups 只读快照（users-*/auto-users-*），不含证书备份 backups/cert-*.pfx；*.corrupt-* 由拒绝表排除；
            // 写仅限自己的 backups/、trash/ 快照（附录 D）。
            ["feat.data"] = new()
            {
                R("users.json"), R("skins.json"), R("bans.json"), R("messages.json"),
                R("notices.json"), R("access.json"), R("skinupload.json"),
                R("maintenance.json"), R("tasks.json"), R("schedule.json"),
                R("skins/*"), R("skinpool/**"),
                R("backups/users-*"), R("backups/auto-users-*"), R("trash/users-*"),
                R("audit.jsonl"), R("audit.jsonl.*"), R("report.json"), R("cache/**"),
                RW("backups/users-*"), RW("backups/auto-users-*"), RW("trash/users-*"),
            },

            // feat.content（notices/skins/skinpool）：公告、皮肤元数据与纹理、默认皮肤池。
            ["feat.content"] = new()
            {
                RW("notices.json"), RW("skins.json"), RW("skins/*"), RW("skinpool/**"),
            },

            // feat.observe（logs/audit/report/...）：审计流水与报表由本插件自己写（附录 C#3）。
            ["feat.observe"] = new()
            {
                RW("audit.jsonl"), RW("audit.jsonl.*"), RW("report.json"),
            },

            // feat.ops（maintenance/tasks/schedule/cache/certlife/configview/deploy）：
            // 维护/任务/计划配置；自动备份产物、缓存与审计轮转；证书与重签备份；配置只读。
            ["feat.ops"] = new()
            {
                RW("maintenance.json"), RW("tasks.json"), RW("schedule.json"),
                RW("cache/**"), RW("cache/version_*"), RW("backups/auto-users-*"), RW("backups/*"),
                RW("backups/cert-*"), RW("trash/users-*"),
                RW("audit.jsonl"), RW("audit.jsonl.*"), RW("*.tmp"),
                RW("cert.pfx"), RW("ratelimit.json"),
                R("server.json"), R("users.json"),
            },

            // feat.tools（apiconsole/probe/ygtest/about/status）：数据经 SDK 服务，不直接落盘。
            ["feat.tools"] = new(),
        };
    }

    // ---- 路径与模式匹配 ----

    private static bool Match(string pattern, string path)
    {
        if (string.IsNullOrEmpty(pattern)) return false;
        var p = pattern.Replace('\\', '/').Trim('/');
        var s = path.Trim('/');
        return MatchSegments(p.Split('/'), 0, s.Split('/'), 0);
    }

    private static bool MatchSegments(string[] p, int pi, string[] s, int si)
    {
        while (true)
        {
            if (pi == p.Length) return si == s.Length;
            if (p[pi] == "**")
            {
                // ** 吃掉 0..N 段（含末尾）。
                for (var k = si; k <= s.Length; k++)
                    if (MatchSegments(p, pi + 1, s, k)) return true;
                return false;
            }
            if (si == s.Length) return false;
            if (!WildcardSegment(p[pi], s[si])) return false;
            pi++;
            si++;
        }
    }

    private static bool WildcardSegment(string pattern, string text)
    {
        if (pattern == "*") return true;
        if (!pattern.Contains('*')) return string.Equals(pattern, text, StringComparison.OrdinalIgnoreCase);
        // 单段内 * 匹配任意字符（0+），大小写不敏感（Windows 文件系统语义）。
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
        return Regex.IsMatch(text, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

/// <summary>Store 相对路径规范化与安全校验（禁止绝对路径、盘符与 .. 穿越）。</summary>
public static class StorePath
{
    /// <summary>规范化为 '/' 分隔的相对路径；非法返回 null。</summary>
    public static string Normalize(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var p = relativePath.Replace('\\', '/').Trim();
        if (p.Length == 0) return null;
        if (p.StartsWith('/') || p.StartsWith('~')) return null;
        if (p.Contains(':')) return null; // 盘符 / ADS
        var parts = new List<string>();
        foreach (var seg in p.Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..") return null;
            parts.Add(seg);
        }
        if (parts.Count == 0) return null;
        return string.Join('/', parts);
    }

    /// <summary>把数据根目录与相对路径合成绝对路径；非法或越界返回 null。</summary>
    public static string Resolve(string rootDirectory, string relativePath)
    {
        var rel = Normalize(relativePath);
        if (rel is null) return null;
        if (string.IsNullOrWhiteSpace(rootDirectory)) return null;
        var root = Path.GetFullPath(rootDirectory);
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return null;
        return full;
    }
}
