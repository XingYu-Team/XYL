// FeatureCertLife.cs —— 面板功能：证书与凭据生命周期
//
// 为什么需要这个功能（真实缺口）：
//   CertTool.Generate 一次性生成 **2 年期**证书（ServerSecurity.cs 里 now.AddYears(2)），
//   到期后浏览器直接 ERR_CERT_DATE_INVALID。而全库只有"文件存在吗"（FeatureConfigView）
//   和"TLS 1.2 能握手吗"（FeatureSecurity 的 https-protocol），grep NotAfter 零命中 ——
//   没有任何到期预警。本功能就是补这一块：把证书的公开元数据与剩余天数摊开，提前几周就能看到。
//
// 路由：
//   GET  /admin/cert                   证书页（Shell.Admin 渲染，带 Nav）
//   GET  /api/v1/admin/cert            证书公开元数据 + 启动握手自检结果（需管理员）
//   POST /api/v1/admin/cert/mint       重新签发自签证书（需管理员 + confirm:"MINT"）
//
// 安全红线（逐条落实，审查时请对照）：
//   1) 只读**公开元数据**：Subject / Issuer / NotBefore / NotAfter / Thumbprint(SHA-1、SHA-256)
//      / SAN / 是否自签 / 密钥算法与位数。**绝不导出私钥**（本文件里没有任何 Export 调用），
//      也绝不把 Config.CertPassword 写进日志、JSON 或页面。
//   2) 读取证书用 X509CertificateLoader.LoadPkcs12FromFile(..., EphemeralKeySet)：
//      EphemeralKeySet 让私钥只以内存句柄形式存在，不在磁盘上留私钥缓存文件。
//   3) 任何读取异常都降级成 readable:false + note，绝不让接口 500 —— 证书坏了也要能打开页面看原因。
//   4) 重新签发是独立 POST + confirm 字面量 "MINT"（Ordinal 比较），并且**先备份旧 pfx**
//      （backups/cert-<yyyyMMdd-HHmmss>.pfx）再写新文件；失败即中止，不动原文件。
//   5) 重新签发后**必须重启进程才生效**：证书是启动时一次性加载（见 Program.Main 的 Listen 装配），
//      运行期不会热加载，所以接口返回 restartRequired:true，页面与提示文案都明确写死这一点。
//   6) 页面所有动态文本走 createElement + textContent；服务端已知文本一律 Shell.Esc。
//
// 已知限制（诚实标注，不粉饰）：
//   CertTool.Generate 的证书有效期写死为 now.AddYears(2)，没有年限参数。任务书要求 mint 受理
//   years(1..10)，本文件照做校验并回显，但**实际年限永远是 2 年**；接口与页面都会明确说明
//   "years 未被采用，实际有效期以 notAfter 为准"，不假装生效。
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Xyl;

/// <summary>
/// 证书公开元数据读取器。
/// 只碰公开字段（主题/签发者/有效期/指纹/SAN/密钥形态），不导出私钥、不回显口令。
/// 任何异常都在内部吞掉并降级成 Exists/Readable 标记 + Note，调用方永远不用 try/catch。
/// </summary>
internal static class CertInspector
{
    /// <summary>一次读取的结果快照。Readable=false 时其余元数据字段为空/0，Level 固定为 err。</summary>
    internal sealed record Facts(
        bool Exists,
        bool Readable,
        string Note,
        string Subject,
        string Issuer,
        bool SelfSigned,
        long NotBefore,
        long NotAfter,
        int DaysLeft,
        string Level,
        string Sha1,
        string Sha256,
        string[] Sans,
        string KeyAlg,
        int KeySize,
        bool HasPrivateKey);

    /// <summary>剩余天数 → 分级。&lt;30 天 err，&lt;90 天 warn，其余 ok（过期必然落在 err）。</summary>
    internal static string LevelOf(int daysLeft) =>
        daysLeft < 30 ? "err" : (daysLeft < 90 ? "warn" : "ok");

    /// <summary>未配置/不存在/读不出时的降级结果。</summary>
    internal static Facts Missing(bool exists, string note) => new(
        exists, false, note,
        "", "", false,
        0, 0, 0, "err",
        "", "", Array.Empty<string>(),
        "", 0, false);

    /// <summary>
    /// 读证书。path 为空、文件不存在、读不出、格式不认识，一律返回降级 Facts，绝不抛。
    /// password 只用于解锁 PKCS#12，绝不写进 Note / 日志 / 返回体。
    /// </summary>
    internal static Facts Inspect(string? path, string? password)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Missing(false, "server.json 未配置 https.certPath，进程没有可以读取的证书文件");

        bool exists;
        try
        {
            exists = File.Exists(path);
        }
        catch (Exception ex)
        {
            return Missing(false, "无法访问证书路径: " + ex.Message);
        }
        if (!exists)
            return Missing(false, "证书文件不存在: " + SafeFileName(path));

