// FileStore.cs —— IStore 默认实现：插件 allow-list 强制、temp+rename 原子写、坏文件 .corrupt-<ts> 隔离。
// 每个插件一个实例（构造时定死 pluginId）；只读多文件由 StorePolicy 授权；写失败一律抛异常（附录 E）。
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Core.Sdk;

/// <summary>
/// IStore 的文件实现。语义：
/// - 所有路径相对数据根目录，经 <see cref="StorePolicy"/> 按插件 id 强制读/写；
/// - 写 = 同目录 .tmp + 刷盘 + rename（失败抛异常）；
/// - 读 .json 时发现非法 JSON → 隔离为 &lt;file&gt;.corrupt-&lt;ts&gt;（仅当本插件对它有写权限，否则告警不越权）；
/// - ListAsync 返回数据根相对路径（正斜杠、排序、仅 allow-list 可见项）。
/// </summary>
public sealed class FileStore : IStore
{
    private static readonly ConcurrentDictionary<string, object> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _root;
    private readonly string _pluginId;
    private readonly IStorePolicy _policy;
    private readonly LogBus _log;

    /// <param name="dataRoot">数据根目录（exe 同级）；null = AppContext.BaseDirectory。</param>
    /// <param name="pluginId">本实例所属插件 id（allow-list 键）。</param>
    /// <param name="policy">授权策略；null = <see cref="StorePolicy.Default"/>。</param>
    /// <param name="log">日志总线；null = 不记日志。</param>
    public FileStore(string dataRoot, string pluginId, IStorePolicy policy = null, LogBus log = null)
    {
        _root = Path.GetFullPath(string.IsNullOrWhiteSpace(dataRoot) ? AppContext.BaseDirectory : dataRoot);
        _pluginId = string.IsNullOrWhiteSpace(pluginId) ? "host" : pluginId.Trim();
        _policy = policy ?? StorePolicy.Default;
        _log = log;
    }

    public string DataRoot => _root;

    public string PluginId => _pluginId;

    public IStorePolicy Policy => _policy;

    // ---------- 读 ----------

