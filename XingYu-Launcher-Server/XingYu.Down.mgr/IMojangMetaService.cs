// IMojangMetaService.cs —— 下载内核对外契约（platform·meta 经 Resolve 取；拟镜像进 XingYu.Sdk）。
namespace XingYu.Downloads;

/// <summary>
/// Mojang 元数据抓取与缓存服务。只负责抓取/缓存/解析/URL 重写，不套信封、不注册路由：
/// platform 插件负责 /api/v1/meta/* 协议面与 502/404 映射（见 MetaFetchResult.Suggested*）。
/// </summary>
public interface IMojangMetaService
{
    /// <summary>
    /// 拉取版本清单并把每个 versions[].url 重写为 {Origin}/api/v1/meta/version/{id}。
    /// 成功 Json=重写后的完整 manifest 原文（顺序与 latest 等其余字段原样）；不含信封。
    /// 上游失败或格式异常 → UpstreamError。
    /// </summary>
    Task<MetaFetchResult> GetVersionsAsync(CancellationToken ct = default);

    /// <summary>
    /// 拉取单个 version json：先查 cache/version_{id}.json（坏文件隔离后回源），再按 manifest 找上游 url，
    /// 成功后永久缓存。成功 Json=上游原文；id 非法/不在 manifest → NotFound；上游失败 → UpstreamError。
    /// </summary>
    Task<MetaFetchResult> GetVersionAsync(string id, CancellationToken ct = default);

    /// <summary>缓存总览（单版本列表、字节数、manifest 状态），给 cache 页与管理台统计用。</summary>
    Task<MetaCacheInfo> GetCacheInfoAsync(CancellationToken ct = default);

    /// <summary>删除单个版本缓存；id 非法或文件不存在返回 false。返回是否真的删掉。</summary>
    Task<bool> DeleteCachedVersionAsync(string id, CancellationToken ct = default);
}
