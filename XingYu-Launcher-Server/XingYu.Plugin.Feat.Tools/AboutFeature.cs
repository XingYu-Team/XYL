// AboutFeature.cs —— 功能 about：关于（GET /admin/about + GET /api/v1/admin/about，需管理员 Bearer）。
// 构建期信息全部在本进程内采集（不联网、不读外部资源）；页面为静态壳 + 前端凭管理员令牌拉接口填充。
using System.Reflection;
using System.Runtime.InteropServices;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Tools;

internal sealed class AboutFeature
{
    private const string PagePath = "/admin/about";
    private const string ApiPath = "/api/v1/admin/about";

    private const string ServerName = "XYL";
    private const string Tagline = "Minecraft 外置登录服务端（Yggdrasil / authlib-injector）+ 内置管理面板";
    private const string YggdrasilPrefix = "/api/yggdrasil/";

    private static readonly (string Path, string Desc)[] DocsIndex =
    {
        ("docs/API.md", "接口契约"),
        ("docs/SECURITY.md", "安全与部署"),
        ("docs/PANEL.md", "面板模块机制"),
        ("docs/HANDOFF.md", "进度交接"),
        ("docs/PITFALLS.md", "踩坑记录"),
    };

    private sealed record BuildInfo(string AssemblyVersion, long BuildTime, string Framework, string Os, string Arch);

    private static readonly Lazy<BuildInfo> Build = new(ReadBuild, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly IPluginContext _ctx;

    internal AboutFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Feature("about", "关于", PagePath);
        _ctx.Nav("工具", PagePath, "关于");
        var model = new PageData();
        model.Vars["version"] = _ctx.Config.Version;
        _ctx.Page(PagePath, "about", model);
        _ctx.Route("GET", ApiPath, AboutApiAsync);
    }

    /// <summary>读构建期信息；每一段独立 try/catch，取不到退回 "-" / 0，绝不让关于页 500。</summary>
    private static BuildInfo ReadBuild()
    {
        var asm = typeof(ToolsPlugin).Assembly;

        var assemblyVersion = "-";
        try { assemblyVersion = asm.GetName().Version?.ToString() ?? "-"; }
        catch { assemblyVersion = "-"; }

        long buildTime = 0;
        try
        {
            var location = asm.Location;
            if (!string.IsNullOrEmpty(location) && File.Exists(location))
            {
                var utc = DateTime.SpecifyKind(File.GetLastWriteTimeUtc(location), DateTimeKind.Utc);
                buildTime = new DateTimeOffset(utc).ToUnixTimeSeconds();
            }
        }
        catch { buildTime = 0; }

        var framework = "-";
        try { framework = RuntimeInformation.FrameworkDescription; } catch { framework = "-"; }

        var os = "-";
        try { os = RuntimeInformation.OSDescription; } catch { os = "-"; }

        var arch = "-";
        try { arch = RuntimeInformation.ProcessArchitecture.ToString(); } catch { arch = "-"; }

        return new BuildInfo(assemblyVersion, buildTime, framework, os, arch);
    }

    /// <summary>GET /api/v1/admin/about —— 字段名是 B 级契约（手工展开成小写驼峰）。</summary>
    private async Task AboutApiAsync(ReqCtx req)
    {
        if (!await ToolsCommon.RequireAdminAsync(req, _ctx)) return;

        try
        {
            var b = Build.Value;
            var now = ToolsCommon.Now();
            var cfg = _ctx.Config;
            var uptime = ToolsCommon.Uptime(cfg.StartedAt, now);
            var features = await ToolsCommon.GetFeatureItemsAsync(req, _ctx).ConfigureAwait(false);
            var items = features.Select(f => new { id = f.Id, title = f.Title }).ToArray();

            await req.WriteOkAsync(new
            {
                name = ServerName,
                tagline = Tagline,
                serverVersion = cfg.Version,
                assemblyVersion = b.AssemblyVersion,
                buildTime = b.BuildTime,
                framework = b.Framework,
                os = b.Os,
                arch = b.Arch,
                processId = Environment.ProcessId,
                startedAt = cfg.StartedAt.ToUnixTimeSeconds(),
                uptimeSec = uptime,
                features = new { count = items.Length, items },
                endpoints = new
                {
                    yggdrasil = YggdrasilPrefix,
                    ali = YggdrasilPrefix,
                    health = "/api/v1/health",
                    status = "/status",
                    notice = "/notice",
                },
                docs = DocsIndex.Select(x => new { path = x.Path, desc = x.Desc }).ToArray(),
            });
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error("关于页采集信息失败: " + ex.Message);
            await req.WriteErrorAsync(ErrorCodes.Internal, "构建信息采集失败", 500);
        }
    }
}
