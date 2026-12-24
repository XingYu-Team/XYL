// WebPipeline.cs —— 请求管线默认实现：OPTIONS 204 → 限流守卫 → Pre 链 → 路由 → Observe 链 → 404/500 兜底。
// 阶段顺序与旧 Program.AccessMiddleware 一致；CORS/安全头/ALI 由 Web.Server 写出响应时统一追加。
using System.Diagnostics;
using System.Globalization;
using XingYu.Core.Sdk;
using XingYu.Sdk;

namespace XingYu.Web.Server.Core;

/// <summary>
/// 管线默认实现。业务分发与钩子链通过 <see cref="IRequestDispatcher"/> 注入；
/// 限流器可空（不传 = 不做登录失败限流）。
/// </summary>
public sealed class WebPipeline : IRequestPipeline
{
    private readonly IRequestDispatcher _dispatcher;
    private readonly ILoginRateLimiter _rateLimiter;
    private readonly Action<string> _log;
    private readonly ILocalizer _localizer;

    /// <param name="dispatcher">路由/钩子桥接（必填）。</param>
    /// <param name="rateLimiter">登录失败限流器（可空）。</param>
    /// <param name="log">日志回调（可空；写访问日志与未处理异常）。</param>
    /// <param name="localizer">文案本地化器（可空；缺省新建 zh-CN/en 内置字典实例）。App 应传入与宿主服务相同的实例。</param>
    public WebPipeline(IRequestDispatcher dispatcher, ILoginRateLimiter rateLimiter = null, Action<string> log = null, ILocalizer localizer = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _rateLimiter = rateLimiter;
        _log = log;
        _localizer = localizer ?? new Localizer();
    }

