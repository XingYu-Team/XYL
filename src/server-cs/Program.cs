// Program.cs —— 进程入口、Kestrel 装配、跨域/日志中间件、/api/v1 路由
// 职责：
//   1) 按 exe 目录读取 server.json，初始化账号库与元数据服务；
//   2) 注册中间件：CORS 头、OPTIONS 204、访问日志、异常兜底；
//   3) 分发请求：先 Yggdrasil（根路径），再 /api/v1/*，其余 404 信封。
// Yggdrasil 与 /api/v1 共用同一套账号库与令牌表。
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Xyl;

/// <summary>运行期聚合上下文，避免把一堆参数在路由函数间传递。</summary>
internal sealed class AppCtx
{
    internal required Accounts Accounts { get; init; }
    internal required Meta Meta { get; init; }
    internal required Yggdrasil Ygg { get; init; }
    internal required AdminAuth Admin { get; init; }
    internal required ServerConfig Config { get; init; }
    internal long StartedAt { get; init; }
}

/// <summary>server.json 配置（缺失或非法均回落默认值）。</summary>
internal sealed class ServerConfig
{
    internal string Bind { get; private init; } = "127.0.0.1";
    internal int Port { get; private init; } = 7010;

    /// <summary>
    /// 管理台密码凭据。可能是 PBKDF2 哈希（推荐，前缀 pbkdf2-sha256$），
    /// 也可能是历史遗留的明文（兼容但会在启动时 WARN）。
    /// 空串表示未配置 = 管理台关闭（不提供任何默认弱密码）。
    /// </summary>
    internal string AdminPassword { get; private init; } = "";

    /// <summary>密码从哪里来：none / plain / hash / file，仅用于日志与自检展示。</summary>
    internal string AdminPasswordSource { get; private init; } = "none";

    internal bool AdminPasswordIsHashed => PasswordVault.LooksHashed(AdminPassword);

    internal bool AdminEnabled => AdminPassword.Length > 0;

    /// <summary>是否监听 HTTPS（需要 certPath 指向可用的 PFX）。</summary>
    internal bool HttpsEnabled { get; private init; }

    internal int HttpsPort { get; private init; } = 7011;

    /// <summary>
    /// 是否允许退回到 TLS 1.0（默认 false = 只提供 TLS 1.2）。
    /// 背景：Windows 7 的 SChannel 服务端**可能根本不支持 TLS 1.2**，此时若不强制，
    /// 它会悄悄降到 TLS 1.0 —— 而现代浏览器（Chrome/Edge/Firefox）已彻底移除 TLS 1.0/1.1，
    /// 结果是一个"看起来启用了 HTTPS、实际谁都连不上"的假安全状态。
    /// 默认 fail-closed（只给 TLS 1.2），宁可握手失败也不要静默降级。
    /// </summary>
    internal bool AllowLegacyTls { get; private init; }

    internal string CertPath { get; private init; } = "";

    internal string CertPassword { get; private init; } = "";

    /// <summary>管理员令牌有效期（分钟）。</summary>
    internal int AdminTokenMinutes { get; private init; } = 120;

    /// <summary>受信反向代理（只有它们的 X-Forwarded-For 被采信）。默认为空 = 一个都不信。</summary>
    internal IReadOnlyList<string> TrustedProxies { get; private init; } = Array.Empty<string>();

    /// <summary>是否附加安全响应头（CSP / nosniff / frame-options 等）。</summary>
    internal bool SecurityHeaders { get; private init; } = true;

    /// <summary>下游重写用的主机名：绑定通配地址时回落到 127.0.0.1。</summary>
    internal string RewriteHost =>
        Bind.Length == 0 || Bind == "0.0.0.0" || Bind == "::" ? "127.0.0.1" : Bind;

    internal string Origin => $"http://{RewriteHost}:{Port}";