        try
        {
            using var cert = Load(path, password, out var how);
            return Read(cert, how);
        }
        catch (CryptographicException ex)
        {
            // 口令不对、pfx 损坏、不是证书文件 —— 都属于"读不出"，不是系统故障
            return Missing(true, "证书文件存在但无法解析（口令不匹配或文件损坏）: " + ex.Message);
        }
        catch (Exception ex)
        {
            return Missing(true, "读取证书失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 先按 PKCS#12 读（pfx 常态）；不是 pfx（.cer/.crt/PEM）时退回纯证书文件读取。
    /// 两种方式都只可能拿到公开元数据：EphemeralKeySet 下私钥仅存在于本进程内存句柄。
    /// </summary>
    private static X509Certificate2 Load(string path, string? password, out string how)
    {
        try
        {
            var cert = X509CertificateLoader.LoadPkcs12FromFile(
                path, password ?? "", X509KeyStorageFlags.EphemeralKeySet);
            how = "PKCS#12";
            return cert;
        }
        catch (CryptographicException)
        {
            var cert = X509CertificateLoader.LoadCertificateFromFile(path);
            how = "证书文件";
            return cert;
        }
    }

    /// <summary>把已加载的证书转成公开元数据快照。</summary>
    private static Facts Read(X509Certificate2 cert, string how)
    {
        var nowUtc = DateTime.UtcNow;
        var notBeforeUtc = cert.NotBefore.ToUniversalTime();
        var notAfterUtc = cert.NotAfter.ToUniversalTime();

        var notBefore = ToUnix(notBeforeUtc);
        var notAfter = ToUnix(notAfterUtc);
        // 向下取整到"整天"：剩余 0.4 天报 0 天，比报 1 天更贴近浏览器的真实判定
        var daysLeft = (int)Math.Floor((notAfterUtc - nowUtc).TotalDays);

        string sha1 = "", sha256 = "";
        try
        {
            sha1 = cert.GetCertHashString();
            sha256 = cert.GetCertHashString(HashAlgorithmName.SHA256);
        }
        catch
        {
            // 指纹只用于人工比对，取不到就不给（绝不为它让整个接口失败）
        }

        var sans = ReadSans(cert, out var sanNote);
        var (keyAlg, keySize) = ReadKey(cert);

        var note = "按 " + how + " 读取公开元数据";
        if (sanNote.Length > 0) note += "；" + sanNote;

        return new Facts(
            true, true, note,
            cert.Subject, cert.Issuer,
            string.Equals(cert.Subject, cert.Issuer, StringComparison.OrdinalIgnoreCase),
            notBefore, notAfter, daysLeft, LevelOf(daysLeft),
            sha1, sha256,
            sans, keyAlg, keySize, cert.HasPrivateKey);
    }

    /// <summary>
    /// SAN 列表：DNS:xxx / IP:x.x.x.x 的原样形态（与证书里一致，方便和浏览器报错对照）。
    /// 解析失败只影响这一项，返回空数组并在 Note 里留一句，不影响其它元数据。
    /// </summary>
    private static string[] ReadSans(X509Certificate2 cert, out string note)
    {
        note = "";
        var list = new List<string>(4);
        try
        {
            foreach (var ext in cert.Extensions)
            {
                if (!string.Equals(ext.Oid?.Value, "2.5.29.17", StringComparison.Ordinal)) continue;
                var san = new X509SubjectAlternativeNameExtension(ext.RawData, ext.Critical);
                foreach (var dns in san.EnumerateDnsNames())
                {
                    if (dns.Length > 0) list.Add("DNS:" + dns);
                }
                foreach (var ip in san.EnumerateIPAddresses())
                {
                    list.Add("IP:" + ip);
                }
                break;
            }
        }
        catch (Exception ex)
        {
            note = "SAN 解析失败（其余元数据不受影响）: " + ex.Message;
            return Array.Empty<string>();
        }
        return list.ToArray();
    }

    /// <summary>公钥算法与位数（只读公钥参数长度，不涉及私钥材料）。</summary>
    private static (string Alg, int Size) ReadKey(X509Certificate2 cert)
    {
        try
        {
            using (var rsa = cert.GetRSAPublicKey())
            {
                if (rsa is not null) return ("RSA", rsa.KeySize);
            }
            using (var ecdsa = cert.GetECDsaPublicKey())
            {
                if (ecdsa is not null) return ("ECDSA", ecdsa.KeySize);
            }
        }
        catch
        {
            // 落到下面的兜底：至少给出 OID，不为一个可选字段让整个接口失败
        }
        try
        {
            var oid = cert.PublicKey.Oid.Value ?? "";
            return (oid.Length > 0 ? "OID " + oid : "未知", 0);
        }
        catch
        {
            return ("未知", 0);
        }
    }

    private static long ToUnix(DateTime utc) =>
        new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeSeconds();

    /// <summary>只取文件名用于提示，避免把完整路径扩散到页面与接口。</summary>
    private static string SafeFileName(string path)
    {
        try
        {
            return Path.GetFileName(path) ?? "";
        }
        catch
        {
            return "";
        }
    }
}

/// <summary>证书与凭据生命周期：只读元数据页 + 重新签发（带备份）接口。</summary>
internal sealed class FeatureCertLife : IFeature
{
    public string Id => "certlife";

    public string Title => "证书";

    private const string PagePath = "/admin/cert";
    private const string ApiBase = "/api/v1/admin/cert";
    private const string MintPath = "/api/v1/admin/cert/mint";

    /// <summary>重新签发的确认字面量（大小写敏感）。</summary>
    private const string ConfirmMint = "MINT";

    /// <summary>允许的 commonName 字符集：证书主题里的 CN 只需要这些字符就够，避免注入与怪字符。</summary>
    private static readonly Regex CommonNamePattern =
        new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant);

    /// <summary>签发串行化：同一时刻只允许一次签发，避免两个请求互相覆盖证书文件。</summary>
    private static readonly SemaphoreSlim MintGate = new(1, 1);

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        ".sanlist{display:flex;flex-wrap:wrap;gap:6px}" +
        ".sanitem{font-family:Consolas,\"Courier New\",monospace;font-size:12px;padding:1px 6px;border:1px solid var(--line,#d0d7de);border-radius:9px}" +
        ".kv .mono.sha{word-break:break-all;white-space:normal}" +
        ".notes{margin:0;padding-left:20px;line-height:1.7}" +
        "</style>";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, app => Shell.Admin("证书", PagePath, Body, Head, Script));
        r.Get(ApiBase, ApiGet);
        r.Post(MintPath, ApiMint);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/cert —— 证书公开元数据 + 启动握手自检结果。绝不 500。</summary>
    private static async Task ApiGet(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;
        await Resp.Json(ctx, 200, Json.Ok(Snapshot(app)));
    }

