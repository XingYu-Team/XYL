// 用途：插件宿主对外数据契约：管理面（/admin/plugins、/api/v1/admin/plugins）所需清单、停用影响与操作结果。
namespace XingYu.PluginSystem;

/// <summary>插件状态取值（管理面展示用）。</summary>
public static class PluginStatuses
{
    public const string Loaded = "loaded";
    public const string Disabled = "disabled";
    public const string Failed = "failed";
    public const string Rejected = "rejected";
    public const string Missing = "missing";
}

/// <summary>单个插件的管理面展示数据（/api/v1/admin/plugins 条目；字段只增不改）。</summary>
public sealed class PluginManagementInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public int Tier { get; set; }
    public bool Enabled { get; set; }

    /// <summary>loaded / disabled / failed / rejected / missing。</summary>
    public string Status { get; set; } = "";

    public string PackageName { get; set; } = "";
    public string PackageKind { get; set; } = "";
    public string RootDirectory { get; set; } = "";
    public string EntryType { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public List<string> Depends { get; set; } = new();
    public string LoadedAt { get; set; } = "";
    public string LastError { get; set; } = "";

    /// <summary>已注册路由/页面数量（供排查；不影响契约）。</summary>
    public int RouteCount { get; set; }
    public int PageCount { get; set; }

    /// <summary>最近日志（时间正序，最多 N 条）。</summary>
    public List<string> RecentLogs { get; set; } = new();

    /// <summary>v1 仅 T3 可停用/重载。</summary>
    public bool CanToggle { get; set; }
}

/// <summary>一条受影响的端点（停用前置检查展示用）。</summary>
public sealed class AffectedEndpoint
{
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsAlevel { get; set; }
    public string Owner { get; set; } = "";
}

/// <summary>停用前置检查结果：A 级路径属主必须二次确认。</summary>
public sealed class DisablePrecheck
{
    public string PluginId { get; set; } = "";
    public bool RequiresConfirmation { get; set; }
    public List<AffectedEndpoint> AffectedEndpoints { get; set; } = new();
    /// <summary>受影响 A 级端点（契约冻结路径）。</summary>
    public List<AffectedEndpoint> AffectedALevelEndpoints { get; set; } = new();
    public string Message { get; set; } = "";
}

/// <summary>宿主操作结果（启用/停用/重载；同时适配控制台 IPluginControl）。</summary>
public sealed class PluginOperationResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string PluginId { get; set; } = "";
    /// <summary>如需二次确认：受影响端点清单。</summary>
    public DisablePrecheck? Precheck { get; set; }

    public static PluginOperationResult Success(string id, string message = "") => new() { Ok = true, PluginId = id, Message = message };
    public static PluginOperationResult Failure(string id, string message) => new() { Ok = false, PluginId = id, Message = message };
}

/// <summary>宿主启动/装载报告（启动失败时列出原因；T3 失败不中断）。</summary>
public sealed class PluginHostReport
{
    public bool Fatal { get; set; }
    public List<string> FatalErrors { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public List<string> Loaded { get; set; } = new();
    public List<string> Skipped { get; set; } = new();
}
