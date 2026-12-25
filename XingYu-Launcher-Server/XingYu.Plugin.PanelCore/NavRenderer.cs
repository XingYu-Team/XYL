// NavRenderer.cs —— 导航渲染：固定入口（总览 / 全部功能▾ / 插件 / 我的账号）+ 插件经 INavCatalog 申报的分组。
// 分组规则沿用旧版观感：旧 7 组保持原顺序，其它插件自定义组按首次出现顺序，未填分组（或组名即「其他」）进「其他」兜底。
using System.Text;
using XingYu.Sdk;

namespace XingYu.Plugins.PanelCore;

/// <summary>导航 HTML 生成（服务端，PanelCore 基础页与 /panel/nav 共用同一份归一化数据）。</summary>
internal static class NavRenderer
{
    /// <summary>旧版 7 个分组（初始申报值），仅决定下拉里的展示顺序。</summary>
    private static readonly string[] PreferredGroups =
    {
        "账号与访问", "数据与备份", "内容与皮肤", "观测", "运维", "安全", "工具",
    };

    /// <summary>固定入口（不申报、不出现在 item 列表里）。第一个固定项后面插入「全部功能」下拉。</summary>
    internal static readonly (string Href, string Label)[] Fixed =
    {
        ("/admin", "总览"),
        ("/admin/plugins", "插件"),
        ("/user", "我的账号"),
    };

    private const string FallbackGroup = "其他";

    /// <summary>取归一化导航项：忽略 null/空 href，去掉固定入口路径，按 href 去重（保留先出现者）。</summary>
    internal static IReadOnlyList<NavItem> GetItems(IPluginContext ctx)
    {
        IReadOnlyList<NavItem> raw;
        try
        {
            raw = ctx.Resolve<INavCatalog>()?.GetAll() ?? Array.Empty<NavItem>();
        }
        catch
        {
            raw = Array.Empty<NavItem>();
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<NavItem>();
        foreach (var item in raw)
        {
            if (item == null) continue;
            var href = item.Href ?? "";
            if (string.IsNullOrWhiteSpace(href)) continue;
            if (href == "/admin" || href == "/admin/plugins") continue;
            if (!seen.Add(href)) continue;
            list.Add(item);
        }
        return list;
    }

    /// <summary>把导航项分组成「组标题 + 项」；顺序与旧版一致。</summary>
    internal static List<KeyValuePair<string, List<NavItem>>> Group(IReadOnlyList<NavItem> items)
    {
        var titles = new List<string>();
        foreach (var known in PreferredGroups)
        {
            if (items.Any(i => GroupOf(i) == known)) titles.Add(known);
        }
        foreach (var i in items)
        {
            var g = GroupOf(i);
            if (g != FallbackGroup && !titles.Contains(g)) titles.Add(g);
        }
        if (items.Any(i => GroupOf(i) == FallbackGroup)) titles.Add(FallbackGroup);

        var result = new List<KeyValuePair<string, List<NavItem>>>(titles.Count);
        foreach (var title in titles)
        {
            var group = items.Where(i => GroupOf(i) == title).ToList();
            if (group.Count > 0) result.Add(new KeyValuePair<string, List<NavItem>>(title, group));
        }
        return result;
    }

    private static string GroupOf(NavItem item)
    {
        var g = (item.Group ?? "").Trim();
        return g.Length == 0 ? FallbackGroup : g;
    }

    /// <summary>管理台导航（/admin 页面、含 /admin/plugins 固定入口）。</summary>
    public static string AdminNav(IPluginContext ctx, string activeHref)
    {
        var items = GetItems(ctx);
        var groups = Group(items);
        var sb = new StringBuilder(8192);

        sb.Append("<a href=\"/admin\"");
        if (activeHref == "/admin") sb.Append(" class=\"active\"");
        sb.Append(">总览</a>");

        sb.Append("<div class=\"nav-more\">");
        sb.Append("<button type=\"button\" class=\"nav-more-btn\" id=\"navAllBtn\" aria-expanded=\"false\">")
          .Append("全部功能 <span class=\"caret\">&#9662;</span>")
          .Append("<span class=\"nav-count\">").Append(items.Count).Append("</span></button>");
        sb.Append("<div class=\"nav-more-panel hidden\" id=\"navAllPanel\">");
        sb.Append("<input type=\"search\" id=\"navAllSearch\" class=\"nav-more-search\" ")
          .Append("placeholder=\"搜索功能（Ctrl+K）\" autocomplete=\"off\">");
        sb.Append("<div class=\"nav-more-list\" id=\"navAllList\">");

        foreach (var g in groups)
        {
            AppendGroup(sb, g.Key, g.Value, activeHref);
        }
        sb.Append("<div class=\"nav-more-empty hidden\" id=\"navAllEmpty\">没有匹配的功能</div>");
        sb.Append("</div></div></div>");

        sb.Append("<a href=\"/admin/plugins\"");
        if (activeHref == "/admin/plugins") sb.Append(" class=\"active\"");
        sb.Append(">插件</a>");

        sb.Append("<a href=\"/user\"");
        if (activeHref == "/user") sb.Append(" class=\"active\"");
        sb.Append(">我的账号</a>");
        return sb.ToString();
    }

    /// <summary>登录页导航（旧语义：登录 / 我的账号）。</summary>
    public static string LoginNav() =>
        "<a href=\"/auth/login\" class=\"active\">登录</a><a href=\"/user\">我的账号</a>";

    /// <summary>用户自助页导航（玩家个人中心：我的账号 / 我的消息 / 我的皮肤 / 公告 / 服务状态 / 管理台）。</summary>
    public static string UserNav(string activeHref)
    {
        var links = new[]
        {
            ("/user", "我的账号"),
            ("/user/messages", "我的消息"),
            ("/user/skin", "我的皮肤"),
            ("/notice", "公告"),
            ("/status", "服务状态"),
            ("/admin", "管理台"),
        };
        var sb = new StringBuilder(256);
        foreach (var (href, label) in links)
        {
            sb.Append("<a href=\"").Append(href).Append('"');
            if (activeHref == href) sb.Append(" class=\"active\"");
            sb.Append('>').Append(label).Append("</a>");
        }
        return sb.ToString();
    }

    private static void AppendGroup(StringBuilder sb, string title, List<NavItem> items, string activeHref)
    {
        sb.Append("<div class=\"nav-group\"><div class=\"nav-group-title\">")
          .Append(TemplateEngine.Escape(title))
          .Append("</div><div class=\"nav-group-links\">");
        foreach (var item in items)
        {
            var href = item.Href ?? "";
            sb.Append("<a href=\"").Append(TemplateEngine.Escape(href)).Append('"');
            // 固定入口路径不会出现在 items（GetItems 已剔除），所以这里不会与「总览」等重复 active。
            if (href == activeHref) sb.Append(" class=\"active\"");
            sb.Append('>').Append(TemplateEngine.Escape(item.Label ?? "")).Append("</a>");
        }
        sb.Append("</div></div>");
    }
}