    /// <summary>
    /// POST /api/v1/admin/cert/mint —— 体 {"confirm":"MINT","commonName":"localhost","years":2}。
    /// 顺序：校验 → 备份旧证书 → 生成新证书 → 回读新证书。任一步失败都中止，旧证书在备份里。
    /// </summary>
    private static async Task ApiMint(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "请求体超过 64KB 上限"));
            return;
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST",
                "请求体不是合法 JSON 对象（示例：{\"confirm\":\"MINT\",\"commonName\":\"localhost\",\"years\":2}）"));
            return;
        }

        // ① 确认字面量：大小写敏感，缺字段也算不匹配
        if (!Program.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, ConfirmMint, StringComparison.Ordinal))
        {
            await Resp.Json(ctx, 400, Json.Error("CONFIRM_MISMATCH",
                "重新签发必须传 {\"confirm\":\"MINT\"}（大小写敏感）"));
            return;
        }

        // ② commonName：缺省 localhost；出现即必须合法
        var commonName = "localhost";
        if (root.TryGetProperty("commonName", out var cnEl))
        {
            if (cnEl.ValueKind != JsonValueKind.String)
            {
                await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "commonName 必须是字符串"));
                return;
            }
            commonName = (cnEl.GetString() ?? "").Trim();
            if (!CommonNamePattern.IsMatch(commonName))
            {
                await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST",
                    "commonName 只能是 1-64 位字母、数字、点、下划线或短横线（例如 localhost、mc.example.com）"));
                return;
            }
        }

        // ③ years：缺省 2；出现即必须是 1-10 的整数
        var years = 2;
        if (root.TryGetProperty("years", out var yEl))
        {
            if (yEl.ValueKind != JsonValueKind.Number || !yEl.TryGetInt32(out years))
            {
                await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "years 必须是整数"));
                return;
            }
            if (years is < 1 or > 10)
            {
                await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "years 需在 1-10 之间"));
                return;
            }
        }

        var certPath = app.Config.CertPath;
        if (string.IsNullOrWhiteSpace(certPath))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST",
                "server.json 未配置 https.certPath，没有可以写入的证书路径。请先配置 certPath（或改用 --gen-cert 生成）"));
            return;
        }

        // 串行化：拿不到闸门说明已有一次签发在跑，直接拒绝，避免两份写入互相覆盖
        if (!await MintGate.WaitAsync(0))
        {
            await Resp.Json(ctx, 409, Json.Error("CONFLICT", "已有一次证书签发正在进行，请稍后再试"));
            return;
        }
        try
        {
            // ④ 先备份旧证书：备份失败就不动原文件（宁可这次签不成，也不能把旧证书弄丢）
            var backup = "";
            try
            {
                if (File.Exists(certPath)) backup = BackupOld(certPath);
            }
            catch (Exception ex)
            {
                Log.Error($"证书签发中止：备份旧证书失败 {ex.Message}");
                await Resp.Json(ctx, 500, Json.Error("INTERNAL",
                    "备份旧证书失败，已中止签发（原证书文件未被改动）: " + ex.Message));
                return;
            }

            // ⑤ 生成：复用既有 CertTool.Generate（密码取自配置，绝不回显；为空则生成无口令 pfx）
            var password = app.Config.CertPassword;
            var names = new[] { commonName };
            if (!CertTool.Generate(certPath, string.IsNullOrEmpty(password) ? null : password, names, out var message))
            {
                Log.Error($"证书签发失败: {message}");
                await Resp.Json(ctx, 500, Json.Error("INTERNAL", "生成证书失败: " + message));
                return;
            }

            // ⑥ 回读新证书，把真实有效期告诉前端（不要凭"2 年"猜）
            var facts = CertInspector.Inspect(certPath, password);
            var notes = new List<string>(3);
            if (years != 2)
            {
                notes.Add("CertTool.Generate 固定签发 2 年期证书，本次请求的 years=" + years +
                          " 未被采用；实际有效期以 notAfter 为准");
            }
            notes.Add("新证书已写入，重启服务进程后生效（运行期不会热加载）");
            notes.Add(backup.Length > 0
                ? "旧证书已备份到 backups/" + backup
                : "签发前没有发现旧证书文件，本次未产生备份");
            if (facts.Readable)
            {
                notes.Add("新证书有效期至 " + Shell.Time(facts.NotAfter) +
                          "（剩余 " + facts.DaysLeft + " 天）");
            }

            Log.Warn($"重新签发自签证书: CN={commonName} 请求年限={years} 备份={(backup.Length > 0 ? backup : "无")} " +
                     $"来源={Features.ClientIp(ctx)}（重启后生效）");

            await Resp.Json(ctx, 200, Json.Ok(new
            {
                minted = true,
                backup,
                restartRequired = true,
                notAfter = facts.NotAfter,
                daysLeft = facts.DaysLeft,
                notes = notes.ToArray(),
            }));
        }
        finally
        {
            MintGate.Release();
        }
    }

    /// <summary>
    /// 把旧证书复制到 backups/cert-&lt;yyyyMMdd-HHmmss&gt;.pfx（目录不存在则创建）。
    /// 同一秒内多次签发时追加 -2 / -3 … 后缀，绝不覆盖已有备份。返回**文件名**（不扩散完整路径）。
    /// </summary>
    private static string BackupOld(string certPath)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "backups");
        Directory.CreateDirectory(dir);

        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var target = Path.Combine(dir, "cert-" + stamp + ".pfx");
        var n = 2;
        while (File.Exists(target) && n < 100)
        {
            target = Path.Combine(dir, "cert-" + stamp + "-" + n.ToString(CultureInfo.InvariantCulture) + ".pfx");
            n++;
        }

        File.Copy(certPath, target, overwrite: false);
        return Path.GetFileName(target) ?? "";
    }

    /// <summary>接口与页面共用的快照。字段名与前端严格一致；口令一律不出现。</summary>
    private static object Snapshot(AppCtx app)
    {
        var cfg = app.Config;
        var facts = CertInspector.Inspect(cfg.CertPath, cfg.CertPassword);

        return new
        {
            enabled = cfg.HttpsEnabled,
            certFile = SafeFileName(cfg.CertPath),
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
                state = HttpsProbe.State,
                protocol = HttpsProbe.Protocol,
                error = HttpsProbe.Error,
            },
            httpsPort = cfg.HttpsPort,
            allowLegacyTls = cfg.AllowLegacyTls,
            notes = BuildNotes(app, facts),
        };
    }

    /// <summary>把"人需要立刻知道的事"整理成短句列表（页面与接口共用同一份文案）。</summary>
    private static string[] BuildNotes(AppCtx app, CertInspector.Facts facts)
    {
        var cfg = app.Config;
        var list = new List<string>(8);

        if (!cfg.HttpsEnabled)
        {
            list.Add("HTTPS 未启用（server.json 的 https.enabled=false）：本机没有 TLS 监听，证书不参与任何连接");
        }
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
            {
                list.Add("证书已于 " + Shell.Time(facts.NotAfter) + " 过期（" + (-facts.DaysLeft) +
                         " 天前）：浏览器会直接拒绝连接并报 ERR_CERT_DATE_INVALID");
            }
            else if (facts.DaysLeft < 30)
            {
                list.Add("证书只剩 " + facts.DaysLeft + " 天：浏览器将开始报证书错误，请尽快更换");
            }
            else if (facts.DaysLeft < 90)
            {
                list.Add("证书还剩 " + facts.DaysLeft + " 天：建议在下个维护窗口更换");
            }
            if (facts.NotBefore > Now())
            {
                list.Add("证书的生效时间在未来（" + Shell.Time(facts.NotBefore) +
                         "）：在此之前浏览器同样会拒绝该证书");
            }
            if (facts.SelfSigned)
            {
                list.Add("当前是自签证书：浏览器默认不信任，需要手动导入或用正规 CA 证书；自签只适合内网与本机验证");
            }
        }

        if (cfg.HttpsEnabled && HttpsProbe.State == false)
        {
            list.Add("启动时的 TLS 握手自检失败：" + (HttpsProbe.Error ?? "原因未知") +
                     "。这不一定是证书的问题，也可能是本机 SChannel 不支持 TLS 1.2");
        }

        list.Add("替换或重新签发证书后必须重启服务进程才生效：证书在启动时一次性加载，运行期不会热加载");
        list.Add("本页只读取证书的公开元数据（主题/签发者/有效期/指纹/SAN/密钥算法），不导出私钥，也不回显 server.json 里的证书口令");
        return list.ToArray();
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static string SafeFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            return Path.GetFileName(path) ?? "";
        }
        catch
        {
            return "";
        }
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 页面骨架：只有静态标签与占位 id，**不含任何证书数据**（页面在框架里不鉴权）。
    /// 全部内容由脚本带管理员令牌调 /api/v1/admin/cert 后用 textContent 回填。
    /// </summary>
    private const string Body = """
<div class="card">
  <h1>证书与凭据生命周期</h1>
  <div class="muted small">本页只读证书的<b>公开元数据</b>（主题 / 签发者 / 有效期 / 指纹 / SAN / 密钥算法），<b>不导出私钥，也不回显证书口令</b>。替换或重新签发证书需要<b>重启服务进程</b>后才生效 —— 新证书不会热加载。</div>
  <div class="toolbar">
    <button id="btnReload" type="button">刷新</button>
    <span class="small muted" id="lastAt">-</span>
  </div>
  <div id="msg" class="msg"></div>
  <div class="flex mt" id="healthBar"></div>
  <div id="countdown" class="mt"></div>
</div>

<div class="grid">
  <div class="stat"><div class="k">剩余天数</div><div class="v" id="stDays">-</div><div class="sub" id="stDaysSub">阈值：&lt;30 天告警，&lt;90 天提醒</div></div>
  <div class="stat"><div class="k">到期时间</div><div class="v mono" id="stNotAfter">-</div><div class="sub" id="stNotAfterSub">-</div></div>
  <div class="stat"><div class="k">HTTPS</div><div class="v" id="stHttps">-</div><div class="sub" id="stHttpsSub">-</div></div>
  <div class="stat"><div class="k">启动自检</div><div class="v" id="stProbe">-</div><div class="sub" id="stProbeSub">-</div></div>
</div>

<div class="card">
  <h2>证书信息</h2>
  <div class="kv">
    <div class="k">状态</div><div id="kState">-</div>
    <div class="k">文件</div><div class="mono" id="kFile">-</div>
    <div class="k">主题 Subject</div><div class="mono" id="kSubject">-</div>
    <div class="k">签发者 Issuer</div><div class="mono" id="kIssuer">-</div>
    <div class="k">是否自签</div><div id="kSelfSigned">-</div>
    <div class="k">有效期起</div><div class="mono" id="kNotBefore">-</div>
    <div class="k">有效期止</div><div class="mono" id="kNotAfter">-</div>
    <div class="k">剩余天数</div><div id="kDaysLeft">-</div>
    <div class="k">SHA-1 指纹</div><div class="mono sha" id="kSha1">-</div>
    <div class="k">SHA-256 指纹</div><div class="mono sha" id="kSha256">-</div>
    <div class="k">SAN（主题备用名）</div><div class="sanlist" id="kSans">-</div>
    <div class="k">密钥算法</div><div class="mono" id="kKeyAlg">-</div>
    <div class="k">密钥位数</div><div class="mono" id="kKeySize">-</div>
    <div class="k">含私钥</div><div id="kPriv">-</div>
    <div class="k">HTTPS 端口</div><div class="mono" id="kPort">-</div>
    <div class="k">允许 TLS 1.0 降级</div><div id="kLegacy">-</div>
  </div>
  <div class="small mt muted">"含私钥"只说明 pfx 里带有私钥（服务端要它才能完成 TLS 握手）；本页不会以任何形式导出私钥内容。</div>
</div>

<div class="card">
  <h2>健康提示</h2>
  <ul class="notes small" id="notes"><li>-</li></ul>
</div>

<div class="card">
  <h2>重新签发自签证书</h2>
  <div class="kv">
    <div class="k">commonName（CN）</div><div><input id="cnInput" type="text" maxlength="64" value="localhost" autocomplete="off" spellcheck="false"></div>
    <div class="k">期望年限 years</div><div><input id="yearsInput" type="number" min="1" max="10" step="1" value="2" style="width:120px"></div>
  </div>
  <div class="row mt">
    <button class="primary" id="btnMint" type="button">重新签发自签证书</button>
    <span class="small muted">点击后需要手输 <span class="mono">MINT</span> 确认</span>
  </div>
  <div id="mintMsg" class="msg"></div>
  <div class="small muted">签发前会把旧证书<b>先备份</b>到服务端目录下的 <span class="mono">backups/cert-&lt;时间戳&gt;.pfx</span>，然后覆盖写入 <span class="mono">certPath</span>。
    <b>必须重启服务进程才生效</b>；且实际年限由 CertTool.Generate 固定为 2 年，years 参数只做 1-10 的合法性校验，不会改变真实有效期。</div>
</div>
""";

    /// <summary>页面脚本（ES5，无外部依赖；所有动态文本走 createElement + textContent）。</summary>
    private const string Script = """
(function(){
  'use strict';
  var TKEY='xyl_admin';
  var token=localStorage.getItem(TKEY);
  if(!token){location.href='/admin';return;}

  var msgEl=document.getElementById('msg');
  var mintMsg=document.getElementById('mintMsg');
  var healthBar=document.getElementById('healthBar');
  var countdown=document.getElementById('countdown');
  var notesEl=document.getElementById('notes');
  var lastAt=document.getElementById('lastAt');
  var btnReload=document.getElementById('btnReload');
  var btnMint=document.getElementById('btnMint');
  var cnInput=document.getElementById('cnInput');
  var yearsInput=document.getElementById('yearsInput');

  function hdr(){return {'Authorization':'Bearer '+token};}
  function hdrJson(){
    var h=hdr();
    h['Content-Type']='application/json';
    return h;
  }
  function setMsg(el,text,cls){
    if(!el)return;
    el.className='msg'+(cls?' '+cls:'');
    el.textContent=text||'';
  }
  function setText(id,v){
    var e=document.getElementById(id);
    if(e)e.textContent=(v===null||v===undefined||v==='')?'-':String(v);
  }
  function clear(el){ while(el&&el.firstChild){ el.removeChild(el.firstChild); } }
  function pad(n){return n<10?('0'+n):(''+n);}
  function fmtTime(ts){
    if(!ts)return '-';
    var d=new Date(ts*1000);
    return d.getFullYear()+'-'+pad(d.getMonth()+1)+'-'+pad(d.getDate())+' '+
           pad(d.getHours())+':'+pad(d.getMinutes())+':'+pad(d.getSeconds());
  }
  function errText(j){return (j&&j.error&&j.error.message)||'未知错误';}
  function badge(text,cls){
    var b=document.createElement('span');
    b.className='badge '+(cls||'info');
    b.textContent=text;
    return b;
  }
  function levelCls(l){
    if(l==='err')return 'err';
    if(l==='warn')return 'warn';
    return 'ok';
  }
  function fail401(){
    token=null;
    try{localStorage.removeItem(TKEY);}catch(e){}
    setMsg(msgEl,'管理员令牌无效或已过期，正在跳转登录…','err');
    setTimeout(function(){location.href='/admin';},900);
  }

  /* 顶部健康条：HTTPS 开关 + 启动握手自检结果 */
  function renderHealth(d){
    if(!healthBar)return;
    clear(healthBar);
    if(d.enabled!==true){
      healthBar.appendChild(badge('HTTPS 未启用','warn'));
    }else{
      healthBar.appendChild(badge('HTTPS 已启用（端口 '+(d.httpsPort===undefined?'-':d.httpsPort)+'）','ok'));
    }
    var probe=d.probe||{};
    if(probe.state===true){
      healthBar.appendChild(badge('启动自检已通过'+(probe.protocol?('（协议 '+probe.protocol+'）'):''),'ok'));
    }else if(probe.state===false){
      healthBar.appendChild(badge('握手自检失败'+(probe.error?('：'+probe.error):''),'err'));
    }else{
      healthBar.appendChild(badge('启动自检未完成','warn'));
    }
    if(d.allowLegacyTls===true)healthBar.appendChild(badge('允许 TLS 1.0 降级','warn'));
  }

  /* 到期倒计时：<=30 天必须给出"浏览器将开始报错"的明确文案 */
  function renderCountdown(d){
    if(!countdown)return;
    clear(countdown);
    if(d.readable!==true){
      countdown.appendChild(badge('无法读取证书元数据，无法计算到期时间','err'));
      return;
    }
    var left=Number(d.daysLeft);
    if(!isFinite(left)){countdown.appendChild(badge('剩余天数未知','warn'));return;}
    if(left<0){
      countdown.appendChild(badge('证书已过期 '+(-left)+' 天：浏览器会直接拒绝连接（ERR_CERT_DATE_INVALID），请立即更换','err'));
      return;
    }
    if(left<30){
      countdown.appendChild(badge('剩余 '+left+' 天：浏览器将开始报证书错误，请尽快更换','err'));
      return;
    }
    if(left<90){
      countdown.appendChild(badge('剩余 '+left+' 天：建议在下个维护窗口更换','warn'));
      return;
    }
    countdown.appendChild(badge('剩余 '+left+' 天：有效期充足','ok'));
  }

  function renderSans(sans){
    var box=document.getElementById('kSans');
    if(!box)return;
    clear(box);
    sans=sans||[];
    if(!sans.length){box.textContent='-';return;}
    for(var i=0;i<sans.length;i++){
      var s=document.createElement('span');
      s.className='sanitem';
      s.textContent=String(sans[i]);
      box.appendChild(s);
    }
  }

  function renderNotes(list){
    if(!notesEl)return;
    clear(notesEl);
    list=list||[];
    if(!list.length){
      var li0=document.createElement('li');
      li0.textContent='没有需要注意的问题';
      notesEl.appendChild(li0);
      return;
    }
    for(var i=0;i<list.length;i++){
      var li=document.createElement('li');
      li.textContent=String(list[i]);
      notesEl.appendChild(li);
    }
  }

  function apply(d){
    d=d||{};
    /* 概览 */
    setText('stDays',d.readable===true?d.daysLeft:'-');
    setText('stDaysSub',d.level==='err'?'已在告警区间（<30 天或无有效证书）':(d.level==='warn'?'提醒区间（<90 天）':'有效期充足'));
    setText('stNotAfter',d.readable===true?fmtTime(d.notAfter):'-');
    setText('stNotAfterSub',d.readable===true?('生效起 '+fmtTime(d.notBefore)):'-');
    setText('stHttps',d.enabled===true?'已启用':'未启用');
    setText('stHttpsSub',d.enabled===true?('端口 '+d.httpsPort):'只有明文 HTTP');
    var probe=d.probe||{};
    setText('stProbe',probe.state===true?'通过':(probe.state===false?'失败':'未完成'));
    setText('stProbeSub',probe.state===true?(probe.protocol||'-'):(probe.error||'-'));

    /* 证书信息 */
    var ck=document.getElementById('kState');
    if(ck){
      clear(ck);
      if(d.readable===true)ck.appendChild(badge('可读','ok'));
      else if(d.exists===true)ck.appendChild(badge('存在但读不出','err'));
      else ck.appendChild(badge('不存在','err'));
    }
    setText('kFile',d.certFile||'（未配置 certPath）');
    setText('kSubject',d.subject);
    setText('kIssuer',d.issuer);
    var self=document.getElementById('kSelfSigned');
    if(self){
      clear(self);
      self.appendChild(d.readable!==true?badge('-','info'):(d.selfSigned===true?badge('是（自签）','warn'):badge('否（由 CA 签发）','ok')));
    }
    setText('kNotBefore',d.readable===true?fmtTime(d.notBefore):'-');
    setText('kNotAfter',d.readable===true?fmtTime(d.notAfter):'-');
    var dl=document.getElementById('kDaysLeft');
    if(dl){
      clear(dl);
      if(d.readable!==true){dl.textContent='-';}
      else{
        dl.appendChild(document.createTextNode(String(d.daysLeft)+' 天 '));
        dl.appendChild(badge(d.level||'-',levelCls(d.level)));
      }
    }
    setText('kSha1',d.thumbprintSha1);
    setText('kSha256',d.thumbprintSha256);
    renderSans(d.sans);
    setText('kKeyAlg',d.keyAlg);
    setText('kKeySize',d.keySize?(d.keySize+' 位'):'-');
    var pv=document.getElementById('kPriv');
    if(pv){
      clear(pv);
      pv.appendChild(d.hasPrivateKey===true?badge('是（不导出）','info'):badge('否','warn'));
    }
    setText('kPort',d.httpsPort);
    setText('kLegacy',d.allowLegacyTls===true?'是（不安全）':'否（仅 TLS 1.2）');

    renderHealth(d);
    renderCountdown(d);
    renderNotes(d.notes);
  }

  function load(quiet){
    if(!quiet)setMsg(msgEl,'读取中…','');
    fetch('/api/v1/admin/cert',{cache:'no-store',headers:hdr()}).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json().then(function(j){return {status:r.status,body:j};});
    }).then(function(res){
      if(!res)return;
      var j=res.body;
      if(!j||j.ok!==true||!j.data){setMsg(msgEl,'读取失败：'+errText(j),'err');return;}
      apply(j.data);
      if(!quiet)setMsg(msgEl,'','');
      if(lastAt)lastAt.textContent='更新于 '+fmtTime(Math.floor(Date.now()/1000));
    }).catch(function(e){
      setMsg(msgEl,'网络错误：'+((e&&e.message)||e),'err');
    });
  }

  function mint(){
    var typed=window.prompt('重新签发会覆盖现有证书文件（旧文件会先备份到 backups/）。\n确认请输入 MINT（大写）：','');
    if(typed===null)return;
    if(typed!=='MINT'){setMsg(mintMsg,'确认词不正确，已取消（必须原样输入 MINT）','err');return;}

    var cn=(cnInput&&cnInput.value?cnInput.value:'').replace(/^\s+|\s+$/g,'');
    if(!/^[A-Za-z0-9._-]{1,64}$/.test(cn)){
      setMsg(mintMsg,'commonName 只能是 1-64 位字母、数字、点、下划线或短横线','err');
      return;
    }
    var years=parseInt(yearsInput&&yearsInput.value?yearsInput.value:'2',10);
    if(!(years>=1&&years<=10)){setMsg(mintMsg,'years 需在 1-10 之间','err');return;}

    setMsg(mintMsg,'签发中…','');
    fetch('/api/v1/admin/cert/mint',{
      method:'POST',
      headers:hdrJson(),
      body:JSON.stringify({confirm:'MINT',commonName:cn,years:years})
    }).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){setMsg(mintMsg,'签发失败：'+errText(j),'err');return;}
      var d=j.data||{};
      var text='已生成新的自签证书，重启服务进程后生效';
      if(d.backup)text+='；旧证书已备份为 backups/'+d.backup;
      else text+='；签发前没有旧证书，未产生备份';
      if(d.notes&&d.notes.length){
        for(var i=0;i<d.notes.length;i++){ text+='\n· '+d.notes[i]; }
      }
      setMsg(mintMsg,text,'ok');
      load(true);
    }).catch(function(e){
      setMsg(mintMsg,'网络错误：'+((e&&e.message)||e),'err');
    });
  }

  if(btnReload)btnReload.addEventListener('click',function(){load(false);});
  if(btnMint)btnMint.addEventListener('click',mint);

  load(false);
})();
""";
}

