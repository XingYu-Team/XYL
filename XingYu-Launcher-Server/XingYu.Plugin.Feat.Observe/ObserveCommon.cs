// ObserveCommon.cs —— Feat.Observe 七个功能共用的请求/JSON/Store/鉴权小工具。
// 所有对 SDK 的易变假设集中在本文件，SDK 定稿后只需在此对齐。
using System.Globalization;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

internal static class ObserveCommon
{
    /// <summary>不转义中文的 JSON 序列化选项（与旧版 Json.Serialize 输出风格一致）。</summary>
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    internal static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal static string Q(ReqCtx req, string key)
    {
        try
        {
            if (req.Query != null && req.Query.TryGetValue(key, out var v) && v != null) return v;
        }
        catch
        {
            // 查询参数缺失/异常一律按空串
        }
        return "";
    }

    internal static string Header(ReqCtx req, string key)
    {
        try
        {
            if (req.Headers != null && req.Headers.TryGetValue(key, out var v) && v != null) return v;
        }
        catch
        {
            // 头缺失/异常一律按空串
        }
        return "";
    }

    /// <summary>解析整数并夹到 [min,max]；空串/非数字返回缺省值。</summary>
    internal static int ClampInt(string raw, int def, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return def;
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return def;
        if (v < min) return min;
        if (v > max) return max;
        return v;
    }

    /// <summary>解析非负序号（after 游标）；非法/负数返回 0。</summary>
    internal static long ParseSeq(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        return long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0
            ? v
            : 0;
    }

    /// <summary>CSV 字段转义：含逗号/引号/换行的按 RFC 4180 加引号，内部引号双写。</summary>
    internal static string Csv(string value)
    {
        var v = value ?? "";
        var needQuote = false;
        for (var i = 0; i < v.Length; i++)
        {
            var c = v[i];
            if (c == ',' || c == '"' || c == '\r' || c == '\n')
            {
                needQuote = true;
                break;
            }
        }
        if (!needQuote) return v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>unix 秒 → 服务器本地时间串（与旧 Shell.Time 一致）。</summary>
    internal static string Time(long unix)
    {
        if (unix <= 0) return "-";
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch
        {
            return "-";
        }
    }

    /// <summary>当前本地时间戳串（用于导出文件名）。</summary>
    internal static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    // ------------------------------ 鉴权 ------------------------------

    /// <summary>抽象主体（由 platform 的 IAdminAuth 实现）；用于兼容性兜底。下同。</summary>
    internal static IAdminAuth Admin(IPluginContext ctx)
    {
        try { return ctx.Resolve<IAdminAuth>(); } catch { return null; }
    }

    internal static bool AdminEnabled(IPluginContext ctx)
    {
        try
        {
            var a = Admin(ctx);
            return a != null && a.IsEnabled;
        }
        catch
        {
            return false;
        }
    }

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

    /// <summary>是否管理员：只认 Bearer 管理员令牌；失败写 401 信封（UNAUTHORIZED）。</summary>
    internal static async Task<bool> RequireAdminAsync(ReqCtx req, IPluginContext ctx)
    {
        var token = req.BearerToken ?? "";
        var ok = false;
        if (token.Length > 0)
        {
            try
            {
                var a = Admin(ctx);
                ok = a != null && a.IsAdminToken(token);
            }
            catch
            {
                ok = false;
            }
        }
        if (!ok)
        {
            await req.WriteErrorAsync("UNAUTHORIZED",
                AdminErrorText(ctx, req, LocKeys.AdminTokenInvalid, "管理员令牌缺失、格式错或已过期"), 401);
            return false;
        }
        return true;
    }

    internal static int AdminSessions(IPluginContext ctx)
    {
        try
        {
            var a = Admin(ctx);
            return a?.ActiveTokenCount ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    internal static IAccountStore Accounts(IPluginContext ctx)
    {
        try { return ctx.Resolve<IAccountStore>(); } catch { return null; }
    }

    // ------------------------------ Store 同步包装 ------------------------------
    // SDK IStore 是异步接口（FileStore 内部同步完成）；观察者/计划任务回调是同步签名，
    // 这里统一 GetAwaiter().GetResult() 包装。失败返回 null/空，不抛出。

    internal static string StoreReadText(IPluginContext ctx, string name)
    {
        try
        {
            return ctx.Store.ReadTextAsync(name).GetAwaiter().GetResult() ?? "";
        }
        catch
        {
            return "";
        }
    }

    internal static long StoreLength(IPluginContext ctx, string name)
    {
        try
        {
            var text = ctx.Store.ReadTextAsync(name).GetAwaiter().GetResult();
            return string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);
        }
        catch
        {
            return 0;
        }
    }

    internal static bool StoreWriteText(IPluginContext ctx, string name, string text)
    {
        try
        {
            ctx.Store.WriteTextAsync(name, text ?? "").GetAwaiter().GetResult();
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void SetHeader(ReqCtx req, string name, string value)
    {
        try
        {
            req.SetHeader(name, value);
        }
        catch
        {
            // 头写不进去不能影响业务响应
        }
    }
}
