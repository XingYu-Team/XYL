// MojangMetaOptions.cs —— 下载内核的可配参数（超时、缓存 TTL、URL 重写基址、正文上限）。
namespace XingYu.Downloads;

/// <summary>Mojang 元数据抓取内核的配置。默认值对齐旧 Meta.cs（Win7 可用的 TLS 1.2、10 分钟 manifest TTL、8MB 上限）。</summary>
public sealed class MojangMetaOptions
{
    /// <summary>上游版本清单地址。</summary>
    public string ManifestUrl { get; set; } = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    /// <summary>
    /// 本服务对外基址（如 http://127.0.0.1:7010），用于把 versions[].url 重写为
    /// {Origin}{VersionPathPrefix}{id}。末尾斜杠会被去掉；必须非空，否则重写结果不可用。
    /// </summary>
    public string Origin { get; set; } = "http://127.0.0.1:7010";

    /// <summary>版本详情路径前缀（必须以 / 开头、以 / 结尾）。</summary>
    public string VersionPathPrefix { get; set; } = "/api/v1/meta/version/";

    /// <summary>单次上游请求总超时（默认 30s；旧版 HttpClient.Timeout）。</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>建连超时（默认 15s；旧版 ConnectTimeout）。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>manifest 缓存有效期（内存与文件共用，默认 10 分钟）。</summary>
    public TimeSpan ManifestTtl { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>单个上游 JSON 正文的字节上限（默认 8MB，防止上游异常撑爆内存）。</summary>
    public long MaxJsonBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>UA；保持旧版前缀 / 主版本号。</summary>
    public string UserAgent { get; set; } = "XYL-Server/0.2";
}
