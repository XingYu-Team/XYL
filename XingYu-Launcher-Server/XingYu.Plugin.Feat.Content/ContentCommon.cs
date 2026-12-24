// ContentCommon.cs —— feat.content 三个功能共用的鉴权/JSON/时间小工具。
// 所有对 SDK 的易变假设都集中在这里：SDK 定稿后只需本文件对齐。
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Content;

internal static class ContentCommon
{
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

    /// <summary>管理员鉴权：只认 Bearer 管理员令牌（经 platform 的 IAdminAuth 校验）；失败时已写好 401 信封。</summary>
    internal static async Task<bool> RequireAdminAsync(ReqCtx req, IPluginContext ctx)
    {
        IAdminAuth auth;
        try
        {
            auth = ctx.Resolve<IAdminAuth>();
        }
        catch
        {
            auth = null;
        }
        if (auth is null)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "管理员鉴权服务不可用", 500);
            return false;
        }
        if (!auth.IsEnabled)
        {
            // 旧语义：未配置 adminPassword 时管理 API 一律 401（不暴露端点细节）
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                AdminErrorText(ctx, req, LocKeys.AdminDisabledConfig, "管理台未启用（server.json 未配置 adminPassword）"), 401);
            return false;
        }
        var token = req.BearerToken;
        if (string.IsNullOrEmpty(token) || !auth.IsAdminToken(token))
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                AdminErrorText(ctx, req, LocKeys.AdminTokenInvalid, "管理员令牌缺失、格式错或已过期"), 401);
            return false;
        }
        return true;
    }

    internal static Task BadRequestAsync(ReqCtx req, string message)
        => req.WriteErrorAsync(ErrorCodes.BadRequest, message, 400);

    /// <summary>解析 JSON 对象请求体；不是对象 / 非法 JSON 返回 null。</summary>
    internal static JsonElement? ParseObject(string body)
    {
        if (string.IsNullOrEmpty(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>与旧 Program.TryString 同义：字段必须存在且为字符串（null 记为空串）。</summary>
    internal static bool TryString(JsonElement obj, string key, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString() ?? "";
        return true;
    }

    internal static string ReadString(JsonElement obj, string key)
        => TryString(obj, key, out var v) ? v : "";

    internal static long ReadNumber(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return 0;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number) return 0;
        return v.TryGetInt64(out var n) ? n : 0;
    }

    internal static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>新公告 id：n + 12 位十六进制（与旧版一致）。</summary>
    internal static string NewNoticeId() => "n" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>UTF-16 长度截断，不把代理对切成半个字符（与旧 Clip 一致）。</summary>
    internal static string Clip(string text, int max)
    {
        if (text is null) return "";
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text.Substring(0, cut);
    }
}
