// MetaService.cs —— Mojang 版本元数据协议面（/api/v1/meta/*）：经 IMetaDownloader 抓上游 + IStore 管 cache/
// 语义对齐旧 Meta.cs：manifest TTL 10 分钟（内存→文件缓存→上游）；version_{id}.json 永久缓存；
// 坏缓存（非法 JSON）删除回源；每个 versions[].url 重写指向本服务；错误 502 UPSTREAM_ERROR / 404 NOT_FOUND。
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

internal sealed record MetaVersionsOutcome(bool Ok, string ErrorMessage, JsonNode Data);
internal sealed record MetaVersionOutcome(bool Ok, int Status, string ErrorCode, string ErrorMessage, string RawJson);

internal sealed class MetaService
{
    private const long TtlSeconds = 600;
    private const long MaxBytes = 8 * 1024 * 1024;
    private const string ManifestPath = "cache/version_manifest.json";
    private const string VersionPrefix = "cache/version_";
    private const string VersionSuffix = ".json";
    private static readonly JsonSerializerOptions OutOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IStore _store;
    private readonly ILog _log;
    private readonly Func<IMetaDownloader> _downloader;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _manifest;
    private long _fetchedAt;

    public MetaService(IStore store, ILog log, Func<IMetaDownloader> downloader)
    {
        _store = store;
        _log = log;
        _downloader = downloader;
    }

