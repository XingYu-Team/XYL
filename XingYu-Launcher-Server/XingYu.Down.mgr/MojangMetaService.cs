// MojangMetaService.cs —— Mojang 元数据抓取内核（manifest / version json / cache / URL 重写）。
// 语义对齐旧 Meta.cs（03 §1.3）：manifest TTL 600s、version_{id}.json 永久缓存、坏 JSON 隔离后回源、
// 版本 url 重写指向本服务；上游失败/格式异常统一归类为 UpstreamError 交给调用方映射 502 UPSTREAM_ERROR。
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYu.Sdk;

namespace XingYu.Downloads;

/// <summary>
/// Mojang 版本元数据下载/缓存内核。一个实例持有一把门闸，串行化抓取与缓存写入。
/// 同时实现 SDK 的 IMetaDownloader（App 注册为宿主服务，platform·meta 经 Resolve 取；返回原始 JSON 文本、失败 null）。
/// </summary>
public sealed class MojangMetaService : IMojangMetaService, IMetaDownloader, IDisposable
{
    /// <summary>manifest 缓存文件名（在 cache/ 下）。</summary>
    public const string ManifestCacheName = "version_manifest.json";

    /// <summary>单版本缓存文件名前缀：version_{id}.json。</summary>
    public const string VersionCachePrefix = "version_";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly MojangMetaOptions _options;
    private readonly IMetaCacheStore _cache;
    private readonly Action<MetaLogLevel, string> _log;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _manifestUrl;
    private readonly string _versionUrlPrefix;

    private string _manifest;
    private long _fetchedAt;

    /// <summary>用显式缓存实现构造（例如平台/宿主传入自己的 IMetaCacheStore 适配器）。</summary>
    public MojangMetaService(MojangMetaOptions options, IMetaCacheStore cache,
        Action<MetaLogLevel, string> log = null, HttpClient httpClient = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _log = log;

        var origin = (options.Origin ?? "").Trim().TrimEnd('/');
        if (origin.Length == 0) throw new ArgumentException("MojangMetaOptions.Origin 不能为空（用于重写版本 url）", nameof(options));
        var prefix = options.VersionPathPrefix ?? "/api/v1/meta/version/";
        if (!prefix.StartsWith("/", StringComparison.Ordinal)) prefix = "/" + prefix;
        if (!prefix.EndsWith("/", StringComparison.Ordinal)) prefix += "/";
        _versionUrlPrefix = origin + prefix;

        _manifestUrl = string.IsNullOrWhiteSpace(options.ManifestUrl)
            ? "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"
            : options.ManifestUrl.Trim();

        if (httpClient is null)
        {
            _http = CreateClient(options);
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    /// <summary>便捷构造：默认用 FileMetaCacheStore 管理 cacheDirectory（为空则取 AppContext.BaseDirectory/cache）。</summary>
    public MojangMetaService(MojangMetaOptions options, string cacheDirectory,
        Action<MetaLogLevel, string> log = null)
        : this(options, new FileMetaCacheStore(ResolveCacheDirectory(cacheDirectory)), log, null)
    {
    }

    /// <summary>默认 cache 目录：运行目录下的 cache/（与旧实现一致）。</summary>
    public static string ResolveCacheDirectory(string cacheDirectory) =>
        string.IsNullOrWhiteSpace(cacheDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "cache")
            : cacheDirectory;

    /// <summary>
    /// 构造上游 HttpClient：锁定 TLS 1.2（Win7 SChannel 不支持 TLS 1.3，旧 Meta.cs 同款处理）、
    /// 可配建连/总超时、UA。返回的实例由调用方（或本服务）释放。
    /// </summary>
    public static HttpClient CreateClient(MojangMetaOptions options)
    {
        var connectTimeout = options.ConnectTimeout > TimeSpan.Zero ? options.ConnectTimeout : TimeSpan.FromSeconds(15);
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12,
            },
            ConnectTimeout = connectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler)
        {
            Timeout = options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(30),
        };
        if (!string.IsNullOrWhiteSpace(options.UserAgent))
            client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
        return client;
    }

