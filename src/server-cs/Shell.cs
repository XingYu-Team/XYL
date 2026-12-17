// Shell.cs —— 面板页面的统一外壳（header / 导航 / 卡片排版），避免每个功能自造样式
// 用法（功能模块内）：
//   r.Page("/admin/xxx", _ => Shell.Admin("标题", "/admin/xxx", body: "...", script: "...")); 
// 约定：body 里只用 /assets/panel.css 已有的 class（.card/.grid/.kv/.toolbar/.badge/...），
//       功能自定义样式请写在 head 参数里，不要改 panel.css（那是共享文件，会冲突）。
using System.Text;

namespace Xyl;

internal static class Shell
{
    /// <summary>HTML 文本转义（所有动态拼接的文本都必须过一遍）。</summary>
    internal static string Esc(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&#39;");
    }

    /// <summary>管理台页面：自动带动态导航（各功能注册的 Nav 项）。</summary>
    internal static string Admin(string title, string? activeHref, string body,
        string? head = null, string? script = null) =>
        Frame(title, "XYL 管理台", Features.NavHtml(activeHref), body, head, script);

    /// <summary>普通用户页面：导航只有"我的账号"。</summary>
    internal static string User(string title, string? activeHref, string body,
        string? head = null, string? script = null) =>
        Frame(title, "XYL", Features.NavHtml(activeHref), body, head, script);

    /// <summary>完全自定义导航（公开页面用）。navHtml 里放 &lt;a&gt; 元素。</summary>
    internal static string Custom(string title, string brand, string navHtml, string body,
        string? head = null, string? script = null) =>
        Frame(title, brand, navHtml, body, head, script);

    private static string Frame(string title, string brand, string navHtml, string body,
        string? head, string? script)
    {
        var sb = new StringBuilder(4096);
        sb.Append("<!doctype html>\n<html lang=\"zh-CN\">\n<head>\n<meta charset=\"utf-8\">\n");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n");
        sb.Append("<title>").Append(Esc(title)).Append("</title>\n");
        sb.Append("<link rel=\"stylesheet\" href=\"/assets/panel.css\">\n");
        if (!string.IsNullOrEmpty(head)) sb.Append(head).Append('\n');
        sb.Append("</head>\n<body>\n");
        sb.Append("<header><span class=\"brand\">").Append(Esc(brand)).Append("</span><nav>")
          .Append(navHtml).Append("</nav></header>\n");
        sb.Append("<main>\n").Append(body).Append("\n</main>\n");
        if (!string.IsNullOrEmpty(script)) sb.Append("<script>\n").Append(script).Append("\n</script>\n");
        // 导航「全部功能」下拉：独立第二个 <script> 块，不改变上面 script 参数的语义。
        // 任何页面（含没有分组导航的 /status、登录页）取不到元素都会整体 return，不报错。
        sb.Append("<script>\n").Append(NavScript).Append("\n</script>\n");
        sb.Append("</body>\n</html>");
        return sb.ToString();
    }

    /// <summary>
    /// 导航分组下拉脚本：ES5 写法（var / function，无箭头函数、无 let/const、无模板字符串），
    /// 以兼容 Win7 上的旧 Chromium。元素 id/class 与 Features.NavHtml 的输出契约绑定，勿改名。
    /// </summary>
    private const string NavScript = """
(function () {
    'use strict';
    var btn = document.getElementById('navAllBtn');
    var panel = document.getElementById('navAllPanel');
    var search = document.getElementById('navAllSearch');
    var empty = document.getElementById('navAllEmpty');
    if (!btn || !panel || !search || !empty) { return; }
    var wrap = btn.parentNode;

    function isOpen() { return !panel.classList.contains('hidden'); }
    function openPanel() {
        panel.classList.remove('hidden');
        btn.setAttribute('aria-expanded', 'true');
        if (search.focus) { search.focus(); }
        if (search.select) { search.select(); }
    }
    function closePanel() {
        panel.classList.add('hidden');
        btn.setAttribute('aria-expanded', 'false');
    }

    btn.addEventListener('click', function (e) {
        e.preventDefault();
        if (isOpen()) { closePanel(); } else { openPanel(); }
    });

    document.addEventListener('click', function (e) {
        if (!isOpen()) { return; }
        var t = e.target;
        if (wrap && wrap.contains && wrap.contains(t)) { return; }
        if (t && t.closest && t.closest('.nav-more')) { return; }
        closePanel();
    });

    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' || e.keyCode === 27) {
            if (isOpen()) { closePanel(); }
            return;
        }
        if ((e.ctrlKey || e.metaKey) && (e.key === 'k' || e.key === 'K')) {
            e.preventDefault();
            openPanel();
        }
    });

    search.addEventListener('input', function () {
        var q = (search.value || '').toLowerCase().trim();
        var groups = panel.querySelectorAll('.nav-group');
        var shown = 0;
        for (var i = 0; i < groups.length; i++) {
            var g = groups[i];
            if (q === '' || (g.textContent || '').toLowerCase().indexOf(q) >= 0) {
                g.classList.remove('hidden');
                shown++;
            } else {
                g.classList.add('hidden');
            }
        }
        if (shown === 0) { empty.classList.remove('hidden'); } else { empty.classList.add('hidden'); }
    });
})();
""";

    /// <summary>把 long 毫秒转成人类可读（"1.2s"/"340ms"）。</summary>
    internal static string Ms(long ms) => ms < 1000 ? ms + "ms" : Math.Round(ms / 1000.0, 1) + "s";

    /// <summary>把秒数转成 "1d02h03m04s" 风格。</summary>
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

    /// <summary>字节数转人类可读。</summary>
    internal static string Bytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return Math.Round(bytes / 1024.0, 1) + " KB";
        if (bytes < 1024L * 1024 * 1024) return Math.Round(bytes / 1048576.0, 1) + " MB";
        return Math.Round(bytes / 1073741824.0, 2) + " GB";
    }

    /// <summary>unix 秒 → 本地时间串（服务器本地时区）。</summary>
    internal static string Time(long unix) =>
        unix <= 0 ? "-" : DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
}
