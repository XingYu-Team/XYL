// TaskSchedulerOptions.cs —— 调度内核的可配参数（轮询周期 30s、注销宽限 3s、历史上限）。
namespace XingYu.Tasks;

/// <summary>TaskScheduler 的配置。默认值对齐旧 FeatureTasks/FeatureSchedule（30 秒轮询、宽限 3 秒）。</summary>
public sealed class TaskSchedulerOptions
{
    /// <summary>调度器轮询周期（默认 30s）；首个 tick 在启动后一个周期到达。</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>注销（UnregisterOwner）时等待在跑任务收尾的宽限（默认 3s，可逐次调用覆盖）。</summary>
    public TimeSpan GraceTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>落库/回包消息长度上限（默认 200，超出截断加 …）。</summary>
    public int MaxMessageLength { get; set; } = 200;

    /// <summary>运行记录环形缓冲上限（默认 200）。</summary>
    public int MaxHistory { get; set; } = 200;

    /// <summary>是否挂 AppDomain.ProcessExit 兜底（仅取消、不阻塞）；宿主优雅关停仍应显式调用 StopAsync。</summary>
    public bool HookProcessExit { get; set; } = true;

    /// <summary>时钟（测试注入；null = DateTimeOffset.UtcNow）。</summary>
    public Func<DateTimeOffset> UtcNow { get; set; }
}
