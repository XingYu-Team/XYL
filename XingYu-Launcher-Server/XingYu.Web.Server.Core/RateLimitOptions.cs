// RateLimitOptions.cs —— 登录失败限流的阈值与受保护路径（R1 恢复旧版：4 条路径、>=400 且 !=429 计失败）。
namespace XingYu.Web.Server.Core;

/// <summary>
/// 登录失败限流配置。默认 5 次 / 60 秒；对 4 条登录/改密路径的 POST 生效（共用一个桶，按 IP 分桶）：
/// /api/v1/auth/login、/api/v1/admin/login、/api/yggdrasil/authserver/authenticate、/api/v1/user/password。
/// 失败判定 = 响应状态 >= 400 且 != 429（401/403/400/500 等均计）；成功（<400）清桶。
/// 阈值运行期可调（failLimit 1-100、windowSec 10-3600），调整后清空全部计数。
/// </summary>
public sealed class RateLimitOptions
{
    /// <summary>窗口内失败次数阈值（默认 5，合法 1-100）。</summary>
    public int FailLimit { get; set; } = 5;

    /// <summary>统计窗口 / 冷却秒数（默认 60，合法 10-3600）。</summary>
    public int WindowSec { get; set; } = 60;

    /// <summary>最多跟踪的 IP 数（默认 2000，超出按最旧失败淘汰，防伪造来源撑爆内存）。</summary>
    public int MaxTrackedIps { get; set; } = 2000;

    /// <summary>最近被拦截请求的记录条数（默认 20）。</summary>
    public int MaxRecent { get; set; } = 20;

    /// <summary>桶状态落盘文件（exe 同级 ratelimit.json；可删，删了回退内存语义）。</summary>
    public string StatePath { get; set; } = "ratelimit.json";

    /// <summary>受保护路径（R1 恢复旧版 LoginGuard 四条，共用一个桶；方法必须是 POST）。</summary>
    public static readonly IReadOnlyList<string> GuardedPaths = new[]
    {
        "/api/v1/auth/login",
        "/api/v1/admin/login",
        "/api/yggdrasil/authserver/authenticate",
        "/api/v1/user/password",
    };

    /// <summary>该请求是否需要经过限流守卫（仅受保护路径的 POST）。</summary>
    public static bool IsGuarded(string method, string path)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)) return false;
        for (var i = 0; i < GuardedPaths.Count; i++)
        {
            if (string.Equals(GuardedPaths[i], path, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
