// TemplateEngine.cs —— PanelCore 自带的小模板引擎（基础页自渲染用；宿主功能页走 T03 的 TemplateRenderer）。
// 语法：{{var}} 自动 HTML 转义；{{raw:var}} / {{raw var}} / {{{var}}} 原样输出；
//       {{> name}} 载入 wwwroot/partials/<name>.html 共享片段（仅本条为 PanelCore 扩展，不依赖宿主）。
using System.Text;
using System.Text.RegularExpressions;

namespace XingYu.Plugins.PanelCore;

/// <summary>极小模板渲染器：变量替换 + 共享 partial 包含；默认全转义，raw 才不转义。</summary>
internal sealed class TemplateEngine
{
    private static readonly Regex Token = new(@"\{\{\{([^{}]+?)\}\}\}|\{\{([^{}]+?)\}\}", RegexOptions.Compiled);
    private static readonly Regex PartialName = new("^[A-Za-z0-9_-]+$", RegexOptions.Compiled);
    private readonly Func<string, string?> _loadPartial;
    private const int MaxDepth = 8;

    public TemplateEngine(Func<string, string?> loadPartial)
    {
        _loadPartial = loadPartial ?? (_ => null);
    }

    /// <summary>渲染模板；模型缺失的变量按空串处理（与宿主 TemplateRenderer 语义一致）。</summary>
    public string Render(string template, IReadOnlyDictionary<string, string> model)
        => RenderCore(template, model, 0);

    private string RenderCore(string template, IReadOnlyDictionary<string, string> model, int depth)
    {
        if (string.IsNullOrEmpty(template)) return "";
        if (depth > MaxDepth) return "";
        return Token.Replace(template, m =>
        {
            var triple = m.Groups[1].Success;
            var expr = (triple ? m.Groups[1].Value : m.Groups[2].Value).Trim();
            if (expr.Length == 0) return "";

            if (!triple && expr[0] == '>')
            {
                var name = expr.Substring(1).Trim();
                if (name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 5);
                if (name.Length == 0 || !PartialName.IsMatch(name)) return "";
                var partial = _loadPartial(name);
                return partial == null ? "" : RenderCore(partial, model, depth + 1);
            }

            var raw = triple;
            if (!raw && expr.StartsWith("raw:", StringComparison.OrdinalIgnoreCase))
            {
                raw = true;
                expr = expr.Substring(4).Trim();
            }
            else if (!raw && expr.StartsWith("raw ", StringComparison.OrdinalIgnoreCase))
            {
                raw = true;
                expr = expr.Substring(4).Trim();
            }
            else if (!raw && expr.EndsWith("|raw", StringComparison.OrdinalIgnoreCase))
            {
                raw = true;
                expr = expr.Substring(0, expr.Length - 4).Trim();
            }

            model.TryGetValue(expr, out var value);
            value ??= "";
            return raw ? value : Escape(value);
        });
    }

    /// <summary>HTML 文本转义（与旧 Shell.Esc 一致：&amp; &lt; &gt; &quot; &#39;）。</summary>
    public static string Escape(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 16);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&#39;"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }
}
