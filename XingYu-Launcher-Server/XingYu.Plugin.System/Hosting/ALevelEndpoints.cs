// 用途：A 级（客户端契约冻结）端点清单与停用影响分析（03 §2：notices/status/userskin 属主停用需二次确认）。
namespace XingYu.PluginSystem;

/// <summary>A 级路径清单与匹配（方法不限）。</summary>
public static class ALevelEndpoints
{
    /// <summary>需二次确认的 A 级路径（附录 A#6）。</summary>
    public static readonly string[] Paths =
    {
        "/api/v1/notice",
        "/api/v1/status",
        "/api/v1/user/skin",
        "/api/v1/user/skin/delete",
    };

    /// <summary>是否 A 级路径（精确匹配，方法不限）。</summary>
    public static bool IsALevel(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var p in Paths)
        {
            if (string.Equals(path, p, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// 启动校验所需的插件属主 id → A 级路径（按插件包归属：notices 功能在 feat.content、status 在 feat.tools、
    /// userskin 在 feat.admin；路由 Owner 永远是插件 id，不是功能 id）。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> RequiredOwners = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["feat.content"] = new[] { "/api/v1/notice" },
        ["feat.tools"] = new[] { "/api/v1/status" },
        ["feat.admin"] = new[] { "/api/v1/user/skin", "/api/v1/user/skin/delete" },
    };
}