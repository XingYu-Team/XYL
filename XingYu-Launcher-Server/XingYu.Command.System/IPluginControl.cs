// IPluginControl —— 宿主机插件操作入口（控制台 reload/enable/disable 命令调用；由 Plugin.System 或 Server.App 实现并注入）
namespace XingYu.Commands;

/// <summary>一次插件操作的结果（供控制台/面板展示）。</summary>
public sealed class PluginControlResult
{
    /// <summary>是否成功。</summary>
    public bool Ok { get; }

    /// <summary>面向用户的结果说明（成功摘要或错误原因）。</summary>
    public string Message { get; }

    /// <summary>创建结果。</summary>
    public PluginControlResult(bool ok, string message)
    {
        Ok = ok;
        Message = message ?? "";
    }

    /// <summary>成功结果。</summary>
    public static PluginControlResult Success(string message = "") => new(true, message);

    /// <summary>失败结果。</summary>
    public static PluginControlResult Failure(string message) => new(false, message);
}

/// <summary>插件操作入口：控制台命令 reload / enable / disable 经此调用宿主（v1 仅 T3 可操作，T1/T2 由实现方返回 NOT_SUPPORTED 语义的错误）。</summary>
public interface IPluginControl
{
    /// <summary>热重载指定插件（影子路由表原子切换；失败保留旧版）。</summary>
    Task<PluginControlResult> ReloadAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>启用指定插件。</summary>
    Task<PluginControlResult> EnableAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>停用指定插件（注销其路由/命令/任务；A 级路径属主需二次确认，控制台不提供确认，一律拒绝或要求面板操作）。</summary>
    Task<PluginControlResult> DisableAsync(string pluginId, CancellationToken cancellationToken = default);
}
