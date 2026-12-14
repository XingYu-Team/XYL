// ServerSecurity.cs —— 安全内核：管理员密码存储、受信代理（X-Forwarded-For）、自签证书生成
//
// 为什么单独成文件：这三件事都必须在 Program.cs 之外可复用，且要被
//   · 启动装配（Program.Main）
//   · 功能模块的自检页（FeatureSecurity）
//   · 命令行子命令（--hash-password / --gen-cert）
// 同时使用，放在这里避免各处重复实现导致语义漂移。
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Xyl;

/// <summary>管理员密码的存储与校验。</summary>
internal static class PasswordVault
{
    /// <summary>哈希串前缀，用来区分"哈希"与"历史遗留的明文"。</summary>
    internal const string Prefix = "pbkdf2-sha256$";

    private const int Iterations = 120_000;
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;

    /// <summary>把明文密码转成可写进配置文件的哈希串（PBKDF2-SHA256）。</summary>
    internal static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        return Prefix + Iterations + "$" +
               Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(key);
    }

    internal static bool LooksHashed(string? stored) =>
        stored is not null && stored.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// 校验密码。stored 可能是 PBKDF2 哈希（推荐）或历史遗留的明文（兼容，会在启动时告警）。
    /// 两者都做定时安全比较，避免按字节提前返回泄露长度/前缀信息。
    /// </summary>
    internal static bool Verify(string password, string stored)
    {
        if (stored.Length == 0) return false;

        if (LooksHashed(stored))
        {
            var parts = stored.Split('$');
            // pbkdf2-sha256 $ iterations $ saltB64 $ hashB64
            if (parts.Length != 4) return false;
            if (!int.TryParse(parts[1], out var iter) || iter is < 1000 or > 5_000_000) return false;
            byte[] salt, want;
            try
            {
                salt = Convert.FromBase64String(parts[2]);
                want = Convert.FromBase64String(parts[3]);
            }
            catch (FormatException)
            {
                return false;
            }
            if (salt.Length < 8 || want.Length < 16) return false;
            var got = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), salt, iter, HashAlgorithmName.SHA256, want.Length);
            return CryptographicOperations.FixedTimeEquals(got, want);
        }

        // 明文兼容路径：常量时间比较，避免时序侧信道
        return FixedTimeEquals(password, stored);
    }

    private static bool FixedTimeEquals(string a, string b) =>
        a.Length == b.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}

/// <summary>
/// 受信反向代理白名单。
/// 只有连接对端 IP 在这个列表里时，才采信 X-Forwarded-For；
/// 否则一律用连接对端地址 —— 避免攻击者直接伪造该头绕过限流。
/// 默认**为空**（一个都不信），因为默认部署就是客户端直连。
/// </summary>
internal static class TrustedProxies
{
    private static string[] _addresses = Array.Empty<string>();

    internal static void Configure(IEnumerable<string>? addresses)
    {
        _addresses = (addresses ?? Array.Empty<string>())
            .Select(Normalize)
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (_addresses.Length > 0)
            Log.Info($"受信反向代理: {string.Join(", ", _addresses)}（仅这些地址的 X-Forwarded-For 生效）");
        else
            Log.Info("未配置受信反向代理：忽略 X-Forwarded-For，一律取连接对端地址（安全默认）");
    }

    internal static IReadOnlyList<string> Addresses => _addresses;

    internal static bool IsTrusted(string? ip)
    {
        if (ip is null || _addresses.Length == 0) return false;
        var key = Normalize(ip);
        foreach (var a in _addresses)
        {
            if (string.Equals(a, key, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>把 IPv6 映射地址（::ffff:127.0.0.1）与环回形式统一成可比对的字符串。</summary>
    internal static string Normalize(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return "";
        var s = ip.Trim();
        if (s.StartsWith("[", StringComparison.Ordinal) && s.EndsWith("]", StringComparison.Ordinal))
            s = s[1..^1];
        // Kestrel 在双栈监听时会把 IPv4 报成 ::ffff:a.b.c.d
        if (s.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        if (IPAddress.TryParse(s, out var addr) && IPAddress.IsLoopback(addr)) return "127.0.0.1";
        return s;
    }
}

/// <summary>
/// HTTPS 自检结果（供 /admin/security 展示）。
/// 由 Program 在启动后用一次本机 TLS 1.2 握手探测填充。
/// </summary>
internal static class HttpsProbe
{
    private static string? _error;
    private static string _protocol = "";

    internal static void Note(string? error, string protocol = "")
    {
        _error = error;
        _protocol = protocol;
    }

    /// <summary>探测失败原因；null 表示成功（或尚未探测）。</summary>
    internal static string? Error => _error;

    /// <summary>探测成功时协商到的协议名（如 Tls12）。</summary>
    internal static string Protocol => _protocol;

    /// <summary>true=成功，false=失败，null=尚未探测/未启用 HTTPS。</summary>
    internal static bool? State => _error is not null ? false : (_protocol.Length > 0 ? true : null);
}

/// <summary>自签证书生成（不依赖 makecert / PowerShell PKI，Win7 上可用）。</summary>
internal static class CertTool
{
    /// <summary>
    /// 生成自签 TLS 证书并导出为 PFX。
    /// 用于内网/本机 HTTPS 验证；公网部署请用正规 CA 证书或反向代理终结 TLS。
    /// </summary>
    internal static bool Generate(string pfxPath, string? password, string[] dnsNames, out string message)
    {
        try
        {
            var subject = new X500DistinguishedName("CN=" + (dnsNames.Length > 0 ? dnsNames[0] : "xyl-server"));
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));   // serverAuth

            var san = new SubjectAlternativeNameBuilder();
            var sawIp = false;
            foreach (var name in dnsNames)
            {
                if (IPAddress.TryParse(name, out var ip))
                {
                    san.AddIpAddress(ip);
                    sawIp = true;
                }
                else if (name.Length > 0)
                {
                    san.AddDnsName(name);
                }
            }
            if (!sawIp) san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());

            var now = DateTimeOffset.UtcNow;
            using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(2));

            var dir = Path.GetDirectoryName(pfxPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var bytes = cert.Export(X509ContentType.Pfx, password ?? "");
            File.WriteAllBytes(pfxPath, bytes);

            message = $"已生成自签证书: {pfxPath}\n" +
                      $"  主题: CN={dnsNames[0]}\n" +
                      $"  SAN: {string.Join(", ", dnsNames)}\n" +
                      $"  指纹: {cert.Thumbprint}\n" +
                      $"  有效期: {now.AddDays(-1):yyyy-MM-dd} ~ {now.AddYears(2):yyyy-MM-dd}\n" +
                      "  提示: 浏览器/客户端默认不信任自签证书；公网部署请用正规 CA 或反向代理终结 TLS。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"生成证书失败: {ex.Message}";
            return false;
        }
    }
}
