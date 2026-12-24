// TemplateRenderer.cs —— 面板模板最小渲染器：{{var}} HTML 转义、{{raw:var}} 原样、未知变量为空。
// 单次扫描，不做递归展开与 include；供宿主（Plugin.System）渲染插件 pages/*.html 使用。
using System.Text;
using XingYu.Sdk;

namespace XingYu.Core.Sdk;

/// <summary>模板渲染：{{var}} 转义、{{raw:var}} 不转义、未知变量→空串（05 §2 / 附录 D）。</summary>
public static class TemplateRenderer
{
    /// <summary>用 PageData.Vars 渲染。</summary>
    public static string Render(string template, PageData data) =>
        Render(template, data is null ? null : (IReadOnlyDictionary<string, string>)data.Vars);

    /// <summary>用变量表渲染；template 为空返回空串。</summary>
    public static string Render(string template, IReadOnlyDictionary<string, string> vars)
    {
        if (string.IsNullOrEmpty(template)) return string.Empty;
        var sb = new StringBuilder(template.Length + 64);
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0)
            {
                sb.Append(template, i, template.Length - i);
                break;
            }
            sb.Append(template, i, open - i);
            var close = template.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                // 未闭合占位符原样保留，便于发现模板错误。
                sb.Append(template, open, template.Length - open);
                break;
            }
            var token = template.Substring(open + 2, close - open - 2).Trim();
            sb.Append(Resolve(token, vars));
            i = close + 2;
        }
        return sb.ToString();
    }

    private static string Resolve(string token, IReadOnlyDictionary<string, string> vars)
    {
        if (token.Length == 0) return string.Empty;
        var raw = false;
        if (token.StartsWith("raw:", StringComparison.OrdinalIgnoreCase))
        {
            raw = true;
            token = token.Substring(4).Trim();
        }
        var value = Lookup(vars, token) ?? string.Empty;
        return raw ? value : EscapeHtml(value);
    }

    private static string Lookup(IReadOnlyDictionary<string, string> vars, string key)
    {
        if (vars is null || string.IsNullOrEmpty(key)) return null;
        if (vars.TryGetValue(key, out var value)) return value;
        // 容忍大小写差异（模板作者与变量名大小写不一致时仍能取到）。
        foreach (var kv in vars)
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return null;
    }

    /// <summary>HTML 转义（与旧版 Shell.Esc 同规则：&amp; &lt; &gt; &quot; &#39;）。</summary>
    public static string EscapeHtml(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&#39;");
    }
}
