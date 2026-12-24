// BuildInfo.cs —— 主进程构建信息常量（版本号唯一出处，内建路由与插件清单共用）
namespace XingYu.Server.App;

/// <summary>宿主版本与产品标识。版号随发布变化，health 形状不变（03 §1.3）。</summary>
internal static class BuildInfo
{
    /// <summary>发布版本；v0.2.0 为本次重写首个发布（06 §8）。</summary>
    public const string Version = "0.2.0";

    /// <summary>/api/v1/health 的 server 字段，契约冻结为 "xyl"。</summary>
    public const string ServerName = "xyl";

    /// <summary>ALI（API 地址指示）值；只加在 HTML 页面响应上（03 §1.2）。</summary>
    public const string YggdrasilApiLocation = "/api/yggdrasil/";
}
