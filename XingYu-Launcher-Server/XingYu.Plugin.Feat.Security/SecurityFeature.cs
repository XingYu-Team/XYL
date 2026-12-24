// SecurityFeature.cs —— 安全加固（security）：/admin/security + GET /api/v1/admin/security
// + POST /api/v1/admin/security/limit + POST /api/v1/admin/password。
// 限流经 SDK IRateLimiter（宿主服务）读写；被拦截记录/开关服务暂缺（记 gaps）。
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Security;

internal sealed record SecurityCheck(string Id, string Title, bool Ok, string Severity, string Detail);

internal sealed class SecurityFeature
{
    private const string PagePath = "/admin/security";
    private const string ApiBase = "/api/v1/admin/security";
    private const string LimitPath = "/api/v1/admin/security/limit";
    private const string PasswordPath = "/api/v1/admin/password";
    /// <summary>
    /// 出厂测试口令的 SHA-256（小写 hex）。源码中不保留明文，只用于对"明文口令配置值"做摘要后比对：
    /// 明文配置恰好等于该出厂值时命中（自检报 err）；PBKDF2 哈希串无法反查明文，不参与判定（不误报）。
    /// </summary>
    private const string FactoryPasswordSha256 = "0c1ed914eb396cd93e1d65347c4aa16af463da346e9a801183de579f1b1de5c4";

