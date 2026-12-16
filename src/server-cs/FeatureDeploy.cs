// FeatureDeploy.cs —— 面板功能：部署 / 反向代理配置助手
//
// 页面：GET /admin/deploy
// 接口：GET /api/v1/admin/deploy?domain=&prefix=   生成配置片段 + 上线前提醒（需管理员）
//
// 本模块的全部价值在"提醒"，不只是生成几段配置：
//   1) trustedProxies 为空却要挂反向代理时，内核不采信 X-Forwarded-For，
//      所有经代理的请求都会被算成代理自己的地址 —— 限流与会话分桶退化成"所有人共用一个桶"，
//      只要有人刷几次登录，全员一起被 429。这条必须最显眼（.badge.err）。
//   2) bind 是通配地址时，Kestrel 等于直接暴露到公网，绕过代理的 TLS 与访问日志。
//   3) 已在 server.json 开启直连 HTTPS 时，要提醒是"代理终结 TLS"还是"继续直连"，二选一。
//
// 安全设计（写死在本文件里的三条底线）：
//   1) 只读 app.Config 的**非敏感**字段（bind/port/https/trustedProxies/adminTokenMinutes）。
//      绝不读取也绝不输出证书口令、管理员密码、证书文件路径或任何令牌。
//      生成的配置片段里连"密码占位符"都没有，避免诱导用户把口令写进配置文件。
//   2) 域名与前缀是**唯一**进入配置文本的外部输入，因此做白名单校验：
//      域名只允许 [A-Za-z0-9._-]，前缀只允许 / 开头且只含 [A-Za-z0-9_/-]，
//      并显式拒绝 ".." 与 "//"。非法一律 400 BAD_REQUEST，绝不"先拼再洗"。
//   3) 拼进 HTML 的动态值全部过 Shell.Esc()；
//      前端刷新得到的片段/提醒/清单一律 createElement + textContent 写入，全程不拼接任何 HTML 片段。
//
// 端口与绑定一律取自当前生效配置（app.Config），不硬编码 7010。
using System.Text;

namespace Xyl;

internal sealed class FeatureDeploy : IFeature
{
    private const string PagePath = "/admin/deploy";
    private const string ApiPath = "/api/v1/admin/deploy";

    /// <summary>域名占位（未填域名时用；Caddy 的站点名不能用 "_"，nginx 的 server_name 可以）。</summary>
    private const string DomainPlaceholder = "xyl.example.com";

    /// <summary>某个配置片段。</summary>
    private sealed record Snippet(string Id, string Title, string Language, string Content);

    /// <summary>一条提醒：severity = err / warn / info。</summary>
    private sealed record Notice(string Severity, string Title, string Detail);

    /// <summary>server.json 里需要改的一个键。</summary>
    private sealed record Hint(string Key, string Value, string Reason);

    /// <summary>一次生成的完整结果（页面首屏与接口共用同一套生成逻辑）。</summary>
    private sealed record Doc(string Domain, string Prefix, string Upstream,
        IReadOnlyList<Snippet> Snippets, IReadOnlyList<Notice> Warnings,
        IReadOnlyList<Hint> Hints, IReadOnlyList<string> Checklist);

    public string Id => "deploy";

    public string Title => "部署助手";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        // 页面只是静态骨架：bind / 端口 / trustedProxies 与本页生成的片段一律由管理员令牌调接口取回，
        // 页面源码里不放任何服务器配置（与本仓其他功能页同一约定）。
        r.Page(PagePath, _ => Shell.Admin("部署助手", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiGet);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/deploy?domain=&prefix=
    /// domain 与 prefix 走白名单校验（它们会进配置文本），非法 400 BAD_REQUEST。
    /// 只输出部署所需的公开信息，不含任何凭据。
    /// </summary>
    private static async Task ApiGet(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var query = ctx.Request.Query;
        var rawDomain = (query["domain"].ToString() ?? "").Trim();
        var rawPrefix = (query["prefix"].ToString() ?? "").Trim();

        if (!ValidDomain(rawDomain, out var domainError))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", domainError));
            return;
        }
        if (!ValidPrefix(rawPrefix, out var prefix, out var prefixError))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", prefixError));
            return;
        }

