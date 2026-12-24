// ILoginRateLimiter.cs —— 登录失败限流接口：实现 SDK 的 IRateLimiter（App 注册为宿主服务）+ Web 管线所需的守卫方法。
namespace XingYu.Web.Server.Core;

/// <summary>
/// 登录失败限流器（G5b：桶状态可落盘 ratelimit.json）。
/// 继承 SDK 的 <see cref="XingYu.Sdk.IRateLimiter"/>：feat.security 经 Resolve 读取 MaxFailures/WindowSeconds/ActiveBuckets 并 Configure。
/// Pre 阶段只读判断（<see cref="BlockRemaining"/>），响应完成后记账（<see cref="RecordOutcome"/>）；
/// 429 响应由管线写出（Retry-After；/api/v1/* 为信封 code=RATE_LIMITED，/api/yggdrasil/* 为原生 Yggdrasil 错误体），限流器只负责决策与状态。
/// </summary>
public interface ILoginRateLimiter : XingYu.Sdk.IRateLimiter
{
    /// <summary>当前生效的配置快照（只读副本）。</summary>
    RateLimitOptions Options { get; }

    /// <summary>剩余冷却秒数；0 表示未拦截（顺带清理过期项）。</summary>
    int BlockRemaining(string clientIp);

    /// <summary>记录一次被拦截的请求（用于 /admin/security 展示，最多保留 MaxRecent 条）。</summary>
    void RecordBlocked(string clientIp, string path, int waitSec);

    /// <summary>
    /// 响应完成后的记账（R1：状态 >= 400 且 != 429 计失败；<400 清空该 IP 的失败与冷却；429 不做任何变更）。
    /// 任何异常自吞，绝不影响已写出的响应。
    /// </summary>
    void RecordOutcome(string clientIp, string path, int status);

    /// <summary>
    /// 运行期调整阈值（null = 保持当前值）；成功即清空全部计数与冷却表。
    /// 参数非法（failLimit 不在 1-100 / windowSec 不在 10-3600）返回 false 并给出中文原因。
    /// </summary>
    bool TryConfigure(int? failLimit, int? windowSec, out string error);

    /// <summary>清空全部计数与冷却表（保留配置）。</summary>
    void Reset();

    /// <summary>读一份状态快照（recent 为新 → 旧）。</summary>
    RateLimitSnapshot Snapshot();

    /// <summary>立即把桶状态落盘（失败不抛异常）。</summary>
    void Save();
}

/// <summary>限流状态摘要（供 /admin/security 展示），字段沿用旧 LimitState（去掉 enabled——SDK 契约无此开关）。</summary>
public sealed class RateLimitState
{
    public int FailLimit { get; set; }
    public int WindowSec { get; set; }
    public int TrackedIps { get; set; }
    public int BlockedNow { get; set; }
}

/// <summary>一条被拦截的请求（字段沿用旧 BlockedHit；At 为 unix 秒）。</summary>
public sealed class BlockedHit
{
    public long At { get; set; }
    public string Ip { get; set; } = "";
    public string Path { get; set; } = "";
    public int RetryAfterSec { get; set; }
}

/// <summary>限流状态快照：当前配置摘要 + 最近拦截记录（新 → 旧）。</summary>
public sealed class RateLimitSnapshot
{
    public RateLimitState State { get; set; } = new();
    public IReadOnlyList<BlockedHit> Recent { get; set; } = Array.Empty<BlockedHit>();
}
