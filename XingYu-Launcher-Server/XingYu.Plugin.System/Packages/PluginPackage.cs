// 用途：插件包发现（三种装载形态）与包指纹/清单校验结果的模型。
using System.Reflection;
using System.Runtime.Loader;

namespace XingYu.PluginSystem;

/// <summary>三种装载形态。</summary>
public enum PluginPackageKind
{
    /// <summary>形态 1：单文件 *.dll（manifest 内嵌）。</summary>
    SingleFile,
    /// <summary>形态 2：目录（Main.dll + lib/ + manifest.json）。</summary>
    Directory,
    /// <summary>形态 3：打包 .tar.gz / .zip（解包到 plugins/.cache 后按形态 2 装载）。</summary>
    Archive,
}

/// <summary>一个被发现的插件包（可能校验失败，Errors 非空）。</summary>
public sealed class PluginPackage
{
    /// <summary>展示名：目录名 / 包名（去掉扩展名）/ dll 文件名（去掉 .dll）。</summary>
    public string PackageName { get; set; } = "";

    public PluginPackageKind Kind { get; set; }

    /// <summary>原始路径（目录、dll 或压缩包）。</summary>
    public string SourcePath { get; set; } = "";

    /// <summary>包含 Main.dll 与 manifest.json 的内容目录；单文件形态为 dll 所在目录。</summary>
    public string ContentDirectory { get; set; } = "";

    /// <summary>入口程序集路径：形态 2/3 为 Main.dll，形态 1 为原 dll。</summary>
    public string EntryAssemblyPath { get; set; } = "";

    /// <summary>独立 manifest.json 路径；形态 1 为空。</summary>
    public string ManifestPath { get; set; } = "";

    /// <summary>解析后的 manifest；失败为 null。</summary>
    public PluginManifest? Manifest { get; set; }

    /// <summary>校验通过的指纹（形态 2/3 为 Main.dll 的 sha256；形态 1 为 dll 自身实际 sha256）。</summary>
    public string Sha256 { get; set; } = "";

    /// <summary>形态 3 的整包文件 sha256（用于缓存目录命名）；其它形态为空。</summary>
    public string PackageSha256 { get; set; } = "";

    /// <summary>形态 3 的解包缓存目录（卸载时清理）；其它形态为空。</summary>
    public string CacheDirectory { get; set; } = "";

    /// <summary>非致命警告（如形态 3 以包指纹替代程序集指纹校验、形态 1 内嵌 sha 无法自校验）。</summary>
    public List<string> Warnings { get; set; } = new();

    /// <summary>致命错误（非空 = 拒载）。</summary>
    public List<string> Errors { get; set; } = new();

    public bool IsValid => Errors.Count == 0 && Manifest is not null;

    public string Id => Manifest?.Id ?? "";

    public int Tier => Manifest?.Tier ?? 0;

    /// <summary>T1/T2 或保留目录名 platform/panelcore 视为宿主必需包（缺失/损坏 = 启动失败）。</summary>
    public bool IsRequired
    {
        get
        {
            if (Manifest is not null && (Manifest.Tier == 1 || Manifest.Tier == 2)) return true;
            return PackageName.Equals("platform", StringComparison.OrdinalIgnoreCase)
                || PackageName.Equals("panelcore", StringComparison.OrdinalIgnoreCase);
        }
    }

    public override string ToString() => $"{PackageName} ({Kind})";
}

/// <summary>插件包发现器：扫描 plugins/ 顶层，识别三种形态，校验 manifest 与 sha256。</summary>
public static class PluginPackageDiscovery
{
    /// <summary>版本库随包交付的宿主必需插件 id。</summary>
    public static readonly string[] RequiredPluginIds = { "platform", "panelcore" };

