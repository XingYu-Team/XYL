// HttpJson.cs —— 平台路由共用的小工具：请求体 JSON 解析与统一错误响应（旧 Program.cs 同名语义）。
using System;
using System.Text.Json;
using System.Threading.Tasks;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

internal static class HttpJson
{
    /// <summary>解析 JSON 对象请求体；空体/非法 JSON/非对象返回 false。</summary>
    public static bool TryParseObject(string text, out JsonElement root)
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

    public static bool TryString(JsonElement obj, string key, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString() ?? "";
        return true;
    }

    public static bool TryTrue(JsonElement obj, string key)
        => obj.ValueKind == JsonValueKind.Object &&
           obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    public static Task BadRequestAsync(ReqCtx req, string message = "请求体不是合法 JSON 对象")
        => req.WriteErrorAsync(ErrorCodes.BadRequest, message, 400);

    public static Task UnauthorizedAsync(ReqCtx req)
        => req.WriteErrorAsync(ErrorCodes.Unauthorized, "token 缺失、格式错或已失效", 401);

    /// <summary>旧 Resp.NotFound 的 404 响应（JSON 信封）。</summary>
    public static Task NotFoundAsync(ReqCtx req)
        => req.WriteErrorAsync(ErrorCodes.NotFound, $"路径不存在: {req.Method} {req.Path}", 404);
}
