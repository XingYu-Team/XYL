// 用途：每插件一个可收集 AssemblyLoadContext；SDK/Core.SDK 走默认 ALC，私有依赖只进本插件的 ALC。
using System.Reflection;
using System.Runtime.Loader;

namespace XingYu.PluginSystem;

/// <summary>插件 ALC：可收集；宿主契约程序集（XingYu.* 已由默认 ALC 加载者）一律回落默认 ALC，其余从插件目录/lib 解析。</summary>
public sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly string _pluginId;
    private readonly string _pluginDirectory;
    private readonly Dictionary<string, Assembly> _privateAssemblies = new(StringComparer.OrdinalIgnoreCase);

    public PluginLoadContext(string pluginId, string pluginDirectory)
        : base("plugin:" + pluginId + ":" + Guid.NewGuid().ToString("N"), isCollectible: true)
    {
        _pluginId = pluginId;
        _pluginDirectory = Path.GetFullPath(pluginDirectory);
    }

    public string PluginId => _pluginId;

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var simpleName = assemblyName.Name ?? "";
        if (simpleName.Length == 0) return null;

        // 宿主契约/框架件：返回 null → 运行时回落到默认 ALC（全进程一份，保证跨 ALC 类型身份一致）。
        // 注意：不主动调用 Default.LoadFromAssemblyName 并返回其结果，否则默认 ALC 可能形成对可收集 ALC 的引用，
        // 导致卸载后 ALC 无法回收（实测：探针 GetTypes 解析 SDK 后 ALC 一直存活）。
        if (IsHostContractAssembly(simpleName))
        {
            return null;
        }

        // 本插件自带第三方类库：Main.dll 所在目录 + lib/ 目录，带缓存保证 ALC 内类型身份一致。
        lock (_privateAssemblies)
        {
            if (_privateAssemblies.TryGetValue(simpleName, out var cached)) return cached;
            foreach (var dir in new[] { _pluginDirectory, Path.Combine(_pluginDirectory, "lib") })
            {
                var candidate = Path.Combine(dir, simpleName + ".dll");
                if (!File.Exists(candidate)) continue;
                var asm = LoadFromAssemblyPath(candidate);
                _privateAssemblies[simpleName] = asm;
                return asm;
            }
        }
        // 框架/BCL 交由默认 ALC 解析。
        return null;
    }

    /// <summary>是否属于宿主契约/系统程序集（这些必须来自默认 ALC，不得使用插件目录里的副本）。</summary>
    public static bool IsHostContractAssembly(string simpleName)
    {
        if (simpleName.Equals("XingYu.SDK", StringComparison.OrdinalIgnoreCase)) return true;
        if (simpleName.Equals("XingYu.Core.SDK", StringComparison.OrdinalIgnoreCase)) return true;
        if (!simpleName.StartsWith("XingYu.", StringComparison.OrdinalIgnoreCase)) return false;
        return Default.Assemblies.Any(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 装载前检查：插件目录内不得携带与宿主版本冲突的 XingYu.SDK / XingYu.Core.SDK 副本（冲突 = 拒载）。
    /// 同版本副本允许存在但不会被使用（Load 永不从插件目录解析契约件）。
    /// </summary>
    public static List<string> ValidateNoContractConflict(string contentDirectory)
    {
        var errors = new List<string>();
        foreach (var contractName in new[] { "XingYu.SDK", "XingYu.Core.SDK" })
        {
            var hostVersion = FindHostContractVersion(contractName);
            foreach (var dir in new[] { contentDirectory, Path.Combine(contentDirectory, "lib") })
            {
                if (!Directory.Exists(dir)) continue;
                var candidate = Path.Combine(dir, contractName + ".dll");
                if (!File.Exists(candidate)) continue;
                string pluginVersion;
                try
                {
                    pluginVersion = AssemblyName.GetAssemblyName(candidate).Version?.ToString() ?? "0.0.0.0";
                }
                catch (Exception ex)
                {
                    errors.Add($"插件自带 {contractName}.dll 无法读取版本：{ex.Message}");
                    continue;
                }
                if (hostVersion is null)
                {
                    errors.Add($"插件自带 {contractName}.dll（版本 {pluginVersion}），但宿主默认 ALC 未加载该契约程序集");
                }
                else if (!string.Equals(hostVersion, pluginVersion, StringComparison.Ordinal))
                {
                    errors.Add($"插件自带 {contractName}.dll 版本冲突：插件 {pluginVersion} ≠ 宿主 {hostVersion}");
                }
            }
        }
        return errors;
    }

    private static string? FindHostContractVersion(string simpleName)
    {
        try
        {
            var asm = Default.LoadFromAssemblyName(new AssemblyName(simpleName));
            return asm.GetName().Version?.ToString();
        }
        catch
        {
            return null;
        }
    }
}