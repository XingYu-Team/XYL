// ToolsCommon.cs —— Feat.Tools 五个功能共用的鉴权、功能清单与 JSON 小工具。
// 所有对 SDK 的易变假设集中在本文件，SDK 定稿后只需在此对齐。
using System.Text.Encodings.Web;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Tools;

/// <summary>功能目录条目（about/apiconsole/probe 的 features 字段）。</summary>
internal sealed record FeatureItem(string Id, string Title);

internal static class ToolsCommon
{
    /// <summary>与旧版输出风格一致的 JSON 选项（中文不转义）。</summary>
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>unix 秒（与旧版 Now() 一致）。</summary>
    internal static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>运行秒数；系统时间被回拨时钳到 0，避免出现负数时长。</summary>
    internal static long Uptime(DateTimeOffset startedAt, long now)
    {
        var up = now - startedAt.ToUnixTimeSeconds();
        return up < 0 ? 0 : up;
    }

    internal static T ResolveSafe<T>(IPluginContext ctx) where T : class
    {
        try { return ctx.Resolve<T>(); } catch { return null; }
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

    /// <summary>
    /// 管理员鉴权（语义与旧版 Program.RequireAdmin 一致）：
    /// 管理台未启用 → UNAUTHORIZED「管理台未启用…」；令牌缺失/无效 → UNAUTHORIZED「管理员令牌缺失、格式错或已过期」。
    /// </summary>
    internal static async Task<bool> RequireAdminAsync(ReqCtx req, IPluginContext ctx)
    {
        var auth = ResolveSafe<IAdminAuth>(ctx);
        if (auth == null || !auth.IsEnabled)
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                AdminErrorText(ctx, req, LocKeys.AdminDisabledConfig, "管理台未启用（server.json 未配置 adminPassword）"), 401);
            return false;
        }
        var token = req.BearerToken;
        var ok = false;
        if (!string.IsNullOrEmpty(token))
        {
            try { ok = auth.IsAdminToken(token); } catch { ok = false; }
        }
        if (!ok)
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                AdminErrorText(ctx, req, LocKeys.AdminTokenInvalid, "管理员令牌缺失、格式错或已过期"), 401);
            return false;
        }
        return true;
    }

    /// <summary>
    /// 取 37 条功能目录（id/title）。
    /// 首选本机回环请求宿主内建的 GET /api/v1/admin/features（沿用当前请求的管理员令牌）；
    /// 回环不可用（绑定地址特殊/宿主未实现该路由）时回退为 Resolve&lt;INavCatalog&gt; 的导航申报（id 由 href 推导）。
    /// </summary>
    internal static async Task<IReadOnlyList<FeatureItem>> GetFeatureItemsAsync(ReqCtx req, IPluginContext ctx, int timeoutMs = 4000)
    {
        // 1) 回环取宿主功能目录
        try
        {
            var url = "http://127.0.0.1:" + ctx.Config.Port + "/api/v1/admin/features";
            using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using var cts = new CancellationTokenSource(timeoutMs);
            using var msg = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(req.BearerToken))
                msg.Headers.TryAddWithoutValidation("Authorization", "Bearer " + req.BearerToken);
            using var resp = await http.SendAsync(msg, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("data", out var data))
                {
                    // 宿主内建形状：{ok:true,data:{count,features:[{id,title,...}]}}；同时兼容 data 直接是数组的旧形状
                    JsonElement arr = default;
                    var hasArr = false;
                    if (data.ValueKind == JsonValueKind.Array) { arr = data; hasArr = true; }
                    else if (data.ValueKind == JsonValueKind.Object &&
                             data.TryGetProperty("features", out var feats) && feats.ValueKind == JsonValueKind.Array)
                    { arr = feats; hasArr = true; }
                    if (!hasArr) goto Fallback;
                    var list = new List<FeatureItem>(arr.GetArrayLength());
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        var id = el.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? (i.GetString() ?? "") : "";
                        var title = el.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "") : "";
                        if (id.Length > 0) list.Add(new FeatureItem(id, title));
                    }
                    if (list.Count > 0) return list;
                }
            }
        }
        catch
        {
            // 回环不可用：落到导航兜底
        }

        Fallback:
        // 2) 回退：导航申报（按 href 推导功能 id）
        try
        {
            var navs = ctx.Resolve<INavCatalog>()?.GetAll();
            if (navs != null && navs.Count > 0)
            {
                return navs.Select(n => new FeatureItem(IdFromHref(n.Href), n.Label)).ToList();
            }
        }
        catch
        {
            // 导航目录也不可用：返回空数组
        }
        return Array.Empty<FeatureItem>();
    }

    private static string IdFromHref(string href)
    {
        var h = href ?? "";
        if (h.StartsWith("/admin/", StringComparison.Ordinal)) return h[7..];
        if (h == "/status") return "status";
        if (h == "/user/skin") return "userskin";
        if (h.StartsWith("/user/", StringComparison.Ordinal)) return h[6..];
        return h.TrimStart('/');
    }
}
