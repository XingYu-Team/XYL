// Program.cs —— 进程入口、Kestrel 装配、跨域/日志中间件、/api/v1 路由
// 职责：
//   1) 按 exe 目录读取 server.json，初始化账号库与元数据服务；
//   2) 注册中间件：CORS 头、OPTIONS 204、访问日志、异常兜底；
//   3) 分发请求：先 Yggdrasil（根路径），再 /api/v1/*，其余 404 信封。
// Yggdrasil 与 /api/v1 共用同一套账号库与令牌表。
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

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

    /// <summary>管理台密码；空串表示未配置 = 管理台关闭（不提供任何默认弱密码）。</summary>
    internal string AdminPassword { get; private init; } = "";

    internal bool AdminEnabled => AdminPassword.Length > 0;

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
            var admin = root.TryGetProperty("adminPassword", out var ae) && ae.ValueKind == JsonValueKind.String
                ? ae.GetString() : null;
            var cfg = new ServerConfig
            {
                Port = port,
                Bind = string.IsNullOrEmpty(bind) ? "127.0.0.1" : bind!,
                AdminPassword = admin ?? "",
            };
            Log.Info($"已加载 server.json: bind={cfg.Bind} port={cfg.Port}");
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
        Log.Info($"运行目录: {baseDir}");
        var cfg = ServerConfig.Load(Path.Combine(baseDir, "server.json"));
        var app = new AppCtx
        {
            Accounts = new Accounts(Path.Combine(baseDir, "users.json")),
            Meta = new Meta(Path.Combine(baseDir, "cache"), cfg.Origin),
            Ygg = new Yggdrasil(),
            Admin = new AdminAuth(cfg.AdminPassword),
            Config = cfg,
            StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        app.Ygg.Bind(app.Accounts);

        // 装配面板功能模块（反射扫描 IFeature 实现；单个功能出错只影响它自己）
        Features.Load();

        // 管理台默认关闭：没配 adminPassword 就彻底不提供服务（绝不给默认弱密码）
        if (cfg.AdminEnabled)
        {
            Log.Info("管理台已启用: /admin（管理员令牌有效期 2 小时）");
        }
        else
        {
            Log.Warn("未配置 adminPassword，管理台已禁用（/admin 页面与 /api/v1/admin/* 均不可用）");
        }

        Log.Info($"xyl_server 就绪，监听 {cfg.Bind}:{cfg.Port}，重写基址 {cfg.Origin}");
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
            k.Listen(IPAddress.Parse(cfg.Bind), cfg.Port);
        });

        var server = builder.Build();
        // 显式写出 (ctx, next) 形参：Use 的两个重载在这里会产生歧义
        server.Use((HttpContext ctx, RequestDelegate next) => AccessMiddleware(ctx, app, next));
        server.Run(ctx => Dispatch(ctx, app));
        await server.RunAsync();
        Log.Info("已退出");
        return 0;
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
