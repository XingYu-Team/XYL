// 用途：功能目录条目（/api/v1/admin/features 的数据形状；由插件 ctx.Feature(...) 登记汇总）。
namespace XingYu.PluginSystem;

/// <summary>功能目录条目（37 条；tier/depends/version 为 v1 additive 只读字段）。</summary>
public sealed class FeatureCatalogItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Href { get; set; } = "";
    /// <summary>登记该功能的插件 id。</summary>
    public string Owner { get; set; } = "";
    public int Tier { get; set; }
    public List<string> Depends { get; set; } = new();
    public string Version { get; set; } = "";
}
