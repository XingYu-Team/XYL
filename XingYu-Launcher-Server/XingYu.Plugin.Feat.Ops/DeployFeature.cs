// DeployFeature.cs —— 部署助手：生成反代/TLS 片段 + 上线前检查清单（只读非敏感配置）。
using System.Text;
using System.Text.RegularExpressions;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

internal sealed class DeployFeature
{
    private const string PagePath = "/admin/deploy";
    private const string ApiPath = "/api/v1/admin/deploy";
    private const string DomainPlaceholder = "xyl.example.com";

    private static readonly Regex DomainPattern = new("^[A-Za-z0-9._-]{1,253}$", RegexOptions.CultureInvariant);
    private static readonly Regex PrefixPattern = new("^/[A-Za-z0-9_/-]{1,63}$", RegexOptions.CultureInvariant);

    private readonly IPluginContext _ctx;

    internal DeployFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Nav("运维", PagePath, "部署助手");
        _ctx.Page(PagePath, "deploy.html");
        _ctx.Route("GET", ApiPath, ApiGet);
    }

    private async Task ApiGet(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;

        var rawDomain = OpsCommon.Query(req, "domain").Trim();
        var rawPrefix = OpsCommon.Query(req, "prefix").Trim();

        if (rawDomain.Length > 0 && (!DomainPattern.IsMatch(rawDomain) || rawDomain.Contains("..")))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "domain 只允许字母、数字、点、下划线、短横线（1-253 位），且不能包含 ..（示例：mc.example.com）", 400);
            return;
        }
        var prefix = "";
        if (rawPrefix.Length > 0)
        {
            if (rawPrefix == "/") prefix = "";
            else
            {
                if (rawPrefix.EndsWith("/", StringComparison.Ordinal)) rawPrefix = rawPrefix.TrimEnd('/');
                if (!PrefixPattern.IsMatch(rawPrefix) || rawPrefix.Contains("..") || rawPrefix.Contains("//"))
                {
                    await req.WriteErrorAsync("BAD_REQUEST", "prefix 必须以 / 开头，只允许字母、数字、下划线、短横线和 /，且不能包含 .. 或 //（示例：/xyl）", 400);
                    return;
                }
                prefix = rawPrefix;
            }
        }

        var doc = Build(rawDomain, prefix);
        await req.WriteOkAsync(new
        {
            domain = doc.Domain,
            prefix = doc.Prefix,
            upstream = doc.Upstream,
            config = new
            {
                bind = _ctx.Config.Bind,
                port = _ctx.Config.Port,
                httpsEnabled = _ctx.Config.HttpsEnabled,
                httpsPort = _ctx.Config.HttpsPort,
                trustedProxies = _ctx.Config.TrustedProxies?.ToArray() ?? Array.Empty<string>(),
                adminTokenMinutes = _ctx.Config.AdminTokenMinutes,
            },
            snippets = doc.Snippets.Select(s => new { id = s.Id, title = s.Title, language = s.Language, content = s.Content }),
            warnings = doc.Warnings.Select(w => new { severity = w.Severity, title = w.Title, detail = w.Detail }),
            serverJsonHints = doc.Hints.Select(h => new { key = h.Key, value = h.Value, reason = h.Reason }),
            checklist = doc.Checklist,
        });
    }

    private sealed record Snippet(string Id, string Title, string Language, string Content);
    private sealed record Notice(string Severity, string Title, string Detail);
    private sealed record Hint(string Key, string Value, string Reason);
    private sealed record Doc(string Domain, string Prefix, string Upstream, IReadOnlyList<Snippet> Snippets,
        IReadOnlyList<Notice> Warnings, IReadOnlyList<Hint> Hints, IReadOnlyList<string> Checklist);

    private Doc Build(string domain, string prefix)
    {
        var cfg = _ctx.Config;
        var port = cfg.Port;
        var upstream = "127.0.0.1:" + port;
        var caddyHost = domain.Length > 0 ? domain : DomainPlaceholder;
        var serverName = domain.Length > 0 ? domain : "_";
        var location = prefix.Length == 0 ? "/" : prefix + "/";

        var snippets = new List<Snippet>
        {
            new("caddy", "Caddy（自动证书，最省事）", "caddy", CaddySnippet(caddyHost, upstream, prefix)),
            new("nginx", "nginx（443 + TLS）", "nginx", NginxSnippet(serverName, upstream, location, true)),
            new("nginx-plain", "nginx（80，仅内网）", "nginx", NginxSnippet(serverName, upstream, location, false)),
        };

        var warnings = new List<Notice>();
        var hints = new List<Hint>();

        if (cfg.TrustedProxies == null || cfg.TrustedProxies.Count == 0)
        {
            warnings.Add(new Notice("err", "缺少受信代理配置（必须修复）",
                "server.json 的 trustedProxies 当前为空，内核默认不采信任何 X-Forwarded-For。一旦前面挂了反向代理，每个请求的对端地址都是代理自己（例如 127.0.0.1），登录失败限流与会话分桶会把全部用户算进同一个桶：攻击者刷几次就能让所有人一起收到 429。请务必在 server.json 里加 \"trustedProxies\": [\"127.0.0.1\"]（代理与服务端同机时），改完重启服务。"));
            hints.Add(new Hint("trustedProxies", "[\"127.0.0.1\"]", "只有这些对端的 X-Forwarded-For 会被采信；代理与服务端同机就填 127.0.0.1，跨机填代理的内网地址。"));
        }
        else
        {
            hints.Add(new Hint("trustedProxies", OpsCommon.ToJson(cfg.TrustedProxies.ToArray()), "已配置。请确认列出的地址就是反向代理的对端地址，否则真实客户端 IP 仍然取不到。"));
        }

        if (IsWildcardBind(cfg.Bind))
        {
            warnings.Add(new Notice("warn", "服务端监听在通配地址（不建议直接对公网）",
                "当前 bind = \"" + (cfg.Bind.Length == 0 ? "(空)" : cfg.Bind) + "\"，服务端会监听所有网卡，这等于让 " + port + " 端口可以被公网直连，反向代理提供的 TLS、访问日志与限流全部形同虚设。建议把 bind 改回 127.0.0.1，只让代理监听 80/443 对外。"));
            hints.Add(new Hint("bind", "\"127.0.0.1\"", "只监听本机回环，由反向代理转发进来；改完记得确认服务端端口不再对外可达。"));
        }

        if (cfg.HttpsEnabled)
        {
            warnings.Add(new Notice("info", "已开启直连 HTTPS：两种 TLS 终结方式只能选一种",
                "当前 server.json 的 https.enabled=true（HTTPS 端口 " + cfg.HttpsPort + "）。如果前面再挂反向代理终结 TLS，就是双层 TLS，请确认这是有意为之（例如代理只处理 80→443 跳转或内网直连），否则建议关闭直连 HTTPS 只保留代理终结。"));
        }

        if (prefix.Length > 0)
        {
            warnings.Add(new Notice("info", "已配置子路径前缀 " + prefix,
                "只有反向代理改写路径（如 nginx 的 proxy_pass 末尾带 /、Caddy 的 handle_path）时子路径部署才成立；客户端与启动器请把 API 地址填成 https://域名" + prefix + "/。若无法保证代理改写，建议用独立子域名根路径部署。"));
        }

        var checklist = new List<string>
        {
            "先备份 users.json 与 server.json（备份与恢复页 / 手动复制）",
            "确认 server.json 的 trustedProxies 已包含反向代理的对端地址（同机填 127.0.0.1）",
            "把 bind 改为 127.0.0.1，只让代理监听对外 80/443（防火墙只放行代理端口）",
            "管理员口令已改为非出厂值；管理台登录后确认未授权接口返回 401 + JSON 信封",
            "在代理层启用 HTTPS（正规证书或受信任的自签），并验证 /api/v1/health 与 /admin 可经代理访问",
            "确认 API 地址指示（ALI）指向的 /api/yggdrasil/ 可由客户端经代理访问，/skins/* 纹理也能取到",
            "用 X-Forwarded-For 实测：限流/会话分桶按真实客户端 IP 计，而非代理地址",
            "上线后观察 logs 与 /admin/cert 的剩余天数，证书到期前安排续期",
        };

        return new Doc(domain, prefix, "http://" + upstream, snippets, warnings, hints, checklist);
    }

    private static bool IsWildcardBind(string bind)
    {
        var b = (bind ?? "").Trim();
        return b.Length == 0 || b == "*" || b == "0.0.0.0" || b == "::" || b == "[::]";
    }

    private static string CaddySnippet(string host, string upstream, string prefix)
    {
        var sb = new StringBuilder();
        sb.Append(host).Append(" {\n");
        if (prefix.Length > 0)
        {
            sb.Append("    handle_path ").Append(prefix).Append("/* {\n");
            sb.Append("        reverse_proxy ").Append(upstream).Append("\n");
            sb.Append("    }\n");
            sb.Append("    handle {\n");
            sb.Append("        reverse_proxy ").Append(upstream).Append("\n");
            sb.Append("    }\n");
        }
        else
        {
            sb.Append("    reverse_proxy ").Append(upstream).Append("\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string NginxSnippet(string serverName, string upstream, string location, bool tls)
    {
        var sb = new StringBuilder();
        sb.Append("server {\n");
        sb.Append(tls ? "    listen 443 ssl;\n    listen [::]:443 ssl;\n" : "    listen 80;\n    listen [::]:80;\n");
        sb.Append("    server_name ").Append(serverName).Append(";\n");
        if (tls)
        {
            sb.Append("\n    ssl_certificate     /etc/letsencrypt/live/").Append(serverName == "_" ? "your-domain" : serverName).Append("/fullchain.pem;\n");
            sb.Append("    ssl_certificate_key /etc/letsencrypt/live/").Append(serverName == "_" ? "your-domain" : serverName).Append("/privkey.pem;\n");
            sb.Append("    ssl_protocols TLSv1.2;\n");
        }
        sb.Append("\n    location ").Append(location).Append(" {\n");
        if (location != "/")
        {
            sb.Append("        proxy_pass http://").Append(upstream).Append("/;\n");
            sb.Append("        proxy_redirect /").Append(location.Length > 1 ? location : "").Append(" /;\n");
        }
        else
        {
            sb.Append("        proxy_pass http://").Append(upstream).Append(";\n");
        }
        sb.Append("        proxy_http_version 1.1;\n");
        sb.Append("        proxy_set_header Host $host;\n");
        sb.Append("        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;\n");
        sb.Append("        proxy_set_header X-Forwarded-Proto $scheme;\n");
        sb.Append("        proxy_set_header X-Real-IP $remote_addr;\n");
        sb.Append("        proxy_read_timeout 60s;\n");
        sb.Append("    }\n");
        sb.Append("}\n");
        return sb.ToString();
    }
}
