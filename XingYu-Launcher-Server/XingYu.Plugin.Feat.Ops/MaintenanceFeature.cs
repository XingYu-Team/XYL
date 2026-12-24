// MaintenanceFeature.cs —— 维护模式：全站 Pre 钩子拦截 + 管理页 + 预览。
// 铁律一：管理员绝不能被锁在门外（放行表硬编码、不读配置；maintenance.json 损坏按关闭处理）。
// 铁律二：钩子绝不抛异常（异常按放行处理）。
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

internal sealed class MaintenanceFeature
{
    private const string PagePath = "/admin/maintenance";
    private const string ApiPath = "/api/v1/admin/maintenance";
    private const string PreviewPath = "/api/v1/admin/maintenance/preview";

    private const int MaxMessageLength = 500;
    private const string DefaultMessage = "服务器维护中，请稍后再试";
    private const int RetryAfterSeconds = 120;
    private const int PageRetrySeconds = 60;
    private const string YggForbidden = "ForbiddenOperationException";
    private const string YggPrefix = "/api/yggdrasil";
    private const string FileName = "maintenance.json";

    /// <summary>硬编码放行表：维护期间这些路径照常走正常路由。</summary>
    private static readonly string[] AllowExactPaths =
    {
        "/admin", "/api/v1/health", "/api/v1/status", "/status", "/api/v1/notice", "/notice",
        "/auth/login", "/api/v1/auth/login", "/user", "/api/v1/auth/me", "/api/v1/user/password",
    };

    private static readonly string[] AllowPrefixPaths =
    {
        "/panel/asset/", "/assets/", "/api/v1/admin/", "/admin/",
    };

    private static readonly string[] AllowedPaths = BuildAllowedPaths();

    private readonly IPluginContext _ctx;
    private readonly object _gate = new();
    private volatile MState _state = MState.Default;
    private bool _loaded;
    private long _blocked;

    internal MaintenanceFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        EnsureLoaded();
        _ctx.Nav("运维", PagePath, "维护模式");
        _ctx.Page(PagePath, "maintenance.html");
        _ctx.Route("GET", ApiPath, ApiGet);
        _ctx.Route("POST", ApiPath, ApiUpdate);
        _ctx.Route("POST", PreviewPath, ApiPreview);
        _ctx.Pre(Hook);