    /// <inheritdoc />
    public async Task<WebResponse> HandleAsync(WebRequest request, CancellationToken cancellationToken = default)
    {
        var response = new WebResponse();
        var ctx = BuildContext(request, response);
        var sw = Stopwatch.StartNew();
        var method = ctx.Method;
        var path = ctx.Path;
        var clientIp = ctx.RemoteIp;
        var guarded = _rateLimiter is not null && RateLimitOptions.IsGuarded(method, path);
        var blockedByLimiter = false;

        try
        {
            if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                // OPTIONS 永远 204 无正文，不进入 Pre/路由（旧 AccessMiddleware 语义）
                await ctx.WriteEmptyAsync(204).ConfigureAwait(false);
                return response;
            }

            if (guarded)
            {
                var wait = _rateLimiter.BlockRemaining(clientIp);
                if (wait > 0)
                {
                    blockedByLimiter = true;
                    _rateLimiter.RecordBlocked(clientIp, path, wait);
                    ctx.SetHeader("Retry-After", wait.ToString(CultureInfo.InvariantCulture));
                    await WriteRateLimitedAsync(ctx, path, wait).ConfigureAwait(false);
                    return response;
                }
            }

            // Pre 钩子链：true = 已写完响应（如维护模式 503 / 访问控制），短路后续分发
            var shortCircuited = await _dispatcher.RunPreAsync(ctx).ConfigureAwait(false);
            if (!shortCircuited)
            {
                var handled = await _dispatcher.DispatchAsync(ctx).ConfigureAwait(false);
                if (!handled && !ctx.ResponseStarted)
                {
                    await ctx.WriteErrorAsync(ErrorCodes.NotFound,
                        _localizer.T(ctx.Language, LocKeys.NotFoundPath, method, path), 404).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[ERROR] 未处理异常: {method} {path}: {ex}");
            if (!ctx.ResponseStarted)
            {
                try
                {
                    await ctx.WriteErrorAsync(ErrorCodes.Internal,
                        _localizer.T(ctx.Language, LocKeys.Internal), 500).ConfigureAwait(false);
                }
                catch (Exception writeEx)
                {
                    Log($"[ERROR] 写 500 兜底响应失败: {writeEx.Message}");
                }
            }
        }
        finally
        {
            var ms = sw.ElapsedMilliseconds;
            try
            {
                if (guarded && !blockedByLimiter)
                {
                    _rateLimiter.RecordOutcome(clientIp, path, ctx.ResponseStarted ? ctx.StatusCode : response.StatusCode);
                }
            }
            catch (Exception ex)
            {
                Log("[WARN] 限流记账失败（已忽略）: " + ex.Message);
            }

            try
            {
                _dispatcher.Observe(ctx, ms);
            }
            catch (Exception ex)
            {
                Log("[WARN] Observe 钩子异常（已忽略）: " + ex.Message);
            }

            Log($"[INFO] {method} {request.Path}{request.QueryString} -> {(ctx.ResponseStarted ? ctx.StatusCode : response.StatusCode)} ({ms} ms, {clientIp})");
        }

        return response;
    }

    /// <summary>
    /// 写 429 响应（调用方已设置 Retry-After）：
    /// /api/yggdrasil/* 用 Yggdrasil 原生错误体（不套 v1 信封）；其余 /api/v1/*、页面用 v1 信封 code=RATE_LIMITED。
    /// </summary>
    private async Task WriteRateLimitedAsync(ReqCtx ctx, string path, int wait)
    {
        var message = _localizer.T(ctx.Language, LocKeys.RateLimitedLogin, wait);
        if (path.StartsWith("/api/yggdrasil/", StringComparison.Ordinal))
        {
            await ctx.WriteJsonAsync(new Dictionary<string, object>
            {
                ["error"] = "ForbiddenOperationException",
                ["errorMessage"] = message,
            }, 429).ConfigureAwait(false);
            return;
        }
        await ctx.WriteErrorAsync("RATE_LIMITED", message, 429).ConfigureAwait(false);
    }

    private ReqCtx BuildContext(WebRequest request, WebResponse response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in request.Headers)
        {
            if (!headers.ContainsKey(kv.Key)) headers[kv.Key] = kv.Value ?? "";
        }

        string bearer = null;
        if (headers.TryGetValue("Authorization", out var auth))
        {
            if (auth.Length >= 8 && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = auth[7..].Trim();
                if (token.Length > 0) bearer = token;
            }
        }

        // N1：语言协商（X-XYL-Lang 优先 → Accept-Language 按 q 取首个受支持 → 默认 zh-CN）。
        headers.TryGetValue("X-XYL-Lang", out var xXylLang);
        headers.TryGetValue("Accept-Language", out var acceptLanguage);
        var language = Localizer.Negotiate(xXylLang, acceptLanguage);

        headers.TryGetValue("Host", out var host);
        return new ReqCtx(
            request.Method,
            request.Path,
            WebQuery.Parse(request.Query),
            headers,
            request.BodyText,
            request.RemoteIp,
            bearer,
            host ?? "",
            request.IsHttps ? "https" : "http",
            new ResponseSink(response),
            request.Body,
            language);
    }

    private void Log(string message)
    {
        try { _log?.Invoke(message); } catch { }
    }

    /// <summary>IResponseSink 实现：把 ReqCtx 的写出落到 WebResponse（宿主头由 Server 之后统一追加）。</summary>
    private sealed class ResponseSink : IResponseSink
    {
        private readonly WebResponse _response;

        public ResponseSink(WebResponse response) => _response = response;

        public Task WriteAsync(int status, string contentType, IReadOnlyDictionary<string, string> headers, byte[] body)
        {
            _response.SetBody(body ?? Array.Empty<byte>(), contentType ?? "", status);
            if (headers is not null)
            {
                foreach (var kv in headers)
                {
                    if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(_response.ContentType)) _response.ContentType = kv.Value ?? "";
                        continue;
                    }
                    _response.SetHeader(kv.Key, kv.Value);
                }
            }
            return Task.CompletedTask;
        }
    }
}
