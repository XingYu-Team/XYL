namespace XingYu.Sdk;

/// <summary>一条导航申报（group/href/label + 属主）。</summary>
public sealed record NavItem(string Group, string Href, string Label, string Owner);

/// <summary>导航目录（宿主服务，PanelCore 渲染导航用）。</summary>
public interface INavCatalog
{
    IReadOnlyList<NavItem> GetAll();
}

/// <summary>插件目录条目（宿主服务）。</summary>
public sealed record PluginInfo(string Id, string Name, string Version, int Tier, bool Enabled, string RootDirectory, string EntryType);

/// <summary>插件目录（宿主服务，PanelCore 资产定位/停用影响分析用）。</summary>
public interface IPluginCatalog
{
    IReadOnlyList<PluginInfo> GetAll();
    PluginInfo? Find(string id);
}

/// <summary>形态 1（单文件 dll）内嵌 manifest：程序集级特性，参数为 manifest JSON 原文。</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class XingYuManifestAttribute : Attribute
{
    public string Json { get; }
    public XingYuManifestAttribute(string json) { Json = json ?? ""; }
}