    public Task<bool> ExistsAsync(string relativePath)
    {
        try
        {
            var full = Resolve(relativePath, write: false, out _);
            return Task.FromResult(full is not null && File.Exists(full));
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public Task<string> ReadTextAsync(string relativePath)
    {
        try
        {
            var full = Resolve(relativePath, write: false, out var rel);
            if (full is null || !File.Exists(full)) return Task.FromResult<string>(null);
            var text = File.ReadAllText(full, Json.Utf8NoBom);
            if (IsJsonPath(rel) && !IsValidJson(text, out var error))
            {
                HandleCorrupt(rel, full, error);
                return Task.FromResult<string>(null);
            }
            return Task.FromResult(text);
        }
        catch (Exception ex)
        {
            _log?.Warn($"IStore 读取失败: plugin={_pluginId} path={relativePath}: {ex.Message}", _pluginId);
            return Task.FromResult<string>(null);
        }
    }

    public Task<byte[]> ReadBytesAsync(string relativePath)
    {
        try
        {
            var full = Resolve(relativePath, write: false, out _);
            if (full is null || !File.Exists(full)) return Task.FromResult<byte[]>(null);
            return Task.FromResult(File.ReadAllBytes(full));
        }
        catch (Exception ex)
        {
            _log?.Warn($"IStore 读取失败: plugin={_pluginId} path={relativePath}: {ex.Message}", _pluginId);
            return Task.FromResult<byte[]>(null);
        }
    }

    // ---------- 写 ----------

    public async Task WriteTextAsync(string relativePath, string text)
    {
        var full = Resolve(relativePath, write: true, out var rel);
        if (full is null)
            throw new UnauthorizedAccessException($"IStore 写入被拒绝（allow-list 未授权）: plugin={_pluginId} path={relativePath}");
        var value = text ?? string.Empty;
        if (IsJsonPath(rel) && !IsValidJson(value, out var error))
            throw new ArgumentException($"拒绝写入非法 JSON: {_pluginId}:{rel}（{error}）", nameof(text));
        await WriteCoreAsync(full, Json.ToUtf8(value)).ConfigureAwait(false);
    }

    public async Task WriteBytesAsync(string relativePath, byte[] bytes)
    {
        var full = Resolve(relativePath, write: true, out _);
        if (full is null)
            throw new UnauthorizedAccessException($"IStore 写入被拒绝（allow-list 未授权）: plugin={_pluginId} path={relativePath}");
        await WriteCoreAsync(full, bytes ?? Array.Empty<byte>()).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string relativePath)
    {
        var full = Resolve(relativePath, write: true, out _);
        if (full is null)
            throw new UnauthorizedAccessException($"IStore 删除被拒绝（allow-list 未授权）: plugin={_pluginId} path={relativePath}");
        if (!File.Exists(full)) return false;
        lock (PathLocks.GetOrAdd(full, _ => new object()))
        {
            File.Delete(full);
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return true;
    }

    // ---------- 枚举 ----------

    public Task<IReadOnlyList<string>> ListAsync(string relativeDir, string searchPattern = "*")
    {
        try
        {
            var dirRel = NormalizeDir(relativeDir);
            if (dirRel is null) return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            var dirFull = dirRel.Length == 0 ? _root : StorePath.Resolve(_root, dirRel);
            if (dirFull is null || !Directory.Exists(dirFull))
                return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

            var pattern = string.IsNullOrWhiteSpace(searchPattern) ? "*" : searchPattern.Trim();
            var result = new List<string>();
            foreach (var file in Directory.EnumerateFiles(dirFull, pattern, SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                var rel = dirRel.Length == 0 ? name : dirRel + "/" + name;
                if (!_policy.IsAllowed(_pluginId, rel, write: false)) continue;
                result.Add(rel);
            }
            result.Sort(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<string>>(result);
        }
        catch (Exception ex)
        {
            _log?.Warn($"IStore 枚举失败: plugin={_pluginId} dir={relativeDir}: {ex.Message}", _pluginId);
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }
    }

    // ---------- 附加能力（宿主/插件可显式调用的坏文件隔离） ----------

    /// <summary>
    /// 显式隔离一个坏文件：改名为 &lt;file&gt;.corrupt-&lt;yyyyMMdd-HHmmss&gt; 并返回隔离后的绝对路径；
    /// 文件不存在返回 null；无写权限抛 UnauthorizedAccessException。
    /// </summary>
    public Task<string> IsolateCorruptAsync(string relativePath, string reason = null)
    {
        try
        {
            var full = Resolve(relativePath, write: true, out var rel);
            if (full is null)
                return Task.FromException<string>(new UnauthorizedAccessException(
                    $"IStore 隔离被拒绝（allow-list 未授权）: plugin={_pluginId} path={relativePath}"));
            if (!File.Exists(full)) return Task.FromResult<string>(null);
            var moved = AtomicFile.IsolateCorrupt(full);
            _log?.Warn($"坏文件已隔离: {rel} -> {Path.GetFileName(moved)}" + (reason is null ? "" : $"（{reason}）"), _pluginId);
            return Task.FromResult(moved);
        }
        catch (Exception ex)
        {
            return Task.FromException<string>(ex);
        }
    }

    // ---------- 内部 ----------

    private string Resolve(string relativePath, bool write, out string normalized)
    {
        normalized = StorePath.Normalize(relativePath);
        if (normalized is null)
        {
            _log?.Warn($"IStore 拒绝{(write ? "写" : "读")}（非法路径）: plugin={_pluginId} path={relativePath}", _pluginId);
            return null;
        }
        if (!_policy.IsAllowed(_pluginId, normalized, write))
        {
            _log?.Warn($"IStore 拒绝{(write ? "写" : "读")}（allow-list 未授权）: plugin={_pluginId} path={normalized}", _pluginId);
            return null;
        }
        var full = StorePath.Resolve(_root, normalized);
        if (full is null)
            _log?.Warn($"IStore 拒绝{(write ? "写" : "读")}（路径越界）: plugin={_pluginId} path={normalized}", _pluginId);
        return full;
    }

    private static string NormalizeDir(string relativeDir)
    {
        if (string.IsNullOrWhiteSpace(relativeDir) || relativeDir.Trim() == "/" || relativeDir.Trim() == ".")
            return string.Empty;
        return StorePath.Normalize(relativeDir);
    }

    private static bool IsJsonPath(string relativePath) =>
        relativePath is not null && relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidJson(string text, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "内容为空";
            return false;
        }
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>读侧发现坏 JSON：有写权限才隔离；只读消费者只告警，避免越权改 owner 文件。</summary>
    private void HandleCorrupt(string rel, string full, string reason)
    {
        try
        {
            if (_policy.IsAllowed(_pluginId, rel, write: true))
            {
                var moved = AtomicFile.IsolateCorrupt(full);
                _log?.Warn($"坏文件已隔离: {rel} -> {Path.GetFileName(moved)}（{reason}）", _pluginId);
            }
            else
            {
                _log?.Warn($"发现坏文件但当前插件对 {rel} 只读，未隔离（交 owner 处理）：{reason}", _pluginId);
            }
        }
        catch (Exception ex)
        {
            _log?.Error($"坏文件隔离失败: {rel}: {ex.Message}", _pluginId, ex);
        }
    }

    private static Task WriteCoreAsync(string full, byte[] bytes)
    {
        return Task.Run(() =>
        {
            var gate = PathLocks.GetOrAdd(full, _ => new object());
            lock (gate)
            {
                AtomicFile.WriteAtomic(full, bytes);
            }
        });
    }
}
