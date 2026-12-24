// AtomicFile.cs —— 原子写与坏文件隔离的底层文件原语。
// 写路径一律「先写同目录 .tmp → 刷盘 → rename 覆盖」，坏文件改名为 <原文件>.corrupt-<ts> 留证。
using System.Text;

namespace XingYu.Core.Sdk;

/// <summary>原子写 / 坏文件隔离 / 安全读的文件原语（不依赖任何接口，Core 与宿主均可直接用）。</summary>
public static class AtomicFile
{
    public static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>坏文件隔离文件名的扩展：<c>xxx.json.corrupt-20261224-181500</c>（06 §4 扫描 * .corrupt-*）。</summary>
    public const string CorruptMarker = ".corrupt-";

    /// <summary>原子写文本（UTF-8 无 BOM）：临时文件 + 刷盘 + 覆盖改名；失败清理临时文件并抛出。</summary>
    public static void WriteAllText(string path, string text) =>
        WriteAtomic(path, Utf8NoBom.GetBytes(text ?? string.Empty));

    /// <summary>原子写字节：临时文件 + 刷盘 + 覆盖改名；失败清理临时文件并抛出。</summary>
    public static void WriteAllBytes(string path, byte[] bytes) => WriteAtomic(path, bytes);

    /// <summary>原子写实现（调用方负责同一路径的并发互斥）。</summary>
    public static void WriteAtomic(string path, byte[] bytes)
    {
        if (string.IsNullOrEmpty(path)) throw new ArgumentException("路径为空", nameof(path));
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = full + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes ?? Array.Empty<byte>(), 0, bytes?.Length ?? 0);
                fs.Flush(flushToDisk: true);
            }
            // Windows 上 File.Move(overwrite:true) = MoveFileEx(REPLACE_EXISTING)，同卷原子替换。
            MoveWithRetry(tmp, full);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不掩盖原始异常 */ }
            throw;
        }
    }

    private static void MoveWithRetry(string source, string target)
    {
        // 杀软/索引器短暂占用时重试几次；仍失败则抛出由上层记 ERROR。
        Exception last = null;
        for (var i = 0; i < 4; i++)
        {
            try
            {
                File.Move(source, target, overwrite: true);
                return;
            }
            catch (IOException ex)
            {
                last = ex;
                Thread.Sleep(20 * (i + 1));
            }
            catch (UnauthorizedAccessException ex)
            {
                last = ex;
                Thread.Sleep(20 * (i + 1));
            }
        }
        throw last ?? new IOException("原子写改名失败: " + target);
    }

    /// <summary>安全读文本：文件不存在或读取失败返回 false，不抛异常（供坏文件隔离分支判断）。</summary>
    public static bool TryReadAllText(string path, out string text, out string error)
    {
        text = null;
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                error = "文件不存在";
                return false;
            }
            text = File.ReadAllText(path, Utf8NoBom);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>读取文件字节；不存在或失败返回 null。</summary>
    public static byte[] TryReadAllBytes(string path, out string error)
    {
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                error = "文件不存在";
                return null;
            }
            return File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 坏文件隔离：把 <paramref name="path"/> 改名为 <c>&lt;path&gt;.corrupt-&lt;yyyyMMdd-HHmmss&gt;</c>，
    /// 重名时追加 -2/-3…；返回隔离后的路径；文件不存在返回 null；改名失败抛出。
    /// </summary>
    public static string IsolateCorrupt(string path, DateTime? now = null)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        var stamp = (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss");
        var baseName = path + CorruptMarker + stamp;
        var target = baseName;
        for (var i = 2; File.Exists(target); i++) target = baseName + "-" + i;
        File.Move(path, target);
        return target;
    }

    /// <summary>判断文件名是否为隔离产物（供清理/盘点排除 *.corrupt-*）。</summary>
    public static bool IsCorruptArtifact(string pathOrName)
    {
        if (string.IsNullOrEmpty(pathOrName)) return false;
        return pathOrName.Contains(CorruptMarker, StringComparison.OrdinalIgnoreCase);
    }
}
