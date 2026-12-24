// PanelAssets.cs —— PanelCore 资产定位与枚举：wwwroot（AppContext.BaseDirectory/wwwroot）与各插件包目录
// （Resolve<IPluginCatalog>().Find(id).RootDirectory 的 pages/ 与 lib/），只登记静态文件，按精确路径注册路由。
using XingYu.Sdk;

namespace XingYu.Plugins.PanelCore;

/// <summary>一个可经 /panel/asset/{owner}/{file} 提供的静态资产。</summary>
internal sealed class PanelAsset
{
    public string UrlPath { get; }
    public string FullPath { get; }
    public string ContentType { get; }

    public PanelAsset(string urlPath, string fullPath, string contentType)
    {
        UrlPath = urlPath;
        FullPath = fullPath;
        ContentType = contentType;
    }
}

/// <summary>定位 wwwroot / 插件目录，并枚举（只读）可服务的静态资产。</summary>
internal sealed class AssetCatalog
{
    private static readonly HashSet<string> WwwRootExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".css", ".js", ".png", ".svg", ".ico", ".jpg", ".jpeg", ".gif", ".webp", ".woff", ".woff2", ".ttf", ".map",
    };

    private static readonly HashSet<string> PluginExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".css", ".js", ".png", ".svg", ".ico", ".jpg", ".jpeg", ".gif", ".webp", ".woff", ".woff2", ".ttf", ".map",
    };

    private readonly IPluginContext _ctx;

    /// <summary>wwwroot 根目录（发布布局：AppContext.BaseDirectory/wwwroot）。</summary>
    public string WwwRoot { get; }

    /// <summary>共享 partial 目录（wwwroot/partials，服务端包含用，不对外注册）。</summary>
    public string PartialDir => Path.Combine(WwwRoot, "partials");

    /// <summary>PanelCore 自己的 pages 目录（插件包内 pages/）。</summary>
    public string PagesDir { get; }

    public AssetCatalog(IPluginContext ctx)
    {
        _ctx = ctx;
        WwwRoot = LocateWwwRoot();
        PagesDir = Path.Combine(LocatePluginRoot(ctx), "pages");
    }

    private static string LocateWwwRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "wwwroot"),
            Path.Combine(baseDir, "XingYu.Web.wwwroot"),
        };
        foreach (var c in candidates)
        {
            if (Directory.Exists(c)) return c;
        }
        return candidates[0];
    }

    private static string LocatePluginRoot(IPluginContext ctx)
    {
        var candidates = new List<string>();
        try
        {
            var info = ctx.Resolve<IPluginCatalog>()?.Find("panelcore");
            if (info != null && !string.IsNullOrWhiteSpace(info.RootDirectory)) candidates.Add(info.RootDirectory);
        }
        catch
        {
            // 宿主服务尚未就绪：退回程序集所在目录（发布形态 plugins/panelcore/）。
        }
        var asmDir = Path.GetDirectoryName(typeof(AssetCatalog).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(asmDir)) candidates.Add(asmDir);
        foreach (var c in candidates)
        {
            if (Directory.Exists(Path.Combine(c, "pages"))) return c;
        }
        return candidates.Count > 0 ? candidates[0] : AppContext.BaseDirectory;
    }

    /// <summary>枚举全部已登记资产（wwwroot + 各插件包 pages/ 与 lib/ 下的静态文件）；同 URL 只取先出现者。</summary>
    public IReadOnlyList<PanelAsset> Discover()
    {
        var map = new Dictionary<string, PanelAsset>(StringComparer.Ordinal);

        // 1) wwwroot：全局共享资产（partials 为服务端片段，不对外；点前缀/隐藏目录忽略）
        if (Directory.Exists(WwwRoot))
        {
            foreach (var file in SafeEnumerate(WwwRoot))
            {
                var rel = Path.GetRelativePath(WwwRoot, file).Replace('\\', '/');
                if (rel.StartsWith("partials/", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsIgnoredRelative(rel)) continue;
                if (!WwwRootExtensions.Contains(Path.GetExtension(file))) continue;
                Add(map, "wwwroot", rel, file);
            }
        }

        // 2) 各插件包：仅 pages/ 与 lib/ 下的静态资产（绝不服务 Main.dll / manifest.json / 数据文件）
        IReadOnlyList<PluginInfo> plugins;
        try
        {
            plugins = _ctx.Resolve<IPluginCatalog>()?.GetAll() ?? Array.Empty<PluginInfo>();
        }
        catch
        {
            plugins = Array.Empty<PluginInfo>();
        }
        foreach (var p in plugins)
        {
            if (p == null || string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.RootDirectory)) continue;
            foreach (var sub in new[] { "pages", "lib" })
            {
                var dir = Path.Combine(p.RootDirectory, sub);
                if (!Directory.Exists(dir)) continue;
                foreach (var file in SafeEnumerate(dir))
                {
                    var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
                    if (IsIgnoredRelative(rel)) continue;
                    if (!PluginExtensions.Contains(Path.GetExtension(file))) continue;
                    Add(map, p.Id, sub + "/" + rel, file);
                }
            }
        }

        return map.Values.ToList();
    }

    private static void Add(Dictionary<string, PanelAsset> map, string owner, string relative, string fullPath)
    {
        var url = "/panel/asset/" + owner + "/" + relative;
        if (map.ContainsKey(url)) return;
        map[url] = new PanelAsset(url, fullPath, ContentTypeOf(fullPath));
    }

    private static bool IsIgnoredRelative(string rel)
    {
        var parts = rel.Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.StartsWith(".")) return true;
        }
        return false;
    }

    private static IEnumerable<string> SafeEnumerate(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    internal static string ContentTypeOf(string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".css": return "text/css; charset=utf-8";
            case ".js": return "application/javascript; charset=utf-8";
            case ".json":
            case ".map": return "application/json; charset=utf-8";
            case ".html": return "text/html; charset=utf-8";
            case ".png": return "image/png";
            case ".svg": return "image/svg+xml";
            case ".ico": return "image/x-icon";
            case ".jpg":
            case ".jpeg": return "image/jpeg";
            case ".gif": return "image/gif";
            case ".webp": return "image/webp";
            case ".woff": return "font/woff";
            case ".woff2": return "font/woff2";
            case ".ttf": return "font/ttf";
            default: return "application/octet-stream";
        }
    }
}
