// Json.cs —— JSON 与响应信封辅助：UTF-8 无 BOM、中文不转义、统一信封。
// 只提供 BCL + System.Text.Json 能力，不引用任何 Web 框架（D5）。
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace XingYu.Core.Sdk;

/// <summary>JSON 统一出口：序列化、反序列化、信封与 UTF-8 无 BOM 编解码。</summary>
public static class Json
{
    /// <summary>UTF-8 无 BOM（04 §1：所有落盘文件与响应均用它）。</summary>
    public static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>
    /// 序列化选项：中文不转义（贴近旧版原文透传）、属性名默认 camelCase、
    /// 反序列化大小写不敏感（容忍旧文件字段大小写差异）。
    /// </summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>缩进输出（配置文件、人读场景）。</summary>
    public static readonly JsonSerializerOptions Indented = new(Options)
    {
        WriteIndented = true,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static string SerializeIndented<T>(T value) => JsonSerializer.Serialize(value, Indented);

    public static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>安全反序列化：失败不抛，返回 false 并给出错误文本（供坏文件隔离判断）。</summary>
    public static bool TryDeserialize<T>(string json, out T value, out string error)
    {
        value = default;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "内容为空";
            return false;
        }
        try
        {
            value = JsonSerializer.Deserialize<T>(json, Options);
            if (value is null)
            {
                error = "内容为 null";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>解析为 JsonDocument；失败返回 null 并给出错误文本。</summary>
    public static JsonDocument TryParse(string json, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "内容为空";
            return null;
        }
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>成功信封：{"ok":true,"data":…}（03 §1 冻结）。</summary>
    public static string Ok(object data = null) => Serialize(new { ok = true, data });

    /// <summary>错误信封：{"ok":false,"error":{"code","message"}}（03 §1 冻结）。</summary>
    public static string Error(string code, string message) =>
        Serialize(new { ok = false, error = new { code, message } });

    /// <summary>UTF-8 无 BOM 编码。</summary>
    public static byte[] ToUtf8(string text) => Utf8NoBom.GetBytes(text ?? string.Empty);

    /// <summary>UTF-8 解码（容忍 BOM：旧文件或外部编辑器可能带 BOM）。</summary>
    public static string FromUtf8(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0) return string.Empty;
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Utf8NoBom.GetString(bytes, start, bytes.Length - start);
    }
}
