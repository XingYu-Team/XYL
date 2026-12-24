// WebServer.cs —— 原始 TCP 双监听（HTTP 7010 / HTTPS 7011）+ SslStream 钉 TLS 1.2 + 启动握手自检 + 优雅关停。
// 每个连接只处理一个请求（一律 Connection: close，无 keep-alive）；解析与写出见 Http/ 目录。
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using XingYu.Web.Server.Core;
using XingYu.Web.Server.Http;
using WebRequest = XingYu.Web.Server.Core.WebRequest;

namespace XingYu.Web.Server;

/// <summary>
/// 自研 Web 服务实现（不使用 ASP.NET Core / Kestrel）：
/// 监听 → 每连接解析一个 HTTP/1.1 请求 → 经 <see cref="IRequestPipeline"/> 处理 → 写响应 → 关闭。
/// HTTPS 用 SslStream 显式钉 TLS 1.2（allowLegacyTls=true 才放宽），启动后立即做真实握手自检。
/// </summary>
public sealed class WebServer : IAsyncDisposable
{
    private readonly WebServerOptions _options;
    private readonly IRequestPipeline _pipeline;
    private readonly Action<string> _log;
    private readonly HttpRequestParser _parser;
    private readonly List<Task> _acceptTasks = new();
    private readonly ConcurrentDictionary<Socket, byte> _sockets = new();
    private readonly object _lifecycleGate = new();

    private CancellationTokenSource _cts;
    private TcpListener _httpListener;
    private TcpListener _httpsListener;
    private X509Certificate2 _certificate;
    private TrustedProxies _trustedProxies = TrustedProxies.None;
    private int _activeConnections;
    private int _running;

    /// <summary>构造；<paramref name="options"/> 由 App 解析 server.json 后传入。</summary>
    public WebServer(WebServerOptions options, IRequestPipeline pipeline, Action<string> log = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _log = log;
        _parser = new HttpRequestParser(_options);
    }

    /// <summary>实际绑定的 HTTP 端口（Port=0 时为临时端口）。</summary>
    public int HttpPort { get; private set; }

    /// <summary>实际绑定的 HTTPS 端口（未启用/启动失败为 0）。</summary>
    public int HttpsPort { get; private set; }

    /// <summary>HTTPS 监听是否已激活。</summary>
    public bool HttpsActive { get; private set; }

    /// <summary>最近一次 HTTPS 启动握手自检结果。</summary>
    public TlsProbeResult TlsProbe { get; private set; } = new();

