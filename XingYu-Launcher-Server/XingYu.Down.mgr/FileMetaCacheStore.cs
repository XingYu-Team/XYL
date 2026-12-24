// FileMetaCacheStore.cs —— IMetaCacheStore 的本地文件实现：cache/ 原子写 + 坏文件隔离。
// 原子写：先写 {name}.tmp 再 File.Move(overwrite) 替换；隔离：改名 *.corrupt-{unixms}（不删除）。
using System.Text;

namespace XingYu.Downloads;

/// <summary>直接管理本地 cache/ 目录的元数据缓存实现。</summary>
public sealed class FileMetaCacheStore : IMetaCacheStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly string _root;
    private readonly string _rootWithSep;

    public FileMetaCacheStore(string cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
            throw new ArgumentException("cache 目录不能为空", nameof(cacheDirectory));
        _root = Path.GetFullPath(cacheDirectory);
        Directory.CreateDirectory(_root);
        _rootWithSep = _root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar;
    }

    /// <summary>缓存根目录（绝对路径）。</summary>
    public string RootDirectory => _root;

    /// <summary>校验 name 为单层安全文件名并返回绝对路径。</summary>
    private string Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("缓存文件名不能为空", nameof(name));
        if (name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || name.Contains("..", StringComparison.Ordinal) ||
            name.Trim() != name || name.EndsWith(".", StringComparison.Ordinal) || name.StartsWith(".", StringComparison.Ordinal))
            throw new ArgumentException($"非法的缓存文件名: {name}", nameof(name));
        var full = Path.GetFullPath(Path.Combine(_root, name));
        if (!full.StartsWith(_rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"缓存路径越界: {name}", nameof(name));
        return full;
    }

    public Task<string> ReadAsync(string name, CancellationToken ct = default)
    {
        var path = Resolve(name);
        try
        {
            if (!File.Exists(path)) return Task.FromResult<string>(null);
            return ReadTextAsync(path, ct);
        }
        catch (FileNotFoundException) { return Task.FromResult<string>(null); }
        catch (DirectoryNotFoundException) { return Task.FromResult<string>(null); }
    }

    private static async Task<string> ReadTextAsync(string path, CancellationToken ct)
    {
        // File.ReadAllTextAsync 在文件被并发删除时会抛 FileNotFound，统一当成"不存在"
        try
        {
            return await File.ReadAllTextAsync(path, Utf8NoBom, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public async Task WriteAsync(string name, string content, CancellationToken ct = default)
    {
        var path = Resolve(name);
        var tmp = path + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content ?? "", Utf8NoBom, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 失败时清掉临时文件，避免残留；原目标文件保持不动
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 尽力而为 */ }
            throw;
        }
    }

    public Task<bool> DeleteAsync(string name, CancellationToken ct = default)
    {
        var path = Resolve(name);
        try
        {
            if (!File.Exists(path)) return Task.FromResult(false);
            File.Delete(path);
            return Task.FromResult(true);
        }
        catch (FileNotFoundException) { return Task.FromResult(false); }
        catch (DirectoryNotFoundException) { return Task.FromResult(false); }
    }

    public Task<string> QuarantineAsync(string name, CancellationToken ct = default)
    {
        var path = Resolve(name);
        if (!File.Exists(path)) return Task.FromResult<string>(null);

        // 隔离名：{不带扩展名}.corrupt-{unixms}{扩展名}，保留 .json 扩展名便于人工查看
        var ext = Path.GetExtension(name);
        var stem = ext.Length > 0 ? name[..^ext.Length] : name;
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var targetName = $"{stem}.corrupt-{stamp}{ext}";
        var targetPath = Resolve(targetName);
        // 极端情况下同一毫秒重复隔离：加序号直到不冲突
        var n = 1;
        while (File.Exists(targetPath))
        {
            targetName = $"{stem}.corrupt-{stamp}-{n}{ext}";
            targetPath = Resolve(targetName);
            n++;
        }
        File.Move(path, targetPath);
        return Task.FromResult(targetName);
    }

    public Task<MetaCacheFile> StatAsync(string name, CancellationToken ct = default)
    {
        var path = Resolve(name);
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return Task.FromResult<MetaCacheFile>(null);
            return Task.FromResult(new MetaCacheFile(
                name, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds()));
        }
        catch (FileNotFoundException) { return Task.FromResult<MetaCacheFile>(null); }
        catch (DirectoryNotFoundException) { return Task.FromResult<MetaCacheFile>(null); }
    }

    public Task<IReadOnlyList<MetaCacheFile>> ListAsync(string prefix, CancellationToken ct = default)
    {
        var list = new List<MetaCacheFile>();
        prefix ??= "";
        try
        {
            foreach (var file in Directory.GetFiles(_root, "*.json"))
            {
                // Win32 通配符对 3 字母扩展名的历史怪癖：复核真实扩展名
                if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                var fileName = Path.GetFileName(file);
                if (fileName.Contains(".corrupt-", StringComparison.OrdinalIgnoreCase)) continue;
                if (prefix.Length > 0 && !fileName.StartsWith(prefix, StringComparison.Ordinal)) continue;
                long size = 0, mtime = 0;
                try
                {
                    var fi = new FileInfo(file);
                    size = fi.Length;
                    mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
                }
                catch { /* 文件在枚举期间消失：按 0 计 */ }
                list.Add(new MetaCacheFile(fileName, size, mtime));
            }
        }
        catch (DirectoryNotFoundException)
        {
            // 目录被外部删除：视为空
        }
        return Task.FromResult<IReadOnlyList<MetaCacheFile>>(list);
    }
}