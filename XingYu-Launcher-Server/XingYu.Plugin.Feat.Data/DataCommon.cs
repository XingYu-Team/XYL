// DataCommon.cs —— feat.data 六个功能共用的鉴权、请求体解析、文件名白名单与格式化工具。
// 行为对齐旧实现：白名单字符级排除 + 正则锚定 + GetFullPath 父目录双重校验；请求体上限 64KB。
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Data;

/// <summary>resolved 服务集合（Register 时解析一次；为空表示宿主服务缺失，相关接口按不可用处理）。</summary>
internal sealed class DataServices
{
    public IPluginContext Ctx { get; init; }
    public IAdminAuth Admin { get; init; }
    public IAccountStore Accounts { get; init; }
    public ISkinStore Skins { get; init; }
    public IBanStore Bans { get; init; }
    public IAppConfig Config => Ctx.Config;
    public ILog Log => Ctx.Log;
    public IStore Store => Ctx.Store;
}

internal static class DataCommon
{
    internal const long MaxDbBytes = 8L * 1024 * 1024;
    internal const int MaxItemsPerCheck = 10;
    private const int MaxBodyBytes = 64 * 1024;

    /// <summary>手动备份（可含同秒 -N 后缀，用于 backupdiff 的宽容匹配）。</summary>
    internal static readonly Regex ManualNamePattern =
        new(@"^users-[0-9]{8}-[0-9]{6}(-[0-9]+)?\.json$", RegexOptions.CultureInvariant);

    /// <summary>自动备份（定时任务产出）。</summary>
    internal static readonly Regex AutoNamePattern =
        new(@"^auto-users-[0-9]{8}-[0-9]{6}\.json$", RegexOptions.CultureInvariant);

    /// <summary>backup 页面的严格白名单（与旧 FeatureBackup 一致，不含 -N 后缀）。</summary>
    internal static readonly Regex BackupNamePattern =
        new(@"^(?:auto-)?users-[0-9]{8}-[0-9]{6}\.json$", RegexOptions.CultureInvariant);

    /// <summary>trash 页面的白名单（可含同秒 -N 后缀）。</summary>
    internal static readonly Regex TrashNamePattern =
        new(@"^users-[0-9]{8}-[0-9]{6}(-[0-9]+)?\.json$", RegexOptions.CultureInvariant);

    private static readonly char[] BadNameChars = ['/', '\\', ':', '"', '<', '>', '|', '?', '*'];

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    // ------------------------------ 鉴权 ------------------------------

    /// <summary>N1：管理员 401 文案本地化（宿主 ILocalizer；缺失时回退原中文，默认 zh-CN 逐字不变）。</summary>
    internal static string AdminErrorText(IPluginContext ctx, ReqCtx req, string key, string fallbackZh)
    {
        try
        {
            var loc = ctx.Resolve<ILocalizer>();
            if (loc != null) return loc.T(req.Language, key);
        }
        catch { }
        return fallbackZh;
    }

