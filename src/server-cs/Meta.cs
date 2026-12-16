// Meta.cs —— Mojang 版本元数据代理
// 职责：
//   1) GET /api/v1/meta/versions：拉上游 manifest，内存/文件缓存 10 分钟，
//      把每个 versions[].url 重写为 http://<bind>:<port>/api/v1/meta/version/<id>，
//      其余字段（含 latest）原样保留，**不裁剪版本数**；
//   2) GET /api/v1/meta/version/{id}：按 id 从 manifest 找上游 url，永久缓存到
//      cache/version_<id>.json，返回 {"ok":true,"data":<上游原文>}。
// 上游失败 → 502 UPSTREAM_ERROR。
// 说明：本机 Win7 的 WinHTTP 不支持 TLS 1.2，但 .NET 走 SChannel 可正常访问 https，
//       因此这里直接用 https，不需要 C++ 版那样的 http 明文回退。
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Xyl;

internal sealed class Meta
{
    private const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private const long TtlSeconds = 600;
    private const long MaxBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly HttpClient Http = CreateClient();

    private readonly string _cacheDir;
    private readonly string _origin;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _manifest;
    private long _fetchedAt;

    internal Meta(string cacheDir, string origin)
    {
        _cacheDir = cacheDir;
        _origin = origin;
        Directory.CreateDirectory(cacheDir);
    }

    private static HttpClient CreateClient()
    {
        // 重要：Windows 7 的 SChannel 不支持 TLS 1.3。.NET 10 默认会尝试协商更高版本，
        // 在本机会直接失败于 0x80090302 (SEC_E_UNSUPPORTED_FUNCTION)，
        // 表现为 "The SSL connection could not be established"。这里显式锁定 TLS 1.2
        // ——Mojang 上游支持，且本机 SChannel 具备该项能力。
        var handler = new SocketsHttpHandler
        {
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12,
            },
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("XYL-Server/0.1");
        return client;
    }

    /// <summary>版本 id 只允许出现在路径段里，拒绝路径穿越。</summary>
    private static bool IsSafeVersionId(string id) =>
        id.Length is >= 1 and <= 64 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    private string ManifestPath => Path.Combine(_cacheDir, "version_manifest.json");