    internal static ServerConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            Log.Info("未找到 server.json，使用默认配置 127.0.0.1:7010");
            return new ServerConfig();
        }
        var dir = Path.GetDirectoryName(path) ?? ".";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var port = 7010;
            if (root.TryGetProperty("port", out var pe) && pe.ValueKind == JsonValueKind.Number)
            {
                var v = pe.GetInt32();
                if (v is >= 1 and <= 65535) port = v; else Log.Warn("server.json 的 port 越界，回退 7010");
            }
            var bind = root.TryGetProperty("bind", out var be) && be.ValueKind == JsonValueKind.String
                ? be.GetString() : null;

            // 密码三种来源：adminPassword（明文或哈希串）、adminPasswordFile（内容为密码/哈希）
            var admin = "";
            var source = "none";
            if (root.TryGetProperty("adminPassword", out var ae) && ae.ValueKind == JsonValueKind.String)
            {
                admin = (ae.GetString() ?? "").Trim();
                if (admin.Length > 0) source = PasswordVault.LooksHashed(admin) ? "hash" : "plain";
            }
            if (root.TryGetProperty("adminPasswordFile", out var af) && af.ValueKind == JsonValueKind.String)
            {
                var fileSpec = af.GetString() ?? "";
                if (fileSpec.Length > 0)
                {
                    var full = Path.IsPathRooted(fileSpec) ? fileSpec : Path.Combine(dir, fileSpec);
                    try
                    {
                        var fromFile = File.ReadAllText(full).Trim();
                        if (fromFile.Length > 0)
                        {
                            admin = fromFile;
                            source = PasswordVault.LooksHashed(fromFile) ? "hash" : "file";
                        }
                        else
                        {
                            Log.Warn($"adminPasswordFile 内容为空: {full}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"读取 adminPasswordFile 失败（{ex.Message}），管理台将不可用");
                    }
                }
            }

            // HTTPS
            var httpsEnabled = false;
            var httpsPort = 7011;
            var certPath = "";
            var certPassword = "";
            var allowLegacyTls = false;
            if (root.TryGetProperty("https", out var he) && he.ValueKind == JsonValueKind.Object)
            {
                if (he.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True) httpsEnabled = true;
                if (he.TryGetProperty("port", out var hp) && hp.ValueKind == JsonValueKind.Number)
                {
                    var v = hp.GetInt32();
                    if (v is >= 1 and <= 65535 && v != port) httpsPort = v; else Log.Warn("https.port 非法或与 port 冲突，回退 7011");
                }
                if (he.TryGetProperty("certPath", out var cp) && cp.ValueKind == JsonValueKind.String)
                    certPath = cp.GetString() ?? "";
                if (he.TryGetProperty("certPassword", out var cw) && cw.ValueKind == JsonValueKind.String)
                    certPassword = cw.GetString() ?? "";
                if (he.TryGetProperty("allowLegacyTls", out var lg) && lg.ValueKind == JsonValueKind.True)
                    allowLegacyTls = true;
            }
            if (httpsEnabled)
            {
                if (certPath.Length == 0)
                {
                    Log.Warn("https.enabled=true 但未配置 https.certPath，HTTPS 监听已跳过（可用 --gen-cert 生成自签证书）");
                    httpsEnabled = false;
                }
                else
                {
                    var full = Path.IsPathRooted(certPath) ? certPath : Path.Combine(dir, certPath);
                    if (!File.Exists(full))
                    {
                        Log.Warn($"HTTPS 证书不存在: {full}，HTTPS 监听已跳过");
                        httpsEnabled = false;
                    }
                    certPath = full;
                }
            }

            // 受信代理
            var proxies = new List<string>();
            if (root.TryGetProperty("trustedProxies", out var tp) && tp.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in tp.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.String)
                    {
                        var s = (e.GetString() ?? "").Trim();
                        if (s.Length > 0) proxies.Add(s);
                    }
                }
            }

            // 管理员令牌 TTL
            var ttl = 120;
            if (root.TryGetProperty("adminTokenMinutes", out var tm) && tm.ValueKind == JsonValueKind.Number)
            {
                var v = tm.GetInt32();
                if (v is >= 5 and <= 1440) ttl = v; else Log.Warn("adminTokenMinutes 越界（5-1440），回退 120");
            }

            // 安全响应头
            var secHeaders = true;
            if (root.TryGetProperty("securityHeaders", out var sh) &&
                (sh.ValueKind == JsonValueKind.True || sh.ValueKind == JsonValueKind.False))
                secHeaders = sh.ValueKind == JsonValueKind.True;

            var cfg = new ServerConfig
            {
                Port = port,
                Bind = string.IsNullOrEmpty(bind) ? "127.0.0.1" : bind!,
                AdminPassword = admin,
                AdminPasswordSource = source,
                HttpsEnabled = httpsEnabled,
                HttpsPort = httpsPort,
                CertPath = certPath,
                CertPassword = certPassword,
                AllowLegacyTls = allowLegacyTls,
                AdminTokenMinutes = ttl,
                TrustedProxies = proxies,
                SecurityHeaders = secHeaders,
            };
            Log.Info($"已加载 server.json: bind={cfg.Bind} port={cfg.Port}" +
                     (cfg.HttpsEnabled ? $" https={cfg.HttpsPort}" : "") +
                     $" 管理员凭据={cfg.AdminPasswordSource}");
            if (source == "plain")
                Log.Warn("管理员密码以**明文**存在 server.json；建议改用 --hash-password 生成哈希串，或把密码放进 adminPasswordFile 并限制文件权限");
            if (source == "file")
                Log.Warn("管理员密码来自独立文件 adminPasswordFile（建议限制该文件权限，且不要提交进版本库）");
            return cfg;
        }
        catch (Exception ex)
        {
            Log.Warn($"server.json 解析失败（{ex.Message}），改用默认配置");
            return new ServerConfig();
        }
    }
}

