// MetaModels.cs —— 下载内核的对外结果类型与缓存元信息。
// 本层不套信封、不写 HTTP 状态码；调用方（platform·meta）据 MetaOutcome 映射 200 / 404 / 502。
namespace XingYu.Downloads;

/// <summary>抓取结果的语义分类；由调用方翻译为信封与 HTTP 状态。</summary>
public enum MetaOutcome
{
    /// <summary>成功，Json 为可直接下发（已去除信封）的 JSON 原文。</summary>
    Ok = 0,
    /// <summary>版本不存在 / 版本 id 非法（映射 404 NOT_FOUND）。</summary>
    NotFound = 1,
    /// <summary>上游不可用或上游数据异常（映射 502 UPSTREAM_ERROR）。</summary>
    UpstreamError = 2,
}

/// <summary>
/// 一次 Mojang 元数据抓取的结果。成功时 Json 是**不含 {ok,data} 信封**的 JSON 原文：
/// 版本清单为已重写 url 的完整 manifest 对象；单版本为上游 version json 原文。
/// </summary>
public sealed class MetaFetchResult
{
    public MetaOutcome Outcome { get; private init; }

    /// <summary>成功时为上游 JSON 原文；失败时为 null。</summary>
    public string Json { get; private init; }

    /// <summary>失败原因（给调用方拼错误消息）；成功时为空串。</summary>
    public string Message { get; private init; } = "";

    public bool IsOk => Outcome == MetaOutcome.Ok;

    /// <summary>建议的 HTTP 状态：Ok=200 / NotFound=404 / UpstreamError=502。</summary>
    public int SuggestedStatus => Outcome switch
    {
        MetaOutcome.Ok => 200,
        MetaOutcome.NotFound => 404,
        _ => 502,
    };

    /// <summary>建议的错误码：Ok="" / NotFound="NOT_FOUND" / UpstreamError="UPSTREAM_ERROR"。</summary>
    public string SuggestedErrorCode => Outcome switch
    {
        MetaOutcome.Ok => "",
        MetaOutcome.NotFound => "NOT_FOUND",
        _ => "UPSTREAM_ERROR",
    };

    public static MetaFetchResult Ok(string json) =>
        new() { Outcome = MetaOutcome.Ok, Json = json, Message = "" };

    public static MetaFetchResult NotFound(string message) =>
        new() { Outcome = MetaOutcome.NotFound, Json = null, Message = message ?? "" };

    public static MetaFetchResult UpstreamError(string message) =>
        new() { Outcome = MetaOutcome.UpstreamError, Json = null, Message = message ?? "" };
}

/// <summary>cache/ 里的一个单版本缓存文件（version_{id}.json）。</summary>
public sealed record MetaCacheEntry(string Id, long Bytes, long MtimeUnix);

/// <summary>缓存总览：面板 cache 页、管理台统计与预热/删除共用。</summary>
public sealed class MetaCacheInfo
{
    /// <summary>已缓存的单版本条目（按 mtime 新 → 旧、再按 id 排序）。</summary>
    public IReadOnlyList<MetaCacheEntry> Versions { get; init; } = Array.Empty<MetaCacheEntry>();

    /// <summary>已缓存的单版本数量（不含 version_manifest.json）。</summary>
    public int VersionCount => Versions.Count;

    /// <summary>cache/ 下全部 *.json 的字节数（含 manifest）。</summary>
    public long CacheBytes { get; init; }

    /// <summary>version_manifest.json 是否已落盘。</summary>
    public bool ManifestCached { get; init; }

    /// <summary>manifest 缓存年龄（秒）；未缓存为 -1。</summary>
    public long ManifestAgeSeconds { get; init; } = -1;

    /// <summary>manifest 文件字节数；未缓存为 0。</summary>
    public long ManifestBytes { get; init; }

    /// <summary>manifest 内 versions 数组长度；取不到为 0。</summary>
    public int ManifestVersionCount { get; init; }
}

/// <summary>下载内核日志级别（由宿主决定接到 ILog 的哪一级）。</summary>
public enum MetaLogLevel
{
    Info = 0,
    Warn = 1,
    Error = 2,
}