    /// <summary>是否正在运行。</summary>
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>
    /// 启动监听。HTTP 绑定失败抛异常；HTTPS 证书缺失/加载失败按旧语义记录 ERROR 并跳过 HTTPS（不静默降级；
    /// 自检失败记录在 <see cref="TlsProbe"/> 与日志，供 /admin/security 展示）。
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycleGate)
        {
            if (IsRunning) throw new InvalidOperationException("Web 服务已启动");
            Volatile.Write(ref _running, 1);
        }
        try
        {
            _options.Validate();
            _trustedProxies = new TrustedProxies(_options.TrustedProxies);
            if (_trustedProxies.IsEmpty) Log("[INFO] 未配置受信反向代理：忽略 X-Forwarded-For，一律取连接对端地址（安全默认）");
            else Log("[INFO] 受信反向代理: " + string.Join(", ", _trustedProxies.Addresses) + "（仅这些地址的 X-Forwarded-For 生效）");

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            _httpListener = CreateListener(_options.Bind, _options.Port);
            _httpListener.Start();
            HttpPort = ((IPEndPoint)_httpListener.LocalEndpoint).Port;
            var httpTask = Task.Run(() => AcceptLoopAsync(_httpListener, false, token), CancellationToken.None);
            _acceptTasks.Add(httpTask);
            Log($"[INFO] HTTP 监听 {FormatEndpoint("http", _options.Bind, HttpPort)}");

            if (_options.HttpsEnabled)
            {
                if (!TryLoadCertificate(out var cert, out var error))
                {
                    HttpsActive = false;
                    TlsProbe = new TlsProbeResult { Ran = false, Ok = false, Error = error, Time = NowText() };
                    HttpsProbe.Last = TlsProbe;
                    Log("[ERROR] HTTPS 监听已跳过: " + error);
                }
                else
                {
                    _certificate = cert;
                    try
                    {
                        _httpsListener = CreateListener(_options.Bind, _options.HttpsPort);
                        _httpsListener.Start();
                        HttpsPort = ((IPEndPoint)_httpsListener.LocalEndpoint).Port;
                        HttpsActive = true;
                        var httpsTask = Task.Run(() => AcceptLoopAsync(_httpsListener, true, token), CancellationToken.None);
                        _acceptTasks.Add(httpsTask);
                        Log($"[INFO] HTTPS 监听 {FormatEndpoint("https", _options.Bind, HttpsPort)}（{( _options.AllowLegacyTls ? "TLS 1.2 优先，允许降级 1.1/1.0（不安全）" : "仅 TLS 1.2，fail-closed" )}）");
                    }
                    catch (Exception ex)
                    {
                        HttpsActive = false;
                        HttpsPort = 0;
                        TlsProbe = new TlsProbeResult { Ran = false, Ok = false, Error = "HTTPS 端口监听失败: " + ex.Message, Time = NowText() };
                        HttpsProbe.Last = TlsProbe;
                        Log("[ERROR] HTTPS 端口监听失败，仅保留 HTTP: " + ex.Message);
                        SafeStop(_httpsListener);
                        _httpsListener = null;
                    }
                }
            }

            if (HttpsActive && _httpsListener is not null)
            {
                await ProbeHttpsAsync(token).ConfigureAwait(false);
            }
        }
        catch
        {
            await ShutdownAfterFailedStartAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 优雅关停：停止接收新连接 → 等待在途请求完成（默认宽限 3 秒）→ 超时强制关闭连接 → 释放证书。
    /// 可重复调用（第二次为 no-op）。
    /// </summary>
    public async Task StopAsync(TimeSpan? grace = null)
    {
        CancellationTokenSource cts;
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _running) == 0 && _cts is null) return;
            cts = _cts;
            _cts = null;
            Volatile.Write(ref _running, 0);
        }
        try { cts?.Cancel(); } catch { }
        SafeStop(_httpListener);
        SafeStop(_httpsListener);
        _httpListener = null;
        _httpsListener = null;

        var wait = grace ?? TimeSpan.FromSeconds(3);
        var deadline = DateTime.UtcNow + wait;
        while (Volatile.Read(ref _activeConnections) > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20).ConfigureAwait(false);
        }
        if (Volatile.Read(ref _activeConnections) > 0)
        {
            Log($"[WARN] 关停宽限 {wait.TotalSeconds:0.#}s 已到，强制关闭 {Volatile.Read(ref _activeConnections)} 个在途连接");
            foreach (var socket in _sockets.Keys)
            {
                try { socket.Close(); } catch { }
            }
        }
        try
        {
            var pending = _acceptTasks.ToArray();
            if (pending.Length > 0) await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch { }
        _acceptTasks.Clear();
        try { _certificate?.Dispose(); } catch { }
        _certificate = null;
        HttpsActive = false;
        cts?.Dispose();
        Log("[INFO] Web 服务已停止");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
    }

    // ------------------------------ 监听循环 ------------------------------

    private async Task AcceptLoopAsync(TcpListener listener, bool isHttps, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                Log("[WARN] 接收连接失败: " + ex.Message);
                await Task.Delay(10, ct).ConfigureAwait(false);
                continue;
            }

            // 同步记账（避免关停竞态漏连接）；处理任务自管异常与资源释放
            Interlocked.Increment(ref _activeConnections);
            var socket = client.Client;
            _sockets[socket] = 0;
            _ = HandleConnectionAsync(client, isHttps, ct);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, bool isHttps, CancellationToken serverToken)
    {
        var socket = client.Client;
        Stream stream = null;
        try
        {
            client.NoDelay = true;
            var peerIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address?.ToString() ?? "";
            stream = client.GetStream();

            if (isHttps)
            {
                var cert = _certificate;
                if (cert is null) return;
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                try
                {
                    using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                    handshakeCts.CancelAfter(_options.TlsHandshakeTimeout);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = cert,
                        EnabledSslProtocols = AllowedProtocols(),
                        ClientCertificateRequired = false,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    }, handshakeCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !serverToken.IsCancellationRequested)
                {
                    Log("[WARN] TLS 握手失败: " + (ex.InnerException?.Message ?? ex.Message));
                    return;
                }
                stream = ssl;
            }

            var reader = new BufferedHttpReader(stream);

            // ① 读请求头（独立超时）
            RequestHead head;
            using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                headerCts.CancelAfter(_options.HeaderTimeout);
                try
                {
                    head = await _parser.ReadHeadAsync(reader, headerCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
                {
                    Log("[WARN] 读取请求头超时，已关闭连接");
                    return;
                }
            }
            if (head is null) return;

            // ② 读请求体（独立超时；chunked 或 Content-Length）
            var body = Array.Empty<byte>();
            if (head.HasBody)
            {
                using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                bodyCts.CancelAfter(_options.BodyTimeout);
                try
                {
                    body = await _parser.ReadBodyAsync(reader, stream, head, bodyCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
                {
                    Log("[WARN] 读取请求体超时，已关闭连接");
                    return;
                }
            }

            // ③ 交给管线：CORS → 限流 → Pre → 路由 → Observe
            var remoteIp = _trustedProxies.ResolveClientIp(peerIp, head.Headers.Get("X-Forwarded-For"));
            var request = new WebRequest
            {
                Method = head.Method,
                Path = head.Path,
                Query = head.Query,
                RawTarget = head.RawTarget,
                Version = head.Version,
                Headers = head.Headers.ToDictionary(),
                Body = body,
                PeerIp = peerIp,
                RemoteIp = remoteIp,
                IsHttps = isHttps,
            };
            var response = await _pipeline.HandleAsync(request, serverToken).ConfigureAwait(false);

            // ④ 写响应（统一追加宿主头；一律 Connection: close）
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            writeCts.CancelAfter(_options.WriteTimeout);
            await HttpResponseWriter.WriteAsync(stream, response, isHttps, _options.SecurityHeaders, writeCts.Token).ConfigureAwait(false);
        }
        catch (HttpParseException pex)
        {
            // 畸形/超长头/超限请求体：回写 400/413 + v1 信封后关闭
            try
            {
                if (stream is not null)
                {
                    var error = HttpResponseWriter.BuildError(pex.StatusCode, pex.Code, pex.Message);
                    using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                    writeCts.CancelAfter(_options.WriteTimeout);
                    await HttpResponseWriter.WriteAsync(stream, error, isHttps, _options.SecurityHeaders, writeCts.Token).ConfigureAwait(false);
                }
            }
            catch { }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (Exception ex)
        {
            Log("[ERROR] 连接处理异常: " + (ex.InnerException?.Message ?? ex.Message));
        }
        finally
        {
            _sockets.TryRemove(socket, out _);
            try { client.Dispose(); } catch { }
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    // ------------------------------ TLS 自检 ------------------------------

    // 冷启动自检参数（R3 修复 E-05：5s 单次探测偶发 "The operation was canceled."）：
    // 首次尝试前预热 300ms；单次超时放宽到 10s；失败后间隔 500ms 最多重试 1 次（共 2 次）。
    // 仍失败 → TlsProbe.Ok=false / HttpsProbeOk=false（/admin/security 的 tls、https-protocol 报 err）；
    // 只认 TLS 1.2 握手成功，不降级、不静默放过（fail-closed 语义不变）。
    private const int TlsProbeMaxAttempts = 2;
    private const int TlsProbeWarmupMs = 300;
    private const int TlsProbeRetryDelayMs = 500;
    private const int TlsProbeAttemptTimeoutMs = 10000;

    /// <summary>
    /// 启动后真实连本机 HTTPS 端口做 TLS 1.2 握手。冷启动（SChannel/证书链尚未预热）可能超过旧的 5s；
    /// 这里预热 300ms + 单次 10s + 最多 2 次尝试（重试 1 次，间隔 500ms）。
    /// 失败大声报错但不静默降级：只有 TLS 1.2 握手成功才置 Ok=true。
    /// </summary>
    private async Task ProbeHttpsAsync(CancellationToken ct)
    {
        var result = new TlsProbeResult
        {
            Ran = true,
            Time = NowText(),
            MaxAttempts = TlsProbeMaxAttempts,
            AttemptTimeoutMs = TlsProbeAttemptTimeoutMs,
            WarmupMs = TlsProbeWarmupMs,
        };
        string lastError = "";

        // 冷启动预热：给 SChannel/证书链一点初始化时间（不改变安全检查本身）。
        try
        {
            if (TlsProbeWarmupMs > 0) await Task.Delay(TlsProbeWarmupMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 服务正在关停：继续走一次尝试会立刻失败，保留失败结果（不静默当作通过）。
        }

        for (var attempt = 1; attempt <= TlsProbeMaxAttempts; attempt++)
        {
            result.Attempts = attempt;
            result.RetryCount = attempt - 1;
            try
            {
                using var tcp = new TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromMilliseconds(TlsProbeAttemptTimeoutMs));
                await tcp.ConnectAsync("127.0.0.1", HttpsPort, cts.Token).ConfigureAwait(false);
                using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls12,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, cts.Token).ConfigureAwait(false);
                result.Ok = true;
                result.Protocol = ssl.SslProtocol.ToString();
                result.Error = "";
                Log($"[INFO] HTTPS 自检通过：第 {attempt}/{TlsProbeMaxAttempts} 次尝试（单次超时 {TlsProbeAttemptTimeoutMs}ms，预热 {TlsProbeWarmupMs}ms，重试 {attempt - 1} 次）：本机可用 {ssl.SslProtocol}（{ssl.NegotiatedCipherSuite}）");
                break;
            }
            catch (Exception ex)
            {
                lastError = ex.InnerException?.Message ?? ex.Message;
                if (!ct.IsCancellationRequested && attempt < TlsProbeMaxAttempts)
                {
                    Log($"[WARN] HTTPS 自检第 {attempt}/{TlsProbeMaxAttempts} 次失败（{lastError}）；{TlsProbeRetryDelayMs}ms 后重试（单次超时 {TlsProbeAttemptTimeoutMs}ms，预热 {TlsProbeWarmupMs}ms）");
                    try
                    {
                        await Task.Delay(TlsProbeRetryDelayMs, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        if (!result.Ok)
        {
            result.Error = lastError;
            Log("[ERROR] HTTPS 自检失败：本机 SChannel 无法以 TLS 1.2 提供服务（" + lastError + "）；已尝试 "
                + $"{result.Attempts}/{TlsProbeMaxAttempts} 次（单次超时 {TlsProbeAttemptTimeoutMs}ms，预热 {TlsProbeWarmupMs}ms，重试间隔 {TlsProbeRetryDelayMs}ms），不静默降级。"
                + "现代浏览器已彻底移除 TLS 1.0/1.1，因此 https 端口在浏览器里会报 ERR_SSL_VERSION_OR_CIPHER_MISMATCH；"
                + "请改由反向代理（nginx 等自带 OpenSSL 的方案）终结 TLS，或仅在本机使用 HTTP。"
                + "确需兼容老客户端可临时设 https.allowLegacyTls=true（不安全，勿用于公网）。");
        }
        TlsProbe = result;
        HttpsProbe.Last = result;
    }

    // ------------------------------ 工具 ------------------------------

    private bool TryLoadCertificate(out X509Certificate2 certificate, out string error)
    {
        certificate = null;
        error = "";
        var path = _options.CertPath ?? "";
        if (path.Trim().Length == 0)
        {
            error = "未配置 https.certPath（可用 --gen-cert 生成自签证书）";
            return false;
        }
        if (!Path.IsPathRooted(path)) path = Path.Combine(AppContext.BaseDirectory, path);
        if (!File.Exists(path))
        {
            error = $"HTTPS 证书不存在: {path}";
            return false;
        }
        try
        {
            certificate = X509CertificateLoader.LoadPkcs12FromFile(path, _options.CertPassword ?? "", X509KeyStorageFlags.Exportable);
            return true;
        }
        catch (Exception ex)
        {
            error = $"HTTPS 证书加载失败: {ex.Message}";
            return false;
        }
    }

    private static TcpListener CreateListener(string bind, int port)
    {
        if (string.IsNullOrWhiteSpace(bind)) bind = "127.0.0.1";
        if (!IPAddress.TryParse(bind, out var address))
        {
            if (string.Equals(bind, "localhost", StringComparison.OrdinalIgnoreCase)) address = IPAddress.Loopback;
            else throw new ArgumentException($"bind 地址非法: {bind}");
        }
        var listener = new TcpListener(address, port);
        if (address.Equals(IPAddress.IPv6Any))
        {
            try { listener.Server.DualMode = true; } catch { }
        }
        return listener;
    }

    private SslProtocols AllowedProtocols()
    {
#pragma warning disable SYSLIB0039
        if (!_options.AllowLegacyTls) return SslProtocols.Tls12;
        return SslProtocols.Tls12 | SslProtocols.Tls11 | SslProtocols.Tls;
#pragma warning restore SYSLIB0039
    }

    private async Task ShutdownAfterFailedStartAsync()
    {
        try
        {
            _cts?.Cancel();
        }
        catch { }
        SafeStop(_httpListener);
        SafeStop(_httpsListener);
        _httpListener = null;
        _httpsListener = null;
        try
        {
            var pending = _acceptTasks.ToArray();
            if (pending.Length > 0) await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch { }
        _acceptTasks.Clear();
        foreach (var socket in _sockets.Keys)
        {
            try { socket.Close(); } catch { }
        }
        try { _certificate?.Dispose(); } catch { }
        _certificate = null;
        HttpsActive = false;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        Volatile.Write(ref _running, 0);
    }

    private static void SafeStop(TcpListener listener)
    {
        if (listener is null) return;
        try { listener.Stop(); } catch { }
    }

    private static string FormatEndpoint(string scheme, string bind, int port)
    {
        var host = string.IsNullOrWhiteSpace(bind) ? "127.0.0.1" : bind;
        if (host == "0.0.0.0" || host == "::") host = "127.0.0.1";
        if (host.Contains(':') && !host.StartsWith('[')) host = "[" + host + "]";
        return $"{scheme}://{host}:{port}";
    }

    private static string NowText() => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");

    private void Log(string message)
    {
        try { _log?.Invoke(message); } catch { }
    }
}