    /// <summary>版本 id 只允许出现在路径段里，拒绝路径穿越。</summary>
    public static bool IsSafeVersionId(string id) =>
        id is not null && id.Length is >= 1 and <= 64 &&
        AllChars(id, c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    private static bool AllChars(string s, Func<char, bool> pred)
    {
        foreach (var c in s) if (!pred(c)) return false;
        return true;
    }

    private string VersionPath(string id) => VersionPrefix + id + VersionSuffix;

    // ------------------------------ 对外 ------------------------------

    /// <summary>GET /api/v1/meta/versions：重写后的完整清单（不含信封）。</summary>
    public async Task<MetaVersionsOutcome> GetVersionsAsync(string origin)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var raw = await EnsureManifestAsync().ConfigureAwait(false);
            if (raw is null)
                return new MetaVersionsOutcome(false, "拉取上游版本清单失败", null);

            JsonObject root;
            try { root = JsonNode.Parse(raw) as JsonObject; }
            catch (JsonException) { root = null; }
            if (root?["versions"] is not JsonArray versions)
                return new MetaVersionsOutcome(false, "上游元数据格式异常: 缺少 versions 数组", null);

            var rewritten = 0;
            foreach (var node in versions)
            {
                if (node is not JsonObject entry) continue;
                if (entry["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id)) continue;
                entry["url"] = $"{origin}/api/v1/meta/version/{Uri.EscapeDataString(id)}";
                rewritten++;
            }
            if (rewritten == 0)
                return new MetaVersionsOutcome(false, "上游元数据格式异常: 版本条目缺少 id", null);

            return new MetaVersionsOutcome(true, "", root);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>GET /api/v1/meta/version/{id}：上游原文（不含信封）或 404/502 语义。</summary>
    public async Task<MetaVersionOutcome> GetVersionAsync(string id)
    {
        if (!IsSafeVersionId(id))
            return new MetaVersionOutcome(false, 404, ErrorCodes.NotFound, $"版本不存在: {id}", null);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var cachedPath = VersionPath(id);
            var cached = await SafeReadTextAsync(cachedPath).ConfigureAwait(false);
            if (cached is not null && cached.Length > 0 && IsValidJson(cached))
                return new MetaVersionOutcome(true, 200, "", "", cached);

            if (cached is not null && cached.Length > 0)
            {
                _log?.Warn($"版本缓存损坏（{cached.Length} 字节），删除并回源: {cachedPath}");
                await SafeDeleteAsync(cachedPath).ConfigureAwait(false);
            }

            var manifest = await EnsureManifestAsync().ConfigureAwait(false);
            if (manifest is null)
                return new MetaVersionOutcome(false, 502, ErrorCodes.UpstreamError, "拉取上游版本清单失败", null);
            if (!ManifestContains(manifest, id))
                return new MetaVersionOutcome(false, 404, ErrorCodes.NotFound, $"版本不存在: {id}", null);

            string raw;
            try
            {
                var downloader = _downloader?.Invoke();
                raw = downloader is null
                    ? null
                    : await downloader.FetchVersionJsonAsync(id).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Error($"拉取版本 {id} 失败: {ex.Message}");
                return new MetaVersionOutcome(false, 502, ErrorCodes.UpstreamError, $"拉取版本 {id} 失败: {ex.Message}", null);
            }
            if (string.IsNullOrEmpty(raw))
                return new MetaVersionOutcome(false, 502, ErrorCodes.UpstreamError, $"拉取版本 {id} 失败", null);
            if (!IsValidJson(raw))
                return new MetaVersionOutcome(false, 502, ErrorCodes.UpstreamError, $"版本 {id} 上游返回的不是合法 JSON", null);

            try
            {
                await _store.WriteTextAsync(cachedPath, raw).ConfigureAwait(false);
                _log?.Info($"版本 {id} 已缓存 {raw.Length} 字节");
            }
            catch (Exception ex)
            {
                _log?.Warn($"写入版本缓存失败: {ex.Message}");
            }
            return new MetaVersionOutcome(true, 200, "", "", raw);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>已缓存的单版本 json 数量（管理台 stats 用；不含 manifest）。</summary>
    public async Task<int> CountCachedVersionsAsync()
    {
        try
        {
            var files = await _store.ListAsync("cache", "version_*.json").ConfigureAwait(false);
            var n = 0;
            foreach (var f in files ?? Array.Empty<string>())
            {
                var name = Path.GetFileName((f ?? "").Replace('\\', '/'));
                if (name.Equals("version_manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.StartsWith("version_", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) n++;
            }
            return n;
        }
        catch
        {
            return 0;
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

    private static bool ManifestContains(string manifest, string id)
    {
        try
        {
            if (JsonNode.Parse(manifest) is not JsonObject root) return false;
            if (root["versions"] is not JsonArray versions) return false;
            foreach (var node in versions)
            {
                if (node is not JsonObject entry) continue;
                if (entry["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var vid) &&
                    string.Equals(vid, id, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>内存缓存 → 文件缓存（尽力判断未过期）→ 上游。失败返回 null。</summary>
    private async Task<string> EnsureManifestAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_manifest is not null && now - _fetchedAt < TtlSeconds) return _manifest;

        var fileRaw = await SafeReadTextAsync(ManifestPath).ConfigureAwait(false);
        if (fileRaw is not null && fileRaw.Length > 0 && fileRaw.Length <= MaxBytes && IsValidJson(fileRaw))
        {
            // 说明：IStore 不暴露文件 mtime，无法精确判断跨进程的 10 分钟 TTL；
            // 进程内首次命中文件缓存后按“尽快回源”（60s 后）处理（已写入 gaps/T10.md）。
            if (_manifest is null)
            {
                _manifest = fileRaw;
                _fetchedAt = now - TtlSeconds + 60;
                _log?.Info("manifest 命中文件缓存");
            }
            if (now - _fetchedAt < TtlSeconds) return _manifest;
        }
        else if (fileRaw is not null && fileRaw.Length > 0)
        {
            _log?.Warn($"manifest 缓存损坏（{fileRaw.Length} 字节），删除并回源: {ManifestPath}");
            await SafeDeleteAsync(ManifestPath).ConfigureAwait(false);
        }

        try
        {
            var downloader = _downloader?.Invoke();
            var raw = downloader is null
                ? null
                : await downloader.FetchManifestAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(raw) || !IsValidJson(raw))
            {
                _log?.Error("上游 manifest 正文为空或不是合法 JSON");
                _manifest = null;
                return null;
            }
            if (raw.Length > MaxBytes)
            {
                _log?.Error("上游 manifest 超过 8MB 上限");
                _manifest = null;
                return null;
            }
            if (JsonNode.Parse(raw) is not JsonObject root || root["versions"] is not JsonArray)
            {
                _log?.Error("上游 manifest 缺少 versions 数组");
                _manifest = null;
                return null;
            }
            _manifest = raw;
            _fetchedAt = now;
            try
            {
                await _store.WriteTextAsync(ManifestPath, raw).ConfigureAwait(false);
                _log?.Info($"manifest 已刷新并缓存 {raw.Length} 字节");
            }
            catch (Exception ex)
            {
                _log?.Warn($"写入 manifest 缓存失败: {ex.Message}");
            }
            return raw;
        }
        catch (Exception ex)
        {
            _log?.Error($"拉取上游 manifest 失败: {ex.Message}");
            _manifest = null;
            return null;
        }
    }

    private async Task<string> SafeReadTextAsync(string path)
    {
        try { return await _store.ReadTextAsync(path).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _log?.Warn($"读取缓存失败 {path}: {ex.Message}");
            return null;
        }
    }

    private async Task SafeDeleteAsync(string path)
    {
        try { await _store.DeleteAsync(path).ConfigureAwait(false); }
        catch (Exception ex) { _log?.Warn($"删除缓存失败 {path}: {ex.Message}"); }
    }
}
