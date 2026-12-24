// MetaRoutes.cs —— /api/v1/meta/* 协议面路由（platform·meta）
// /api/v1/meta/versions 走精确路由；/api/v1/meta/version/{id} 为路径参数端点，由 Pre 钩子处理。
// 语义：成功 {ok:true,data:…}；上游失败 502 UPSTREAM_ERROR；版本不存在 404 NOT_FOUND。
using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

internal sealed class MetaRoutes
{
    private const string VersionPrefix = "/api/v1/meta/version/";
    private readonly MetaService _meta;
    private readonly IAppConfig _config;

    public MetaRoutes(MetaService meta, IAppConfig config)
    {
        _meta = meta;
        _config = config;
    }

    public void Register(IPluginContext ctx)
    {
        ctx.Route("GET", "/api/v1/meta/versions", Versions);
    }

    /// <summary>Pre 钩子：处理 GET /api/v1/meta/version/{id}；非 GET 不接管（旧语义 404）。</summary>
    public async Task<bool> TryHandleVersionPreAsync(ReqCtx req)
    {
        var path = req.Path ?? "";
        if (!path.StartsWith(VersionPrefix, StringComparison.Ordinal)) return false;
        if (req.Method != "GET") return false;

        var id = path[VersionPrefix.Length..];
        var r = await _meta.GetVersionAsync(id);
        if (!r.Ok)
        {
            await req.WriteErrorAsync(r.ErrorCode, r.ErrorMessage, r.Status);
            return true;
        }
        JsonNode data;
        try { data = JsonNode.Parse(r.RawJson); }
        catch
        {
            await req.WriteErrorAsync(ErrorCodes.UpstreamError, $"版本 {id} 上游返回的不是合法 JSON", 502);
            return true;
        }
        await req.WriteOkAsync(data);
        return true;
    }

    private async Task Versions(ReqCtx req)
    {
        var origin = string.IsNullOrEmpty(_config.Origin)
            ? $"{req.Scheme}://{req.Host}"
            : _config.Origin;
        var r = await _meta.GetVersionsAsync(origin);
        if (!r.Ok)
        {
            await req.WriteErrorAsync(ErrorCodes.UpstreamError, r.ErrorMessage, 502);
            return;
        }
        await req.WriteOkAsync(r.Data);
    }
}