/// <summary>最小日志：时间戳 + 级别 + 正文；访问日志一行一条。</summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    // 输出通道按目标分两种（本机实测约束，勿改成统一设置 Console.OutputEncoding）：
    //   · 真实控制台：直接用 Console.WriteLine，.NET 内部按 Unicode 写控制台，
    //     不经过代码页，所以不需要 chcp、也不该去改 Console.OutputEncoding
    //     （本机 chcp 65001 有缺陷：切过去后连 echo 都报 "cannot write to the device"）。
    //   · 重定向到文件/管道：Console.Out 的默认编码取自控制台代码页（本机 936），
    //     实测会写出 GBK 字节；而日志采集方按 UTF-8 解码，故这里直接写 UTF-8 字节。
    private static readonly bool Redirected = Console.IsOutputRedirected;
    private static readonly Stream? RawStdout = Redirected ? Console.OpenStandardOutput() : null;

    private static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>日志订阅者（实时日志页等）。用 [ThreadStatic] 防递归：tee 里再写日志不会无限套娃。</summary>
    private static readonly List<Action<string>> Tees = new();

    [ThreadStatic] private static bool _inTee;

    internal static void AddTee(Action<string> tee)
    {
        lock (Gate) Tees.Add(tee);
    }

    private static void Raw(string level, string msg)
    {
        var line = $"[{Stamp()}] {level} {msg}";
        lock (Gate) EmitLocked(line);
        Notify(line);
    }

    /// <summary>实际写出（调用方必须已持有 Gate）。</summary>
    private static void EmitLocked(string line)
    {
        if (!Redirected)
        {
            // 真实控制台：.NET 默认行为即可，中文正常，不碰代码页
            Console.WriteLine(line);
            return;
        }
        try
        {
            var bytes = Utf8NoBom.GetBytes(line + "\n");
            var stream = RawStdout!;
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
        catch
        {
            // 输出不可写时静默忽略，不影响服务
        }
    }

    /// <summary>通知订阅者（在锁外执行，避免 tee 内部再取日志锁导致死锁）。</summary>
    private static void Notify(string line)
    {
        if (_inTee) return;
        Action<string>[] snapshot;
        lock (Gate)
        {
            if (Tees.Count == 0) return;
            snapshot = Tees.ToArray();
        }
        _inTee = true;
        try
        {
            foreach (var tee in snapshot)
            {
                try { tee(line); } catch { /* 订阅者出错不影响日志主流程 */ }
            }
        }
        finally
        {
            _inTee = false;
        }
    }

    internal static void Info(string msg) => Raw("INFO ", msg);
    internal static void Warn(string msg) => Raw("WARN ", msg);
    internal static void Error(string msg) => Raw("ERROR", msg);

    internal static void Access(string method, string path, int status, long ms) =>
        Raw("ACCESS", $"{method} {path} {status} {ms}ms");
}

/// <summary>JSON 与响应的统一出口：信封、UTF-8 无 BOM、精确 Content-Length。</summary>
internal static class Json
{
    /// <summary>
    /// 只转义 JSON 语法必须转义的字符（引号、反斜杠、控制字符），其余原样输出：
    /// 中文不转义、上游时间串里的 '+' 也不会变成 \u002B，最贴近 C++ 版的原文透传。
    /// 响应固定为 application/json，不嵌入 HTML，因此不需 HTML 级转义。
    /// </summary>
    internal static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    internal static string Error(string code, string message) =>
        Serialize(new { ok = false, error = new { code, message } });

    internal static string Ok(object? data) => Serialize(new { ok = true, data });
}

internal static class Resp
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    internal static async Task Json(HttpContext ctx, int status, string body)
    {
        var bytes = Utf8NoBom.GetBytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes);
    }

    /// <summary>ALI（API 地址指示）头的值：面板页面据此告诉启动器真正的 Yggdrasil 前缀。</summary>
    internal const string YggdrasilApiLocation = "/api/yggdrasil/";

    /// <summary>
    /// HTML 页面响应：附带 X-Authlib-Injector-API-Location，供 authlib-injector 做服务发现。
    /// 注意：只给 HTML 页面加；/api/yggdrasil/* 的 JSON 响应**不加**（规范里自指会被忽略，
    /// 且可能干扰解析）。
    /// </summary>
    internal static async Task Html(HttpContext ctx, int status, string html)
    {
        ctx.Response.Headers["X-Authlib-Injector-API-Location"] = YggdrasilApiLocation;
        await Text(ctx, status, "text/html; charset=utf-8", html);
    }

    /// <summary>二进制响应（皮肤 PNG 等）：精确 Content-Length，可选浏览器缓存。</summary>
    internal static async Task Bytes(HttpContext ctx, int status, string contentType, byte[] body,
        int cacheSeconds = 0)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength = body.Length;
        if (cacheSeconds > 0)
            ctx.Response.Headers["Cache-Control"] = $"public, max-age={cacheSeconds}";
        await ctx.Response.Body.WriteAsync(body);
    }

    /// <summary>非 JSON 响应（HTML/CSS）：同样 UTF-8 无 BOM + 精确 Content-Length。</summary>
    internal static async Task Text(HttpContext ctx, int status, string contentType, string body)
    {
        var bytes = Utf8NoBom.GetBytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes);
    }

    /// <summary>204：无正文（Yggdrasil 多处用它表示"无结果"）。</summary>
    internal static Task NoContent(HttpContext ctx)
    {
        ctx.Response.StatusCode = 204;
        // 契约 0 节要求所有响应都带 Content-Length；204 无正文故为 0。
        // （RFC 7230 禁止 204 携带 Content-Length，若 Kestrel 拒绝设置则自动省略。）
        ctx.Response.ContentLength = 0;
        return Task.CompletedTask;
    }

    internal static Task NotFound(HttpContext ctx, string method, string path) =>
        // 类内有一个同名方法 Json(...)，这里必须限定到 Xyl.Json 静态类
        Json(ctx, 404, Xyl.Json.Error("NOT_FOUND", $"路径不存在: {method} {path}"));

    /// <summary>读请求正文（上限 64KB）。返回 null 表示超限。</summary>
    internal static async Task<string?> ReadBody(HttpContext ctx)
    {
        const int Max = 64 * 1024;
        if (ctx.Request.ContentLength is long len && len > Max) return null;
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int total = 0, n;
        while ((n = await ctx.Request.Body.ReadAsync(buf)) > 0)
        {
            total += n;
            if (total > Max) return null;
            ms.Write(buf, 0, n);
        }
        return Utf8NoBom.GetString(ms.ToArray());
    }

    /// <summary>取 Authorization: Bearer &lt;token&gt; 里的 token。</summary>
    internal static string? Bearer(HttpContext ctx)
    {
        var h = ctx.Request.Headers.Authorization.ToString();
        if (h.Length < 8 || !h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var t = h[7..].Trim();
        return t.Length == 0 ? null : t;
    }
}

