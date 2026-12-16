// FeatureSchedule.cs —— 面板功能：维护计划（可选维护任务 + 自有调度器）
//
// 页面：GET  /admin/schedule
// 接口：GET  /api/v1/admin/schedule            任务清单 + 最近运行记录 + 服务器当前时间
//       POST /api/v1/admin/schedule/config     改启用状态 / 间隔 / 参数（字段都可选）
//       POST /api/v1/admin/schedule/run        立即执行一次
//
// 与既有 FeatureTasks（「定时任务」页 /admin/tasks）的分工：
//   FeatureTasks 管账号库备份（backups/）、版本缓存清理（cache/）、审计日志轮转（audit.jsonl）；
//   本功能管删号快照（trash/）、孤儿皮肤（SkinStore）、程序目录根下的残留 *.tmp 文件。
//   两者各有独立的调度器、独立的状态与配置文件（tasks.json / schedule.json），
//   互不改写对方的文件与状态，因此新增本功能不需要（也不允许）改 FeatureTasks.cs。
//
// 只有这 3 种**固定**任务（写死在 RunAction 的 switch 里，不可扩展、不可自定义）：
//   prune-trash  days  (1-365，默认 30)  删除 <BaseDirectory>/trash/ 下修改时间早于 N 天的 users-*.json
//   prune-skins  无参数                     SkinStore 里有、账号库里已不存在的皮肤 → SkinStore.Delete
//   sweep-tmp    hours (1-720，默认 24)  删除 <BaseDirectory> 根目录下修改时间早于 N 小时的 *.tmp（不递归）
//
// 安全与健壮性边界（重要）：
//   1) 任务类型是固定枚举，**不开放自定义 shell / 任意命令 / 任意路径**：参数只有受限整数，
//      目标路径全部由程序目录拼出且写死后缀，因此本页不存在被当成 RCE 或任意删文件的入口。
//   2) 所有接口开头统一 Program.RequireAdmin；页面 HTML 内不含任何业务数据，
//      数字与状态一律由前端带管理员 Bearer 调接口取回（页面本身在框架里不鉴权）。
//   3) 调度器是 System.Threading.Timer（线程池线程 = 后台线程），30 秒轮询一次；
//      回调整段 try/catch，绝不让未处理异常冒到线程池；Timer 由静态字段持有防 GC，
//      进程退出（ProcessExit）时 Dispose 且吞异常。
//   4) 配置落 schedule.json 用 "<path>.tmp" + File.Move 原子替换，半截文件不会让下次启动读崩；
//      读配置失败只记警告并退回默认值，不影响服务启动。
//   5) 同一时刻只允许一个任务在跑（RunGate），避免调度器与"立即运行"同时删同一批文件；
//      sweep-tmp 另外显式跳过本功能正在写的 "schedule.json.tmp"。
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureSchedule : IFeature
{
    // ------------------------------ 契约常量 ------------------------------

    private const string PagePath = "/admin/schedule";
    private const string ApiPath = "/api/v1/admin/schedule";
    private const string ApiConfig = "/api/v1/admin/schedule/config";
    private const string ApiRun = "/api/v1/admin/schedule/run";

    /// <summary>三个固定任务 id（除此之外一律 NOT_FOUND）。</summary>
    private const string TaskTrash = "prune-trash";
    private const string TaskSkins = "prune-skins";
    private const string TaskTmp = "sweep-tmp";

    /// <summary>间隔上下限（分钟）：5 分钟防抖，10080 = 7 天。</summary>
    private const int MinInterval = 5;
    private const int MaxInterval = 10080;

    /// <summary>prune-trash 参数（天）范围与默认值。</summary>
    private const int TrashMinDays = 1;
    private const int TrashMaxDays = 365;
    private const int TrashDefaultDays = 30;

    /// <summary>sweep-tmp 参数（小时）范围与默认值。</summary>
    private const int TmpMinHours = 1;
    private const int TmpMaxHours = 720;
    private const int TmpDefaultHours = 24;

    /// <summary>运行记录环形缓冲上限。</summary>
    private const int MaxHistory = 50;

    /// <summary>调度器轮询周期（秒）。</summary>
    private const int TickSeconds = 30;

    /// <summary>落库/回包的消息长度上限，防止异常文本把响应撑大。</summary>
    private const int MaxMessage = 200;

    /// <summary>配置文件名（在程序目录下；与 FeatureTasks 的 tasks.json 完全分开）。</summary>
    private const string ConfigName = "schedule.json";

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "#cards .card h2{margin:0;font-size:15px}" +
        "#cards .kv{margin:10px 0}" +
        "#cards .toolbar{margin-bottom:0}" +
        "</style>";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>保护任务状态、运行记录与配置文件读写的锁。持锁期间不做耗时文件 IO（SaveConfigLocked 除外，见调用点）。</summary>
    private static readonly object Gate = new();

    /// <summary>同一时刻只跑一个任务（调度器线程与 HTTP 请求线程用同一把闸门）。</summary>
    private static readonly object RunGate = new();

    private static readonly List<ScheduleTask> Registry = new();
    private static readonly List<RunRecord> Runs = new();
    private static volatile bool _loaded;
    private static System.Threading.Timer? _timer;
    private static int _tickBusy;

    /// <summary>
    /// 注册阶段拿不到 AppCtx（IFeature.Register 只给 Router），
    /// 所以用前置钩子把第一次请求的 AppCtx 存下来：prune-skins 需要 app.Accounts.ListUsers()。
    /// 服务刚起来还没人来访问管理台时它是 null —— 该任务会明确失败并提示原因，不会误删。
    /// </summary>
    private static volatile AppCtx? _app;

    public string Id => "schedule";

    public string Title => "维护计划";

    public void Register(FeatureRouter r)
    {
        EnsureLoaded();

        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("维护计划", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiList);
        r.Post(ApiConfig, ApiConfigHandler);
        r.Post(ApiRun, ApiRunHandler);

        // 轻量钩子：只做一次引用赋值，返回 false 表示不短路后续分发
        r.Pre((_, app) =>
        {
            _app = app;
            return Task.FromResult(false);
        });

        StartScheduler();
    }

    // ------------------------------ 任务状态 ------------------------------

    /// <summary>单个维护任务的可变状态（进程内单例，跨请求共享，全部在 Gate 下读写）。</summary>
    private sealed class ScheduleTask
    {
        internal string Id = "";
        internal string Name = "";

        /// <summary>一句话说明这个任务会动哪些文件（固定文本，仅用于展示）。</summary>
        internal string Scope = "";

        internal bool Enabled;

        /// <summary>间隔（分钟，5-10080）。</summary>
        internal int IntervalMinutes;

        /// <summary>受限数字参数：prune-trash = 天数，sweep-tmp = 小时数；prune-skins 恒为 0。</summary>
        internal int Param;

        /// <summary>上次运行时间（unix 秒），0 = 从未运行。</summary>
        internal long LastRunAt;

        internal bool LastOk;
        internal string LastMessage = "";

        /// <summary>下次预计运行时间（unix 秒），0 = 未排程（停用）。</summary>
        internal long NextRunAt;

        internal int SuccessCount;
        internal int FailCount;
    }

    /// <summary>一条运行记录（只存内存，重启即清空）。</summary>
    private sealed class RunRecord
    {
        internal long At;
        internal string Id = "";
        internal bool Ok;
        internal string Message = "";
        internal long Ms;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static string Clip(string? s, int max)
    {
        s ??= "";
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static string RunDir => AppContext.BaseDirectory;

    private static string ConfigFile => Path.Combine(RunDir, ConfigName);

    /// <summary>删号快照目录（由其它流程写入；本功能只按保留期清理，不创建、不写）。</summary>
    private static string TrashDir => Path.Combine(RunDir, "trash");

    /// <summary>该任务是否接受数字参数。</summary>
    private static bool HasParam(string id) => id == TaskTrash || id == TaskTmp;

    /// <summary>参数范围（对无参数任务返回 (0,0)）。</summary>
    private static (int Min, int Max) ParamRange(string id) => id switch
    {
        TaskTrash => (TrashMinDays, TrashMaxDays),
        TaskTmp => (TmpMinHours, TmpMaxHours),
        _ => (0, 0),
    };

    /// <summary>参数名（供页面显示与报错文案）。</summary>
    private static string ParamName(string id) => id switch
    {
        TaskTrash => "保留天数",
        TaskTmp => "保留小时数",
        _ => "参数",
    };

    /// <summary>参数单位。</summary>
    private static string ParamUnit(string id) => id switch
    {
        TaskTrash => "天",
        TaskTmp => "小时",
        _ => "",
    };

    /// <summary>首次访问时按默认值建表并读回配置（幂等，任意线程可调）。</summary>
    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;

            // 三个任务默认全部**停用**：删除类动作必须由管理员在本页显式启用。
            var now = Now();
            Registry.Clear();
            Registry.Add(new ScheduleTask
            {
                Id = TaskTrash,
                Name = "清理删号快照",
                Scope = "运行目录 trash/ 下的 users-*.json（只删修改时间早于保留天数的快照）",
                Enabled = false,
                IntervalMinutes = 1440,
                Param = TrashDefaultDays,
                NextRunAt = 0,
            });
            Registry.Add(new ScheduleTask
            {
                Id = TaskSkins,
                Name = "清理孤儿皮肤",
                Scope = "skins 存储中用户名已不在账号库里的皮肤（逐个 SkinStore.Delete）",
                Enabled = false,
                IntervalMinutes = 10080,
                Param = 0,
                NextRunAt = 0,
            });
            Registry.Add(new ScheduleTask
            {
                Id = TaskTmp,
                Name = "清理残留临时文件",
                Scope = "运行目录根下的 *.tmp（不递归，只删修改时间早于保留小时数的文件）",
                Enabled = false,
                IntervalMinutes = 1440,
                Param = TmpDefaultHours,
                NextRunAt = 0,
            });

            LoadConfigLocked(now);
        }
    }

    /// <summary>读 schedule.json 覆盖默认值（调用方必须持有 Gate）。任何异常都只记警告。</summary>
    private static void LoadConfigLocked(long now)
    {
        try
        {
            var path = ConfigFile;
            if (!File.Exists(path)) return;

            var text = File.ReadAllText(path, Utf8NoBom);
            if (!Program.TryParseObject(text, out var root))
            {
                Log.Warn("schedule.json 不是合法 JSON 对象，改用默认维护计划配置");
                return;
            }
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;

            var applied = 0;
            foreach (var el in items.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!Program.TryString(el, "id", out var rawId)) continue;

                var t = Registry.FirstOrDefault(x => x.Id == rawId.Trim());
                if (t is null) continue;   // 不认识的 id 直接忽略（允许手改配置后降级）

                if (el.TryGetProperty("enabled", out var en) &&
                    (en.ValueKind == JsonValueKind.True || en.ValueKind == JsonValueKind.False))
                {
                    t.Enabled = en.ValueKind == JsonValueKind.True;
                }
                if (el.TryGetProperty("intervalMinutes", out var im) &&
                    im.ValueKind == JsonValueKind.Number && im.TryGetInt32(out var mins) &&
                    mins >= MinInterval && mins <= MaxInterval)
                {
                    t.IntervalMinutes = mins;
                }
                if (el.TryGetProperty("param", out var pm) &&
                    pm.ValueKind == JsonValueKind.Number && pm.TryGetInt32(out var pv))
                {
                    var (lo, hi) = ParamRange(t.Id);
                    if (HasParam(t.Id) && pv >= lo && pv <= hi) t.Param = pv;
                }
                applied++;
            }

            // 重启后重新排程：不在启动瞬间补跑，统一从现在 + 间隔开始
            foreach (var t in Registry)
            {
                t.NextRunAt = t.Enabled ? now + t.IntervalMinutes * 60L : 0;
            }
            Log.Info($"已读取维护计划配置 schedule.json（{applied} 项）");
        }
        catch (Exception ex)
        {
            Log.Warn($"读取 schedule.json 失败，使用默认维护计划配置: {ex.Message}");
        }
    }

    /// <summary>原子写配置：先写 .tmp 再 File.Move 覆盖（调用方必须持有 Gate）。</summary>
    private static void SaveConfigLocked()
    {
        try
        {
            var text = Json.Serialize(new
            {
                items = Registry.Select(t => new
                {
                    id = t.Id,
                    enabled = t.Enabled,
                    intervalMinutes = t.IntervalMinutes,
                    param = t.Param,
                }).ToArray(),
                savedAt = Now(),
            });

            var path = ConfigFile;
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text, Utf8NoBom);
            File.Move(tmp, path, true);
        }
        catch (Exception ex)
        {
            Log.Warn($"写入 schedule.json 失败（本次改动只在内存生效）: {ex.Message}");
        }
    }

    // ------------------------------ 调度器 ------------------------------

    /// <summary>
    /// 启动后台定时器。只启动一次；线程池线程是后台线程（IsBackground），
    /// 不会阻止进程退出，退出时 Dispose 也不会抛错。
    /// </summary>
    private static void StartScheduler()
    {
        lock (Gate)
        {
            if (_timer is not null) return;
            try
            {
                _timer = new System.Threading.Timer(Tick, null,
                    TimeSpan.FromSeconds(TickSeconds), TimeSpan.FromSeconds(TickSeconds));

                // 进程退出时停掉定时器，避免收尾阶段还在跑文件操作
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    try { _timer?.Dispose(); } catch { /* 退出阶段不再关心 */ }
                };

                Log.Info($"维护计划调度器已启动（{TickSeconds} 秒轮询，任务 {Registry.Count} 个）");
            }
            catch (Exception ex)
            {
                Log.Error($"维护计划调度器启动失败（任务仍可手动运行）: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 定时器回调：挑出"已启用且到点"的任务逐个执行。
    /// 整段用 try/catch 兜住；另外用 _tickBusy 防止上一轮没跑完时重入。
    /// </summary>
    private static void Tick(object? state)
    {
        try
        {
            if (Interlocked.CompareExchange(ref _tickBusy, 1, 0) != 0) return;  // 上一轮还在跑

            try
            {
                EnsureLoaded();

                List<string>? due = null;
                lock (Gate)
                {
                    var now = Now();
                    foreach (var t in Registry)
                    {
                        if (!t.Enabled) continue;
                        if (t.NextRunAt <= 0 || t.NextRunAt > now) continue;
                        (due ??= new List<string>()).Add(t.Id);
                        // 先推进下次时间：即使执行很慢，也不会在下一轮被重复触发
                        t.NextRunAt = now + t.IntervalMinutes * 60L;
                    }
                }
                if (due is null) return;

                foreach (var id in due) Execute(id);   // Execute 内部已有 RunGate 与兜底 try/catch
            }
            finally
            {
                Interlocked.Exchange(ref _tickBusy, 0);
            }
        }
        catch (Exception ex)
        {
            // 定时器线程绝不能抛未处理异常
            Log.Error($"维护计划调度器异常: {ex.Message}");
        }
    }

    // ------------------------------ 执行 ------------------------------

    /// <summary>
    /// 同步执行一个任务并记录结果（调度器与"立即运行"共用）。
    /// 全过程不抛异常：失败以 ok=false + 简短消息返回。
    /// </summary>
    private static (bool Ok, string Message, long Ms) Execute(string id)
    {
        EnsureLoaded();
        lock (RunGate)
        {
            ScheduleTask? t;
            lock (Gate) t = Registry.FirstOrDefault(x => x.Id == id);
            if (t is null) return (false, $"未知任务 id: {id}", 0);

            var sw = Stopwatch.StartNew();
            bool ok;
            string message;
            try
            {
                (ok, message) = RunAction(id);
            }
            catch (Exception ex)
            {
                ok = false;
                message = "执行异常: " + ex.Message;
                Log.Error($"维护任务 {id} 执行异常: {ex}");
            }
            sw.Stop();
            var ms = sw.ElapsedMilliseconds;
            message = Clip(message, MaxMessage);

            lock (Gate)
            {
                var now = Now();
                t.LastRunAt = now;
                t.LastOk = ok;
                t.LastMessage = message;
                if (ok) t.SuccessCount++;
                else t.FailCount++;
                t.NextRunAt = t.Enabled ? now + t.IntervalMinutes * 60L : 0;

                Runs.Add(new RunRecord { At = now, Id = id, Ok = ok, Message = message, Ms = ms });
                while (Runs.Count > MaxHistory) Runs.RemoveAt(0);
            }

            if (ok) Log.Info($"维护任务 {id} 完成（{ms}ms）: {message}");
            else Log.Warn($"维护任务 {id} 失败（{ms}ms）: {message}");

            return (ok, message, ms);
        }
    }

    /// <summary>固定枚举派发：新增任务必须改这里，**不接受任何运行期传入的类型名**。</summary>
    private static (bool Ok, string Message) RunAction(string id) => id switch
    {
        TaskTrash => PruneTrash(),
        TaskSkins => PruneSkins(),
        TaskTmp => SweepTmp(),
        _ => (false, $"未知任务 id: {id}"),
    };

    /// <summary>读某个任务的数字参数（持 Gate，取不到时用默认值）。</summary>
    private static int ParamOf(string id, int fallback)
    {
        lock (Gate)
        {
            var t = Registry.FirstOrDefault(x => x.Id == id);
            if (t is null) return fallback;
            if (!HasParam(id)) return fallback;
            var (lo, hi) = ParamRange(id);
            return t.Param >= lo && t.Param <= hi ? t.Param : fallback;
        }
    }

    /// <summary>
    /// 清理删号快照：只删 trash/ 下修改时间早于 (now - N 天) 的 users-*.json。
    /// 目录不存在、没有到期文件都算成功（无事可做不是失败）。
    /// </summary>
    private static (bool Ok, string Message) PruneTrash()
    {
        try
        {
            var days = ParamOf(TaskTrash, TrashDefaultDays);
            var dir = TrashDir;
            if (!Directory.Exists(dir)) return (true, "trash/ 目录不存在，无需清理");

            var cutoff = DateTime.UtcNow.AddDays(-days);
            var deleted = 0;
            var failed = 0;
            long freed = 0;

            foreach (var p in Directory.GetFiles(dir, "users-*.json"))
            {
                // Win32 通配符对 3 字母扩展名有历史怪癖（*.json 可能带出 .jsonxxx），
                // 这里再按真实扩展名复核一次，绝不误删非 .json 文件。
                if (!p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

                FileInfo fi;
                try
                {
                    fi = new FileInfo(p);
                    if (!fi.Exists) continue;
                    if (fi.LastWriteTimeUtc > cutoff) continue;   // 还没到期
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn($"读取快照信息失败 {Path.GetFileName(p)}: {ex.Message}");
                    continue;
                }

                try
                {
                    var size = fi.Length;
                    fi.Delete();
                    deleted++;
                    freed += size;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn($"删除旧快照失败 {fi.Name}: {ex.Message}");
                }
            }

            if (failed > 0)
                return (false, $"已清理 {deleted} 个（释放 {Shell.Bytes(freed)}），{failed} 个删除失败");
            if (deleted == 0)
                return (true, $"没有超过 {days} 天的删号快照需要清理");

            return (true, $"已清理 {deleted} 个超过 {days} 天的删号快照（释放 {Shell.Bytes(freed)}）");
        }
        catch (Exception ex)
        {
            Log.Error($"清理删号快照失败: {ex}");
            return (false, "清理失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 清理孤儿皮肤：SkinStore.List() 里用户名不在 Accounts.ListUsers() 中的，
    /// 逐个 SkinStore.Delete（它自己会删掉 skins.json 条目与对应 png）。
    /// 账号库名单拿不到时宁可失败也不动手，避免把所有皮肤当孤儿删掉。
    /// </summary>
    private static (bool Ok, string Message) PruneSkins()
    {
        try
        {
            var app = _app;
            if (app is null)
                return (false, "尚未取得运行上下文（请先在管理台打开任意页面触发一次请求，或重启服务后重试）");

            List<Accounts.UserSummary> users;
            try
            {
                users = app.Accounts.ListUsers();
            }
            catch (Exception ex)
            {
                Log.Error($"读取账号库失败，跳过孤儿皮肤清理: {ex}");
                return (false, "读取账号库失败: " + ex.Message);
            }

            var alive = new HashSet<string>(users.Select(u => u.Username), StringComparer.Ordinal);
            var skins = SkinStore.List();

            var deleted = 0;
            var failed = 0;
            var kept = 0;

            foreach (var s in skins)
            {
                var name = s.Username ?? "";
                if (name.Length == 0)
                {
                    kept++;   // 用户名取不到就不猜，保持原样
                    continue;
                }
                if (alive.Contains(name))
                {
                    kept++;
                    continue;
                }

                try
                {
                    if (SkinStore.Delete(name)) deleted++;
                    else failed++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn($"删除孤儿皮肤失败 {name}: {ex.Message}");
                }
            }

            if (failed > 0)
                return (false, $"已删除 {deleted} 个孤儿皮肤，{failed} 个删除失败（保留 {kept} 个）");
            if (deleted == 0)
                return (true, $"没有孤儿皮肤（{skins.Count} 个皮肤，账号库 {users.Count} 人）");

            return (true, $"已删除 {deleted} 个孤儿皮肤（保留 {kept} 个，账号库 {users.Count} 人）");
        }
        catch (Exception ex)
        {
            Log.Error($"清理孤儿皮肤失败: {ex}");
            return (false, "清理失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 清理残留临时文件：只删程序目录**根**下（不递归）修改时间早于 (now - N 小时) 的 *.tmp。
    /// 正在写的 schedule.json.tmp 一律跳过，避免和原子写配置互相干扰。
    /// </summary>
    private static (bool Ok, string Message) SweepTmp()
    {
        try
        {
            var hours = ParamOf(TaskTmp, TmpDefaultHours);
            var dir = RunDir;
            if (!Directory.Exists(dir)) return (true, "运行目录不存在，无需清理");

            var cutoff = DateTime.UtcNow.AddHours(-hours);
            var selfTmp = ConfigName + ".tmp";
            var deleted = 0;
            var failed = 0;
            var skipped = 0;
            long freed = 0;

            foreach (var p in Directory.GetFiles(dir, "*.tmp"))
            {
                var name = Path.GetFileName(p);
                if (string.Equals(name, selfTmp, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;   // 本功能自己的原子写临时文件
                    continue;
                }
                // 同上：复核真实扩展名，别被 Win32 通配符怪癖带偏
                if (!p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;

                FileInfo fi;
                try
                {
                    fi = new FileInfo(p);
                    if (!fi.Exists) continue;
                    if (fi.LastWriteTimeUtc > cutoff) continue;   // 还没到期
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn($"读取临时文件信息失败 {name}: {ex.Message}");
                    continue;
                }

                try
                {
                    var size = fi.Length;
                    fi.Delete();
                    deleted++;
                    freed += size;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn($"删除残留临时文件失败 {name}: {ex.Message}");
                }
            }

            if (failed > 0)
                return (false, $"已清理 {deleted} 个（释放 {Shell.Bytes(freed)}），{failed} 个删除失败");
            if (deleted == 0)
                return (true, $"没有超过 {hours} 小时的残留临时文件需要清理");

            var message = $"已清理 {deleted} 个超过 {hours} 小时的残留临时文件（释放 {Shell.Bytes(freed)}）";
            if (skipped > 0) message += $"，跳过本功能配置临时文件 {skipped} 个";
            return (true, message);
        }
        catch (Exception ex)
        {
            Log.Error($"清理残留临时文件失败: {ex}");
            return (false, "清理失败: " + ex.Message);
        }
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/schedule —— 任务清单 + 最近运行记录 + 服务器当前时间。</summary>
    private static async Task ApiList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        EnsureLoaded();
        string body;
        lock (Gate)
        {
            var take = Math.Min(MaxHistory, Runs.Count);
            var history = new object[take];
            for (var i = 0; i < take; i++)
            {
                var r = Runs[Runs.Count - 1 - i];   // 最新的排在前面
                history[i] = new { at = r.At, id = r.Id, ok = r.Ok, message = r.Message, ms = r.Ms };
            }

            body = Json.Ok(new
            {
                now = Now(),
                items = Registry.Select(Dto).ToArray(),
                history,
            });
        }
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>任务对象的对外形状（字段名与页面/文档一致）。</summary>
    private static object Dto(ScheduleTask t)
    {
        var (lo, hi) = ParamRange(t.Id);
        return new
        {
            id = t.Id,
            name = t.Name,
            scope = t.Scope,
            enabled = t.Enabled,
            intervalMinutes = t.IntervalMinutes,
            param = t.Param,
            hasParam = HasParam(t.Id),
            paramName = ParamName(t.Id),
            paramUnit = ParamUnit(t.Id),
            paramMin = lo,
            paramMax = hi,
            successCount = t.SuccessCount,
            failCount = t.FailCount,
            lastRunAt = t.LastRunAt,
            lastOk = t.LastOk,
            lastMessage = t.LastMessage,
            nextRunAt = t.NextRunAt,
        };
    }

    /// <summary>
    /// POST /api/v1/admin/schedule/config —— 体 {"id":"...","enabled":true,"intervalMinutes":1440,"param":30}。
    /// 三个字段都可选：只给 enabled 就只改启用状态，依此类推。
    /// </summary>
    private static async Task ApiConfigHandler(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (okBody, root) = await ReadJsonObject(ctx);
        if (!okBody) return;

        if (!Program.TryString(root, "id", out var rawId))
        {
            await BadRequest(ctx, "缺少字符串字段 id");
            return;
        }
        var id = rawId.Trim();
        if (id.Length == 0)
        {
            await BadRequest(ctx, "id 不能为空字符串");
            return;
        }

        bool? enabled = null;
        int? interval = null;
        int? param = null;

        if (root.TryGetProperty("enabled", out var en))
        {
            if (en.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                await BadRequest(ctx, "enabled 必须是布尔值（true / false）");
                return;
            }
            enabled = en.ValueKind == JsonValueKind.True;
        }

        if (root.TryGetProperty("intervalMinutes", out var im))
        {
            if (im.ValueKind != JsonValueKind.Number || !im.TryGetInt32(out var mins))
            {
                await BadRequest(ctx, "intervalMinutes 必须是整数分钟");
                return;
            }
            interval = mins;
        }

        if (root.TryGetProperty("param", out var pm))
        {
            if (pm.ValueKind != JsonValueKind.Number || !pm.TryGetInt32(out var pv))
            {
                await BadRequest(ctx, "param 必须是整数");
                return;
            }
            param = pv;
        }

        EnsureLoaded();

        ScheduleTask? task;
        lock (Gate) task = Registry.FirstOrDefault(x => x.Id == id);
        if (task is null)
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"任务不存在: {id}"));
            return;
        }

        // 范围校验放在存在性之后：id 写错了要能明确看到 404，而不是先被参数范围挡住
        if (interval.HasValue && (interval.Value < MinInterval || interval.Value > MaxInterval))
        {
            await BadRequest(ctx, $"intervalMinutes 越界：必须在 {MinInterval}-{MaxInterval} 之间（当前 {interval.Value}）");
            return;
        }

        if (param.HasValue)
        {
            if (!HasParam(id))
            {
                await BadRequest(ctx, $"任务 {id} 不接受参数");
                return;
            }
            var (lo, hi) = ParamRange(id);
            if (param.Value < lo || param.Value > hi)
            {
                await BadRequest(ctx,
                    $"{ParamName(id)} 越界：{id} 的 {ParamName(id)} 必须在 {lo}-{hi} {ParamUnit(id)}之间（当前 {param.Value}）");
                return;
            }
        }

        object dto;
        lock (Gate)
        {
            var now = Now();
            if (enabled.HasValue)
            {
                task.Enabled = enabled.Value;
                task.NextRunAt = task.Enabled ? now + task.IntervalMinutes * 60L : 0;
            }
            if (interval.HasValue)
            {
                task.IntervalMinutes = interval.Value;
                task.NextRunAt = task.Enabled ? now + task.IntervalMinutes * 60L : 0;
            }
            if (param.HasValue) task.Param = param.Value;

            if (enabled.HasValue || interval.HasValue || param.HasValue) SaveConfigLocked();
            dto = Dto(task);
        }

        await Resp.Json(ctx, 200, Json.Ok(dto));
    }

    /// <summary>
    /// POST /api/v1/admin/schedule/run —— 体 {"id":"..."}，立即执行一次。
    /// 注意：任务本身失败时仍是 HTTP 200 + data.ok=false —— 那是"任务执行结果"，不是请求失败。
    /// </summary>
    private static async Task ApiRunHandler(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (okBody, root) = await ReadJsonObject(ctx);
        if (!okBody) return;

        if (!Program.TryString(root, "id", out var rawId))
        {
            await BadRequest(ctx, "缺少字符串字段 id");
            return;
        }
        var id = rawId.Trim();
        if (id.Length == 0)
        {
            await BadRequest(ctx, "id 不能为空字符串");
            return;
        }

        EnsureLoaded();
        bool exists;
        lock (Gate) exists = Registry.Any(t => t.Id == id);
        if (!exists)
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"任务不存在: {id}"));
            return;
        }

        // 三个任务都是本地文件操作（秒级），但仍丢到线程池执行，避免占住请求线程
        var (doneOk, message, ms) = await Task.Run(() => Execute(id));
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            id,
            ok = doneOk,
            message,
            ranAt = Now(),
            ms,
        }));
    }

    // ------------------------------ 请求体小工具 ------------------------------

    /// <summary>读并解析 JSON 对象请求体；失败时已写好 400 响应，调用方直接 return。</summary>
    private static async Task<(bool Ok, JsonElement Root)> ReadJsonObject(HttpContext ctx)
    {
        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await BadRequest(ctx, "请求体超过 64KB 上限");
            return (false, default);
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象");
            return (false, default);
        }
        return (true, root);
    }

    private static Task BadRequest(HttpContext ctx, string message) =>
        Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", message));

    // ------------------------------ 页面骨架 ------------------------------
    // 注意：这里只有骨架与静态说明；任务名称、徽章、时间、计数一律由脚本
    // 经鉴权接口取回后用 createElement + textContent 写入，页面源码不含任何数据。

    private const string Body = """
<div class="card">
  <h1>维护计划</h1>
  <p class="muted small">本页只做本地文件维护：不访问外网、不执行任何系统命令、不接受自定义路径。任务类型固定为 3 种，参数只有受限整数（保留天数 / 保留小时数）。</p>
  <p class="muted small">与「<a href="/admin/tasks">定时任务</a>」页的分工：那边负责账号库备份、版本缓存清理、审计日志轮转；这边负责删号快照（trash/）、孤儿皮肤、运行目录根下的残留 .tmp 文件。两边各有独立的调度器与配置文件（tasks.json / schedule.json），互不覆盖。</p>
  <p class="muted small">调度器每 30 秒检查一次，只执行「已启用且已到点」的任务；服务重启后按当前时间重新排程，不会补跑错过的任务。三个任务默认都是停用状态，需要在这里显式启用。</p>
  <div id="msg" class="msg"></div>
</div>

<div id="cards"></div>

<div class="card">
  <h2>最近运行记录</h2>
  <div class="table-wrap hidden" id="hwrap">
    <table class="zebra">
      <thead><tr><th>时间</th><th>任务</th><th>结果</th><th>耗时</th><th>消息</th></tr></thead>
      <tbody id="hrows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="hempty">暂无运行记录</div>
  <div class="small mt muted">最多保留最近 50 条（仅内存，重启后清空）。</div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------
    // 卡片由 renderCards 动态生建；任何来自服务端的文本都走 textContent，绝不用 innerHTML 拼数据。

    private const string Script = """
(function(){
  'use strict';

  /* 管理台令牌：主流功能页都用 xyl_admin；保留 xyl_token 作为历史兼容回退 */
  var TKEY = 'xyl_admin';
  var TKEY_ALT = 'xyl_token';
  var atoken = null;
  try {
    atoken = localStorage.getItem(TKEY) || localStorage.getItem(TKEY_ALT);
  } catch (e) { atoken = null; }

  var msg = document.getElementById('msg');
  var cards = document.getElementById('cards');
  var hwrap = document.getElementById('hwrap');
  var hrows = document.getElementById('hrows');
  var hempty = document.getElementById('hempty');

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  /* 与 Shell.Time 同格式：yyyy-MM-dd HH:mm:ss（浏览器本地时区） */
  function fmtTime(ts){
    var v = Number(ts);
    if (!v || v <= 0) return '-';
    var d = new Date(v * 1000);
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + ' ' +
      pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

  /* 统一请求：401 就地提示并清掉本地令牌；解析失败返回 null */
  function api(url, payload){
    if (!atoken) { setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err'); return Promise.resolve(null); }
    var opt = {headers: hdr(), cache: 'no-store'};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) {
        atoken = null;
        try { localStorage.removeItem(TKEY); } catch (e) { }
        try { localStorage.removeItem(TKEY_ALT); } catch (e2) { }
        setMsg('管理员令牌无效或已过期，请先到 /admin 重新登录。', 'err');
        return null;
      }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    });
  }

  function el(tag, cls, text){
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== null && text !== undefined) e.textContent = String(text);
    return e;
  }

  function button(text, cls){
    var b = el('button', cls || '');
    b.type = 'button';
    b.textContent = text;
    return b;
  }

  function kvRow(kv, key, value, cls){
    kv.appendChild(el('span', 'k', key));
    kv.appendChild(el('span', cls || '', value));
  }

  function statusBadge(t){
    return el('span', 'badge ' + (t.enabled ? 'ok' : 'warn'), t.enabled ? '启用' : '停用');
  }

  function resultBadge(t){
    if (!t.lastRunAt) return el('span', 'badge', '尚未运行');
    return el('span', 'badge ' + (t.lastOk ? 'ok' : 'err'), t.lastOk ? '上次成功' : '上次失败');
  }

  function paramText(t){
    if (!t.hasParam) return '无参数';
    return String(t.param) + ' ' + String(t.paramUnit || '') +
      '（可设 ' + t.paramMin + '-' + t.paramMax + '）';
  }

  /* 一张任务卡：kv 明细 + 立即运行 / 启用停用 / 改间隔 / 改参数 */
  function cardOf(t){
    var card = el('div', 'card');

    var head = el('div', 'flex');
    head.appendChild(el('h2', 'grow', t.name || t.id));
    head.appendChild(statusBadge(t));
    head.appendChild(resultBadge(t));
    card.appendChild(head);

    var kv = el('div', 'kv');
    kvRow(kv, '任务 id', t.id, 'mono');
    kvRow(kv, '维护范围', t.scope || '-');
    kvRow(kv, '间隔', String(t.intervalMinutes) + ' 分钟');
    kvRow(kv, '参数', paramText(t));
    kvRow(kv, '上次运行', t.lastRunAt ? fmtTime(t.lastRunAt) : '从未运行');
    kvRow(kv, '上次结果', t.lastRunAt
      ? ((t.lastOk ? '成功' : '失败') + '：' + (t.lastMessage || '(无消息)'))
      : '-', t.lastRunAt ? (t.lastOk ? '' : 'err') : '');
    kvRow(kv, '下次预计运行', (t.enabled && t.nextRunAt) ? fmtTime(t.nextRunAt) : '未排程（已停用）');
    kvRow(kv, '成功 / 失败', String(t.successCount) + ' / ' + String(t.failCount));
    card.appendChild(kv);

    var tb = el('div', 'toolbar');
    var runBtn = button('立即运行', 'primary');
    var tgBtn = button(t.enabled ? '停用' : '启用');
    var saveInterval = button('保存间隔');
    var iInp = document.createElement('input');
    iInp.type = 'number';
    iInp.min = '5';
    iInp.max = '10080';
    iInp.step = '1';
    iInp.value = String(t.intervalMinutes);
    iInp.style.width = '110px';
    iInp.title = '间隔分钟数（5-10080）';

    runBtn.onclick = function(){ runTask(t.id, runBtn); };
    tgBtn.onclick = function(){
      tgBtn.disabled = true;
      api('/api/v1/admin/schedule/config', {id: t.id, enabled: !t.enabled}).then(function(j){
        tgBtn.disabled = false;
        if (!j) return;
        if (!j.ok) { setMsg('修改启用状态失败：' + errText(j), 'err'); return; }
        setMsg((t.enabled ? '已停用 ' : '已启用 ') + (t.name || t.id), 'ok');
        load(true);
      });
    };
    saveInterval.onclick = function(){
      var v = parseInt(iInp.value, 10);
      if (!isFinite(v) || String(v) !== String(iInp.value).trim()) { setMsg('间隔必须是整数分钟', 'err'); return; }
      if (v < 5 || v > 10080) { setMsg('间隔必须在 5-10080 分钟之间', 'err'); return; }
      saveInterval.disabled = true;
      api('/api/v1/admin/schedule/config', {id: t.id, intervalMinutes: v}).then(function(j){
        saveInterval.disabled = false;
        if (!j) return;
        if (!j.ok) { setMsg('保存间隔失败：' + errText(j), 'err'); return; }
        setMsg((t.name || t.id) + ' 的间隔已改为 ' + v + ' 分钟', 'ok');
        load(true);
      });
    };

    tb.appendChild(runBtn);
    tb.appendChild(tgBtn);
    tb.appendChild(el('span', 'grow'));
    tb.appendChild(el('span', 'small muted', '间隔（分钟，5-10080）'));
    tb.appendChild(iInp);
    tb.appendChild(saveInterval);
    card.appendChild(tb);

    if (t.hasParam) {
      var tb2 = el('div', 'toolbar');
      var pInp = document.createElement('input');
      pInp.type = 'number';
      pInp.min = String(t.paramMin);
      pInp.max = String(t.paramMax);
      pInp.step = '1';
      pInp.value = String(t.param);
      pInp.style.width = '110px';
      pInp.title = String(t.paramName) + '（' + t.paramMin + '-' + t.paramMax + '）';
      var saveParam = button('保存参数');
      saveParam.onclick = function(){
        var v = parseInt(pInp.value, 10);
        if (!isFinite(v) || String(v) !== String(pInp.value).trim()) { setMsg('参数必须是整数', 'err'); return; }
        if (v < t.paramMin || v > t.paramMax) {
          setMsg(t.paramName + ' 必须在 ' + t.paramMin + '-' + t.paramMax + ' ' + (t.paramUnit || '') + '之间', 'err');
          return;
        }
        saveParam.disabled = true;
        api('/api/v1/admin/schedule/config', {id: t.id, param: v}).then(function(j){
          saveParam.disabled = false;
          if (!j) return;
          if (!j.ok) { setMsg('保存参数失败：' + errText(j), 'err'); return; }
          setMsg((t.name || t.id) + ' 的' + t.paramName + '已改为 ' + v + ' ' + (t.paramUnit || ''), 'ok');
          load(true);
        });
      };
      tb2.appendChild(el('span', 'small muted', String(t.paramName) + '（' + t.paramMin + '-' + t.paramMax + ' ' + (t.paramUnit || '') + '）'));
      tb2.appendChild(pInp);
      tb2.appendChild(saveParam);
      card.appendChild(tb2);
    }

    return card;
  }

  function renderCards(list){
    cards.textContent = '';
    if (!list.length) {
      var c = el('div', 'card');
      c.appendChild(el('div', 'empty', '没有可显示的任务（服务端 schedule.json 可能已被改坏，重启后会恢复默认）'));
      cards.appendChild(c);
      return;
    }
    for (var i = 0; i < list.length; i++) cards.appendChild(cardOf(list[i]));
  }

  function runTask(id, btn){
    if (!atoken) { setMsg('尚未登录管理台，无法运行任务', 'err'); return; }
    btn.disabled = true;
    setMsg('正在运行 ' + id + ' …');
    api('/api/v1/admin/schedule/run', {id: id}).then(function(j){
      btn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('运行失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      setMsg((d.ok ? '任务成功' : '任务失败') + '：' + (d.message || '(无消息)') +
        '（耗时 ' + (Number(d.ms) || 0) + 'ms）', d.ok ? 'ok' : 'err');
      load(true);
    });
  }

  function renderHistory(list){
    hrows.textContent = '';
    if (!list.length) {
      hwrap.classList.add('hidden');
      hempty.classList.remove('hidden');
      return;
    }
    hwrap.classList.remove('hidden');
    hempty.classList.add('hidden');
    for (var i = 0; i < list.length; i++) {
      var it = list[i];
      var tr = document.createElement('tr');
      tr.appendChild(el('td', 'nowrap', fmtTime(it.at)));
      tr.appendChild(el('td', 'mono', String(it.id || '')));
      tr.appendChild(el('td', 'nowrap', it.ok ? '成功' : '失败'));
      tr.appendChild(el('td', 'mono nowrap', (Number(it.ms) || 0) + 'ms'));
      tr.appendChild(el('td', '', String(it.message || '')));
      hrows.appendChild(tr);
    }
  }

  /* silent=true 时不覆盖调用方刚设置的结果消息 */
  function load(silent){
    return api('/api/v1/admin/schedule').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      var list = d.items || [];
      renderCards(list);
      renderHistory(d.history || []);
      if (!silent) {
        var on = 0;
        for (var i = 0; i < list.length; i++) if (list[i].enabled) on++;
        setMsg('共 ' + list.length + ' 个任务，已启用 ' + on + ' 个。');
      }
    });
  }

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    renderCards([]);
    renderHistory([]);
  }
})();
""";
}