        if (_state.Enabled)
            _ctx.Log?.Warn("维护模式在启动时处于开启状态：玩家请求将被拒绝（文案「" + _state.Message + "」）；管理员请到 " + PagePath + " 关闭");
    }

    private sealed record MState(bool Enabled, string Message, long StartedAt, long UpdatedAt)
    {
        internal static MState Default => new(false, DefaultMessage, 0, 0);
    }

    private static string[] BuildAllowedPaths()
    {
        var list = new List<string>(AllowExactPaths.Length + AllowPrefixPaths.Length);
        list.AddRange(AllowExactPaths);
        foreach (var prefix in AllowPrefixPaths) list.Add(prefix + "*");
        return list.ToArray();
    }

    // ------------------------------ 前置钩子 ------------------------------
    private async Task<bool> Hook(ReqCtx req)
    {
        try
        {
            var st = _state;
            if (!st.Enabled) return false;

            var path = req.Path ?? "";
            if (IsAlwaysAllowed(path)) return false;

            if (IsYggdrasilPath(path))
            {
                Interlocked.Increment(ref _blocked);
                await req.WriteJsonAsync(new { error = YggForbidden, errorMessage = st.Message }, 403);
                return true;
            }

            Interlocked.Increment(ref _blocked);
            OpsCommon.SetHeader(req, "Retry-After", RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));

            if (IsBrowserPageRequest(req))
            {
                await req.WriteHtmlAsync(MaintenancePage(st), 503);
                return true;
            }

            await req.WriteErrorAsync("MAINTENANCE", st.Message, 503);
            return true;
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error("维护模式钩子异常（已按放行处理）: " + ex.Message);
            // 若响应已开始写，就不能再返回 false 让框架继续分发（会造成双写）
            return req.ResponseStarted;
        }
    }

    private static bool IsAlwaysAllowed(string path)
    {
        if (path.Length == 0) return false;
        foreach (var exact in AllowExactPaths)
            if (string.Equals(path, exact, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var prefix in AllowPrefixPaths)
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsYggdrasilPath(string path)
    {
        if (!path.StartsWith(YggPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        return path.Length == YggPrefix.Length || path[YggPrefix.Length] == '/';
    }

    private static bool IsBrowserPageRequest(ReqCtx req)
    {
        if (!string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase)) return false;
        var accept = OpsCommon.Header(req, "Accept");
        return accept.Length > 0 && accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    private string YggBody(string message) => OpsCommon.ToJson(new { error = YggForbidden, errorMessage = message });

    /// <summary>玩家浏览器里看到的维护页：服务端直出、无 JS、meta refresh 自动重试。</summary>
    private string MaintenancePage(MState st)
    {
        var sb = new StringBuilder(2048);
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta http-equiv=\"refresh\" content=\"").Append(PageRetrySeconds).Append("\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append("<title>服务器维护中</title>");
        sb.Append("<link rel=\"stylesheet\" href=\"/panel/asset/wwwroot/panel.css\">");
        sb.Append("</head><body><main><div class=\"card\">");
        sb.Append("<h1>服务器维护中</h1>");
        sb.Append("<p id=\"mt-msg\" class=\"mtmsg\">").Append(Esc(st.Message)).Append("</p>");
        sb.Append("<p class=\"muted small\">本页每 ").Append(PageRetrySeconds).Append(" 秒自动重试；维护结束后无需操作，页面会自动恢复。</p>");
        sb.Append("</div>");
        if (st.StartedAt > 0)
        {
            sb.Append("<div class=\"card\"><div class=\"kv\"><div class=\"k\">维护开始</div><div class=\"mono\">")
              .Append(Esc(TimeText(st.StartedAt))).Append("</div></div></div>");
        }
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    // ------------------------------ 接口 ------------------------------
    private async Task ApiGet(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        EnsureLoaded();
        await req.WriteOkAsync(Dto(_state));
    }

    private async Task ApiUpdate(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;

        var root = OpsCommon.ParseObject(req.BodyText);
        if (root is null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var body = root.Value;

        bool? enabled = null;
        if (body.TryGetProperty("enabled", out var enabledEl))
        {
            if (enabledEl.ValueKind == JsonValueKind.True) enabled = true;
            else if (enabledEl.ValueKind == JsonValueKind.False) enabled = false;
            else
            {
                await req.WriteErrorAsync("BAD_REQUEST", "enabled 必须是布尔值", 400);
                return;
            }
        }

        string message = null;
        if (body.TryGetProperty("message", out var messageEl))
        {
            if (messageEl.ValueKind != JsonValueKind.String)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "message 必须是字符串", 400);
                return;
            }
            var cleaned = CleanMessage(messageEl.GetString());
            if (cleaned.Length > MaxMessageLength)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "维护文案最多 " + MaxMessageLength + " 字（当前 " + cleaned.Length + " 字）", 400);
                return;
            }
            message = cleaned.Length == 0 ? DefaultMessage : cleaned;
        }

        if (enabled is null && message is null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "至少要提供 enabled 或 message 之一", 400);
            return;
        }

        MState saved;
        bool turnedOn = false, turnedOff = false;
        lock (_gate)
        {
            EnsureLoadedLocked();
            var current = _state;
            var now = OpsCommon.Now();
            var nextEnabled = enabled ?? current.Enabled;
            var nextMessage = message ?? current.Message;
            var startedAt = current.StartedAt;
            if (nextEnabled && !current.Enabled) { startedAt = now; turnedOn = true; }
            else if (!nextEnabled) { startedAt = 0; turnedOff = current.Enabled; }

            var next = new MState(nextEnabled, nextMessage, startedAt, now);
            var payload = OpsCommon.ToJson(new { version = 1, enabled = next.Enabled, message = next.Message, startedAt = next.StartedAt, updatedAt = next.UpdatedAt });
            if (!OpsCommon.StoreWriteText(_ctx, FileName, payload))
            {
                _ctx.Log?.Error("维护状态写入失败");
                saved = current;
                // 落盘失败不改内存态，避免"看起来开了、重启后没了"
            }
            else
            {
                _state = next;
                saved = next;
                if (turnedOn) Interlocked.Exchange(ref _blocked, 0);
            }
        }

        if (turnedOn) _ctx.Log?.Warn("维护模式已开启：玩家请求将被拒绝（管理员不受影响，可在 " + PagePath + " 关闭）");
        else if (turnedOff) _ctx.Log?.Info("维护模式已关闭：服务恢复对外");
        else _ctx.Log?.Info("维护模式设置已更新（enabled=" + saved.Enabled + "）");

        await req.WriteOkAsync(Dto(saved));
    }

    private async Task ApiPreview(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        EnsureLoaded();
        var message = _state.Message;

        var body = OpsCommon.ParseObject(req.BodyText);
        if (body is not null && OpsCommon.TryString(body.Value, "message", out var rawMessage))
        {
            var cleaned = CleanMessage(rawMessage);
            if (cleaned.Length > MaxMessageLength)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "维护文案最多 " + MaxMessageLength + " 字（当前 " + cleaned.Length + " 字）", 400);
                return;
            }
            if (cleaned.Length > 0) message = cleaned;
        }

        await req.WriteOkAsync(new
        {
            message,
            httpStatus = 503,
            retryAfterSec = RetryAfterSeconds,
            code = "MAINTENANCE",
            jsonBody = new { ok = false, error = new { code = "MAINTENANCE", message } },
            yggdrasilStatus = 403,
            yggdrasilError = YggForbidden,
            yggdrasilBody = new { error = YggForbidden, errorMessage = message },
            pageNote = "浏览器打开任意面板页面：HTTP 503 + 中文维护页（标题「服务器维护中」，原文案 + " + PageRetrySeconds + " 秒自动重试）。",
            allowedPaths = AllowedPaths,
        });
    }

    private object Dto(MState st) => new
    {
        enabled = st.Enabled,
        message = st.Message,
        startedAt = st.StartedAt,
        updatedAt = st.UpdatedAt,
        blockedCount = Interlocked.Read(ref _blocked),
        allowedPaths = AllowedPaths,
        adminTokens = OpsCommon.AdminTokenCount(_ctx),
    };

    // ------------------------------ 存储 ------------------------------
    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_gate) EnsureLoadedLocked();
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _state = Load();
        _loaded = true;
    }

    private MState Load()
    {
        try
        {
            if (!OpsCommon.StoreExists(_ctx, FileName)) return MState.Default;
            var text = OpsCommon.StoreReadText(_ctx, FileName);
            var root = OpsCommon.ParseObject(text);
            if (root is null) return MState.Default;
            var body = root.Value;
            var enabled = body.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
            var message = Clip(CleanMessage(OpsCommon.GetString(body, "message")), MaxMessageLength);
            if (message.Length == 0) message = DefaultMessage;
            long startedAt = ReadNumber(body, "startedAt");
            long updatedAt = ReadNumber(body, "updatedAt");
            if (!enabled) startedAt = 0;
            if (updatedAt <= 0) updatedAt = startedAt;
            return new MState(enabled, message, startedAt, updatedAt);
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error("maintenance.json 读取失败（按维护已关闭处理）: " + ex.Message);
            return MState.Default;
        }
    }

    private static long ReadNumber(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return 0;
        return obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }

    // ------------------------------ 清洗 ------------------------------
    private static string CleanMessage(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '\r') continue;
            if (ch == '\n') { sb.Append('\n'); continue; }
            if (ch == '\t') { sb.Append(' '); continue; }
            if (char.IsControl(ch)) continue;
            if (char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string Clip(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut];
    }

    private static string TimeText(long unix)
    {
        if (unix <= 0) return "-";
        try { return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"); }
        catch { return "-"; }
    }

    private static string Esc(string s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");
}