internal static class Program
{
    private const string VersionPrefix = "/api/v1/meta/version/";

    private static async Task<int> Main(string[] args)
    {
        // 不要设置 Console.OutputEncoding：.NET 在真实控制台下本来就以 Unicode 写控制台，
        // 不需要代码页配合；而本机 chcp 65001 有缺陷（切到 65001 后连 echo 都报
        // "The system cannot write to the specified device."），一旦触发就把正常输出搞坏。
        // 重定向到文件时 .NET 默认也写 UTF-8 字节，同样无需补偿。
        var baseDir = AppContext.BaseDirectory;

        // 命令行子命令（不启动服务）：安全相关的离线工具
        if (TryRunCli(args, baseDir, out var cliExit)) return cliExit;

        Log.Info($"运行目录: {baseDir}");
        var cfg = ServerConfig.Load(Path.Combine(baseDir, "server.json"));

        // 受信代理必须在任何请求进来之前配置好（ClientIp 会读它）
        TrustedProxies.Configure(cfg.TrustedProxies);

        var app = new AppCtx
        {
            Accounts = new Accounts(Path.Combine(baseDir, "users.json")),
            Meta = new Meta(Path.Combine(baseDir, "cache"), cfg.Origin),
            Ygg = new Yggdrasil(),
            Admin = new AdminAuth(cfg.AdminPassword, cfg.AdminTokenMinutes),
            Config = cfg,
            StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        app.Ygg.Bind(app.Accounts);

        // 装配面板功能模块（反射扫描 IFeature 实现；单个功能出错只影响它自己）
        Features.Load();

        // 皮肤库（XungYuSkins 服务端侧）：必须早于任何 Yggdrasil profile 请求就绪
        SkinStore.PublicOrigin = cfg.Origin;
        SkinStore.Configure(baseDir);

        // 管理台默认关闭：没配 adminPassword 就彻底不提供服务（绝不给默认弱密码）
        if (cfg.AdminEnabled)
        {
            Log.Info($"管理台已启用: /admin（管理员令牌有效期 {cfg.AdminTokenMinutes} 分钟，" +
                     $"密码存储={cfg.AdminPasswordSource}）");
        }
        else
        {
            Log.Warn("未配置管理员凭据，管理台已禁用（/admin 页面与 /api/v1/admin/* 均不可用）");
        }

        Log.Info($"xyl_server 就绪，监听 {cfg.Bind}:{cfg.Port}" +
                 (cfg.HttpsEnabled ? $" 与 https:{cfg.HttpsPort}" : "") + $"，重写基址 {cfg.Origin}");
        Log.Info("Yggdrasil 端点前缀: /api/yggdrasil/");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = baseDir,
        });
        // 只用我们自己的访问日志，屏蔽框架的 Information 噪声（保留 Warning 以上）。
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            var bindIp = IPAddress.Parse(cfg.Bind);
            k.Listen(bindIp, cfg.Port);
            if (cfg.HttpsEnabled)
            {
                try
                {
                    var cert = X509CertificateLoader.LoadPkcs12FromFile(cfg.CertPath, cfg.CertPassword);
                    var protocols = cfg.AllowLegacyTls
                        ? System.Security.Authentication.SslProtocols.None      // 系统默认（Win7 上可能降到 TLS1.0）
                        : System.Security.Authentication.SslProtocols.Tls12;    // fail-closed：只给 TLS 1.2
                    k.Listen(bindIp, cfg.HttpsPort, lo => lo.UseHttps(new HttpsConnectionAdapterOptions
                    {
                        ServerCertificate = cert,
                        SslProtocols = protocols,
                    }));
                    Log.Info($"HTTPS 已启用: https://{cfg.Bind}:{cfg.HttpsPort}（证书 {cfg.CertPath}，" +
                             $"协议 {(cfg.AllowLegacyTls ? "系统默认（允许 TLS1.0 降级）" : "仅 TLS 1.2")}）");
                }
                catch (Exception ex)
                {
                    Log.Error($"HTTPS 监听配置失败，仅保留 HTTP: {ex.Message}");
                }
            }
        });

        var server = builder.Build();
        // 显式写出 (ctx, next) 形参：Use 的两个重载在这里会产生歧义
        server.Use((HttpContext ctx, RequestDelegate next) => AccessMiddleware(ctx, app, next));
        server.Run(ctx => Dispatch(ctx, app));
        // 先启动再自检 HTTPS：Win7 的 SChannel 可能压根给不出 TLS 1.2，
        // 必须在启动后立刻验证并大声报错，而不是等浏览器连不上再猜。
        await server.StartAsync();
        ProbeHttpsTls(cfg);
        await server.WaitForShutdownAsync();
        Log.Info("已退出");
        return 0;
    }

    /// <summary>
    /// 自检本机能否真的以 TLS 1.2 提供 HTTPS：连自己的 HTTPS 端口做一次 TLS1.2 握手。
    /// Win7 的 SChannel 服务端可能只支持 TLS 1.0/1.1 —— 那样浏览器必然连不上，
    /// 这里如实暴露（结果供 /admin/security 展示），不做静默降级。
    /// </summary>
    private static void ProbeHttpsTls(ServerConfig cfg)
    {
        if (!cfg.HttpsEnabled) return;
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            if (!tcp.ConnectAsync("127.0.0.1", cfg.HttpsPort).Wait(TimeSpan.FromSeconds(5)))
            {
                HttpsProbe.Note("连接本机 HTTPS 端口超时");
                Log.Warn("HTTPS 自检：连接本机 HTTPS 端口超时");
                return;
            }
            using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false,
                (_, _, _, _) => true);
            ssl.AuthenticateAsClient("localhost", null,
                System.Security.Authentication.SslProtocols.Tls12, false);
            HttpsProbe.Note(null, ssl.SslProtocol.ToString());
            Log.Info($"HTTPS 自检通过：本机可用 {ssl.SslProtocol}（{ssl.CipherAlgorithm}/{ssl.CipherStrength} 位）");
        }
        catch (Exception ex)
        {
            var msg = ex.InnerException?.Message ?? ex.Message;
            HttpsProbe.Note(msg);
            Log.Error("HTTPS 自检失败：本机 SChannel 无法以 TLS 1.2 提供服务（" + msg + "）。"
                + "现代浏览器已彻底移除 TLS 1.0/1.1，因此 https 端口在浏览器里会报 "
                + "ERR_SSL_VERSION_OR_CIPHER_MISMATCH；请改由反向代理（nginx 等自带 OpenSSL 的方案）终结 TLS，"
                + "或仅在本机使用 HTTP。确需兼容老客户端可临时设 https.allowLegacyTls=true（不安全，勿用于公网）。");
        }
    }

    /// <summary>
    /// 离线安全工具（不启动服务）：
    ///   --hash-password &lt;password&gt;        生成可写进 server.json 的 PBKDF2 哈希串
    ///   --gen-cert &lt;pfx路径&gt; [密码] [SAN...]  生成自签 TLS 证书
    ///   --help                             用法
    /// 返回 false 表示"没有匹配的子命令"，继续正常启动服务。
    /// </summary>
    private static bool TryRunCli(string[] args, string baseDir, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0) return false;
        var cmd = args[0];

        if (cmd is "--help" or "-h" or "/?")
        {
            Console.WriteLine("""
                xyl_server —— XYL 服务端

                启动（默认）:
                  xyl_server.exe

                离线安全工具:
                  xyl_server.exe --hash-password <密码>
                      生成 PBKDF2-SHA256 哈希串，填进 server.json 的 adminPassword
                      （也可以用 adminPasswordFile 指向一个只含密码的文件）

                  xyl_server.exe --gen-cert <pfx路径> [密码] [SAN...]
                      生成自签 TLS 证书（默认 SAN: localhost,127.0.0.1）
                      例: xyl_server.exe --gen-cert cert.pfx pfx-pass localhost 127.0.0.1 192.168.1.10

                配置项（server.json）:
                  bind / port / adminPassword / adminPasswordFile /
                  https:{enabled,port,certPath,certPassword} /
                  trustedProxies:[...] / adminTokenMinutes / securityHeaders
                """);
            return true;
        }

        if (cmd == "--hash-password")
        {
            if (args.Length < 2)
            {
                Console.WriteLine("用法: xyl_server.exe --hash-password <密码>");
                exitCode = 2;
                return true;
            }
            Console.WriteLine(PasswordVault.Hash(args[1]));
            Console.WriteLine("# 把上面这行填进 server.json 的 adminPassword 字段（该串以 pbkdf2-sha256$ 开头）");
            return true;
        }

        if (cmd == "--gen-cert")
        {
            if (args.Length < 2)
            {
                Console.WriteLine("用法: xyl_server.exe --gen-cert <pfx路径> [密码] [SAN...]");
                exitCode = 2;
                return true;
            }
            var pfx = Path.IsPathRooted(args[1]) ? args[1] : Path.Combine(baseDir, args[1]);
            var pw = args.Length >= 3 ? args[2] : "";
            var sans = args.Length >= 4
                ? args[3..]
                : new[] { "localhost", "127.0.0.1" };
            var okCert = CertTool.Generate(pfx, pw, sans, out var msg);
            Console.WriteLine(msg);
            exitCode = okCert ? 0 : 1;
            return true;
        }

        return false;
    }

    /// <summary>
    /// CORS（契约 0 节）+ OPTIONS 204 + 访问日志 + 指标 + 异常兜底。
    /// 功能模块的两个钩子挂在这里：PreHandle（限流等，可短路）与 Observe（审计等，只观察）。
    /// </summary>
    private static async Task AccessMiddleware(HttpContext ctx, AppCtx app, RequestDelegate next)
    {
        var sw = Stopwatch.StartNew();
        ctx.Response.OnStarting(() =>
        {
            var h = ctx.Response.Headers;
            h["Access-Control-Allow-Origin"] = "*";
            h["Access-Control-Allow-Headers"] = "Content-Type, Authorization";
            h["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            h["Connection"] = "close";
            // 安全响应头（可通过 server.json 的 securityHeaders:false 关闭）。
            // CSP 允许 'unsafe-inline'：面板页面用的是内嵌 <script>/<style>，没有外部资源。
            if (app.Config.SecurityHeaders)
            {
                h["X-Content-Type-Options"] = "nosniff";
                h["X-Frame-Options"] = "DENY";
                h["Referrer-Policy"] = "no-referrer";
                h["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";
                h["Content-Security-Policy"] =
                    "default-src 'self'; script-src 'self' 'unsafe-inline'; " +
                    "style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
                    "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
                if (ctx.Request.IsHttps) h["Strict-Transport-Security"] = "max-age=31536000";
            }
            return Task.CompletedTask;
        });
        try
        {
            if (HttpMethods.IsOptions(ctx.Request.Method))
            {
                ctx.Response.StatusCode = 204;
                ctx.Response.ContentLength = 0;
            }
            else if (!await Features.PreHandle(ctx, app))
            {
                await next(ctx);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"未处理异常: {ex}");
            if (!ctx.Response.HasStarted)
            {
                await Resp.Json(ctx, 500, Json.Error("INTERNAL", "服务端内部错误"));
            }
        }
        finally
        {
            var ms = sw.ElapsedMilliseconds;
            var path = ctx.Request.Path.Value ?? "/";
            Log.Access(ctx.Request.Method, path + ctx.Request.QueryString.Value,
                ctx.Response.StatusCode, ms);
            Metrics.Record(ctx.Request.Method, path, ctx.Response.StatusCode, ms, Features.ClientIp(ctx));
            Features.Observe(ctx, app, ms);
        }
    }

    private static async Task Dispatch(HttpContext ctx, AppCtx app)
    {
        var path = ctx.Request.Path.Value ?? "/";
        var method = ctx.Request.Method;

        // Yggdrasil 全部位于 /api/yggdrasil/* 前缀下，命中即返回
        if (await app.Ygg.TryHandle(ctx, path, method)) return;

        // 根路径不再提供 Yggdrasil 元数据（已迁到 /api/yggdrasil/）：
        // 返回 200 + meta refresh 进面板，并带 ALI 头，让启动器用根地址也能发现 API。
        if (method == "GET" && (path == "/" || path.Length == 0))
        {
            await Resp.Html(ctx, 200, Panel.IndexPage(app.Admin.Enabled));
            return;
        }

        // ---- 面板页面（HTML / CSS，内嵌，无外部依赖；HTML 一律带 ALI 头）----
        if (method == "GET" && path == "/auth/login")
        {
            await Resp.Html(ctx, 200, Panel.LoginPage);
            return;
        }
        if (method == "GET" && path == "/user")
        {
            await Resp.Html(ctx, 200, Panel.UserPage);
            return;
        }
        if (method == "GET" && path == "/assets/panel.css")
        {
            await Resp.Text(ctx, 200, "text/css; charset=utf-8", Panel.Css);
            return;
        }
        // 皮肤纹理：GET /skins/<uuid>.png（Yggdrasil textures 属性指向这里）
        if (method == "GET" && path.StartsWith("/skins/", StringComparison.Ordinal) &&
            path.EndsWith(".png", StringComparison.Ordinal))
        {
            var uuid = path["/skins/".Length..^".png".Length];
            if (uuid.Length == 0 || uuid.Contains('/'))
            {
                await Resp.NotFound(ctx, method, path);
                return;
            }
            var png = SkinStore.ReadBytesByUuid(uuid);
            if (png is null)
            {
                await Resp.NotFound(ctx, method, path);
                return;
            }
            await Resp.Bytes(ctx, 200, "image/png", png, cacheSeconds: 60);
            return;
        }
        if (method == "GET" && path == "/admin")
        {
            if (!app.Admin.Enabled)
            {
                await Resp.NotFound(ctx, method, path);
                return;
            }
            await Resp.Html(ctx, 200, Panel.AdminPage());
            return;
        }

        // ---- /api/v1/* ----
        if (method == "GET" && path == "/api/v1/health") await Health(ctx, app);
        else if (method == "POST" && path == "/api/v1/auth/login") await Login(ctx, app);
        else if (method == "GET" && path == "/api/v1/auth/me") await Me(ctx, app);
        else if (method == "POST" && path == "/api/v1/auth/logout") await Logout(ctx, app);
        else if (method == "GET" && path == "/api/v1/meta/versions") await Versions(ctx, app);
        else if (method == "GET" && path.StartsWith(VersionPrefix, StringComparison.Ordinal))
            await Version(ctx, app, path[VersionPrefix.Length..]);
        else if (method == "POST" && path == "/api/v1/admin/login") await AdminLogin(ctx, app);
        else if (method == "GET" && path == "/api/v1/admin/stats") await AdminStats(ctx, app);
        else if (method == "GET" && path == "/api/v1/admin/users") await AdminUsers(ctx, app);
        else if (method == "POST" && path == "/api/v1/admin/reset") await AdminReset(ctx, app);
        else if (method == "POST" && path == "/api/v1/admin/kick") await AdminKick(ctx, app);
        else if (method == "POST" && path == "/api/v1/user/password") await UserPassword(ctx, app);
        else if (method == "GET" && path == "/api/v1/admin/features") await AdminFeatures(ctx, app);
        // 面板功能模块（/admin/* 页面、/api/v1/admin/* 扩展接口）统一在最后分发：
        // 核心路由永远优先，功能模块只能补位，不能覆盖。
        else if (await Features.Dispatch(ctx, app, method, path)) { }
        else
            await Resp.NotFound(ctx, method, path);
    }

    // ------------------------------ /api/v1 端点 ------------------------------

    private static Task Health(HttpContext ctx, AppCtx app)
    {
        var uptime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - app.StartedAt;
        return Resp.Json(ctx, 200, Json.Ok(new { server = "xyl", version = "0.1.0", uptimeSec = uptime }));
    }

    private static async Task Login(HttpContext ctx, AppCtx app)
    {
        var body = await Resp.ReadBody(ctx);
        if (body is null) { await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "请求体超过 64KB 上限")); return; }
        if (!TryParseObject(body, out var root)) { await BadRequest(ctx); return; }
        if (!TryString(root, "username", out var username) || !TryString(root, "password", out var password))
            { await BadRequest(ctx, "缺少字符串字段 username 或 password"); return; }

        var lr = app.Accounts.Login(username, password);
        if (lr.Ok)
        {
            { await Resp.Json(ctx, 200, Json.Ok(new
            {
                token = lr.Token,
                uuid = lr.Uuid,
                username = lr.Username,
                accessToken = lr.Token,
                userType = "legacy",
            })); return; }
        }
        if (lr.BadRequest) { await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", lr.Message)); return; }
        if (lr.BadCredentials) { await Resp.Json(ctx, 401, Json.Error("BAD_CREDENTIALS", "用户名或密码错误")); return; }
        { await Resp.Json(ctx, 500, Json.Error("INTERNAL", lr.Message.Length == 0 ? "服务端内部错误" : lr.Message)); return; }
    }

    private static async Task Me(HttpContext ctx, AppCtx app)
    {
        var token = Resp.Bearer(ctx);
        if (token is null || !app.Accounts.Lookup(token, out var info)) { await Unauthorized(ctx); return; }
        await Resp.Json(ctx, 200, Json.Ok(new { username = info.Username, uuid = info.Uuid, issuedAt = info.IssuedAt }));
    }

    private static async Task Logout(HttpContext ctx, AppCtx app)
    {
        var token = Resp.Bearer(ctx);
        if (token is null || !app.Accounts.Lookup(token, out _)) { await Unauthorized(ctx); return; }
        app.Accounts.Logout(token);
        await Resp.Json(ctx, 200, Json.Ok(new { loggedOut = true }));
    }

    private static async Task Versions(HttpContext ctx, AppCtx app)
    {
        var (status, body) = await app.Meta.VersionsAsync();
        await Resp.Json(ctx, status, body);
    }

    private static async Task Version(HttpContext ctx, AppCtx app, string id)
    {
        var (status, body) = await app.Meta.VersionAsync(id);
        await Resp.Json(ctx, status, body);
    }

    // ------------------------------ 管理台 / 自助改密端点 ------------------------------

    /// <summary>未配置 adminPassword 时，管理 API 一律按"未授权"处理（不暴露端点细节）。</summary>
    internal static Task AdminDisabled(HttpContext ctx) =>
        Resp.Json(ctx, 401, Json.Error("UNAUTHORIZED", "管理台未启用（server.json 未配置 adminPassword）"));

    /// <summary>校验管理员 Bearer；失败时已写好 401 响应。功能模块也用它做鉴权。</summary>
    internal static async Task<bool> RequireAdmin(HttpContext ctx, AppCtx app)
    {
        if (!app.Admin.Enabled)
        {
            await AdminDisabled(ctx);
            return false;
        }
        var token = Resp.Bearer(ctx);
        if (token is null || !app.Admin.Validate(token))
        {
            await Resp.Json(ctx, 401, Json.Error("UNAUTHORIZED", "管理员令牌缺失、格式错或已过期"));
            return false;
        }
        return true;
    }

    private static async Task AdminLogin(HttpContext ctx, AppCtx app)
    {
        if (!app.Admin.Enabled)
        {
            await AdminDisabled(ctx);
            return;
        }
        var body = await Resp.ReadBody(ctx);
        if (body is null || !TryParseObject(body, out var root))
        {
            await BadRequest(ctx);
            return;
        }
        if (!TryString(root, "password", out var password))
        {
            await BadRequest(ctx, "缺少字符串字段 password");
            return;
        }
        if (!app.Admin.VerifyPassword(password))
        {
            await Resp.Json(ctx, 401, Json.Error("UNAUTHORIZED", "管理员密码错误"));
            return;
        }
        var token = app.Admin.Issue();
        if (token is null)
        {
            await AdminDisabled(ctx);
            return;
        }
        await Resp.Json(ctx, 200, Json.Ok(new { token }));
    }

    private static async Task AdminStats(HttpContext ctx, AppCtx app)
    {
        if (!await RequireAdmin(ctx, app)) return;
        var (cachedVersions, _) = app.Meta.Stats();
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            users = app.Accounts.UserCount,
            activeTokens = app.Accounts.ActiveTokenCount,
            versionsCached = cachedVersions,
            bind = app.Config.Bind,
            port = app.Config.Port,
        }));
    }

    private static async Task AdminUsers(HttpContext ctx, AppCtx app)
    {
        if (!await RequireAdmin(ctx, app)) return;
        var users = app.Accounts.ListUsers().Select(u => new
        {
            username = u.Username,
            uuid = u.Uuid,
            createdAt = u.CreatedAt,
            iconline = u.Online,   // 字段名按任务书字面；语义 = 该用户当前是否有活跃令牌
        });
        await Resp.Json(ctx, 200, Json.Ok(users));
    }

    private static async Task AdminReset(HttpContext ctx, AppCtx app)
    {
        if (!await RequireAdmin(ctx, app)) return;
        var body = await Resp.ReadBody(ctx);
        if (body is null || !TryParseObject(body, out var root))
        {
            await BadRequest(ctx);
            return;
        }
        if (!TryString(root, "username", out var username) ||
            !TryString(root, "newPassword", out var newPassword))
        {
            await BadRequest(ctx, "缺少字符串字段 username 或 newPassword");
            return;
        }
        if (!Accounts.IsValidPassword(newPassword))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "新密码长度需为 1-64 位"));
            return;
        }
        if (!app.Accounts.UserExists(username))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"用户不存在: {username}"));
            return;
        }
        var revoked = app.Accounts.RevokeAllForUser(username);
        if (!app.Accounts.ResetPassword(username, newPassword))
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "重置密码失败"));
            return;
        }
        await Resp.Json(ctx, 200, Json.Ok(new { reset = true, username, revokedTokens = revoked }));
    }

    private static async Task AdminKick(HttpContext ctx, AppCtx app)
    {
        if (!await RequireAdmin(ctx, app)) return;
        var body = await Resp.ReadBody(ctx);
        if (body is null || !TryParseObject(body, out var root))
        {
            await BadRequest(ctx);
            return;
        }
        if (!TryString(root, "username", out var username))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }
        if (!app.Accounts.UserExists(username))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"用户不存在: {username}"));
            return;
        }
        var revoked = app.Accounts.RevokeAllForUser(username);
        await Resp.Json(ctx, 200, Json.Ok(new { kicked = true, username, revokedTokens = revoked }));
    }

    /// <summary>用户自助改密：Bearer 用户令牌 + 旧密码校验；成功后该用户全部令牌失效。</summary>
    private static async Task UserPassword(HttpContext ctx, AppCtx app)
    {
        var token = Resp.Bearer(ctx);
        if (token is null || !app.Accounts.Lookup(token, out var info))
        {
            await Unauthorized(ctx);
            return;
        }
        var body = await Resp.ReadBody(ctx);
        if (body is null || !TryParseObject(body, out var root))
        {
            await BadRequest(ctx);
            return;
        }
        if (!TryString(root, "oldPassword", out var oldPassword) ||
            !TryString(root, "newPassword", out var newPassword))
        {
            await BadRequest(ctx, "缺少字符串字段 oldPassword 或 newPassword");
            return;
        }
        if (!Accounts.IsValidPassword(newPassword))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "新密码长度需为 1-64 位"));
            return;
        }
        if (!app.Accounts.ChangePassword(info.Username, oldPassword, newPassword, out var badOldPassword))
        {
            if (badOldPassword)
                await Resp.Json(ctx, 401, Json.Error("BAD_CREDENTIALS", "原密码错误"));
            else
                await Resp.Json(ctx, 500, Json.Error("INTERNAL", "修改密码失败"));
            return;
        }
        await Resp.Json(ctx, 200, Json.Ok(new { changed = true }));
    }

    /// <summary>已装配的面板功能清单（自检与诊断用）。</summary>
    private static async Task AdminFeatures(HttpContext ctx, AppCtx app)
    {
        if (!await RequireAdmin(ctx, app)) return;
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            count = Features.All.Count,
            features = Features.All.Select(f => new { id = f.Id, title = f.Title }),
        }));
    }

    private static Task Unauthorized(HttpContext ctx) =>
        Resp.Json(ctx, 401, Json.Error("UNAUTHORIZED", "token 缺失、格式错或已失效"));

    private static Task BadRequest(HttpContext ctx, string msg = "请求体不是合法 JSON 对象") =>
        Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", msg));

    // ------------------------------ 小工具 ------------------------------

    internal static bool TryParseObject(string text, out JsonElement root)
    {
        root = default;
        if (text.Length == 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryString(JsonElement obj, string key, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString() ?? "";
        return true;
    }
}
