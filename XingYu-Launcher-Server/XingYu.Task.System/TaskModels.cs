// TaskModels.cs —— 任务调度内核的台账快照/运行记录/结果类型与日志级别。
// 说明：调度入口按 SDK 契约 ITaskScheduler（Register/UnregisterOwner）；本文件的台账类型供宿主/运维页只读查询。
namespace XingYu.Tasks;

/// <summary>调度内核日志级别（由宿主接到 ILog 或控制台日志）。</summary>
public enum TaskLogLevel
{
    Info = 0,
    Warn = 1,
    Error = 2,
}

/// <summary>一个已登记任务（WorkItem）的只读台账快照。</summary>
public sealed class WorkItemSnapshot
{
    public string Owner { get; init; } = "";
    public string Name { get; init; } = "";

    /// <summary>周期间隔（秒）。</summary>
    public double IntervalSeconds { get; init; }

    /// <summary>当前是否有一次执行正在进行。</summary>
    public bool Running { get; init; }

    /// <summary>上次运行时间（unix 秒）；0 = 从未运行。</summary>
    public long LastRunAt { get; init; }

    public bool LastOk { get; init; }
    public string LastMessage { get; init; } = "";

    /// <summary>下次预计运行时间（unix 秒）；0 = 已注销/未排程。</summary>
    public long NextRunAt { get; init; }

    public int SuccessCount { get; init; }
    public int FailCount { get; init; }
}

/// <summary>一条运行记录（内存环形缓冲，最多 MaxHistory 条，重启清空）。</summary>
public sealed class WorkRunRecord
{
    /// <summary>运行完成时间（unix 秒）。</summary>
    public long At { get; init; }
    public string Owner { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public long Ms { get; init; }

    /// <summary>true = 手动立即运行；false = 调度器触发。</summary>
    public bool Manual { get; init; }
}

/// <summary>一次"立即运行"的结果；Found=false 表示该 owner/name 未登记。</summary>
public sealed class WorkRunResult
{
    public bool Found { get; init; }
    public bool Ok { get; init; }
    public string Message { get; init; } = "";

    /// <summary>运行完成时间（unix 秒）。</summary>
    public long RanAt { get; init; }
    public long Ms { get; init; }
}