    /// <summary>版本 id 只允许出现在路径段里，拒绝路径穿越（与旧 Meta.cs 一致）。</summary>
    public static bool IsSafeVersionId(string id) =>
        !string.IsNullOrEmpty(id) && id.Length is >= 1 and <= 64 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    // ------------------------------ 对外：协议面调用的两个抓取入口 ------------------------------

    public async Task<MetaFetchResult> GetVersionsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var raw = await EnsureManifestAsync(ct).ConfigureAwait(false);
            if (raw is null) return MetaFetchResult.UpstreamError("拉取上游版本清单失败");

            JsonObject root;
            try { root = JsonNode.Parse(raw) as JsonObject; }
            catch (JsonException) { root = null; }
            if (root?["versions"] is not JsonArray versions)
                return MetaFetchResult.UpstreamError("上游元数据格式异常: 缺少 versions 数组");

            // 逐项重写 url：保持上游顺序与其余字段（含 latest）原样，不裁剪版本数
            var rewritten = 0;
            foreach (var node in versions)
            {
                if (node is not JsonObject entry) continue;
                if (entry["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id)) continue;
                entry["url"] = _versionUrlPrefix + Uri.EscapeDataString(id);
                rewritten++;
            }
            if (rewritten == 0)
                return MetaFetchResult.UpstreamError("上游元数据格式异常: 版本条目缺少 id");

            return MetaFetchResult.Ok(root.ToJsonString());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MetaFetchResult> GetVersionAsync(string id, CancellationToken ct = default)
    {
        if (!IsSafeVersionId(id)) return MetaFetchResult.NotFound($"版本不存在: {id}");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cacheName = VersionCachePrefix + id + ".json";

            // 1) 缓存命中：必须校验 JSON 合法性；半截文件不能原样下发（旧版"毒化"事故根治点）
            try
            {
                var cached = await _cache.ReadAsync(cacheName, ct).ConfigureAwait(false);
                if (cached is not null)
                {
                    if (cached.Length > 0 && IsValidJson(cached))
                        return MetaFetchResult.Ok(cached);

                    // 坏文件不得吞掉：隔离保留（*.corrupt-<ts>）、记日志，然后回源
                    Log(MetaLogLevel.Warn, $"版本缓存损坏（{cached.Length} 字节），隔离并回源: {cacheName}");
                    try
                    {
                        var quarantined = await _cache.QuarantineAsync(cacheName, ct).ConfigureAwait(false);
                        if (quarantined is not null)
                            Log(MetaLogLevel.Warn, $"损坏的版本缓存已隔离为 {quarantined}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log(MetaLogLevel.Warn, $"隔离损坏的版本缓存失败（{cacheName}）: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log(MetaLogLevel.Warn, $"读取版本缓存失败（{cacheName}）: {ex.Message}");
            }

            // 2) 从 manifest 找上游 url
            var manifest = await EnsureManifestAsync(ct).ConfigureAwait(false);
            if (manifest is null) return MetaFetchResult.UpstreamError("拉取上游版本清单失败");
            var upstreamUrl = FindVersionUrl(manifest, id);
            if (upstreamUrl is null) return MetaFetchResult.NotFound($"版本不存在: {id}");

            // 3) 回源
            string raw;
            try
            {
                raw = await GetStringAsync(upstreamUrl, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log(MetaLogLevel.Error, $"拉取版本 {id} 失败: {ex}");
                return MetaFetchResult.UpstreamError($"拉取版本 {id} 失败: {ex.Message}");
            }
            if (raw.Length == 0) return MetaFetchResult.UpstreamError($"版本 {id} 上游正文为空");
            if (!IsValidJson(raw))
                return MetaFetchResult.UpstreamError($"版本 {id} 上游返回的不是合法 JSON");

            // 4) 永久缓存（原子写；写失败只记警告，不影响本次返回）
            try
            {
                await _cache.WriteAsync(cacheName, raw, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log(MetaLogLevel.Warn, $"写入版本缓存失败: {ex.Message}");
            }
            Log(MetaLogLevel.Info, $"版本 {id} 已缓存 {raw.Length} 字节");
            return MetaFetchResult.Ok(raw);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------ 对外：SDK IMetaDownloader（platform·meta 经 Resolve 取） ------------------------------
    // 契约（lead 定稿）：返回原始 JSON 文本，失败返回 null；URL 重写与 /api/v1/meta/* 协议面由 platform 负责。
    // 内部仍复用本内核的 manifest 缓存（TTL 600s）与 version_{id}.json 永久缓存（坏文件隔离后回源）。

    /// <summary>拉取上游版本清单原文（未重写 url）；失败返回 null。platform 负责重写 versions[].url。</summary>
    public async Task<string> FetchManifestAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await EnsureManifestAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>按版本 id 拉取 version json 原文（先查 version_{id}.json 缓存，坏文件隔离后回源）；失败返回 null。</summary>
    public async Task<string> FetchVersionJsonAsync(string versionId, CancellationToken ct = default)
    {
        if (!IsSafeVersionId(versionId)) return null;
        var result = await GetVersionAsync(versionId, ct).ConfigureAwait(false);
        return result.IsOk ? result.Json : null;
    }

    // ------------------------------ 对外：缓存管理（cache 页 / 管理台统计） ------------------------------

    public async Task<MetaCacheInfo> GetCacheInfoAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var entries = new List<MetaCacheEntry>();
        long totalBytes = 0;

        try
        {
            var files = await _cache.ListAsync("", ct).ConfigureAwait(false);
            foreach (var f in files)
            {
                totalBytes += f.Bytes;
                if (f.Name.StartsWith(VersionCachePrefix, StringComparison.Ordinal) &&
                    f.Name.EndsWith(".json", StringComparison.Ordinal))
                {
                    var id = f.Name[VersionCachePrefix.Length..^".json".Length];
                    if (id.Length == 0 || id.Contains(".corrupt-", StringComparison.OrdinalIgnoreCase)) continue;
                    entries.Add(new MetaCacheEntry(id, f.Bytes, f.MtimeUnix));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(MetaLogLevel.Warn, $"列出缓存文件失败: {ex.Message}");
        }

        entries.Sort((a, b) =>
        {
            var c = b.MtimeUnix.CompareTo(a.MtimeUnix);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        });

        var info = new MetaCacheInfo
        {
            Versions = entries,
            CacheBytes = totalBytes,
        };

        // manifest 状态与版本数（best-effort，读不到不影响结果）
        try
        {
            var stat = await _cache.StatAsync(ManifestCacheName, ct).ConfigureAwait(false);
            if (stat is not null)
            {
                var age = now - stat.MtimeUnix;
                var manifestText = _manifest;
                if (manifestText is null)
                {
                    try { manifestText = await _cache.ReadAsync(ManifestCacheName, ct).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { manifestText = null; }
                }
                var count = 0;
                if (!string.IsNullOrEmpty(manifestText) &&
                    JsonNode.Parse(manifestText)?["versions"] is JsonArray arr)
                    count = arr.Count;
                return new MetaCacheInfo
                {
                    Versions = entries,
                    CacheBytes = totalBytes,
                    ManifestCached = true,
                    ManifestAgeSeconds = age,
                    ManifestBytes = stat.Bytes,
                    ManifestVersionCount = count,
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(MetaLogLevel.Warn, $"读取 manifest 缓存信息失败: {ex.Message}");
        }

        return info;
    }

    public async Task<bool> DeleteCachedVersionAsync(string id, CancellationToken ct = default)
    {
        if (!IsSafeVersionId(id)) return false;
        try
        {
            var deleted = await _cache.DeleteAsync(VersionCachePrefix + id + ".json", ct).ConfigureAwait(false);
            if (deleted) Log(MetaLogLevel.Info, $"已删除版本缓存: {id}");
            return deleted;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(MetaLogLevel.Warn, $"删除版本缓存失败 {id}: {ex.Message}");
            return false;
        }
    }

    // ------------------------------ 内部：manifest 获取（内存 → 文件 → 上游） ------------------------------

    private async Task<string> EnsureManifestAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ttl = (long)Math.Max(0, _options.ManifestTtl.TotalSeconds);

        // 1) 内存缓存
        if (_manifest is not null && now - _fetchedAt < ttl) return _manifest;

        // 2) 文件缓存（未过期；命中仍须校验 JSON 合法性；坏文件隔离后回源）
        try
        {
            var stat = await _cache.StatAsync(ManifestCacheName, ct).ConfigureAwait(false);
            if (stat is not null)
            {
                var age = now - stat.MtimeUnix;
                if (age >= 0 && age < ttl)
                {
                    var raw = await _cache.ReadAsync(ManifestCacheName, ct).ConfigureAwait(false);
                    if (raw is not null)
                    {
                        if (raw.Length > 0 && IsValidJson(raw))
                        {
                            _manifest = raw;
                            _fetchedAt = now - age;
                            Log(MetaLogLevel.Info, $"manifest 命中文件缓存（{age}s 前）");
                            return _manifest;
                        }
                        Log(MetaLogLevel.Warn, $"manifest 缓存损坏（{raw.Length} 字节），隔离并回源: {ManifestCacheName}");
                        try
                        {
                            var quarantined = await _cache.QuarantineAsync(ManifestCacheName, ct).ConfigureAwait(false);
                            if (quarantined is not null)
                                Log(MetaLogLevel.Warn, $"损坏的 manifest 缓存已隔离为 {quarantined}");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log(MetaLogLevel.Warn, $"隔离损坏的 manifest 缓存失败: {ex.Message}");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(MetaLogLevel.Warn, $"读取 manifest 缓存失败: {ex.Message}");
        }

        // 3) 上游
        try
        {
            var raw = await GetStringAsync(_manifestUrl, ct).ConfigureAwait(false);
            if (raw.Length == 0 || !IsValidJson(raw))
            {
                Log(MetaLogLevel.Error, "上游 manifest 正文为空或不是合法 JSON");
                _manifest = null;
                return null;
            }
            if (raw.Length > _options.MaxJsonBytes)
            {
                Log(MetaLogLevel.Error, $"上游 manifest 超过 {_options.MaxJsonBytes} 字节上限");
                _manifest = null;
                return null;
            }
            _manifest = raw;
            _fetchedAt = now;

            // 原子写缓存（.tmp + Move）；写失败只警告，不阻断本次返回
            try
            {
                await _cache.WriteAsync(ManifestCacheName, raw, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log(MetaLogLevel.Warn, $"写入 manifest 缓存失败: {ex.Message}");
            }
            Log(MetaLogLevel.Info, $"manifest 已刷新并缓存 {raw.Length} 字节");
            return raw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 打印完整异常链：Win7 上 SSL 失败的具体原因（协议/证书）必须能看到
            Log(MetaLogLevel.Error, $"拉取上游 manifest 失败: {ex}");
            _manifest = null;
            return null;
        }
    }

    // ------------------------------ 内部：HTTP 读取（限长 + 超时） ------------------------------

    private async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = _options.Timeout > TimeSpan.Zero ? _options.Timeout : TimeSpan.FromSeconds(30);
        timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;

        try
        {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"上游返回 HTTP {(int)resp.StatusCode}");

            await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            var max = _options.MaxJsonBytes > 0 ? _options.MaxJsonBytes : 8L * 1024 * 1024;
            while (true)
            {
                var n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), token).ConfigureAwait(false);
                if (n <= 0) break;
                if (ms.Length + n > max)
                    throw new InvalidOperationException($"上游正文超过 {max} 字节上限");
                ms.Write(buf, 0, n);
            }
            return Utf8NoBom.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 自身超时（非调用方取消）：按上游失败处理
            throw new TimeoutException($"请求上游超时（{timeout.TotalSeconds:0.#}s）");
        }
    }

    // ------------------------------ 内部：解析辅助 ------------------------------

    private static bool IsValidJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>在 manifest 原文里按 id 找上游 url；只接受 https://（与旧实现一致）。</summary>
    private static string FindVersionUrl(string manifest, string id)
    {
        try
        {
            if (JsonNode.Parse(manifest) is not JsonObject root) return null;
            if (root["versions"] is not JsonArray versions) return null;
            foreach (var node in versions)
            {
                if (node is not JsonObject entry) continue;
                if (entry["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var vid)) continue;
                if (!string.Equals(vid, id, StringComparison.Ordinal)) continue;
                if (entry["url"] is JsonValue urlValue && urlValue.TryGetValue<string>(out var url) &&
                    url.StartsWith("https://", StringComparison.Ordinal))
                    return url;
                return null;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Log(MetaLogLevel level, string message) => _log?.Invoke(level, message);

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
        _gate.Dispose();
    }
}