// TrustedProxies.cs —— 受信反向代理白名单（fail-closed）与客户端 IP 解析。
// 只有连接对端在 trustedProxies 列表里时才采信 X-Forwarded-For；列表为空 = 一个都不信。
using System.Net;

namespace XingYu.Web.Server.Core;

/// <summary>
/// 受信反向代理白名单。语义继承旧版 ServerSecurity.TrustedProxies / Features.ClientIp：
/// 默认**为空**（一个都不信），此时完全忽略 X-Forwarded-For，一律取连接对端地址。
/// </summary>
public sealed class TrustedProxies
{
    private readonly string[] _addresses;

    /// <summary>空列表（默认，fail-closed）。</summary>
    public static TrustedProxies None { get; } = new(Array.Empty<string>());

    /// <summary>用配置里的受信代理地址构造；非法空串忽略，IPv4/IPv6 环回与 IPv4 映射地址归一。</summary>
    public TrustedProxies(IEnumerable<string> addresses)
    {
        _addresses = (addresses ?? Array.Empty<string>())
            .Select(Normalize)
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>归一后的受信代理地址（用于日志/自检展示）。</summary>
    public IReadOnlyList<string> Addresses => _addresses;

    /// <summary>是否未配置任何受信代理（= 忽略 XFF）。</summary>
    public bool IsEmpty => _addresses.Length == 0;

    /// <summary>指定连接对端是否为受信代理。</summary>
    public bool IsTrusted(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || _addresses.Length == 0) return false;
        var key = Normalize(ip);
        foreach (var a in _addresses)
        {
            if (string.Equals(a, key, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 解析客户端 IP：连接对端为受信代理且 X-Forwarded-For 非空时取最左一项；
    /// 否则一律返回连接对端地址（防止伪造 XFF 绕过限流/污染审计）。
    /// </summary>
    public string ResolveClientIp(string peerIp, string xForwardedFor)
    {
        if (!string.IsNullOrEmpty(xForwardedFor) && IsTrusted(peerIp))
        {
            var comma = xForwardedFor.IndexOf(',');
            var first = (comma < 0 ? xForwardedFor : xForwardedFor[..comma]).Trim();
            if (first.Length > 0) return first;
        }
        return string.IsNullOrWhiteSpace(peerIp) ? "-" : peerIp;
    }

    /// <summary>把 IPv6 映射地址（::ffff:127.0.0.1）与环回形式统一成可比对的字符串。</summary>
    public static string Normalize(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return "";
        var s = ip.Trim();
        if (s.StartsWith('[') && s.EndsWith(']')) s = s[1..^1];
        if (s.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        if (IPAddress.TryParse(s, out var addr) && IPAddress.IsLoopback(addr)) return "127.0.0.1";
        return s;
    }
}
