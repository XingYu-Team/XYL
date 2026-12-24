namespace XingYu.Sdk;

/// <summary>运行时插件入口契约（每插件一个实现，manifest.entry 指向其类型全名）。</summary>
public interface IWebPlugin
{
    string Id { get; }
    string Title { get; }
    int Version { get; }
    int Tier { get; }
    IReadOnlyList<string> Depends { get; }
    void Register(IPluginContext ctx);
}

/// <summary>插件注册面：路由/页面/导航/钩子/计划任务/命令/服务，宿主按属主记账并在注销时整体摘除。</summary>
public interface IPluginContext
{
    IAppConfig Config { get; }
    ILog Log { get; }
    IStore Store { get; }

    void Route(string method, string path, Func<ReqCtx, Task> handler);
    void Page(string path, string templateId, PageData? model = null);
    void Nav(string group, string href, string label);
    void Pre(Func<ReqCtx, Task<bool>> hook);
    void Observe(Action<ReqCtx, long> observer);
    void LogTee(Action<string> tee);
    void Schedule(string name, ScheduleSpec spec, Action<PluginScope> job);
    void Command(string name, string summary, Func<ConsoleCtx, Task> run);

    /// <summary>登记一个面板功能（37 条功能目录：/api/v1/admin/features 的来源）。</summary>
    void Feature(string id, string title, string? href = null);

    /// <summary>向宿主注册服务，供其他插件 Resolve&lt;T&gt;()（同类型全进程只允许一个提供者，注销时摘除）。</summary>
    void Provide<T>(T service) where T : class;

    /// <summary>跨插件取服务；pluginId 为空先查宿主服务再查全部已启用插件；指定时只查该插件。</summary>
    T Resolve<T>(string? pluginId = null) where T : class;
}

/// <summary>页面模板变量模型：Vars 用于 {{var}} / {{raw:var}}，Model 原样传给模板实现。</summary>
public sealed class PageData
{
    public Dictionary<string, string> Vars { get; } = new(StringComparer.Ordinal);
    public object? Model { get; set; }

    public PageData() { }
    public PageData(object? model) { Model = model; }
}

/// <summary>计划任务规格（Name 在插件内唯一）。</summary>
public sealed class ScheduleSpec
{
    public string Name { get; }
    public TimeSpan Interval { get; }
    public DateTimeOffset? FirstRunAt { get; }
    /// <summary>是否启用（默认 true）；停用后调度器仍保留登记，可由管理员再启用。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>登记后是否立即先跑一次（默认 false；首次运行时间仍由 FirstRunAt 决定）。</summary>
    public bool RunOnRegister { get; set; }
    /// <summary>任务参数（整数，语义由属主插件定义，默认 0；tasks.json 的 days/hours 等参数可映射到此）。</summary>
    public int Param { get; set; }

    public ScheduleSpec(string name, TimeSpan interval, DateTimeOffset? firstRunAt = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name required", nameof(name));
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        Name = name;
        Interval = interval;
        FirstRunAt = firstRunAt;
    }
}

/// <summary>一个插件的作用域（注销/停用时取消）。</summary>
public sealed class PluginScope
{
    private readonly Action<string>? _report;

    public string PluginId { get; }
    public CancellationToken Cancelled { get; }
    /// <summary>当前任务名（旧构造方式创建时为空串）。</summary>
    public string JobName { get; }

    public PluginScope(string pluginId, CancellationToken cancelled)
        : this(pluginId, cancelled, null, null)
    {
    }

    /// <summary>带任务名与消息上报通道的作用域；job 可调用 Report 把本次结果消息交给调度器台账。</summary>
    public PluginScope(string pluginId, CancellationToken cancelled, string? jobName, Action<string>? report)
    {
        PluginId = pluginId ?? "";
        Cancelled = cancelled;
        JobName = jobName ?? "";
        _report = report;
    }

    /// <summary>上报本次运行的结果消息（可供 tasks 管理页的 lastMessage 展示；无通道时为空操作）。</summary>
    public void Report(string message) => _report?.Invoke(message ?? "");
}

/// <summary>命令执行上下文（XingYu&gt; 控制台与插件命令共用）。</summary>
public sealed class ConsoleCtx
{
    public string Name { get; }
    public string[] Args { get; }
    public string RawLine { get; }
    public Action<string> WriteLine { get; }
    public Action<string> WriteError { get; }

    public ConsoleCtx(string name, string[] args, string rawLine, Action<string> writeLine, Action<string> writeError)
    {
        Name = name ?? "";
        Args = args ?? Array.Empty<string>();
        RawLine = rawLine ?? "";
        WriteLine = writeLine ?? (_ => { });
        WriteError = writeError ?? (_ => { });
    }
}

/// <summary>一条已注册命令（供 XingYu&gt; 帮助/分发）。</summary>
public sealed class CommandInfo
{
    public string Owner { get; set; } = "";
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public Func<ConsoleCtx, Task> Run { get; set; }
}

/// <summary>命令表契约（SDK 定义，Command.System 实现；Plugin.System 经此转发 ctx.Command）。</summary>
public interface ICommandRegistry
{
    void Register(string owner, string name, string summary, Func<ConsoleCtx, Task> run);
    void UnregisterOwner(string owner);
    /// <summary>摘除一个命令（按属主 + 命令名）；不存在返回 false。</summary>
    bool Unregister(string owner, string name);
    /// <summary>按命令名查找（命令名全进程唯一）；找不到返回 false。</summary>
    bool TryGet(string name, out CommandInfo? command);
    /// <summary>全部已注册命令（按名称排序）。</summary>
    IReadOnlyList<CommandInfo> List();
}

/// <summary>任务调度契约（SDK 定义，Task.System 实现；Plugin.System 经此转发 ctx.Schedule）。</summary>
public interface ITaskScheduler
{
    void Register(string owner, string name, ScheduleSpec spec, Action<PluginScope> job);
    void UnregisterOwner(string owner);
    /// <summary>任务台账快照（owner 为 null 时返回全部；按 Owner、Name 排序）。</summary>
    IReadOnlyList<TaskInfo> List(string? owner = null);
    /// <summary>立即执行一次指定任务（不改变下次计划时间）；param 非 null 时覆盖本次参数。任务异常由调度器转为失败结果。</summary>
    Task<TaskRunResult> RunNow(string owner, string name, int? param = null, CancellationToken ct = default);
    /// <summary>运行期调整任务配置；null 表示该项不改。越界值由实现夹取或拒绝（不得抛异常破坏调用方）。</summary>
    void Configure(string owner, string name, bool? enabled = null, int? intervalMinutes = null, int? param = null);
}

/// <summary>任务台账的一项（tasks/schedule 管理页展示用）。时间均为 UTC 时刻；未运行/未排程为 null。</summary>
public sealed class TaskInfo
{
    public string Owner { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Enabled { get; set; }
    public int IntervalMinutes { get; set; }
    public int Param { get; set; }
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public bool LastOk { get; set; }
    public string LastMessage { get; set; } = "";
    public bool Running { get; set; }
}

/// <summary>一次立即执行的结果。</summary>
public sealed class TaskRunResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string ErrorCode { get; set; } = "";
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}
