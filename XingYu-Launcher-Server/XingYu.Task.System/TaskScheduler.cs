// TaskScheduler.cs —— 计划任务/定时器宿主内核（XingYu.Task.System）。
// 职责：插件经 IPluginContext.Schedule 登记的 WorkItem 台账、30s 轮询调度（全局串行不叠跑）、
//       注销时取消并给 3s 宽限、启动/优雅关停。不含任何业务规则与 HTTP 路由（tasks/schedule 页面归 Feat.Ops）。
// 语义对齐旧 FeatureTasks.cs / FeatureSchedule.cs：首次触发 = now + Interval（或 FirstRunAt），
// 到点先推进 NextRunAt 防重复触发，完成后 NextRunAt = 完成时刻 + Interval；消息截断 200，历史环形 200。
using System.Diagnostics;
using XingYu.Sdk;

namespace XingYu.Tasks;

/// <summary>任务调度内核：实现 SDK ITaskScheduler，并额外提供台账/历史/立即运行/优雅关停。</summary>
public sealed class TaskScheduler : ITaskScheduler, IAsyncDisposable
{
    private readonly TaskSchedulerOptions _options;
    private readonly Action<TaskLogLevel, string> _log;
    private readonly object _sync = new();

    /// <summary>台账：key = (Owner, Name)（Ordinal 比较）。</summary>
    private readonly Dictionary<(string Owner, string Name), WorkItem> _items = new();

    /// <summary>运行记录环形缓冲（旧 → 新）。</summary>
    private readonly List<WorkRunRecord> _history = new();

    /// <summary>全局执行闸：调度器与 RunNow 共用，保证同一时刻只跑一个任务（串行不叠跑）。</summary>
    private readonly SemaphoreSlim _runGate = new(1, 1);

    /// <summary>关停令牌：Stop 时取消；各登记的任务令牌与之 link。</summary>
    private readonly CancellationTokenSource _shutdownCts = new();

    private Task _loopTask;
    private EventHandler _processExitHandler;
    private bool _started;
    private volatile bool _stopping;
    private bool _stopped;

    public TaskScheduler(TaskSchedulerOptions options = null, Action<TaskLogLevel, string> log = null)
    {
        _options = options ?? new TaskSchedulerOptions();
        _log = log;
        if (_options.MaxHistory < 1) _options.MaxHistory = 1;
        if (_options.MaxMessageLength < 16) _options.MaxMessageLength = 16;
    }

    /// <summary>调度器是否处于运行状态（已启动且未在停止）。</summary>
    public bool IsRunning
    {
        get { lock (_sync) return _started && !_stopping; }
    }

    private DateTimeOffset UtcNow() => (_options.UtcNow ?? DefaultUtcNow)();

    private static DateTimeOffset DefaultUtcNow() => DateTimeOffset.UtcNow;

    private TimeSpan TickInterval =>
        _options.TickInterval > TimeSpan.Zero ? _options.TickInterval : TimeSpan.FromSeconds(30);

    private TimeSpan NormalizeGrace(TimeSpan? grace)
    {
        var g = grace ?? _options.GraceTimeout;
        return g < TimeSpan.Zero ? TimeSpan.Zero : g;
    }

    private void Log(TaskLogLevel level, string message) => _log?.Invoke(level, message ?? "");

    // ------------------------------ 生命周期 ------------------------------

    /// <summary>启动调度循环（首个 tick 在一个 TickInterval 后；重复调用幂等）。</summary>
    public void Start()
    {
        lock (_sync)
        {
            if (_started) return;
            if (_stopping) throw new InvalidOperationException("任务调度器已停止，无法启动");
            _started = true;
            _loopTask = Task.Run(() => LoopAsync(_shutdownCts.Token));
        }

        // 进程退出兜底：只做非阻塞取消（旧 FeatureTasks 在 ProcessExit 时 Dispose Timer 的同位语义）。
        // 优雅关停仍应由宿主显式调用 StopAsync 等待在跑任务收尾。
        if (_options.HookProcessExit)
        {
            _processExitHandler = (_, _) =>
            {
                try { Stop(); } catch { /* 退出阶段不再关心 */ }
            };
            try { AppDomain.CurrentDomain.ProcessExit += _processExitHandler; } catch { /* 忽略 */ }
        }

        Log(TaskLogLevel.Info, $"任务调度器已启动（{TickInterval.TotalSeconds:0.#}s 轮询）");
    }