    /// <summary>对明文口令配置值做 SHA-256 并与出厂测试口令摘要比对（仅明文；空值/异常返回 false）。</summary>
    private static bool IsFactoryPassword(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return false;
        try
        {
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plain)));
            return string.Equals(digest, FactoryPasswordSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>T04 限流守卫覆盖的 4 条 POST 路径（与管线 RateLimitOptions.GuardedPaths 同步；SDK 未提供，故此处静态列出）。</summary>
    private static readonly string[] GuardedPaths =
    {
        "/api/v1/auth/login",
        "/api/v1/admin/login",
        "/api/yggdrasil/authserver/authenticate",
        "/api/v1/user/password",
    };

    /// <summary>失败计数规则（T04 新语义）：>=400 且 !=429 记一次失败；<400 清空该 IP 计数。</summary>
    private const string FailureRule = "响应状态 >=400 且 !=429 计一次失败；<400 清空该 IP 计数；429 由限流器自身产生、不重复计数";

    /// <summary>运行期改密的持久化提示（只改内存，不回写配置）。</summary>
    private const string PasswordPersistMessage = "管理员密码已在本进程内修改并吊销全部管理员令牌；仅本进程生效，进程重启后恢复 server.json / admin.password 中配置的口令，请同步修改配置文件。";

    private readonly IPluginContext _ctx;
    internal SecurityFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Nav("安全", PagePath, "安全加固");
        _ctx.Page(PagePath, "security", BuildPageModel());
        _ctx.Route("GET", ApiBase, ApiOverview);
        _ctx.Route("POST", LimitPath, ApiLimit);
        _ctx.Route("POST", PasswordPath, ApiPassword);
    }

    private IAdminAuth Auth
    {
        get
        {
            try { return _ctx.Resolve<IAdminAuth>(); } catch { return null; }
        }
    }

    private IRateLimiter Limiter
    {
        get
        {
            try { return _ctx.Resolve<IRateLimiter>(); } catch { return null; }
        }
    }

    /// <summary>N1：管理员 401 文案本地化（宿主 ILocalizer；缺失时回退原中文，默认 zh-CN 逐字不变）。</summary>
    private string AdminErrorText(ReqCtx req, string key, string fallbackZh)
    {
        try
        {
            var loc = _ctx.Resolve<ILocalizer>();
            if (loc != null) return loc.T(req.Language, key);
        }
        catch { }
        return fallbackZh;
    }

    private async Task<bool> RequireAdminAsync(ReqCtx req)
    {
        var auth = Auth;
        if (auth == null || !auth.IsEnabled || !auth.IsAdminToken(req.BearerToken))
        {
            await req.WriteErrorAsync("UNAUTHORIZED",
                AdminErrorText(req, LocKeys.AdminTokenInvalid, "管理员令牌缺失、格式错或已过期"), 401);
            return false;
        }
        return true;
    }

    private static string Esc(string s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private PageData BuildPageModel()
    {
        var cfg = _ctx.Config;
        var model = new PageData();
        model.Vars["bindHtml"] = Esc((cfg.Bind ?? "") + ":" + cfg.Port.ToString(CultureInfo.InvariantCulture));
        model.Vars["adminHtml"] = cfg.AdminEnabled
            ? "<span class=\"badge ok\">已启用</span>"
            : "<span class=\"badge err\">未启用（管理接口一律 401）</span>";
        model.Vars["started"] = Esc(cfg.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        return model;
    }

    private async Task ApiOverview(ReqCtx req)
    {
        if (!await RequireAdminAsync(req)) return;
        var cfg = _ctx.Config;
        var auth = Auth;
        var limiter = Limiter;
        var checks = await BuildChecksAsync(limiter, auth);
        await req.WriteOkAsync(new
        {
            limit = new
            {
                enabled = limiter != null,
                failLimit = limiter?.MaxFailures ?? 0,
                windowSec = limiter?.WindowSeconds ?? 0,
                trackedIps = limiter?.ActiveBuckets ?? 0,
                blockedNow = 0,
                // additive：与 T04 新限流语义配套（4 条 POST 路径 + 失败计数规则）
                paths = GuardedPaths,
                failureRule = FailureRule,
            },
            // 宿主/限流服务未提供"最近拦截记录"查询接口（SDK IRateLimiter 仅有摘要）→ 降级为空
            blocked = Array.Empty<object>(),
            checks = checks.Select(c => new
            {
                id = c.Id,
                title = c.Title,
                ok = c.Ok,
                severity = c.Severity,
                detail = c.Detail,
            }),
            adminSessions = auth?.ActiveTokenCount ?? 0,
            adminEnabled = cfg.AdminEnabled,
            bind = cfg.Bind,
            port = cfg.Port,
        });
    }

    private async Task ApiLimit(ReqCtx req)
    {
        if (!await RequireAdminAsync(req)) return;
        var root = ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        var limiter = Limiter;
        if (limiter == null)
        {
            await req.WriteErrorAsync("INTERNAL", "限流服务不可用", 500);
            return;
        }
        var failLimit = limiter.MaxFailures;
        var windowSec = limiter.WindowSeconds;
        var hasFailLimit = obj.TryGetProperty("failLimit", out var fl);
        var hasWindow = obj.TryGetProperty("windowSec", out var we);
        var hasEnabled = obj.TryGetProperty("enabled", out var en);
        if (!hasFailLimit && !hasWindow && !hasEnabled)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "至少提供 failLimit / windowSec / enabled 之一", 400);
            return;
        }
        if (hasFailLimit)
        {
            if (fl.ValueKind != JsonValueKind.Number || !fl.TryGetInt32(out failLimit))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "failLimit 必须是整数", 400);
                return;
            }
            if (failLimit is < 1 or > 100)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "failLimit 需在 1-100 之间", 400);
                return;
            }
        }
        if (hasWindow)
        {
            if (we.ValueKind != JsonValueKind.Number || !we.TryGetInt32(out windowSec))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "windowSec 必须是整数", 400);
                return;
            }
            if (windowSec is < 10 or > 3600)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "windowSec 需在 10-3600 之间", 400);
                return;
            }
        }
        if (hasEnabled)
        {
            if (en.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "enabled 必须是 true 或 false", 400);
                return;
            }
            // IRateLimiter 无运行期开关；false 无法生效（记 gaps）
            if (en.ValueKind == JsonValueKind.False)
                _ctx.Log?.Warn("security：请求关闭限流，但当前 IRateLimiter 不支持运行期开关，已忽略 enabled=false");
        }
        limiter.Configure(failLimit, windowSec);
        _ctx.Log?.Info("登录失败限流配置已更新: failLimit=" + failLimit + " windowSec=" + windowSec + "（宿主负责清空计数）");
        await req.WriteOkAsync(new
        {
            enabled = true,
            failLimit,
            windowSec,
            trackedIps = limiter.ActiveBuckets,
            blockedNow = 0,
            reset = true,
            paths = GuardedPaths,
            failureRule = FailureRule,
        });
    }

    private async Task ApiPassword(ReqCtx req)
    {
        if (!await RequireAdminAsync(req)) return;
        var root = ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        if (!TryString(obj, "oldPassword", out var oldPassword) || !TryString(obj, "newPassword", out var newPassword))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 oldPassword 或 newPassword", 400);
            return;
        }
        if (newPassword.Length < 1 || newPassword.Length > 64)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "新密码长度需为 1-64 位", 400);
            return;
        }
        var auth = Auth;
        if (auth == null)
        {
            await req.WriteErrorAsync("INTERNAL", "管理员鉴权服务不可用", 500);
            return;
        }
        var ok = await auth.ChangePasswordAsync(oldPassword, newPassword);
        if (!ok)
        {
            // SDK 只返回 bool（无法区分"原密码错"与"运行期其他失败"）→ 按旧语义 401，gaps 记录
            await req.WriteErrorAsync("BAD_CREDENTIALS", "原密码错误", 401);
            return;
        }
        _ctx.Log?.Info("管理员密码已在运行期修改，全部管理员令牌已吊销（仅本进程生效，重启恢复配置）");
        // additive：persistent=false 表示不回写配置；message 给调用方与页面展示的明确提示
        await req.WriteOkAsync(new
        {
            changed = true,
            revokedAdminTokens = true,
            persistent = false,
            message = PasswordPersistMessage,
        });
    }

    // ------------------------------ 自检清单 ------------------------------

    private async Task<List<SecurityCheck>> BuildChecksAsync(IRateLimiter limiter, IAdminAuth auth)
    {
        var cfg = _ctx.Config;
        var list = new List<SecurityCheck>(10);
        var sessions = auth?.ActiveTokenCount ?? 0;

        // ① 出厂测试密码
        var stored = cfg.AdminPassword ?? "";
        var isHashed = stored.StartsWith("pbkdf2-sha256$", StringComparison.Ordinal);
        if (stored.Length == 0)
        {
            list.Add(new SecurityCheck("default-admin-password", "管理员密码不是出厂默认值", false, "warn",
                "未配置管理员凭据：管理台整体关闭，没有可用的管理入口"));
        }
        else if (isHashed)
        {
            list.Add(new SecurityCheck("default-admin-password", "管理员密码不是出厂默认值", true, "ok",
                "密码以 PBKDF2-SHA256 哈希存储，无法反查明文；只要不是用出厂值生成的哈希即可。运行期改密仅本进程生效（不回写 server.json / admin.password），重启恢复配置文件中的口令，请同步修改配置"));
        }
        else if (IsFactoryPassword(stored))
        {
            list.Add(new SecurityCheck("default-admin-password", "管理员密码不是出厂默认值", false, "err",
                "管理员密码仍是出厂测试口令，知道该值的人都能登录管理台；请用 --hash-password 生成哈希串替换（或改用 adminPasswordFile）"));
        }
        else
        {
            list.Add(new SecurityCheck("default-admin-password", "管理员密码不是出厂默认值", true, "ok",
                "管理员密码已改为自定义值；运行期改密仅本进程生效（不回写 server.json / admin.password），重启后恢复配置文件中的口令，请同步修改配置"));
        }

        // ② 管理台是否启用
        var adminEnabled = cfg.AdminEnabled;
        list.Add(new SecurityCheck("admin-enabled", "管理台已启用", adminEnabled, adminEnabled ? "ok" : "warn",
            adminEnabled ? "管理台已启用，当前活跃管理员令牌 " + sessions + " 个" : "未配置管理员凭据，/admin 与 /api/v1/admin/* 一律返回 401"));

        // ③ 监听地址
        var bind = cfg.Bind;
        var wildcard = bind is "0.0.0.0" or "::" or "[::]" or "*" or "+";
        list.Add(new SecurityCheck("bind-wildcard", "监听地址不是通配地址", !wildcard, wildcard ? "warn" : "ok",
            wildcard
                ? "当前监听 " + bind + ":" + cfg.Port + "，面板与全部 API 对所有网卡开放；建议改回 127.0.0.1，或前置反向代理并配置防火墙"
                : "当前只监听 " + bind + ":" + cfg.Port + "，仅本机可访问"));

        // ④ 登录失败限流
        if (limiter == null)
        {
            list.Add(new SecurityCheck("login-rate-limit", "登录失败限流已启用", false, "warn",
                "限流服务不可用（IRateLimiter 未注册）：登录接口可被无限次暴力尝试。受保护路径（仅 POST）：" + string.Join("、", GuardedPaths) + "；" + FailureRule));
        }
        else
        {
            list.Add(new SecurityCheck("login-rate-limit", "登录失败限流已启用", true, "ok",
                "已启用：同一 IP 在 " + limiter.WindowSeconds + " 秒内失败 " + limiter.MaxFailures + " 次后拦截（由 Web 管线执行）；" +
                "受保护路径（仅 POST）：" + string.Join("、", GuardedPaths) + "；" + FailureRule));
        }

        // ⑤ 管理员令牌 TTL
        var ttl = auth?.TtlMinutes ?? cfg.AdminTokenMinutes;
        list.Add(new SecurityCheck("admin-token-ttl", "管理员令牌有效期不过长", ttl <= 240, ttl <= 240 ? "ok" : "warn",
            "当前 TTL = " + ttl + " 分钟（server.json 的 adminTokenMinutes，可配 5-1440）；令牌只存内存，进程重启即失效。当前活跃 " + sessions + " 个"));

        // ⑥ 凭据存储方式（users.json 只读检查经 IStore）
        var users = await InspectUsersAsync();
        var plaintext = stored.Length > 0 && !isHashed;
        var storageNote = isHashed
            ? "管理员密码以 PBKDF2-SHA256 哈希存储（推荐）"
            : (cfg.AdminPasswordFile != null
                ? "管理员密码来自 adminPasswordFile（独立文件，请限制 ACL 且不要提交进版本库）"
                : (stored.Length > 0 ? "管理员密码以明文存在 server.json，建议用 --hash-password 生成哈希串替换" : "未配置管理员凭据"));
        list.Add(new SecurityCheck("secret-storage", "凭据不以明文保存", !plaintext && users.HashOnly, plaintext ? "warn" : "ok",
            storageNote + "；" + users.Note));

        // ⑦ 传输加密
        var probe = cfg.HttpsProbeOk;
        var tlsOk = cfg.HttpsEnabled && probe;
        var tlsSeverity = !cfg.HttpsEnabled ? "warn" : (!probe ? "err" : "ok");
        list.Add(new SecurityCheck("tls", "使用 TLS 加密传输", tlsOk, tlsSeverity,
            !cfg.HttpsEnabled
                ? "全部入口均为明文 HTTP（" + bind + ":" + cfg.Port + "），密码与 Bearer 令牌在链路上可被嗅探；可在 server.json 配 https:{enabled:true,certPath:...}，或用 --gen-cert 生成自签证书，或置于 HTTPS 反向代理之后"
                : (probe
                    ? "HTTPS 已启用（端口 " + cfg.HttpsPort + "），启动自检通过"
                    : "HTTPS 端口在监听，但启动自检未通过；请检查证书或改由反向代理终结 TLS")));

        if (cfg.HttpsEnabled)
        {
            list.Add(new SecurityCheck("https-protocol", "HTTPS 协议版本符合现代要求", probe, probe ? "ok" : "err",
                probe
                    ? "实测协商协议可用，现代浏览器可接受" + (cfg.AllowLegacyTls ? "（已设 allowLegacyTls=true，允许降级 TLS 1.0，不安全）" : "")
                    : (cfg.AllowLegacyTls ? "已设 allowLegacyTls=true：允许降级到 TLS 1.0（不安全）" : "仅允许 TLS 1.2") + "；但启动自检未通过"));
        }

        // ⑧ X-Forwarded-For 信任边界
        var proxies = cfg.TrustedProxies ?? Array.Empty<string>();
        list.Add(new SecurityCheck("trusted-proxies", "X-Forwarded-For 只在受信代理下采信",
            !(wildcard && proxies.Contains("0.0.0.0")),
            proxies.Count == 0 ? "ok" : (wildcard ? "warn" : "ok"),
            proxies.Count == 0
                ? "未配置受信代理：完全忽略 X-Forwarded-For，一律取连接对端地址，攻击者伪造该头无法绕过限流"
                : "受信代理: " + string.Join(", ", proxies) + "；仅这些地址发来的 X-Forwarded-For 被采信" + (wildcard ? "。当前绑定通配地址，请确认该列表没有把不可信网段算进去" : "")));

        // ⑨ 安全响应头
        list.Add(new SecurityCheck("security-headers", "已附加安全响应头", cfg.SecurityHeaders, cfg.SecurityHeaders ? "ok" : "warn",
            cfg.SecurityHeaders
                ? "已发送 CSP / X-Frame-Options / X-Content-Type-Options / Referrer-Policy；HTTPS 下另加 HSTS"
                : "securityHeaders 已被关闭：页面缺少 CSP 与防点击劫持头"));

        return list;
    }

    private async Task<(string Note, bool HashOnly)> InspectUsersAsync()
    {
        try
        {
            string text;
            try { text = await _ctx.Store.ReadTextAsync("users.json"); }
            catch (Exception ex) { return ("无法读取 users.json（" + ex.Message + "），未能确认存储方式", false); }
            if (string.IsNullOrWhiteSpace(text)) return ("users.json 尚未生成（首次登录才会创建），账号库为空", true);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Object)
                return ("users.json 结构不符合预期（缺少 users 对象），未能确认存储方式", false);
            var count = 0;
            var bad = 0;
            foreach (var user in users.EnumerateObject())
            {
                count++;
                var hasSalt = user.Value.ValueKind == JsonValueKind.Object &&
                              user.Value.TryGetProperty("salt", out var salt) && salt.ValueKind == JsonValueKind.String &&
                              (salt.GetString() ?? "").Length > 0;
                var hasHash = user.Value.ValueKind == JsonValueKind.Object &&
                              user.Value.TryGetProperty("hash", out var hash) && hash.ValueKind == JsonValueKind.String &&
                              (hash.GetString() ?? "").Length > 0;
                if (!hasSalt || !hasHash) bad++;
            }
            if (bad > 0)
                return ("users.json 共 " + count + " 个账号，其中 " + bad + " 个缺少 salt/hash 字段，存储方式需人工确认", false);
            return ("users.json 只存 salt+hash（已检查 " + count + " 个账号，无明文密码字段）", true);
        }
        catch (Exception ex)
        {
            return ("无法读取 users.json（" + ex.Message + "），未能确认存储方式", false);
        }
    }

    // ------------------------------ JSON 小工具 ------------------------------

    private static JsonElement? ParseObject(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.Clone();
        }
        catch { return null; }
    }

    private static bool TryString(JsonElement obj, string key, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString() ?? "";
        return true;
    }
}