        var doc = Build(rawDomain, prefix, app.Config);
        var body = Json.Ok(new
        {
            domain = doc.Domain,
            prefix = doc.Prefix,
            upstream = doc.Upstream,
            // 页面顶部"当前生效配置"要显示的值：全部来自当前 config，非敏感项，且只给管理员令牌持有者。
            config = new
            {
                bind = app.Config.Bind,
                port = app.Config.Port,
                httpsEnabled = app.Config.HttpsEnabled,
                httpsPort = app.Config.HttpsPort,
                trustedProxies = app.Config.TrustedProxies.ToArray(),
                adminTokenMinutes = app.Config.AdminTokenMinutes,
            },
            snippets = doc.Snippets.Select(s => new
            {
                id = s.Id,
                title = s.Title,
                language = s.Language,
                content = s.Content,
            }),
            warnings = doc.Warnings.Select(w => new
            {
                severity = w.Severity,
                title = w.Title,
                detail = w.Detail,
            }),
            serverJsonHints = doc.Hints.Select(h => new
            {
                key = h.Key,
                value = h.Value,
                reason = h.Reason,
            }),
            checklist = doc.Checklist,
        });
        await Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 生成逻辑 ------------------------------

    /// <summary>把当前配置 + 用户输入组装成一份完整结果。纯函数，不碰 IO、不读凭据。</summary>
    private static Doc Build(string domain, string prefix, ServerConfig cfg)
    {
        var upstream = Upstream(cfg);
        // Caddy 的站点地址必须有真实名字；未填域名时给占位并在页面上提示先填。
        var caddyHost = domain.Length > 0 ? domain : DomainPlaceholder;
        // nginx 允许 server_name _;（未填域名时用它，避免写死一个假域名）。
        var serverName = domain.Length > 0 ? domain : "_";

        var snippets = new List<Snippet>
        {
            new("caddy", "Caddy（自动证书，最省事）", "caddy", CaddySnippet(caddyHost, upstream, prefix)),
            new("nginx", "nginx（443 + TLS）", "nginx", NginxTlsSnippet(serverName, upstream, prefix)),
            new("nginx-plain", "nginx（80，仅内网）", "nginx", NginxPlainSnippet(serverName, upstream, prefix)),
        };

        var warnings = new List<Notice>();
        var hints = new List<Hint>();

        // 1) 最核心的一条：没有受信代理，限流与会话分桶会失效。
        if (cfg.TrustedProxies.Count == 0)
        {
            warnings.Add(new Notice("err", "缺少受信代理配置（必须修复）",
                "server.json 的 trustedProxies 当前为空，内核默认不采信任何 X-Forwarded-For。" +
                "一旦前面挂了反向代理，每个请求的对端地址都是代理自己（例如 127.0.0.1），" +
                "登录失败限流与会话分桶会把全部用户算进同一个桶：" +
                "攻击者刷几次就能让所有人一起收到 429。" +
                "请务必在 server.json 里加 \"trustedProxies\": [\"127.0.0.1\"]（代理与 Kestrel 同机时），改完重启服务。"));
            hints.Add(new Hint("trustedProxies", "[\"127.0.0.1\"]",
                "只有这些对端的 X-Forwarded-For 会被采信；代理与 Kestrel 同机就填 127.0.0.1，跨机填代理的内网地址。"));
        }
        else
        {
            hints.Add(new Hint("trustedProxies", Json.Serialize(cfg.TrustedProxies.ToArray()),
                "已配置。请确认列出的地址就是反向代理的对端地址，否则真实客户端 IP 仍然取不到。"));
        }

        // 2) bind 是通配地址 = 绕过代理直接暴露。
        if (IsWildcardBind(cfg.Bind))
        {
            warnings.Add(new Notice("warn", "Kestrel 监听在通配地址（不建议直接对公网）",
                "当前 bind = \"" + (cfg.Bind.Length == 0 ? "(空)" : cfg.Bind) + "\"，Kestrel 会监听所有网卡，" +
                "这等于让 7010 端口可以被公网直连，反向代理提供的 TLS、访问日志与限流全部形同虚设。" +
                "建议把 bind 改回 127.0.0.1，只让代理监听 80/443 对外。" +
                "（Win7 上的旧版 Windows 服务端尤其要注意：通配绑定会同时监听 IPv4 与 IPv6。）"));
            hints.Add(new Hint("bind", "\"127.0.0.1\"",
                "只监听本机回环，由反向代理转发进来；改完记得确认 Kestrel 端口不再对外可达。"));
        }

        // 3) 已开启直连 HTTPS：两种 TLS 终结方式只能选一种。
        if (cfg.HttpsEnabled)
        {
            warnings.Add(new Notice("info", "已启用直连 HTTPS",
                "本服务同时监听 https（端口 " + cfg.HttpsPort + "，证书来自 server.json 的 certPath）。" +
                "既可以由代理终结 TLS 后以明文反代到 HTTP 端口，也可以让代理直接反代到 HTTPS 端口；" +
                "两种方式选一种即可，不要在同一站点上混用。若选择直连 HTTPS，请把片段里的 proxy_pass " +
                "改成 https:// 并把上游端口换成 " + cfg.HttpsPort + "。"));
        }

        // 4) 子路径部署的额外说明（ALI 头是相对路径，所以子路径可直接用）。
        if (prefix.Length > 0)
        {
            warnings.Add(new Notice("info", "子路径部署 " + prefix,
                "ALI 头（X-Authlib-Injector-API-Location）给的是相对路径 /api/yggdrasil/，" +
                "启动器会基于访问地址拼出完整 URL，所以子路径部署不需要客户端额外配置。" +
                "但反向代理必须先把 " + prefix + " 前缀剥掉再转发（下面的片段已经写好），" +
                "否则上游收到的路径会带着前缀，直接 404。"));
        }

        var checklist = new List<string>
        {
            "把域名解析（A / AAAA 记录）指向服务器公网地址，等 DNS 生效",
            "证书：Caddy 自动申请与续期；nginx 自行 certbot 申请或放置自签证书",
            "在 server.json 添加或确认 trustedProxies（本页提醒区给出精确值）",
            "把 bind 收回到 127.0.0.1，只让反向代理监听 80 / 443",
            "重启服务后用 https://域名/admin 登录，再回到本页确认提醒全部为正常",
            "用外网访问 /api/v1/health 确认 200，并确认 Kestrel 端口已无法从公网直连",
        };
        if (cfg.AdminTokenMinutes is < 5 or > 1440)
        {
            checklist.Add("adminTokenMinutes 超出建议范围 5-1440 分钟，请复核 server.json");
        }

        return new Doc(domain.Length > 0 ? domain : "_", prefix, upstream,
            snippets, warnings, hints, checklist);
    }

