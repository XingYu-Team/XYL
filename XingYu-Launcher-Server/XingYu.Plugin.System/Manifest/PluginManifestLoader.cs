// 用途：读取独立 manifest.json / 程序集内嵌 manifest，并计算 sha256 指纹。
using System.Reflection;
using System.Security.Cryptography;

namespace XingYu.PluginSystem;

/// <summary>manifest 读取与指纹校验工具。</summary>
public static class PluginManifestLoader
{
    /// <summary>计算文件 sha256（小写 hex）。</summary>
    public static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>读取独立 manifest.json。文件不存在/过大/解析失败时 errors 给出原因。</summary>
    public static PluginManifest? ReadFile(string manifestPath, out List<string> errors)
    {
        errors = new List<string>();
        if (!File.Exists(manifestPath))
        {
            errors.Add($"缺少 manifest.json：{manifestPath}");
            return null;
        }
        try
        {
            var info = new FileInfo(manifestPath);
            if (info.Length > 1024 * 1024)
            {
                errors.Add("manifest.json 过大（>1MB）");
                return null;
            }
            var json = File.ReadAllText(manifestPath);
            return PluginManifest.Parse(json, out errors);
        }
        catch (IOException ex)
        {
            errors.Add("读取 manifest.json 失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 读取程序集内嵌 manifest（形态 1）。兼容任意名为 *ManifestAttribute、构造参数为 JSON 字符串的 Attribute；
    /// 优先使用 Plugin.System 自己定义的 <see cref="PluginManifestAttribute"/>。
    /// </summary>
    public static PluginManifest? ReadEmbedded(Assembly assembly, out List<string> errors)
    {
        errors = new List<string>();
        string? json = null;
        foreach (var data in assembly.GetCustomAttributesData())
        {
            var typeName = data.AttributeType.Name;
            if (!typeName.EndsWith("ManifestAttribute", StringComparison.Ordinal)) continue;
            if (data.ConstructorArguments.Count >= 1 && data.ConstructorArguments[0].Value is string s)
            {
                json = s;
                break;
            }
        }
        if (json is null)
        {
            errors.Add("程序集内未找到内嵌 manifest Attribute（需 [assembly: PluginManifest(\"…json…\")]）");
            return null;
        }
        return PluginManifest.Parse(json, out errors);
    }
}

/// <summary>形态 1 单文件插件的内嵌 manifest：[assembly: XingYu.PluginSystem.PluginManifest("{…}")]。</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class PluginManifestAttribute : Attribute
{
    public PluginManifestAttribute(string json)
    {
        Json = json ?? "";
    }

    /// <summary>manifest JSON 文本。</summary>
    public string Json { get; }
}
