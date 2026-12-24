// CertTool —— 自签 TLS 证书生成（离线 --gen-cert 使用，不依赖 makecert / PowerShell PKI）
// 语义对齐旧版 ServerSecurity.CertTool.Generate：RSA 2048、SHA256、有效期 now-1d ~ now+2y、PFX 导出。
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace XingYu.Commands;

/// <summary>自签 TLS 证书生成器（内网/本机验证用；公网部署请用正规 CA 或反向代理终结 TLS）。</summary>
public static class CertTool
{
    /// <summary>生成自签证书并导出为 PFX；成功返回 true，message 为面向用户的说明。</summary>
    public static bool Generate(string pfxPath, string? password, string[] dnsNames, out string message)
    {
        try
        {
            if (dnsNames.Length == 0) dnsNames = new[] { "localhost", "127.0.0.1" };
            var first = dnsNames[0];
            var subject = new X500DistinguishedName("CN=" + (first.Length > 0 ? first : "xyl-server"));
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
                      $"  主题: CN={first}\n" +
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