// ------------------------------ 风险点（写给后续维护者与审查者，非运行期代码）------------------------------
//
// 1) years 参数是"受理但不生效"：CertTool.Generate 内部写死 now.AddYears(2)，且本任务不允许改既有文件，
//    因此 years 只做 1-10 的合法性校验并原样回显，实际年限永远是 2 年。接口 notes 与页面文案都写明了这点，
//    绝不能对外宣称"按 years 签发"。若将来要真正支持年限，需要在 ServerSecurity.cs 里给 Generate 加参数。
//
// 2) 证书是启动时一次性加载（Program.Main 里 X509CertificateLoader.LoadPkcs12FromFile + Listen），
//    所以重新签发后**必须重启进程**。本功能不回写 server.json，也不尝试热替换 Kestrel 的证书。
//
// 3) 读取用 EphemeralKeySet，私钥只以内存句柄存在（不在磁盘留私钥缓存）；本文件没有任何 Export 调用，
//    也不输出 CertPassword。若 pfx 有口令而 server.json 里 certPassword 为空或不匹配，
//    加载会失败 —— 此时降级为 readable:false + note，接口仍是 200，页面照常能打开看原因。
//
// 4) mint 期间旧证书先备份再覆盖：备份失败直接中止（原文件不动）；生成失败时原文件已被备份，
//    但磁盘上的 certPath 可能仍是旧文件（CertTool.Generate 是"生成成功才写"，写入前不删原文件），
//    因此失败路径下服务仍可用旧证书启动 —— 这是有意的取舍：宁可签发失败，也不能让服务失去证书。
//
// 5) 并发：同一时刻只允许一次签发（SemaphoreSlim），第二次请求返回 409 CONFLICT。
//    但备份与写入都不是原子的：若进程在"备份完成、写入进行中"被强杀，certPath 可能是半个文件，
//    此时靠 backups/ 里那份备份手工恢复即可（页面会显示 backups/ 里的文件名）。
//
// 6) 相对路径的坑：certPath 若是相对路径（如 cert.pfx），读写解析基准是**进程当前工作目录**，
//    与 exe 目录不一定相同 —— 这与启动时加载证书的行为完全一致（同一条相对路径），因此不会
//    出现"页面读的是 A、Kestrel 加载的是 B"；但备份目录固定用 AppContext.BaseDirectory，
//    两者可能不在同一处。建议在 server.json 里写绝对路径，页面上的"文件"只显示文件名便于核对。
//
// 7) SAN 解析用了 X509SubjectAlternativeNameExtension（.NET 7+）。本机没有 dotnet SDK，
//    无法编译验证；该调用已整体包在 try/catch 里，解析失败只影响 SAN 展示并在 note 里留一句，
//    其它元数据与接口状态都不受影响。若目标框架版本低于 .NET 7，需改为手工解析 2.5.29.17。
