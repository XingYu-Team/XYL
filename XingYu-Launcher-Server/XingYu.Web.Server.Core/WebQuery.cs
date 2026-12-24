// WebQuery.cs —— query string 解析（name → value，UTF-8 百分号解码，'+' 视为空格）。
using System.Text;

namespace XingYu.Web.Server.Core;

/// <summary>把原始 query（不含前导 '?'）解析成字典。重复键按 "," 合并（对齐旧 StringValues 语义）。</summary>
public static class WebQuery
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static IReadOnlyDictionary<string, string> Parse(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query)) return result;
        var s = query[0] == '?' ? query[1..] : query;
        if (s.Length == 0) return result;

        foreach (var part in s.Split('&'))
        {
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            var rawKey = eq < 0 ? part : part[..eq];
            var rawValue = eq < 0 ? "" : part[(eq + 1)..];
            var key = Decode(rawKey);
            var value = Decode(rawValue);
            if (result.TryGetValue(key, out var existing))
            {
                result[key] = existing + "," + value;
            }
            else
            {
                result[key] = value;
            }
        }
        return result;
    }

    /// <summary>百分号解码（'+' → 空格；非法转义按字面保留）。</summary>
    public static string Decode(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.IndexOf('%') < 0 && text.IndexOf('+') < 0) return text;
        var bytes = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '+')
            {
                bytes.Add((byte)' ');
            }
            else if (c == '%' && i + 2 < text.Length && TryHex(text[i + 1], out var hi) && TryHex(text[i + 2], out var lo))
            {
                bytes.Add((byte)((hi << 4) | lo));
                i += 2;
            }
            else
            {
                var chunk = text[i].ToString();
                bytes.AddRange(Utf8NoBom.GetBytes(chunk));
            }
        }
        return Utf8NoBom.GetString(bytes.ToArray());
    }

    private static bool TryHex(char c, out int value)
    {
        if (c >= '0' && c <= '9') { value = c - '0'; return true; }
        if (c >= 'a' && c <= 'f') { value = c - 'a' + 10; return true; }
        if (c >= 'A' && c <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }
}