    /// <summary>扫描 plugins 根目录。不抛异常：包级错误记录在对应 PluginPackage.Errors。</summary>
    /// <param name="pluginsRoot">plugins 目录（可以是尚不存在的路径）。</param>
    /// <param name="cleanOrphanCache">是否清理 plugins/.cache 下无主缓存与残留临时目录。</param>
    public static List<PluginPackage> Discover(string pluginsRoot, bool cleanOrphanCache = true)
    {
        var packages = new List<PluginPackage>();
        if (!Directory.Exists(pluginsRoot)) return packages;

        var cacheRoot = Path.Combine(pluginsRoot, ".cache");
        var expectedCaches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var entries = Directory.GetFileSystemEntries(pluginsRoot)
            .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
            .ToList();

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (name.StartsWith(".", StringComparison.Ordinal)) continue; // 点前缀目录/文件忽略（含 .cache）
            if (Directory.Exists(entry))
            {
                packages.Add(LoadDirectory(entry));
            }
            else if (File.Exists(entry))
            {
                if (ArchiveExtractor.IsArchive(entry)) packages.Add(LoadArchive(entry, cacheRoot, expectedCaches));
                else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) packages.Add(LoadSingleFile(entry));
            }
        }

        if (cleanOrphanCache) CleanOrphanCache(cacheRoot, expectedCaches);
        return packages;
    }

    private static PluginPackage LoadDirectory(string dir)
    {
        var pkg = new PluginPackage
        {
            PackageName = Path.GetFileName(dir),
            Kind = PluginPackageKind.Directory,
            SourcePath = dir,
            ContentDirectory = dir,
            EntryAssemblyPath = Path.Combine(dir, "Main.dll"),
            ManifestPath = Path.Combine(dir, "manifest.json"),
        };
        ValidateDirectoryLike(pkg);
        return pkg;
    }

    private static PluginPackage LoadArchive(string archivePath, string cacheRoot, HashSet<string> expectedCaches)
    {
        var packageName = ArchiveExtractor.GetPackageName(archivePath);
        var pkg = new PluginPackage
        {
            PackageName = packageName,
            Kind = PluginPackageKind.Archive,
            SourcePath = archivePath,
        };
        try
        {
            var pkgSha = PluginManifestLoader.ComputeSha256(archivePath);
            pkg.PackageSha256 = pkgSha;
            ValidateSidecar(archivePath, pkgSha, "整包", pkg.Errors);
            var cacheDir = Path.Combine(cacheRoot, packageName + "-" + pkgSha[..12]);
            pkg.CacheDirectory = cacheDir;
            expectedCaches.Add(cacheDir);

            var marker = Path.Combine(cacheDir, ".xyl-extracted");
            var needExtract = !File.Exists(marker) || !File.Exists(Path.Combine(cacheDir, "manifest.json"));
            if (needExtract)
            {
                var tempDir = Path.Combine(cacheRoot, ".tmp-" + packageName + "-" + Guid.NewGuid().ToString("N")[..8]);
                try
                {
                    if (Directory.Exists(cacheDir)) TryDeleteDirectory(cacheDir);
                    ArchiveExtractor.Extract(archivePath, tempDir);
                    File.WriteAllText(Path.Combine(tempDir, ".xyl-extracted"), pkgSha);
                    if (Directory.Exists(cacheDir)) TryDeleteDirectory(cacheDir);
                    Directory.Move(tempDir, cacheDir);
                }
                catch
                {
                    TryDeleteDirectory(tempDir);
                    throw;
                }
            }

            // 包内可能把内容放在唯一顶层目录下
            var contentRoot = ArchiveExtractor.ResolveContentRoot(cacheDir);
            pkg.ContentDirectory = contentRoot;
            pkg.EntryAssemblyPath = Path.Combine(contentRoot, "Main.dll");
            pkg.ManifestPath = Path.Combine(contentRoot, "manifest.json");
            ValidateDirectoryLike(pkg);
        }
        catch (Exception ex)
        {
            pkg.Errors.Add($"解包失败：{ex.Message}");
        }
        return pkg;
    }

    private static PluginPackage LoadSingleFile(string dllPath)
    {
        var pkg = new PluginPackage
        {
            PackageName = Path.GetFileNameWithoutExtension(dllPath),
            Kind = PluginPackageKind.SingleFile,
            SourcePath = dllPath,
            ContentDirectory = Path.GetDirectoryName(dllPath) ?? "",
            EntryAssemblyPath = dllPath,
            ManifestPath = "",
        };
        try
        {
            pkg.Sha256 = PluginManifestLoader.ComputeSha256(dllPath);
            ValidateSidecar(dllPath, pkg.Sha256, "dll", pkg.Errors);
            var manifest = ReadEmbeddedManifest(dllPath, out var errors);
            pkg.Errors.AddRange(errors);
            pkg.Manifest = manifest;
            if (manifest is not null)
            {
                if (manifest.Sha256.Length > 0)
                {
                    pkg.Warnings.Add("形态 1 的 manifest 内嵌于程序集自身，sha256 字段忽略（按附录 A#5，改由旁路 <dll>.sha256 校验）");
                }
                // 内部清单的 id/tier 已由 Validate 校验；形态 1 的完整性由旁路文件保证。
            }
        }
        catch (Exception ex)
        {
            pkg.Errors.Add("读取单文件插件失败：" + ex.Message);
        }
        return pkg;
    }

    private static PluginManifest? ReadEmbeddedManifest(string dllPath, out List<string> errors)
    {
        // 用临时可收集 ALC 读取元数据，避免把 T3 插件装进默认 ALC 造成无法卸载。
        var alc = new AssemblyLoadContext("xyl-manifest-probe-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(Path.GetFullPath(dllPath));
            return PluginManifestLoader.ReadEmbedded(asm, out errors);
        }
        finally
        {
            alc.Unload();
        }
    }

    /// <summary>校验形态 2/3 内容：manifest.json + Main.dll，且 manifest.sha256 必须等于 Main.dll 的 SHA-256。</summary>
    private static void ValidateDirectoryLike(PluginPackage pkg)
    {
        if (!Directory.Exists(pkg.ContentDirectory))
        {
            pkg.Errors.Add($"插件目录不存在：{pkg.ContentDirectory}");
            return;
        }
        var manifest = PluginManifestLoader.ReadFile(pkg.ManifestPath, out var manifestErrors);
        pkg.Errors.AddRange(manifestErrors);
        pkg.Manifest = manifest;
        if (!File.Exists(pkg.EntryAssemblyPath))
        {
            pkg.Errors.Add("缺少 Main.dll");
            return;
        }
        try
        {
            pkg.Sha256 = PluginManifestLoader.ComputeSha256(pkg.EntryAssemblyPath);
        }
        catch (Exception ex)
        {
            pkg.Errors.Add("计算 Main.dll sha256 失败：" + ex.Message);
            return;
        }
        if (manifest is null) return;
        if (manifest.Sha256.Length == 0)
        {
            pkg.Errors.Add("manifest.sha256 缺失（防篡改校验必需）");
            return;
        }
        if (string.Equals(manifest.Sha256, pkg.Sha256, StringComparison.OrdinalIgnoreCase)) return;
        pkg.Errors.Add($"manifest.sha256 不匹配：manifest={manifest.Sha256} 实际 Main.dll={pkg.Sha256}");
    }

    /// <summary>
    /// 校验旁路 sha256 文件（<文件全名>.sha256）：内容为 64 位 hex（可带 sha256sum 的空白+文件名后缀）。
    /// 缺失/不匹配/不可读 = 拒载 ERROR（附录 A#5：形态 1 与形态 3 均需旁路文件）。
    /// </summary>
    private static void ValidateSidecar(string targetPath, string actualSha256, string what, List<string> errors)
    {
        var sidecar = targetPath + ".sha256";
        if (!File.Exists(sidecar))
        {
            errors.Add($"缺少旁路指纹文件（{what}）：{Path.GetFileName(sidecar)}");
            return;
        }
        string expected;
        try
        {
            var raw = File.ReadAllText(sidecar).Trim();
            if (raw.Length == 0)
            {
                errors.Add($"旁路指纹文件为空：{Path.GetFileName(sidecar)}");
                return;
            }
            var token = raw.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
            expected = PluginManifest.NormalizeSha(token);
        }
        catch (Exception ex)
        {
            errors.Add($"读取旁路指纹文件失败（{Path.GetFileName(sidecar)}）：{ex.Message}");
            return;
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(expected, "^[0-9a-f]{64}$"))
        {
            errors.Add($"旁路指纹文件格式非法（需 64 位 hex）：{Path.GetFileName(sidecar)}");
            return;
        }
        if (!string.Equals(expected, actualSha256, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"旁路指纹不匹配（{what}）：期望 {expected} 实际 {actualSha256}");
        }
    }

    private static void CleanOrphanCache(string cacheRoot, HashSet<string> expected)
    {
        if (!Directory.Exists(cacheRoot)) return;
        foreach (var dir in Directory.GetDirectories(cacheRoot))
        {
            var name = Path.GetFileName(dir);
            if (expected.Contains(Path.GetFullPath(dir))) continue;
            // .tmp-* 为上次中断的残留，一并清理；其它为无主旧缓存。
            TryDeleteDirectory(dir);
        }
    }

    /// <summary>尽力删除目录（文件被占用等失败静默忽略，启动时由无主缓存清理兜底）。</summary>
    public static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 忽略：下次启动清理无主缓存。
        }
    }
}