    /// <summary>立即取消调度循环与全部任务令牌（不等待在跑任务；供 ProcessExit 或紧急停止用）。</summary>
    public void Stop()
    {
        lock (_sync) { _stopping = true; }
        try { _shutdownCts.Cancel(); } catch { /* 已释放/已取消 */ }
    }

    /// <summary>
    /// 优雅关停：停止触发新任务 → 取消全部任务令牌 → 最多等待 grace（默认 3s）让在跑任务收尾 →
    /// 注销全部登记并清理。重复调用幂等。
    /// </summary>
    public async Task StopAsync(TimeSpan? grace = null)
    {
        var graceTimeout = NormalizeGrace(grace);
        lock (_sync)
        {
            if (_stopped) return;
            _stopping = true;
        }

        // 1) 取消调度循环与全部任务令牌（不再触发新任务）
        try { _shutdownCts.Cancel(); } catch { /* 已取消 */ }

        Task loop;
        lock (_sync) loop = _loopTask;
        if (loop is not null)
        {
            var finish = await Task.WhenAny(loop, Task.Delay(graceTimeout)).ConfigureAwait(false);
            if (finish == loop)
            {
                try { await loop.ConfigureAwait(false); } catch { /* 退出异常忽略 */ }
            }
            else
            {
                Log(TaskLogLevel.Warn, $"停止调度器：调度循环超过宽限 {graceTimeout.TotalSeconds:0.#}s 未退出");
            }
        }

        // 2) 等待在跑任务收尾：能拿到全局执行闸即表示没有任务在跑
        var idle = await _runGate.WaitAsync(graceTimeout).ConfigureAwait(false);
        if (idle)
        {
            _runGate.Release();
        }
        else
        {
            Log(TaskLogLevel.Warn, $"关停宽限 {graceTimeout.TotalSeconds:0.#}s 内仍有任务在跑，已放弃等待（取消令牌已发出）");
        }

        // 3) 注销全部登记、释放令牌
        List<WorkItem> left;
        lock (_sync)
        {
            left = _items.Values.ToList();
            _items.Clear();
            foreach (var item in left) item.Removed = true;
        }
        foreach (var item in left)
        {
            try { item.Cts.Cancel(); } catch { /* 忽略 */ }
        }
        foreach (var item in left)
        {
            bool done;
            lock (_sync) done = item.RunningTask is null;
            if (done)
            {
                try { item.Cts.Dispose(); } catch { /* 忽略 */ }
            }
        }

        if (_processExitHandler is not null)
        {
            try { AppDomain.CurrentDomain.ProcessExit -= _processExitHandler; } catch { /* 忽略 */ }
            _processExitHandler = null;
        }

        lock (_sync)
        {
            _stopped = true;
            _started = false;
        }
        Log(TaskLogLevel.Info, "任务调度器已停止");
    }

    public async ValueTask DisposeAsync()
    {
        // 不主动释放 _runGate/_shutdownCts：宽限后被放弃的任务仍可能在 finally 里 Release 闸门；
        // 对象生命周期与进程一致，留由 GC 回收更安全。
        await StopAsync().ConfigureAwait(false);
    }

    // ------------------------------ 登记 / 注销（ITaskScheduler） ------------------------------

    /// <summary>
    /// 登记一个周期任务。同名同 owner 已存在时抛 InvalidOperationException（不静默替换；
    /// 热重载请先 UnregisterOwner 再逐条 Register）。首次触发：FirstRunAt ?? now + Interval。
    /// </summary>
    public void Register(string owner, string name, ScheduleSpec spec, Action<PluginScope> job)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("owner 不能为空", nameof(owner));
        if (spec is null) throw new ArgumentNullException(nameof(spec));
        if (job is null) throw new ArgumentNullException(nameof(job));

        var keyName = string.IsNullOrWhiteSpace(name) ? spec.Name : name.Trim();
        if (string.IsNullOrWhiteSpace(keyName)) throw new ArgumentException("name 不能为空", nameof(name));

        var interval = spec.Interval > TimeSpan.Zero ? spec.Interval : TimeSpan.FromSeconds(30);
        var now = UtcNow();

