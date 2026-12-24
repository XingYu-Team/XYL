// 用途：形态 3 打包插件（.tar.gz / .zip）解包到 plugins/.cache，含路径穿越防护与缓存目录管理。
using System.Formats.Tar;
using System.IO.Compression;

namespace XingYu.PluginSystem;

/// <summary>插件包解包器：只写文件与目录，拒绝绝对路径/穿越/符号链接。</summary>
public static class ArchiveExtractor
{
    /// <summary>判断扩展名是否受支持的插件包。</summary>
    public static bool IsArchive(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        return name.EndsWith(".zip") || name.EndsWith(".tar.gz") || name.EndsWith(".tgz");
    }

    /// <summary>取包名（去掉 .tar.gz / .tgz / .zip 后缀），用作 .cache 目录前缀与展示名。</summary>
    public static string GetPackageName(string archivePath)
    {
        var name = Path.GetFileName(archivePath);
        var lower = name.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz")) return name[..^7];
        if (lower.EndsWith(".tgz")) return name[..^4];
        if (lower.EndsWith(".zip")) return name[..^4];
        return name;
    }

    /// <summary>解包到 destDir（目录必须不存在或为空，由调用方保证）。失败抛出异常，由调用方转成拒载 ERROR。</summary>
    public static void Extract(string archivePath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ExtractZip(archivePath, destDir);
        else ExtractTarGz(archivePath, destDir);
    }

    private static void ExtractZip(string archivePath, string destDir)
    {
        using var fs = File.OpenRead(archivePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
        foreach (var entry in zip.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.EndsWith("/"))
            {
                EnsureSafeDirectory(destDir, normalized);
                continue;
            }
            var target = ResolveSafePath(destDir, normalized);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = File.Create(target);
            input.CopyTo(output);
        }
    }

    private static void ExtractTarGz(string archivePath, string destDir)
    {
        using var fs = File.OpenRead(archivePath);
        using var gzip = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry(copyData: false)) is not null)
        {
            var normalized = entry.Name.Replace('\\', '/');
            if (entry.EntryType == TarEntryType.Directory)
            {
                EnsureSafeDirectory(destDir, normalized);
                continue;
            }
            // 只接受普通文件；符号链接/硬链接/设备等一律跳过（防越界与防挂载）。
            if (entry.EntryType != TarEntryType.RegularFile && entry.EntryType != TarEntryType.V7RegularFile) continue;
            var target = ResolveSafePath(destDir, normalized);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = File.Create(target);
            entry.DataStream?.CopyTo(output);
        }
    }

    private static void EnsureSafeDirectory(string destDir, string relative)
    {
        var target = ResolveSafePath(destDir, relative.TrimEnd('/'));
        Directory.CreateDirectory(target);
    }

    /// <summary>把包内相对路径解析到 destDir 下；绝对路径、盘符、.. 越界一律抛 InvalidDataException。</summary>
    private static string ResolveSafePath(string destDir, string relative)
    {
        var rel = relative.Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0) throw new InvalidDataException("包内存在空路径条目");
        if (rel.Contains(':')) throw new InvalidDataException($"包内存在非法路径（含冒号）：{relative}");
        var root = Path.GetFullPath(destDir);
        if (!root.EndsWith(Path.DirectorySeparatorChar)) root += Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, rel));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"包内路径越界（疑似路径穿越）：{relative}");
        return full;
    }

    /// <summary>
    /// 定位包内容根：正常包在解包根即含 manifest.json；若包是把一个目录整体压缩（唯一顶层目录内含 manifest.json），
    /// 则返回该顶层目录；无法判定时返回解包根（由后续 manifest 校验给出明确错误）。
    /// </summary>
    public static string ResolveContentRoot(string extractDir)
    {
        if (File.Exists(Path.Combine(extractDir, "manifest.json"))) return extractDir;
        var dirs = Directory.GetDirectories(extractDir);
        if (dirs.Length == 1)
        {
            var candidate = dirs[0];
            if (File.Exists(Path.Combine(candidate, "manifest.json"))) return candidate;
        }
        return extractDir;
    }
}
