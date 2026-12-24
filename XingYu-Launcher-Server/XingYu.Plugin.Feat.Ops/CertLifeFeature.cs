// CertLifeFeature.cs —— 证书：公开元数据 + 剩余天数 + 启动握手自检结果；重签（先备份旧证书，重启生效）。
// 安全红线：只读公开元数据（Subject/Issuer/有效期/指纹/SAN/密钥形态），绝不导出私钥、绝不回显证书口令。
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

internal sealed class CertLifeFeature
{
    private const string PagePath = "/admin/cert";
    private const string ApiBase = "/api/v1/admin/cert";
    private const string MintPath = "/api/v1/admin/cert/mint";
    private const string ConfirmMint = "MINT";
    private const string CertFile = "cert.pfx";

    private static readonly Regex CommonNamePattern = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly SemaphoreSlim MintGate = new(1, 1);

    private readonly IPluginContext _ctx;

    internal CertLifeFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Nav("运维", PagePath, "证书");
        _ctx.Page(PagePath, "certlife.html");
        _ctx.Route("GET", ApiBase, ApiGet);
        _ctx.Route("POST", MintPath, ApiMint);
    }

    // ------------------------------ 证书公开元数据 ------------------------------
    private sealed record Facts(
        bool Exists, bool Readable, string Note, string Subject, string Issuer, bool SelfSigned,
        long NotBefore, long NotAfter, int DaysLeft, string Level, string Sha1, string Sha256,
        string[] Sans, string KeyAlg, int KeySize, bool HasPrivateKey);

    private string CertPath => _ctx.Config.CertPath ?? "";
    private string CertPassword => _ctx.Config.CertPassword ?? "";

    private static Facts Missing(bool exists, string note) => new(exists, false, note, "", "", false, 0, 0, 0, "err", "", "", Array.Empty<string>(), "", 0, false);

    private static string LevelOf(int daysLeft) => daysLeft < 30 ? "err" : (daysLeft < 90 ? "warn" : "ok");

    private Facts Inspect()
    {
        var path = CertPath;
        if (string.IsNullOrWhiteSpace(path)) return Missing(false, "server.json 未配置 https.certPath，进程没有可以读取的证书文件");
        var exists = OpsCommon.StoreExists(_ctx, CertFile) || File.Exists(path);
        if (!exists) return Missing(false, "证书文件不存在: " + SafeFileName(path));
        try
        {
            var bytes = OpsCommon.StoreReadBytes(_ctx, CertFile);
            if (bytes is null || bytes.Length == 0) bytes = File.ReadAllBytes(path);
            X509Certificate2 cert;
            string how;
            try
            {
                cert = X509CertificateLoader.LoadPkcs12(bytes, string.IsNullOrEmpty(CertPassword) ? null : CertPassword, X509KeyStorageFlags.EphemeralKeySet);
                how = "PKCS#12";
            }
            catch (CryptographicException)
            {
                cert = X509CertificateLoader.LoadCertificate(bytes);
                how = "证书文件";
            }
            using (cert) return Read(cert, how);
        }
        catch (CryptographicException ex)
        {
            return Missing(true, "证书文件存在但无法解析（口令不匹配或文件损坏）: " + ex.Message);
        }
        catch (Exception ex)
        {
            return Missing(true, "读取证书失败: " + ex.Message);
        }
    }

    private static Facts Read(X509Certificate2 cert, string how)
    {
        var nowUtc = DateTime.UtcNow;
        var notBeforeUtc = cert.NotBefore.ToUniversalTime();
        var notAfterUtc = cert.NotAfter.ToUniversalTime();
        var notBefore = new DateTimeOffset(notBeforeUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var notAfter = new DateTimeOffset(notAfterUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var daysLeft = (int)Math.Floor((notAfterUtc - nowUtc).TotalDays);

        string sha1 = "", sha256 = "";
        try
        {
            sha1 = cert.GetCertHashString();
            sha256 = cert.GetCertHashString(HashAlgorithmName.SHA256);
        }
        catch { }

        var sans = ReadSans(cert, out var sanNote);
        var (keyAlg, keySize) = ReadKey(cert);
        var note = "按 " + how + " 读取公开元数据";
        if (sanNote.Length > 0) note += "；" + sanNote;

        return new Facts(true, true, note, cert.Subject, cert.Issuer,
            string.Equals(cert.Subject, cert.Issuer, StringComparison.OrdinalIgnoreCase),
            notBefore, notAfter, daysLeft, LevelOf(daysLeft), sha1, sha256, sans, keyAlg, keySize, cert.HasPrivateKey);
    }

    private static string[] ReadSans(X509Certificate2 cert, out string note)
    {
        note = "";
        var list = new List<string>(4);
        try
        {
            foreach (var ext in cert.Extensions)
            {
                if (ext is X509SubjectAlternativeNameExtension san)
                {
                    foreach (var dns in san.EnumerateDnsNames()) list.Add("DNS:" + dns);
                    foreach (var ip in san.EnumerateIPAddresses()) list.Add("IP:" + ip);
                }
            }
        }
        catch (Exception ex)
        {
            note = "SAN 解析失败: " + ex.Message;
        }
        return list.ToArray();
    }

    private static (string Alg, int Size) ReadKey(X509Certificate2 cert)
    {
        try
        {
            using var rsa = cert.GetRSAPublicKey();
            if (rsa is not null) return ("RSA", rsa.KeySize);
        }
        catch { }
        try
        {
            using var ecdsa = cert.GetECDsaPublicKey();
            if (ecdsa is not null) return ("ECDSA", ecdsa.KeySize);
        }
        catch { }
        return ("", 0);
    }

    // ------------------------------ 接口 ------------------------------
    private async Task ApiGet(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        await req.WriteOkAsync(Snapshot());
    }

    private async Task ApiMint(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;

        var root = OpsCommon.ParseObject(req.BodyText);
        if (root is null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象（示例：{\"confirm\":\"MINT\",\"commonName\":\"localhost\",\"years\":2}）", 400);
            return;
        }
        var body = root.Value;

        if (!OpsCommon.TryString(body, "confirm", out var confirm) || !string.Equals(confirm, ConfirmMint, StringComparison.Ordinal))
        {
            await req.WriteErrorAsync("CONFIRM_MISMATCH", "重新签发必须传 {\"confirm\":\"MINT\"}（大小写敏感）", 400);
            return;
        }

        var commonName = "localhost";
        if (body.TryGetProperty("commonName", out var cnEl))
        {
            if (cnEl.ValueKind != JsonValueKind.String)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "commonName 必须是字符串", 400);
                return;
            }
            commonName = (cnEl.GetString() ?? "").Trim();
            if (!CommonNamePattern.IsMatch(commonName))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "commonName 只能是 1-64 位字母、数字、点、下划线或短横线（例如 localhost、mc.example.com）", 400);
                return;
            }
        }

        var years = 2;
        if (body.TryGetProperty("years", out var yEl))
        {
            if (yEl.ValueKind != JsonValueKind.Number || !yEl.TryGetInt32(out years))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "years 必须是整数", 400);
                return;
            }
            if (years is < 1 or > 10)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "years 需在 1-10 之间", 400);
                return;
            }
        }

        var certPath = CertPath;
        if (string.IsNullOrWhiteSpace(certPath))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "server.json 未配置 https.certPath，没有可以写入的证书路径。请先配置 certPath（或改用 --gen-cert 生成）", 400);
            return;
        }

        if (!await MintGate.WaitAsync(0))
        {
            await req.WriteErrorAsync("CONFLICT", "已有一次证书签发正在进行，请稍后再试", 409);
            return;
        }
        try
        {
            // 先备份旧证书：备份失败就不动原文件
            var backup = "";
            if (OpsCommon.StoreExists(_ctx, CertFile))
            {
                try
                {
                    var old = OpsCommon.StoreReadBytes(_ctx, CertFile);
                    if (old is null || old.Length == 0) throw new InvalidOperationException("读取旧证书失败");
                    backup = WriteBackup(old);
                }
                catch (Exception ex)
                {
                    _ctx.Log?.Error("证书签发中止：备份旧证书失败 " + ex.Message);
                    await req.WriteErrorAsync("INTERNAL", "备份旧证书失败，已中止签发（原证书文件未被改动）: " + ex.Message, 500);
                    return;
                }
            }

            byte[] pfx;
            try
            {
                pfx = GeneratePfx(commonName, years, CertPassword);
            }
            catch (Exception ex)
            {
                _ctx.Log?.Error("证书签发失败: " + ex.Message);
                await req.WriteErrorAsync("INTERNAL", "生成证书失败: " + ex.Message, 500);
                return;
            }

            if (!OpsCommon.StoreWriteBytes(_ctx, CertFile, pfx))
            {
                await req.WriteErrorAsync("INTERNAL", "新证书写入失败（旧证书备份: " + (backup.Length > 0 ? backup : "无") + "）", 500);
                return;
            }

            var facts = Inspect();
            var notes = new List<string>(4);
            notes.Add("新证书已写入，重启服务进程后生效（运行期不会热加载）");
            notes.Add(backup.Length > 0 ? "旧证书已备份到 backups/" + backup : "签发前没有发现旧证书文件，本次未产生备份");
            if (facts.Readable) notes.Add("新证书有效期至 " + TimeText(facts.NotAfter) + "（剩余 " + facts.DaysLeft + " 天）");

            _ctx.Log?.Warn("重新签发自签证书: CN=" + commonName + " 年限=" + years + " 备份=" + (backup.Length > 0 ? backup : "无") + " 来源=" + req.RemoteIp + "（重启后生效）");

            await req.WriteOkAsync(new
            {
                minted = true,
                backup,
                restartRequired = true,
                notAfter = facts.NotAfter,
                daysLeft = facts.DaysLeft,
                notes = notes.ToArray(),
            });
        }
        finally
        {
            MintGate.Release();
        }
    }

    // ------------------------------ 快照 ------------------------------
    private object Snapshot()
    {
        var cfg = _ctx.Config;
        var facts = Inspect();
        bool? probeState = cfg.HttpsEnabled ? cfg.HttpsProbeOk : null;
        return new
        {
            enabled = cfg.HttpsEnabled,
            certFile = SafeFileName(CertPath),
            exists = facts.Exists,
            readable = facts.Readable,
            subject = facts.Subject,
            issuer = facts.Issuer,
            selfSigned = facts.SelfSigned,
            notBefore = facts.NotBefore,
            notAfter = facts.NotAfter,
            daysLeft = facts.DaysLeft,
            level = facts.Level,
            thumbprintSha1 = facts.Sha1,
            thumbprintSha256 = facts.Sha256,
            sans = facts.Sans,
            keyAlg = facts.KeyAlg,
            keySize = facts.KeySize,
            hasPrivateKey = facts.HasPrivateKey,
            probe = new
            {
                state = probeState,
                protocol = "TLS 1.2",
                error = probeState == false ? "启动握手自检未通过（详见日志）" : "",
            },
            httpsPort = cfg.HttpsPort,
            allowLegacyTls = cfg.AllowLegacyTls,
            notes = BuildNotes(facts, probeState),
        };
    }

    private string[] BuildNotes(Facts facts, bool? probeState)
    {
        var cfg = _ctx.Config;
        var list = new List<string>(8);
        if (!cfg.HttpsEnabled)
            list.Add("HTTPS 未启用（server.json 的 https.enabled=false）：本机没有 TLS 监听，证书不参与任何连接");
        if (!facts.Exists)
        {
            list.Add(facts.Note.Length > 0 ? facts.Note : "证书文件不存在");
            list.Add("HTTPS 启用时进程在启动阶段就监听不了 TLS；请用本页「重新签发」或在 server.json 配置 certPath");
        }
        else if (!facts.Readable)
        {
            list.Add("证书文件存在但读不出公开元数据：" + facts.Note);
        }

        if (facts.Readable)
        {
            if (facts.DaysLeft < 0)
                list.Add("证书已于 " + TimeText(facts.NotAfter) + " 过期（" + (-facts.DaysLeft) + " 天前）：浏览器会直接拒绝连接并报 ERR_CERT_DATE_INVALID");
            else if (facts.DaysLeft < 30)
                list.Add("证书只剩 " + facts.DaysLeft + " 天：浏览器将开始报证书错误，请尽快更换");
            else if (facts.DaysLeft < 90)
                list.Add("证书还剩 " + facts.DaysLeft + " 天：建议在下个维护窗口更换");
            if (facts.NotBefore > OpsCommon.Now())
                list.Add("证书的生效时间在未来（" + TimeText(facts.NotBefore) + "）：在此之前浏览器同样会拒绝该证书");
            if (facts.SelfSigned)
                list.Add("当前是自签证书：浏览器默认不信任，需要手动导入或用正规 CA 证书；自签只适合内网与本机验证");
        }

        if (cfg.HttpsEnabled && probeState == false)
            list.Add("启动时的 TLS 握手自检失败：这不一定是证书的问题，也可能是本机 SChannel 不支持 TLS 1.2");

        list.Add("替换或重新签发证书后必须重启服务进程才生效：证书在启动时一次性加载，运行期不会热加载");
        list.Add("本页只读取证书的公开元数据（主题/签发者/有效期/指纹/SAN/密钥算法），不导出私钥，也不回显 server.json 里的证书口令");
        return list.ToArray();
    }

    // ------------------------------ 生成与备份 ------------------------------
    private static byte[] GeneratePfx(string commonName, int years, string password)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=" + commonName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(commonName, out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(commonName);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddYears(years);
        using var cert = req.CreateSelfSigned(notBefore, notAfter);
        return cert.Export(X509ContentType.Pfx, string.IsNullOrEmpty(password) ? null : password);
    }

    private string WriteBackup(byte[] oldCert)
    {
        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = "backups/cert-" + stamp + ".pfx";
        var n = 2;
        while (OpsCommon.StoreExists(_ctx, name) && n < 100)
        {
            name = "backups/cert-" + stamp + "-" + n.ToString(CultureInfo.InvariantCulture) + ".pfx";
            n++;
        }
        if (!OpsCommon.StoreWriteBytes(_ctx, name, oldCert)) throw new InvalidOperationException("写入证书备份失败: " + name);
        return Path.GetFileName(name) ?? "";
    }

    private static string SafeFileName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFileName(path) ?? ""; } catch { return ""; }
    }

    private static string TimeText(long unix)
    {
        if (unix <= 0) return "-";
        try { return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"); }
        catch { return "-"; }
    }
}