        CancellationTokenSource cts = null;
        WorkItem item;
        lock (_sync)
        {
            if (_stopping) throw new InvalidOperationException("任务调度器正在停止，无法登记任务");
            if (_items.ContainsKey((owner, keyName)))
                throw new InvalidOperationException($"同名任务已登记: {owner}/{keyName}");

            cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            item = new WorkItem
            {
                Owner = owner,
                Name = keyName,
                Interval = interval,
                Enabled = spec.Enabled,
                Param = spec.Param,
                // 首次触发：FirstRunAt 优先；否则 RunOnRegister=true 时下一 tick 立即跑，否则一个 Interval 后
                NextRunAtUtc = spec.FirstRunAt.HasValue
                    ? spec.FirstRunAt.Value.ToUniversalTime()
                    : (spec.RunOnRegister ? now : now + interval),
                Job = job,
                Cts = cts,
            };
            // 4 参 PluginScope：job 可经 scope.Report(message) 上报本次结果消息（写入台账 LastMessage）
            item.Scope = new PluginScope(owner, cts.Token, keyName, msg => item.ReportedMessage = msg);
            _items[(owner, keyName)] = item;
        }

        Log(TaskLogLevel.Info,
            $"任务已登记: {owner}/{keyName}（间隔 {interval.TotalSeconds:0.#}s，启用 {item.Enabled}，下次 {item.NextRunAtUtc:yyyy-MM-dd HH:mm:ss}Z）");
    }

    /// <summary>
    /// 注销某属主的全部任务（Plugin.System 在停用/重载/卸载时调用）：
    /// 立即取消令牌、移除台账与历史，并最多等待宽限（默认 3s）让在跑任务收尾，超时放弃等待。
    /// </summary>
    public void UnregisterOwner(string owner)
    {
        // 同步包装：SDK 契约为 void；内部异步全程 ConfigureAwait(false)，无同步上下文死锁风险。
        UnregisterOwnerAsync(owner, null).GetAwaiter().GetResult();
    }

    /// <summary>UnregisterOwner 的异步版本（宿主优雅关停/测试用），返回注销的任务数。</summary>
    public async Task<int> UnregisterOwnerAsync(string owner, TimeSpan? grace = null)
    {
        if (string.IsNullOrWhiteSpace(owner)) return 0;
        var graceTimeout = NormalizeGrace(grace);

        List<WorkItem> removed;
        var running = new List<Task>();
        lock (_sync)
        {
            removed = _items.Values.Where(i => string.Equals(i.Owner, owner, StringComparison.Ordinal)).ToList();
            foreach (var item in removed)
            {
                _items.Remove((item.Owner, item.Name));
                item.Removed = true;
                if (item.RunningTask is not null) running.Add(item.RunningTask);
            }
            if (removed.Count > 0)
                _history.RemoveAll(h => string.Equals(h.Owner, owner, StringComparison.Ordinal));
        }
        if (removed.Count == 0) return 0;

        // 立即发出取消（旧 scope 的后续触发全部失效；未开始的已入队任务在入闸后被跳过）
        foreach (var item in removed)
        {
            try { item.Cts.Cancel(); } catch { /* 忽略 */ }
        }

        if (running.Count > 0)
        {
            var all = Task.WhenAll(running);
            // 观察潜在异常，避免 UnobservedTaskException
            _ = all.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                System.Threading.Tasks.TaskScheduler.Default);
            var finish = await Task.WhenAny(all, Task.Delay(graceTimeout)).ConfigureAwait(false);
            if (finish != all)
            {
                Log(TaskLogLevel.Warn,
                    $"注销 {owner}: {running.Count} 个在跑任务超过宽限 {graceTimeout.TotalSeconds:0.#}s，已放弃等待（由任务自行收尾）");
            }
        }

        foreach (var item in removed)
        {
            bool done;
            lock (_sync) done = item.RunningTask is null;
            if (done)
            {
                try { item.Cts.Dispose(); } catch { /* 忽略 */ }
            }
        }

        Log(TaskLogLevel.Info, $"已注销 {owner} 的 {removed.Count} 个任务");
        return removed.Count;
    }

    // ------------------------------ 立即运行 / 台账查询（扩展能力） ------------------------------

    /// <summary>
    /// 立即执行一次（与调度器共用全局执行闸，不会与调度触发叠跑）。未登记返回 Found=false。
    /// ct 只取消"等待执行槽位"，不会中断已经开跑的任务（任务取消由注销/关停令牌驱动）。
    /// </summary>
    public async Task<WorkRunResult> RunNowAsync(string owner, string name, CancellationToken ct = default)
    {
        WorkItem item;
        lock (_sync)
        {
            if (_stopping)
                return new WorkRunResult { Found = true, Ok = false, Message = "任务调度器正在停止，无法运行" };
            if (!_items.TryGetValue((owner ?? "", name ?? ""), out item))
                return new WorkRunResult { Found = false, Ok = false, Message = $"任务不存在: {owner}/{name}" };
        }
        return await ExecuteAsync(item, manual: true, waitToken: ct).ConfigureAwait(false);
    }

    /// <summary>SDK ITaskScheduler.List：任务台账（owner 为空返回全部；按 Owner、Name 排序）。</summary>
    public IReadOnlyList<TaskInfo> List(string owner = null)
    {
        lock (_sync)
        {
            return _items.Values
                .Where(i => owner is null || string.Equals(i.Owner, owner, StringComparison.Ordinal))
                .OrderBy(i => i.Owner, StringComparer.Ordinal)
                .ThenBy(i => i.Name, StringComparer.Ordinal)
                .Select(ToTaskInfo)
                .ToList();
        }
    }

    private static TaskInfo ToTaskInfo(WorkItem i) => new()
    {
        Owner = i.Owner,
        Name = i.Name,
        Description = i.Description,
        Enabled = i.Enabled,
        IntervalMinutes = Math.Max(1, (int)Math.Round(i.Interval.TotalMinutes, MidpointRounding.AwayFromZero)),
        Param = i.Param,
        NextRunAt = i.Enabled && !i.Removed ? i.NextRunAtUtc : (DateTimeOffset?)null,
        LastRunAt = i.LastRunAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(i.LastRunAt) : (DateTimeOffset?)null,
        LastOk = i.LastOk,
        LastMessage = i.LastMessage,
        Running = i.RunningTask is not null,
    };

    /// <summary>
    /// SDK ITaskScheduler.RunNow：立即执行一次（不改变下次计划时间；禁用的任务也可手动运行）。
    /// param 仅记录（当前 job 委托无参数通道，插件业务参数由插件自身台账维护）。
    /// </summary>
    public async Task<TaskRunResult> RunNow(string owner, string name, int? param = null, CancellationToken ct = default)
    {
        var started = UtcNow();
        WorkItem item;
        lock (_sync)
        {
            if (_stopping)
                return new TaskRunResult
                {
                    Ok = false, Message = "任务调度器正在停止，无法运行", ErrorCode = "UNAVAILABLE",
                    StartedAt = started, FinishedAt = UtcNow(),
                };
            if (!_items.TryGetValue((owner ?? "", name ?? ""), out item))
                return new TaskRunResult
                {
                    Ok = false, Message = $"任务不存在: {owner}/{name}", ErrorCode = "NOT_FOUND",
                    StartedAt = started, FinishedAt = UtcNow(),
                };
        }

        try
        {
            var r = await ExecuteAsync(item, manual: true, waitToken: ct).ConfigureAwait(false);
            var ok = r.Found && r.Ok;
            return new TaskRunResult
            {
                Ok = ok,
                Message = r.Message,
                ErrorCode = !r.Found ? "NOT_FOUND" : (ok ? "" : "TASK_FAILED"),
                StartedAt = started,
                FinishedAt = UtcNow(),
            };
        }
        catch (OperationCanceledException)
        {
            // 仅取消"等待执行槽位"，任务未执行
            return new TaskRunResult
            {
                Ok = false, Message = "等待执行槽位已取消", ErrorCode = "CANCELLED",
                StartedAt = started, FinishedAt = UtcNow(),
            };
        }
    }

    /// <summary>
    /// SDK ITaskScheduler.Configure：运行期调整 enabled / intervalMinutes / param（null = 不改）。
    /// 未知任务静默忽略；intervalMinutes 夹取到 1..10080；本方法不抛异常。
    /// </summary>
    public void Configure(string owner, string name, bool? enabled = null, int? intervalMinutes = null, int? param = null)
    {
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(name)) return;
        try
        {
            lock (_sync)
            {
                if (!_items.TryGetValue((owner, name), out var item) || item.Removed) return;
                var now = UtcNow();

                if (intervalMinutes.HasValue)
                {
                    var mins = Math.Clamp(intervalMinutes.Value, 1, 10080);
                    item.Interval = TimeSpan.FromMinutes(mins);
                    if (item.Enabled) item.NextRunAtUtc = now + item.Interval;
                }

                if (enabled.HasValue)
                {
                    var was = item.Enabled;
                    item.Enabled = enabled.Value;
                    if (!was && item.Enabled) item.NextRunAtUtc = now + item.Interval;
                }

                if (param.HasValue) item.Param = param.Value;
            }
        }
        catch (Exception ex)
        {
            Log(TaskLogLevel.Warn, $"Configure 任务失败 {owner}/{name}: {ex.Message}");
        }
    }

    /// <summary>只读台账快照（扩展查询；owner 为空返回全部）。</summary>
    public IReadOnlyList<WorkItemSnapshot> ListWorkItems(string owner = null)
    {
        lock (_sync)
        {
            return _items.Values
                .Where(i => owner is null || string.Equals(i.Owner, owner, StringComparison.Ordinal))
                .OrderBy(i => i.Owner, StringComparer.Ordinal)
                .ThenBy(i => i.Name, StringComparer.Ordinal)
                .Select(Snapshot)
                .ToList();
        }
    }

    /// <summary>是否存在登记（owner/name）。</summary>
    public bool Contains(string owner, string name)
    {
        lock (_sync) return _items.ContainsKey((owner ?? "", name ?? ""));
    }

    /// <summary>最近运行记录（新 → 旧），最多 max 条；owner 为空返回全部属主。</summary>
    public IReadOnlyList<WorkRunRecord> GetHistory(int max = 50, string owner = null)
    {
        if (max <= 0) return Array.Empty<WorkRunRecord>();
        lock (_sync)
        {
            var list = new List<WorkRunRecord>();
            for (var i = _history.Count - 1; i >= 0 && list.Count < max; i--)
            {
                var h = _history[i];
                if (owner is null || string.Equals(h.Owner, owner, StringComparison.Ordinal)) list.Add(h);
            }
            return list;
        }
    }

    /// <summary>清空某属主（或全部）运行记录。</summary>
    public void ClearHistory(string owner = null)
    {
        lock (_sync)
        {
            if (owner is null) _history.Clear();
            else _history.RemoveAll(h => string.Equals(h.Owner, owner, StringComparison.Ordinal));
        }
    }

    private static WorkItemSnapshot Snapshot(WorkItem i) => new()
    {
        Owner = i.Owner,
        Name = i.Name,
        IntervalSeconds = i.Interval.TotalSeconds,
        Running = i.RunningTask is not null,
        LastRunAt = i.LastRunAt,
        LastOk = i.LastOk,
        LastMessage = i.LastMessage,
        NextRunAt = i.Removed ? 0 : i.NextRunAtUtc.ToUnixTimeSeconds(),
        SuccessCount = i.SuccessCount,
        FailCount = i.FailCount,
    };

    // ------------------------------ 调度循环 ------------------------------

    private async Task LoopAsync(CancellationToken ct)
    {
        var interval = TickInterval;
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (!ct.IsCancellationRequested)
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;

                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // 单个 tick 异常绝不让调度循环退出（旧实现整段 try/catch 兜底）
                    Log(TaskLogLevel.Error, "调度器 tick 异常: " + ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            Log(TaskLogLevel.Error, "调度循环异常退出: " + ex.Message);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = UtcNow();
        List<WorkItem> due;
        lock (_sync)
        {
            due = _items.Values
                .Where(i => i.Enabled && i.NextRunAtUtc <= now)
                .OrderBy(i => i.NextRunAtUtc)
                .ThenBy(i => i.Owner, StringComparer.Ordinal)
                .ThenBy(i => i.Name, StringComparer.Ordinal)
                .ToList();

            // 先推进下次时间：即使执行很慢，也不会在下一轮被重复触发（旧 Tick 同款）
            foreach (var item in due) item.NextRunAtUtc = now + item.Interval;
        }

        foreach (var item in due)
        {
            if (ct.IsCancellationRequested) break;
            bool removed;
            lock (_sync) removed = item.Removed;
            if (removed) continue;
            await ExecuteAsync(item, manual: false, waitToken: ct).ConfigureAwait(false);
        }
    }

    // ------------------------------ 单次执行 ------------------------------

    /// <summary>
    /// 在全局执行闸内执行一个任务并记录结果；全过程不向调用方抛业务异常（仅 manual 等待被取消时抛 OCE）。
    /// </summary>
    private async Task<WorkRunResult> ExecuteAsync(WorkItem item, bool manual, CancellationToken waitToken)
    {
        try
        {
            await _runGate.WaitAsync(waitToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (manual) throw;
            return new WorkRunResult { Found = !item.Removed, Ok = false, Message = "等待执行槽位已取消" };
        }

        try
        {
            // 入闸后复核：排队期间可能已被注销/替换
            lock (_sync)
            {
                if (item.Removed)
                    return new WorkRunResult { Found = false, Ok = false, Message = "任务已注销" };
            }

            var sw = Stopwatch.StartNew();
            var ok = false;
            var message = "";

            // Job 是同步委托：放到线程池执行，既避免占住调度循环，也让注销宽限能观察到 RunningTask
            Task jobTask;
            lock (_sync)
            {
                item.ReportedMessage = null;
                jobTask = Task.Run(() => item.Job(item.Scope));
                item.RunningTask = jobTask;
            }
            try
            {
                await jobTask.ConfigureAwait(false);
                ok = true;
                var reported = item.ReportedMessage;
                if (!string.IsNullOrEmpty(reported)) message = reported;
            }
            catch (OperationCanceledException) when (item.Cts.IsCancellationRequested)
            {
                message = "已取消";
            }
            catch (Exception ex)
            {
                ok = false;
                message = "执行异常: " + ex.Message;
            }

            sw.Stop();
            message = Clip(message, _options.MaxMessageLength);
            var finished = UtcNow();
            var ranAt = finished.ToUnixTimeSeconds();
            var ms = sw.ElapsedMilliseconds;

            lock (_sync)
            {
                item.RunningTask = null;
                if (!item.Removed)
                {
                    item.LastRunAt = ranAt;
                    item.LastOk = ok;
                    item.LastMessage = message;
                    if (ok) item.SuccessCount++; else item.FailCount++;
                    // SDK 契约：立即运行（RunNow）不改变下次计划时间；仅调度触发完成后重排
                    if (!manual) item.NextRunAtUtc = finished + item.Interval;
                }
                AddHistoryLocked(new WorkRunRecord
                {
                    At = ranAt,
                    Owner = item.Owner,
                    Name = item.Name,
                    Ok = ok,
                    Message = message,
                    Ms = ms,
                    Manual = manual,
                });
            }

            if (ok) Log(TaskLogLevel.Info, $"任务完成 {item.Owner}/{item.Name}: {message}");
            else Log(TaskLogLevel.Warn, $"任务失败 {item.Owner}/{item.Name}: {message}");

            return new WorkRunResult { Found = !item.Removed, Ok = ok, Message = message, RanAt = ranAt, Ms = ms };
        }
        finally
        {
            _runGate.Release();

            bool dispose;
            lock (_sync) dispose = item.Removed && item.RunningTask is null;
            if (dispose)
            {
                try { item.Cts.Dispose(); } catch { /* 忽略 */ }
            }
        }
    }

    private void AddHistoryLocked(WorkRunRecord record)
    {
        _history.Add(record);
        while (_history.Count > _options.MaxHistory) _history.RemoveAt(0);
    }

    private static string Clip(string s, int max)
    {
        s ??= "";
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    // ------------------------------ 台账条目 ------------------------------

    private sealed class WorkItem
    {
        public string Owner = "";
        public string Name = "";
        public string Description = "";
        public bool Enabled = true;
        public int Param;
        public TimeSpan Interval;
        public DateTimeOffset NextRunAtUtc;
        public Action<PluginScope> Job;
        public PluginScope Scope;
        public CancellationTokenSource Cts;

        /// <summary>已注销/被移除（volatile：执行收尾与调度循环无锁读取）。</summary>
        public volatile bool Removed;

        /// <summary>当前在跑的任务（调度器或 RunNow 创建）；null = 未在跑。读写均在 _sync 下。</summary>
        public Task RunningTask;

        /// <summary>job 经 scope.Report 上报的本次结果消息（volatile；每次执行前清空）。</summary>
        public volatile string ReportedMessage;

        public long LastRunAt;
        public bool LastOk;
        public string LastMessage = "";
        public int SuccessCount;
        public int FailCount;
    }
}