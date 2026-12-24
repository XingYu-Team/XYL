// AdminCommon.cs —— feat.admin 共用工具：鉴权、JSON 读取、时间/CSV 格式化、Store 同步包装。
// 所有对 SDK 的依赖集中在此，SDK 变更只需改这一处。
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal static class AdminCommon
{
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    internal static string ToJson(object value) => JsonSerializer.Serialize(value, JsonOpts);

    internal static JsonElement? ParseObject(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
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

    internal static string GetString(JsonElement obj, string key) =>
        TryString(obj, key, out var v) ? v : "";

    internal static bool TryBool(JsonElement obj, string key, out bool value)
    {
        value = false;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v)) return false;
        if (v.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (v.ValueKind == JsonValueKind.False) { value = false; return true; }
        return false;
    }

    internal static bool TryInt(JsonElement obj, string key, out int value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number) return false;
        return v.TryGetInt32(out value);
    }

    internal static string Query(ReqCtx req, string key)
    {
        try
        {
            if (req.Query != null && req.Query.TryGetValue(key, out var v) && v != null) return v;
        }
        catch { }
        return "";
    }

    internal static long NowSec() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal static bool IsValidUsername(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length < 3 || name.Length > 16) return false;
        foreach (var ch in name)
        {
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_';
            if (!ok) return false;
        }
        return true;
    }

    internal static bool IsValidPassword(string pwd) => pwd is not null && pwd.Length >= 1 && pwd.Length <= 64;

    /// <summary>管理员鉴权：只认 IAdminAuth 的管理员令牌，未授权一律 401 + 统一信封（禁止 302）。</summary>
    internal static async Task<bool> RequireAdminAsync(ReqCtx req, IPluginContext ctx)
    {
        IAdminAuth auth = null;
        try { auth = ctx.Resolve<IAdminAuth>(); } catch { auth = null; }
        if (auth == null)
        {
            await req.WriteErrorAsync("UNAUTHORIZED", "管理员鉴权服务不可用", 401);
            return false;
        }
        if (!auth.IsEnabled)
        {
            await req.WriteErrorAsync("UNAUTHORIZED", "管理台未启用（server.json 未配置管理员凭据）", 401);
            return false;
        }
        if (!auth.IsAdminToken(req.BearerToken))
        {
            await req.WriteErrorAsync("UNAUTHORIZED", "管理员令牌缺失、格式错或已过期", 401);
            return false;
        }
        return true;
    }

    internal static IAccountStore Accounts(IPluginContext ctx)
    {
        try { return ctx.Resolve<IAccountStore>(); } catch { return null; }
    }

    internal static ISkinStore Skins(IPluginContext ctx)
    {
        try { return ctx.Resolve<ISkinStore>(); } catch { return null; }
    }

    internal static IAdminAuth Admin(IPluginContext ctx)
    {
        try { return ctx.Resolve<IAdminAuth>(); } catch { return null; }
    }

    /// <summary>用户令牌 → 当前身份；失败返回 null。</summary>
    internal static UserIdentity ResolveUser(ReqCtx req, IPluginContext ctx)
    {
        var token = req.BearerToken;
        if (string.IsNullOrEmpty(token)) return null;
        var accounts = Accounts(ctx);
        if (accounts == null) return null;
        try
        {
            if (accounts.TryValidateUserToken(token, out var identity) && identity != null) return identity;
        }
        catch { }
        return null;
    }

    internal static string TimeText(long unixSeconds)
    {
        if (unixSeconds <= 0) return "-";
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch { return "-"; }
    }

    internal static string DurationText(long seconds)
    {
        if (seconds <= 0) return "0 秒";
        var d = seconds / 86400; var h = (seconds % 86400) / 3600; var m = (seconds % 3600) / 60; var s = seconds % 60;
        if (d > 0) return d + " 天 " + h + " 小时";
        if (h > 0) return h + " 小时 " + m + " 分钟";
        if (m > 0) return m + " 分钟 " + s + " 秒";
        return s + " 秒";
    }

    /// <summary>CSV 单元格：压换行/制表符、压缩空白；含逗号/引号加引号；=+-@ 开头加单引号防公式注入。</summary>
    internal static string Csv(string value)
    {
        var v = OneLine(value ?? "");
        var needQuote = v.Contains(',') || v.Contains('"');
        var sb = new StringBuilder(v.Length + 4);
        if (v.Length > 0 && (v[0] == '=' || v[0] == '+' || v[0] == '-' || v[0] == '@')) sb.Append('\'');
        if (needQuote) sb.Append('"').Append(v.Replace("\"", "\"\"")).Append('"');
        else sb.Append(v);
        return sb.ToString();
    }

    internal static string OneLine(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length);
        var lastSpace = false;
        foreach (var ch in value)
        {
            var c = ch == '\r' || ch == '\n' || ch == '\t' ? ' ' : ch;
            if (c == ' ')
            {
                if (lastSpace) continue;
                lastSpace = true;
            }
            else lastSpace = false;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    internal static string StripDashes(string uuid) => (uuid ?? "").Replace("-", "");

    // ------------------------------ Store 同步包装 ------------------------------
    // 数据文件都很小，且宿主 Store 为原子写；同步等待异步接口在这里可接受（v1，记 gaps）。
    internal static string StoreRead(IStore store, string path)
    {
        try { return store.ReadTextAsync(path).GetAwaiter().GetResult() ?? ""; } catch { return ""; }
    }

    internal static bool StoreWrite(IStore store, string path, string text)
    {
        try { store.WriteTextAsync(path, text).GetAwaiter().GetResult(); return true; } catch { return false; }
    }

    internal static string Clip(string text, int max)
    {
        text ??= "";
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text.Substring(0, cut);
    }
}