    /// <summary>管理员鉴权：未启用 → 401「管理台未启用」；令牌无效 → 401「缺失、格式错或已过期」。</summary>
    internal static async Task<bool> RequireAdminAsync(DataServices s, ReqCtx req)
    {
        if (s.Admin == null || !s.Admin.IsEnabled)
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                AdminErrorText(s.Ctx, req, LocKeys.AdminDisabledConfig, "管理台未启用（server.json 未配置 adminPassword）"), 401);
            return false;
        }
        if (!s.Admin.IsAdminToken(req.BearerToken))
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                AdminErrorText(s.Ctx, req, LocKeys.AdminTokenInvalid, "管理员令牌缺失、格式错或已过期"), 401);
            return false;
        }
        return true;
    }

    // ------------------------------ 请求体 ------------------------------

    /// <summary>读并解析 JSON 对象请求体；失败时已写 400 响应，调用方直接 return。</summary>
    internal static async Task<(bool Ok, JsonElement Root)> ReadJsonObjectAsync(ReqCtx req)
    {
        var text = req.BodyText ?? "";
        if (Encoding.UTF8.GetByteCount(text) > MaxBodyBytes)
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, "请求体超过 64KB 上限", 400);
            return (false, default);
        }
        if (!TryParseObject(text, out var root))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, "请求体不是合法 JSON 对象", 400);
            return (false, default);
        }
        return (true, root);
    }

    internal static bool TryParseObject(string text, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryString(JsonElement obj, string key, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString() ?? "";
        return true;
    }

    internal static Task BadRequest(ReqCtx req, string message) =>
        req.WriteErrorAsync(ErrorCodes.BadRequest, message, 400);

    // ------------------------------ 文件名白名单 ------------------------------

    internal static bool IsSafeName(string raw, Regex pattern, int maxLength = 64)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        var name = raw.Trim();
        if (name.Length == 0 || name.Length > maxLength) return false;
        if (name.Contains("..", StringComparison.Ordinal)) return false;
        if (name.IndexOfAny(BadNameChars) >= 0) return false;
        for (var i = 0; i < name.Length; i++)
            if (char.IsControl(name[i])) return false;
        return pattern.IsMatch(name);
    }

    /// <summary>把白名单文件名解析为 backups/ 下绝对路径（GetFullPath 父目录双重校验）。</summary>
    internal static bool TryResolveBackupPath(string rawName, out string fullPath, out string name)
    {
        fullPath = "";
        name = (rawName ?? "").Trim();
        if (!IsSafeName(name, BackupNamePattern)) return false;
        return TryResolveUnder("backups", name, out fullPath);
    }

    /// <summary>backupdiff 的宽容白名单：手动（可带 -N）或自动备份。</summary>
    internal static bool IsSafeDiffName(string raw) =>
        IsSafeName(raw, ManualNamePattern, 96) || IsSafeName(raw, AutoNamePattern, 96);

    /// <summary>把 backupdiff 白名单文件名解析为 backups/ 下绝对路径。</summary>
    internal static bool TryResolveDiffPath(string rawName, out string fullPath, out string name)
    {
        fullPath = "";
        name = (rawName ?? "").Trim();
        if (!IsSafeDiffName(name)) return false;
        return TryResolveUnder("backups", name, out fullPath);
    }

    /// <summary>把白名单文件名解析为 trash/ 下绝对路径（GetFullPath 父目录双重校验）。</summary>
    internal static bool TryResolveTrashPath(string rawName, out string fullPath, out string name)
    {
        fullPath = "";
        name = (rawName ?? "").Trim();
        if (!IsSafeName(name, TrashNamePattern)) return false;
        return TryResolveUnder("trash", name, out fullPath);
    }

    private static bool TryResolveUnder(string dirName, string name, out string fullPath)
    {
        fullPath = "";
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, dirName));
        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(dir, name));
        }
        catch
        {
            return false;
        }
        var parent = Path.GetDirectoryName(candidate);
        if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Path.GetFileName(candidate), name, StringComparison.Ordinal)) return false;
        fullPath = candidate;
        return true;
    }

    // ------------------------------ IStore 路径辅助 ------------------------------

    /// <summary>ListAsync 的条目可能是相对部署目录的路径，也可能是纯文件名；统一成 dir/name。</summary>
    internal static string RelIn(string dir, string entry)
    {
        var e = (entry ?? "").Replace('\\', '/').TrimStart('/');
        if (e.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase)) return e;
        return dir + "/" + e;
    }

    internal static string NameOf(string entry)
    {
        var e = (entry ?? "").Replace('\\', '/');
        var i = e.LastIndexOf('/');
        return i < 0 ? e : e[(i + 1)..];
    }

    /// <summary>只读枚举目录下匹配文件；目录不存在或不可读返回空列表（绝不创建目录）。</summary>
    internal static async Task<List<string>> ListRelAsync(IStore store, string dir, string pattern)
    {
        var list = new List<string>();
        try
        {
            var raw = await store.ListAsync(dir, pattern);
            if (raw == null) return list;
            foreach (var e in raw)
            {
                var rel = RelIn(dir, e);
                list.Add(rel);
            }
        }
        catch
        {
            // 目录不存在 / 不可读：按空列表处理（旧实现同语义）
        }
        return list;
    }

    /// <summary>从文件名时间戳（yyyyMMdd-HHmmss，本地时区）推出 createdAt（unix 秒）；失败返回 0。</summary>
    internal static long StampFromName(string name)
    {
        if (string.IsNullOrEmpty(name)) return 0;
        var m = Regex.Match(name, "([0-9]{8}-[0-9]{6})", RegexOptions.CultureInvariant);
        if (!m.Success) return 0;
        if (!DateTime.TryParseExact(m.Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var dt)) return 0;
        return new DateTimeOffset(dt).ToUnixTimeSeconds();
    }

    /// <summary>新 → 旧排序（时间戳降序，同秒按文件名降序）。</summary>
    internal static int CompareNewestFirst(string nameA, string nameB)
    {
        var c = StampFromName(nameB).CompareTo(StampFromName(nameA));
        return c != 0 ? c : string.CompareOrdinal(nameB, nameA);
    }

    // ------------------------------ 格式化 ------------------------------

    internal static string Bytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return Math.Round(bytes / 1024.0, 1) + " KB";
        if (bytes < 1024L * 1024 * 1024) return Math.Round(bytes / 1048576.0, 1) + " MB";
        return Math.Round(bytes / 1073741824.0, 2) + " GB";
    }

    internal static string Time(long unix) =>
        unix <= 0 ? "-" : DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    internal static string TimeOf(DateTimeOffset? dt) =>
        dt == null ? "-" : dt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    internal static string Duration(long seconds)
    {
        if (seconds < 0) seconds = 0;
        var d = seconds / 86400;
        var h = seconds % 86400 / 3600;
        var m = seconds % 3600 / 60;
        var s = seconds % 60;
        if (d > 0) return $"{d}d{h:00}h{m:00}m{s:00}s";
        if (h > 0) return $"{h}h{m:00}m{s:00}s";
        if (m > 0) return $"{m}m{s:00}s";
        return s + "s";
    }

    internal static string Clip(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..max] + "...";
    }

    internal static string MaskToken(string token) =>
        string.IsNullOrEmpty(token) ? "-" : (token.Length <= 8 ? token : token[..8] + "...");

    /// <summary>用户名规则（3–16 位字母数字下划线，与账号库一致）。</summary>
    internal static bool IsValidUsername(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length < 3 || name.Length > 16) return false;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9') && c != '_')
                return false;
        }
        return true;
    }

    internal static string StripDashes(string s) => (s ?? "").Replace("-", "");

    internal static string Stamp(DateTime now) => now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
}