    /// <summary>上游地址：绑定通配地址时用回环，IPv6 字面量加方括号。</summary>
    private static string Upstream(ServerConfig cfg)
    {
        var host = cfg.RewriteHost;
        if (host.Length == 0 || host == "*" || host == "+") host = "127.0.0.1";
        if (host.IndexOf(':') >= 0 && host[0] != '[') host = "[" + host + "]";
        return host + ":" + cfg.Port;
    }

    /// <summary>是否是"监听所有网卡"的通配绑定。</summary>
    private static bool IsWildcardBind(string bind)
    {
        var b = (bind ?? "").Trim();
        return b.Length == 0 || b == "*" || b == "+" || b == "0.0.0.0"
            || b == "::" || b == "[::]" || b == "any" || b == "0:0:0:0:0:0:0:0";
    }

    // ------------------------------ 三种配置片段 ------------------------------

    /// <summary>Caddy 2：自动证书。子路径部署用 handle_path，它会先剥掉前缀。</summary>
    private static string CaddySnippet(string host, string upstream, string prefix)
    {
        var sb = new StringBuilder();
        sb.Append("# Caddy 2：首个请求自动申请证书，之后自动续期。改完执行 reload 即可\n");
        sb.Append(host).Append(" {\n");
        sb.Append("    encode zstd gzip\n\n");
        if (prefix.Length > 0)
        {
            sb.Append("    # 子路径部署：handle_path 会先剥掉 ").Append(prefix).Append(" 前缀再转发\n");
            sb.Append("    handle_path ").Append(prefix).Append("/* {\n");
            sb.Append("        reverse_proxy ").Append(upstream).Append('\n');
            sb.Append("    }\n");
        }
        else
        {
            sb.Append("    reverse_proxy ").Append(upstream).Append('\n');
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>nginx：443 + TLS 终结。</summary>
    private static string NginxTlsSnippet(string serverName, string upstream, string prefix)
    {
        var sb = new StringBuilder();
        sb.Append("# nginx：由 nginx 终结 TLS。证书路径按实际修改（下例假定 /etc/ssl/xyl/）\n");
        sb.Append("server {\n");
        sb.Append("    listen 443 ssl;\n");
        sb.Append("    server_name ").Append(serverName).Append(";\n\n");
        sb.Append("    ssl_certificate     /etc/ssl/xyl/fullchain.pem;\n");
        sb.Append("    ssl_certificate_key /etc/ssl/xyl/privkey.pem;\n");
        sb.Append("    ssl_protocols       TLSv1.2 TLSv1.3;\n");
        sb.Append("    ssl_session_cache   shared:SSL:10m;\n");
        sb.Append("    ssl_session_timeout 10m;\n\n");
        AppendLocation(sb, upstream, prefix);
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>nginx：80 明文，只给内网用。</summary>
    private static string NginxPlainSnippet(string serverName, string upstream, string prefix)
    {
        var sb = new StringBuilder();
        sb.Append("# nginx：80 明文，只能在内网使用。不要把这个 server 暴露到公网\n");
        sb.Append("server {\n");
        sb.Append("    listen 80;\n");
        sb.Append("    server_name ").Append(serverName).Append(";\n\n");
        sb.Append("    # 只放行内网网段，其余一律拒绝\n");
        sb.Append("    allow 127.0.0.1;\n");
        sb.Append("    allow 10.0.0.0/8;\n");
        sb.Append("    allow 172.16.0.0/12;\n");
        sb.Append("    allow 192.168.0.0/16;\n");
        sb.Append("    deny  all;\n\n");
        AppendLocation(sb, upstream, prefix);
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>nginx location 块（含反代头）。prefix 非空时末尾的 / 会剥掉前缀。</summary>
    private static void AppendLocation(StringBuilder sb, string upstream, string prefix)
    {
        if (prefix.Length > 0)
        {
            sb.Append("    location ").Append(prefix).Append("/ {\n");
            sb.Append("        # proxy_pass 末尾的 / 会先剥掉 ").Append(prefix).Append(" 前缀再转发\n");
            sb.Append("        proxy_pass http://").Append(upstream).Append("/;\n");
        }
        else
        {
            sb.Append("    location / {\n");
            sb.Append("        proxy_pass http://").Append(upstream).Append(";\n");
        }
        sb.Append("        proxy_http_version 1.1;\n");
        sb.Append("        # 让上游看到真实 Host 与真实客户端 IP（配合 server.json 的 trustedProxies 才生效）\n");
        sb.Append("        proxy_set_header Host $host;\n");
        sb.Append("        proxy_set_header X-Real-IP $remote_addr;\n");
        sb.Append("        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;\n");
        sb.Append("        proxy_set_header X-Forwarded-Proto $scheme;\n");
        sb.Append("        # 备份导入 / 皮肤上传较大，超时与体积都要放宽\n");
        sb.Append("        client_max_body_size 64m;\n");
        sb.Append("        proxy_read_timeout 300s;\n");
        sb.Append("        proxy_send_timeout 300s;\n");
        sb.Append("    }\n");
    }

    // ------------------------------ 输入校验 ------------------------------

    /// <summary>域名白名单校验：空串合法（表示"还没填"）；只允许 [A-Za-z0-9._-]。</summary>
    private static bool ValidDomain(string s, out string error)
    {
        error = "";
        if (s.Length == 0) return true;
        if (s.Length > 253)
        {
            error = "域名过长（上限 253 字符）";
            return false;
        }
        if (s.Contains("..", StringComparison.Ordinal))
        {
            error = "域名不能包含连续的 .";
            return false;
        }
        if (s[0] == '.' || s[0] == '-')
        {
            error = "域名不能以 . 或 - 开头";
            return false;
        }
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            var ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                     || c == '.' || c == '_' || c == '-';
            if (!ok)
            {
                error = "域名只允许字母、数字与 . _ -（不要带协议与路径，例如填 xyl.example.com）";
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 子路径前缀校验：必须以 / 开头，只允许 [A-Za-z0-9_/-]；去掉末尾多余的 /；
    /// 单独的 "/" 等价于"根路径"（归一化为空串）。显式拒绝 .. 与 //。
    /// </summary>
    private static bool ValidPrefix(string s, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        var p = (s ?? "").Trim();
        while (p.Length > 1 && p.EndsWith("/", StringComparison.Ordinal)) p = p[..^1];
        if (p.Length == 0 || p == "/") return true;
        if (p[0] != '/')
        {
            error = "子路径前缀必须以 / 开头（例如 /xyl）";
            return false;
        }
        if (p.Length > 64)
        {
            error = "子路径前缀过长（上限 64 字符）";
            return false;
        }
        if (p.Contains("..", StringComparison.Ordinal))
        {
            error = "子路径前缀不能包含 ..";
            return false;
        }
        if (p.Contains("//", StringComparison.Ordinal))
        {
            error = "子路径前缀不能包含 //";
            return false;
        }
        for (var i = 1; i < p.Length; i++)
        {
            var c = p[i];
            var ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                     || c == '_' || c == '-' || c == '/';
            if (!ok)
            {
                error = "子路径前缀只允许字母、数字与 _ - /";
                return false;
            }
        }
        normalized = p;
        return true;
    }

    // ------------------------------ 页面渲染 ------------------------------

    /// <summary>本页专用微调样式（共享的 panel.css 不能改）。</summary>
    private const string Head = """
<style>
.muted{color:var(--muted)}
#domain{min-width:200px}
#prefix{min-width:160px}
.snip{margin-top:16px}
.snip .code{max-height:300px}
.warn-item{border-left:3px solid var(--line);padding:2px 0 4px 12px;margin:10px 0}
.warn-item.err{border-left-color:var(--err)}
.warn-item.warn{border-left-color:#d4a72c}
.warn-item.info{border-left-color:var(--accent)}
.warn-item .t{font-weight:600;margin:6px 0 2px}
.checklist{margin:6px 0 0 20px;padding:0}
.checklist li{margin:4px 0}
#hintBox .table-wrap{max-height:300px}
</style>
""";

    /// <summary>
    /// 页面骨架：纯静态标记，不含任何服务器配置。
    /// bind / 端口 / trustedProxies / 令牌有效期与生成的片段全部由脚本带管理员 Bearer 调接口后填入。
    /// </summary>
    private const string Body = """
<div class="card">
  <h1>部署 / 反向代理配置助手</h1>
  <div class="small muted">按当前生效的 <span class="mono">server.json</span> 生成 Caddy / nginx 配置片段，并提示上线前必须改的配置。生成的片段与说明<b>不含任何密码、证书口令或令牌</b>；本页源码里也不含任何服务器配置，全部由登录后的管理接口取回。</div>
  <div class="kv mt">
    <div class="k">监听地址 bind</div><div class="mono" id="cfgBind">-</div>
    <div class="k">HTTP 端口</div><div class="mono" id="cfgPort">-</div>
    <div class="k">直连 HTTPS</div><div id="cfgHttps">-</div>
    <div class="k">受信反向代理</div><div class="mono" id="cfgProxies">-</div>
    <div class="k">管理员令牌有效期</div><div id="cfgTtl">-</div>
  </div>
</div>

<div class="card">
  <h2>关键提醒</h2>
  <div id="warnBox"><div class="empty">登录管理台后显示</div></div>
</div>

<div class="card">
  <h2>生成参数</h2>
  <div class="toolbar">
    <input id="domain" type="text" placeholder="xyl.example.com" spellcheck="false" autocomplete="off">
    <input id="prefix" type="text" placeholder="/xyl（可留空）" spellcheck="false" autocomplete="off">
    <button id="btnGen" type="button" class="primary">生成</button>
    <button id="btnAll" type="button">复制为纯文本</button>
  </div>
  <div class="small muted">域名只允许字母、数字与 <span class="mono">. _ -</span>；子路径前缀必须以 <span class="mono">/</span> 开头，只允许 <span class="mono">字母 数字 _ - /</span>。未填域名时，nginx 片段用 <span class="mono">server_name _;</span>，Caddy 片段用占位域名 xyl.example.com，请先填真实域名再复制。</div>
  <div id="genMsg" class="msg"></div>
</div>

<div class="card">
  <h2>配置片段（三段，各自可单独复制）</h2>
  <div id="snippetBox"><div class="empty">登录管理台后显示</div></div>
</div>

<div class="card">
  <h2>server.json 需要修改的键</h2>
  <div class="small muted">合并进现有文件后重启服务；只改这几项，不要整份覆盖。</div>
  <div id="hintBox" class="mt"><div class="empty">登录管理台后显示</div></div>
</div>

<div class="card">
  <h2>上线检查清单</h2>
  <div id="checkList"><div class="empty">登录管理台后显示</div></div>
</div>
""";

    // ------------------------------ 前端脚本（ES5）------------------------------
    // 只做三件事：带管理员 Bearer 调接口、把结果（含顶部"当前生效配置"）用 createElement + textContent
    // 填进页面、复制。全程不拼 HTML 字符串（不拼接任何 HTML 片段），服务端给什么就原样当文本显示。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var API  = '/api/v1/admin/deploy';

  var elDomain = document.getElementById('domain');
  var elPrefix = document.getElementById('prefix');
  var elGen    = document.getElementById('btnGen');
  var elAll    = document.getElementById('btnAll');
  var elMsg    = document.getElementById('genMsg');
  var elWarn   = document.getElementById('warnBox');
  var elSnips  = document.getElementById('snippetBox');
  var elHints  = document.getElementById('hintBox');
  var elList   = document.getElementById('checkList');

  var lastDoc = null;   // 最近一次生成结果，供"复制为纯文本"用
  var busy = false;

  /* ------------------------------ 小工具 ------------------------------ */

  function token(){
    var t = null;
    try { t = localStorage.getItem(TKEY); } catch (e) { t = null; }
    return t || null;
  }

  function authHdr(){
    var t = token();
    return t ? {'Authorization': 'Bearer ' + t} : {};
  }

  function txt(v){
    return v === null || v === undefined ? '' : String(v);
  }

  function setText(id, v){
    var el = document.getElementById(id);
    if (!el) return;
    el.textContent = v === null || v === undefined ? '-' : String(v);
  }

  function setMsg(text, cls){
    if (!elMsg) return;
    elMsg.className = cls ? 'msg ' + cls : 'msg';
    elMsg.textContent = text || '';
  }

  function clearNode(n){
    if (!n) return;
    while (n.firstChild) n.removeChild(n.firstChild);
  }

  function badgeCls(s){
    if (s === 'err') return 'badge err';
    if (s === 'warn') return 'badge warn';
    if (s === 'ok') return 'badge ok';
    return 'badge info';
  }

  function itemCls(s){
    if (s === 'err') return 'warn-item err';
    if (s === 'warn') return 'warn-item warn';
    return 'warn-item info';
  }

  function badgeText(s){
    if (s === 'err') return '必须修复';
    if (s === 'warn') return '注意';
    if (s === 'ok') return '正常';
    return '提示';
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function trim(s){
    return txt(s).replace(/^\s+|\s+$/g, '');
  }

  /* ------------------------------ 渲染 ------------------------------ */

  function renderConfig(c){
    if (!c) return;
    var bind = txt(c.bind);
    setText('cfgBind', bind.length ? bind : '(未配置，按 127.0.0.1 处理)');
    setText('cfgPort', txt(c.port));
    setText('cfgHttps', c.httpsEnabled
      ? ('已启用（https 端口 ' + txt(c.httpsPort) + '）')
      : '未启用（TLS 需由代理终结）');
    var px = c.trustedProxies || [];
    setText('cfgProxies', px.length ? px.join('，') : '（空 —— 不采信任何 X-Forwarded-For）');
    setText('cfgTtl', txt(c.adminTokenMinutes) + ' 分钟');
  }

  function renderWarnings(list){
    clearNode(elWarn);
    if (!list || !list.length) {
      var ok = document.createElement('div');
      ok.className = 'empty';
      ok.textContent = '当前配置没有发现需要提醒的问题';
      elWarn.appendChild(ok);
      return;
    }
    for (var i = 0; i < list.length; i++) {
      var w = list[i] || {};
      var item = document.createElement('div');
      item.className = itemCls(txt(w.severity));

      var b = document.createElement('span');
      b.className = badgeCls(txt(w.severity));
      b.textContent = badgeText(txt(w.severity));

      var t = document.createElement('div');
      t.className = 't';
      t.textContent = txt(w.title);

      var d = document.createElement('div');
      d.className = 'small';
      d.textContent = txt(w.detail);

      item.appendChild(b);
      item.appendChild(t);
      item.appendChild(d);
      elWarn.appendChild(item);
    }
  }

  function renderSnippets(list){
    clearNode(elSnips);
    if (!list || !list.length) return;
    for (var i = 0; i < list.length; i++) {
      var s = list[i] || {};

      var wrap = document.createElement('div');
      wrap.className = 'snip';

      var bar = document.createElement('div');
      bar.className = 'flex';

      var t = document.createElement('b');
      t.textContent = txt(s.title);

      var lang = document.createElement('span');
      lang.className = 'badge info';
      lang.textContent = txt(s.language) || 'text';

      var grow = document.createElement('span');
      grow.className = 'grow';

      var btn = document.createElement('button');
      btn.type = 'button';
      btn.textContent = '复制';
      btn.setAttribute('data-copy', String(i));

      var pre = document.createElement('pre');
      pre.className = 'code';
      pre.id = 'code-' + i;
      pre.textContent = txt(s.content);

      bar.appendChild(t);
      bar.appendChild(lang);
      bar.appendChild(grow);
      bar.appendChild(btn);
      wrap.appendChild(bar);
      wrap.appendChild(pre);
      elSnips.appendChild(wrap);
    }
  }

  function renderHints(list){
    clearNode(elHints);
    if (!list || !list.length) {
      var e = document.createElement('div');
      e.className = 'empty';
      e.textContent = '不需要额外修改 server.json';
      elHints.appendChild(e);
      return;
    }

    var wrap = document.createElement('div');
    wrap.className = 'table-wrap';

    var table = document.createElement('table');
    table.className = 'zebra';

    var thead = document.createElement('thead');
    var hr = document.createElement('tr');
    var heads = ['键', '建议值', '原因'];
    for (var i = 0; i < heads.length; i++) {
      var th = document.createElement('th');
      th.textContent = heads[i];
      if (i < 2) th.className = 'nowrap';
      hr.appendChild(th);
    }
    thead.appendChild(hr);
    table.appendChild(thead);

    var tb = document.createElement('tbody');
    for (var k = 0; k < list.length; k++) {
      var h = list[k] || {};
      var tr = document.createElement('tr');

      var c1 = document.createElement('td');
      c1.className = 'mono nowrap';
      c1.textContent = txt(h.key);

      var c2 = document.createElement('td');
      c2.className = 'mono';
      c2.textContent = txt(h.value);

      var c3 = document.createElement('td');
      c3.className = 'small';
      c3.textContent = txt(h.reason);

      tr.appendChild(c1);
      tr.appendChild(c2);
      tr.appendChild(c3);
      tb.appendChild(tr);
    }
    table.appendChild(tb);
    wrap.appendChild(table);
    elHints.appendChild(wrap);
  }

  function renderChecklist(list){
    clearNode(elList);
    if (!list || !list.length) return;
    var ol = document.createElement('ol');
    ol.className = 'small checklist';
    for (var i = 0; i < list.length; i++) {
      var li = document.createElement('li');
      li.textContent = txt(list[i]);
      ol.appendChild(li);
    }
    elList.appendChild(ol);
  }

  /* ------------------------------ 复制 ------------------------------ */

  function legacyCopy(text){
    var ta = document.createElement('textarea');
    ta.value = text;
    ta.setAttribute('readonly', 'readonly');
    ta.style.position = 'fixed';
    ta.style.top = '-1000px';
    ta.style.left = '-1000px';
    document.body.appendChild(ta);
    var ok = false;
    try { ta.select(); ok = document.execCommand('copy'); } catch (e) { ok = false; }
    document.body.removeChild(ta);
    return ok;
  }

  function copyText(text){
    var s = txt(text);
    var done = function(ok){
      setMsg(ok ? '已复制到剪贴板' : '复制失败：请手动选中代码块后按 Ctrl+C', ok ? 'ok' : 'err');
    };
    if (navigator.clipboard && navigator.clipboard.writeText) {
      var p = null;
      try { p = navigator.clipboard.writeText(s); } catch (e) { p = null; }
      if (p && p.then) {
        p.then(function(){ done(true); }, function(){ done(legacyCopy(s)); });
        return;
      }
    }
    done(legacyCopy(s));
  }

  /* 片段复制按钮：重绘后用 data-copy 索引找回对应代码块文本 */
  function bindCopy(){
    if (!elSnips) return;
    var btns = elSnips.querySelectorAll('button[data-copy]');
    for (var i = 0; i < btns.length; i++) {
      (function(btn){
        btn.onclick = function(){
          var idx = btn.getAttribute('data-copy');
          var pre = document.getElementById('code-' + idx);
          copyText(pre ? pre.textContent : '');
        };
      })(btns[i]);
    }
  }

  /* ------------------------------ 纯文本导出 ------------------------------ */

  function buildText(d){
    var L = [];
    L.push('XYL 部署 / 反向代理配置说明');
    L.push('生成时间：' + new Date().toLocaleString());
    L.push('对外域名：' + (txt(d.domain) === '_' ? '（未填写，片段里是占位域名）' : txt(d.domain)));
    L.push('子路径前缀：' + (txt(d.prefix) ? txt(d.prefix) : '（根路径）'));
    L.push('上游地址：' + txt(d.upstream));
    if (d.config) {
      L.push('当前监听：' + (txt(d.config.bind) || '(未配置)') + ':' + txt(d.config.port));
      L.push('直连 HTTPS：' + (d.config.httpsEnabled ? ('已启用，端口 ' + txt(d.config.httpsPort)) : '未启用'));
      L.push('管理员令牌有效期：' + txt(d.config.adminTokenMinutes) + ' 分钟');
    }
    L.push('');

    L.push('[关键提醒]');
    var ws = d.warnings || [];
    if (!ws.length) {
      L.push('* 无');
    } else {
      for (var i = 0; i < ws.length; i++) {
        L.push('* [' + badgeText(txt(ws[i].severity)) + '] ' + txt(ws[i].title));
        L.push('  ' + txt(ws[i].detail));
      }
    }
    L.push('');

    L.push('[配置片段]');
    var ss = d.snippets || [];
    for (var j = 0; j < ss.length; j++) {
      L.push('');
      L.push('--- ' + txt(ss[j].title) + ' ---');
      L.push(txt(ss[j].content));
    }
    L.push('');

    L.push('[server.json 需要改的键（合并进现有文件后重启服务）]');
    var hs = d.serverJsonHints || [];
    if (!hs.length) {
      L.push('（无需修改）');
    } else {
      var lines = [];
      for (var k = 0; k < hs.length; k++) {
        lines.push('  "' + txt(hs[k].key) + '": ' + txt(hs[k].value));
      }
      L.push('{');
      L.push(lines.join(',\n'));
      L.push('}');
      L.push('说明：');
      for (var m = 0; m < hs.length; m++) {
        L.push('- ' + txt(hs[m].key) + '：' + txt(hs[m].reason));
      }
    }
    L.push('');

    L.push('[上线检查清单]');
    var cs = d.checklist || [];
    for (var n = 0; n < cs.length; n++) {
      L.push((n + 1) + '. ' + txt(cs[n]));
    }
    L.push('');
    L.push('注意：本说明由 XYL 面板按当前生效配置生成，不含任何密码、证书口令或令牌。');
    return L.join('\n');
  }

  /* ------------------------------ 取数据 ------------------------------ */

  function applyDoc(d){
    lastDoc = d || {};
    renderConfig(lastDoc.config);
    renderWarnings(lastDoc.warnings);
    renderSnippets(lastDoc.snippets);
    bindCopy();
    renderHints(lastDoc.serverJsonHints);
    renderChecklist(lastDoc.checklist);

    var dom = txt(lastDoc.domain);
    var note = dom === '_' ? '未填域名（片段里是占位域名，请先填真实域名）' : dom;
    setMsg('已生成：域名 ' + note + '，上游 ' + txt(lastDoc.upstream) + '。', 'ok');
  }

  function refresh(){
    if (busy) return;
    if (!token()) {
      setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
      return;
    }

    busy = true;
    var url = API +
      '?domain=' + encodeURIComponent(trim(elDomain.value)) +
      '&prefix=' + encodeURIComponent(trim(elPrefix.value));

    fetch(url, {headers: authHdr(), cache: 'no-store'}).then(function(r){
      if (r.status === 401) {
        try { localStorage.removeItem(TKEY); } catch (e) { }
        busy = false;
        setMsg('管理员令牌无效或已过期，请到 /admin 重新登录。', 'err');
        return null;
      }
      if (r.status === 400) {
        busy = false;
        setMsg('参数被拒绝：域名/前缀含非法字符，请按提示修正。', 'err');
        return null;
      }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      busy = false;
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    }).then(function(j){
      busy = false;
      if (!j) return;
      if (!j.ok) {
        setMsg('生成失败：' + errText(j), 'err');
        return;
      }
      applyDoc(j.data);
    });
  }

  /* ------------------------------ 事件绑定 ------------------------------ */

  if (elGen) elGen.onclick = refresh;

  if (elAll) {
    elAll.onclick = function(){
      if (!lastDoc) {
        setMsg('还没有生成结果，请先点"生成"（或先登录管理台）。', 'err');
        return;
      }
      copyText(buildText(lastDoc));
    };
  }

  if (elDomain) {
    elDomain.onkeydown = function(ev){
      var e = ev || window.event;
      if (e && e.keyCode === 13) refresh();
    };
  }

  if (elPrefix) {
    elPrefix.onkeydown = function(ev){
      var e = ev || window.event;
      if (e && e.keyCode === 13) refresh();
    };
  }

  /* ------------------------------ 初始化 ------------------------------ */

  bindCopy();     // 首屏片段由服务端渲染，这里补上复制按钮
  refresh();      // 有令牌则用接口数据校正一遍（无令牌时保留首屏内容）
})();
""";
}
