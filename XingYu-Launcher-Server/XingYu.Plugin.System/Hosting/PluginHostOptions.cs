// 用途：插件宿主构造选项（由 App 装配：路由表、命令/任务登记接口、日志总线、配置、Store 工厂、宿主服务解析器）。
using XingYu.Core.Sdk;
using XingYu.Sdk;

namespace XingYu.PluginSystem;

/// <summary>PluginHost 构造参数。</summary>
public sealed class PluginHostOptions
{
    /// <summary>插件根目录（默认 &lt;exe 目录&gt;/plugins）。</summary>
    public string PluginsDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "plugins");

    /// <summary>记账文件（默认 &lt;exe 目录&gt;/plugins-state.json）。</summary>
    public string StateFilePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "plugins-state.json");

    /// <summary>进程日志总线（默认 LogBus.Shared）。</summary>
    public LogBus LogBus { get; set; } = LogBus.Shared;

    /// <summary>COW 路由/登记表唯一真源（必需）。</summary>
    public RouteTable Routes { get; set; } = null!;

    /// <summary>命令登记表（SDK 契约；由 App 注入 CommandRegistry）。</summary>
    public ICommandRegistry Commands { get; set; } = null!;

    /// <summary>任务调度器（SDK 契约；由 App 注入 TaskScheduler）。</summary>
    public ITaskScheduler Tasks { get; set; } = null!;

    /// <summary>server.json 只读视图（插件 Config）。</summary>
    public IAppConfig Config { get; set; } = null!;

    /// <summary>按插件 id 创建 IStore（App 用 Core.SDK FileStore + allow-list 策略构造）。</summary>
    public Func<string, IStore> CreateStore { get; set; } = null!;

    /// <summary>其它宿主服务解析（可选）：参数为请求方插件 id 与目标类型；找不到返回 null。INavCatalog/IPluginCatalog 由宿主自身提供。</summary>
    public Func<string, Type, object?> HostServiceResolver { get; set; }

    /// <summary>宿主必需插件 id（缺失/损坏 = 启动失败）。默认 platform、panelcore。</summary>
    public List<string> RequiredPluginIds { get; set; } = new() { "platform", "panelcore" };

    /// <summary>启动时是否清理 plugins/.cache 无主缓存与残留临时目录。</summary>
    public bool CleanOrphanCache { get; set; } = true;

    /// <summary>启动后校验 A 级路径属主（notices/status/userskin）已注册对应路由（缺失 = 启动失败）。</summary>
    public bool ValidateALevelRoutes { get; set; } = true;

    /// <summary>是否允许对 T1/T2 做停用/重载（附录 A#7：v1 仅 T3，默认 false → NOT_SUPPORTED）。</summary>
    public bool AllowRequiredPluginOperations { get; set; }
}