    /// <summary>管理台状态用：已缓存的单版本 json 数、manifest 是否已落盘。</summary>
    internal (int CachedVersions, bool ManifestCached) Stats()
    {
        var count = 0;
        try
        {
            count = Directory
                .GetFiles(_cacheDir, "version_*.json")
                .Count(f => !f.EndsWith("version_manifest.json", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // 缓存目录不可读时按 0 计，不影响服务
        }
        return (count, File.Exists(ManifestPath));
    }

    // ------------------------------ 面板功能用的扩展原语 ------------------------------

    /// <summary>缓存目录里的单个版本文件。</summary>
    internal sealed record CacheEntry(string Id, long Bytes, long MtimeUnix);

    /// <summary>列出已缓存的单版本 json（按 mtime 新 → 旧）。</summary>
    internal List<CacheEntry> ListCachedVersions()
    {
        var list = new List<CacheEntry>();
        try
        {
            foreach (var f in Directory.GetFiles(_cacheDir, "version_*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(f);
                if (name.Equals("version_manifest", StringComparison.OrdinalIgnoreCase)) continue;
                var id = name["version_".Length..];
                if (id.Length == 0) continue;
                long size = 0;
                try { size = new FileInfo(f).Length; } catch { }
                list.Add(new CacheEntry(id, size,
                    new DateTimeOffset(File.GetLastWriteTimeUtc(f)).ToUnixTimeSeconds()));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"列出版本缓存失败: {ex.Message}");
        }
        return list.OrderByDescending(e => e.MtimeUnix).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>删除单个版本缓存；返回是否真的删掉。</summary>
    internal bool DeleteCachedVersion(string id)
    {
        if (!IsSafeVersionId(id)) return false;
        var path = Path.Combine(_cacheDir, $"version_{id}.json");
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            Log.Info($"已删除版本缓存: {id}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"删除版本缓存失败 {id}: {ex.Message}");
            return false;
        }
    }

    /// <summary>缓存占用：单版本文件数 + 总字节（含 manifest）。</summary>
    internal (int Count, long Bytes) CacheUsage()
    {
        var count = 0;
        long bytes = 0;
        try
        {
            foreach (var f in Directory.GetFiles(_cacheDir, "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(f);
                if (name.StartsWith("version_", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("version_manifest", StringComparison.OrdinalIgnoreCase)) count++;
                try { bytes += new FileInfo(f).Length; } catch { }
            }
        }
        catch
        {
            // 目录不可读按 0 计
        }
        return (count, bytes);
    }

    /// <summary>manifest 状态：是否已落盘、年龄、大小、包含多少版本。</summary>
    internal (bool Cached, long AgeSeconds, long Bytes, int VersionCount) ManifestInfo()
    {
        var path = ManifestPath;
        if (!File.Exists(path)) return (false, -1, 0, 0);
        long age = -1, bytes = 0;
        try
        {
            bytes = new FileInfo(path).Length;
            age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() -
                  new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds();
        }
        catch
        {
            // 忽略
        }
        var n = 0;
        try
        {
            if (_manifest is not null && JsonNode.Parse(_manifest)?["versions"] is JsonArray arr) n = arr.Count;
            else if (JsonNode.Parse(File.ReadAllText(path))?["versions"] is JsonArray fileArr) n = fileArr.Count;
        }
        catch
        {
            // 忽略
        }
        return (true, age, bytes, n);
    }

    /// <summary>预热单个版本缓存（幂等；已缓存则直接命中）。</summary>
    internal async Task<(int Status, string Message)> WarmVersionAsync(string id)
    {
        if (!IsSafeVersionId(id)) return (400, $"版本 id 非法: {id}");
        try
        {
            var (status, body) = await VersionAsync(id);
            if (status == 200)
            {
                var size = 0L;
                try { size = new FileInfo(Path.Combine(_cacheDir, $"version_{id}.json")).Length; } catch { }
                return (200, $"已就绪 {id}（{size} 字节）");
            }
            return (status, $"上游失败 {id}（HTTP {status}）: {Truncate(body, 160)}");
        }
        catch (Exception ex)
        {
            return (500, $"预热异常 {id}: {ex.Message}");
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    // ------------------------------ 对外 ------------------------------

    internal async Task<(int Status, string Body)> VersionsAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var raw = await EnsureManifestAsync();
            if (raw is null) return (502, Json.Error("UPSTREAM_ERROR", "拉取上游版本清单失败"));
            JsonObject? root;
            try { root = JsonNode.Parse(raw) as JsonObject; }
            catch (JsonException) { root = null; }
            if (root?["versions"] is not JsonArray versions)
                return (502, Json.Error("UPSTREAM_ERROR", "上游元数据格式异常: 缺少 versions 数组"));

            var rewritten = 0;
            foreach (var node in versions)
            {
                if (node is not JsonObject entry) continue;
                if (entry["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id)) continue;
                entry["url"] = $"{_origin}/api/v1/meta/version/{Uri.EscapeDataString(id)}";
                rewritten++;
            }
            if (rewritten == 0)
                return (502, Json.Error("UPSTREAM_ERROR", "上游元数据格式异常: 版本条目缺少 id"));

            // 直接拼信封，避免把 280KB 的版本数组再反序列化一遍
            return (200, "{\"ok\":true,\"data\":" + root.ToJsonString(Json.Options) + "}");
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<(int Status, string Body)> VersionAsync(string id)
    {
        if (!IsSafeVersionId(id)) return (404, Json.Error("NOT_FOUND", $"版本不存在: {id}"));

        await _gate.WaitAsync();
        try
        {
            var cachedPath = Path.Combine(_cacheDir, $"version_{id}.json");
            if (File.Exists(cachedPath))
            {
                var cached = await File.ReadAllTextAsync(cachedPath);
                // 命中缓存不能只看"非空"：写入若中途崩溃会留下半截 JSON，
                // 那种文件会被当成正常数据原样下发给所有客户端（静默毒化）。
                // 所以这里必须校验 JSON 合法性，坏文件直接删掉并回源。
                if (cached.Length > 0 && IsValidJson(cached))
                {
                    return (200, Wrap(cached));
                }
                Log.Warn($"版本缓存损坏（{cached.Length} 字节），删除并回源: {cachedPath}");
                try { File.Delete(cachedPath); }
                catch (Exception ex) { Log.Warn($"删除损坏的版本缓存失败: {ex.Message}"); }
            }

            var manifest = await EnsureManifestAsync();
            if (manifest is null) return (502, Json.Error("UPSTREAM_ERROR", "拉取上游版本清单失败"));
            var upstreamUrl = FindVersionUrl(manifest, id);
            if (upstreamUrl is null) return (404, Json.Error("NOT_FOUND", $"版本不存在: {id}"));

            string raw;
            try
            {
                raw = await Http.GetStringAsync(upstreamUrl);
            }
            catch (Exception ex)
            {
                Log.Error($"拉取版本 {id} 失败: {ex}");
                return (502, Json.Error("UPSTREAM_ERROR", $"拉取版本 {id} 失败: {ex.Message}"));
            }
            if (raw.Length == 0) return (502, Json.Error("UPSTREAM_ERROR", $"版本 {id} 上游正文为空"));
            if (!IsValidJson(raw))
                return (502, Json.Error("UPSTREAM_ERROR", $"版本 {id} 上游返回的不是合法 JSON"));

            // 原子写：先写 .tmp 再 Move 替换，避免中途崩溃留下半截缓存（与 Accounts.Save 同一手法）
            try
            {
                var tmp = cachedPath + ".tmp";
                await File.WriteAllTextAsync(tmp, raw, Utf8NoBom);
                File.Move(tmp, cachedPath, overwrite: true);
            }
            catch (Exception ex) { Log.Warn($"写入版本缓存失败: {ex.Message}"); }
            Log.Info($"版本 {id} 已缓存 {raw.Length} 字节");
            return (200, Wrap(raw));
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------ 内部 ------------------------------

    private static string Wrap(string raw) => "{\"ok\":true,\"data\":" + raw + "}";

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

    /// <summary>内存缓存 → 文件缓存（未过期）→ 上游。失败返回 null。</summary>
    private async Task<string?> EnsureManifestAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_manifest is not null && now - _fetchedAt < TtlSeconds) return _manifest;

        var path = ManifestPath;
        if (File.Exists(path))
        {
            var age = now - new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds();
            if (age >= 0 && age < TtlSeconds)
            {
                try
                {
                    var fileRaw = await File.ReadAllTextAsync(path);
                    // 与版本缓存同一口径：命中缓存不能只看"非空"。写入若中途崩溃会留下半截
                    // JSON，它会被当成 manifest 接受 → VersionsAsync 502，更糟的是
                    // FindVersionUrl 解析失败会被上层理解成"版本不存在"，对合法版本回 404。
                    if (fileRaw.Length > 0 && IsValidJson(fileRaw))
                    {
                        _manifest = fileRaw;
                        _fetchedAt = now - age;
                        Log.Info($"manifest 命中文件缓存（{age}s 前）");
                        return _manifest;
                    }
                    Log.Warn($"manifest 缓存损坏（{fileRaw.Length} 字节），删除并回源: {path}");
                    try { File.Delete(path); }
                    catch (Exception ex) { Log.Warn($"删除损坏的 manifest 缓存失败: {ex.Message}"); }
                }
                catch (Exception ex)
                {
                    Log.Warn($"读取 manifest 缓存失败: {ex.Message}");
                }
            }
        }

        try
        {
            var raw = await Http.GetStringAsync(ManifestUrl);
            if (raw.Length == 0 || !IsValidJson(raw))
            {
                Log.Error("上游 manifest 正文为空或不是合法 JSON");
                _manifest = null;
                return null;
            }
            if (raw.Length > MaxBytes)
            {
                Log.Error("上游 manifest 超过 8MB 上限");
                _manifest = null;
                return null;
            }
            _manifest = raw;
            _fetchedAt = now;
            // 原子写（.tmp + Move），与版本缓存/账号库同一手法，避免半截文件被当缓存
            try
            {
                var tmp = path + ".tmp";
                await File.WriteAllTextAsync(tmp, raw, Utf8NoBom);
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex) { Log.Warn($"写入 manifest 缓存失败: {ex.Message}"); }
            Log.Info($"manifest 已刷新并缓存 {raw.Length} 字节");
            return raw;
        }
        catch (Exception ex)
        {
            // 打印完整异常链：Win7 上 SSL 失败的具体原因（协议/证书）必须能看到
            Log.Error($"拉取上游 manifest 失败: {ex}");
            _manifest = null;
            return null;
        }
    }

    private static string? FindVersionUrl(string manifest, string id)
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
                {
                    return url;
                }
                return null;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
