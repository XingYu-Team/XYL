// FeatureTasks.cs —— 面板功能：定时任务与自动备份
//
// 页面：GET /admin/tasks
// 接口：GET  /api/v1/admin/tasks            任务清单（含调度状态）
//       POST /api/v1/admin/tasks/config     改启用状态 / 间隔（字段都可选）
//       POST /api/v1/admin/tasks/run        立即同步执行一次
//       GET  /api/v1/admin/tasks/history    最近运行记录（环形缓冲，最多 200 条）
//
// 内置 3 个"维护任务"（不做通用 cron，够用即可）：
//   backup-users   把 users.json 复制到 backups/auto-users-<yyyyMMdd-HHmmss>.json，保留最多 30 份
//                  （用 auto- 前缀是为了与面板「备份与恢复」页的手动 users-*.json 区分，
//                    两套各自只裁剪自己那批，避免互相删除对方刚生成的备份）
//   prune-cache    删除 cache/version_*.json 中修改时间早于 N 天的文件（N 默认 30，来自 tasks.json）
//   compact-audit  audit.jsonl 超过 8MB 时 File.Move 成 audit.jsonl.1（覆盖旧的）
//
// 安全与健壮性边界（重要）：
//   1) 所有接口开头统一 Program.RequireAdmin；页面 HTML 里不含任何任务数据，
//      数字与状态一律由前端带管理员 Bearer 调接口取回（页面本身在框架里不鉴权）。
//   2) 任务动作只碰运行目录（AppContext.BaseDirectory）下的本地文件，不访问外网。
//   3) 调度器是 System.Threading.Timer（线程池线程 = 后台线程），30 秒轮询一次；
//      回调里所有异常都就地吞掉并记日志，绝不让未处理异常冒到线程池；
//      Timer 由静态字段持有，防止被 GC 回收；进程退出时 Dispose 且不抛错。
//   4) 配置落盘用 "<path>.tmp" + File.Move 原子替换，半截文件不会让下次启动读崩；
//      读配置失败只记警告并退回默认值，不影响服务启动。
//   5) 同一时刻只允许一个任务在跑（RunGate），避免调度器与"立即运行"同时写同一文件。
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureTasks : IFeature
{
    private const string PagePath = "/admin/tasks";
    private const string ApiPath = "/api/v1/admin/tasks";
    private const string ApiConfig = "/api/v1/admin/tasks/config";
    private const string ApiRun = "/api/v1/admin/tasks/run";
    private const string ApiHistory = "/api/v1/admin/tasks/history";

    /// <summary>间隔上下限（分钟）：5 分钟防抖，10080 = 7 天。</summary>
    private const int MinInterval = 5;
    private const int MaxInterval = 10080;

    /// <summary>自动备份保留份数。</summary>
    private const int MaxBackups = 30;

    /// <summary>审计文件轮转阈值：8MB。</summary>
    // 注意：审计模块自己每 2MB 就轮转 audit.jsonl（FeatureAudit 的 MaxFileBytes），
    // 所以文件根本长不到 8MB —— 原来的 8MB 阈值让本任务永远不会触发（死任务）。
    // 这里取 1.5MB，让它能在审计自身轮转之前真正起到"兜底检查"的作用。
    private const long AuditRotateBytes = 1536L * 1024;

    /// <summary>运行记录环形缓冲上限。</summary>
    private const int MaxHistory = 200;

    /// <summary>调度器轮询周期（秒）。</summary>
    private const int TickSeconds = 30;

    /// <summary>落库/回包的消息长度上限，防止异常文本把响应撑大。</summary>
    private const int MaxMessage = 200;

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "#cards .card h2{margin:0;font-size:15px}" +
        "#cards .kv{margin:10px 0}" +
        "#cards .toolbar{margin-bottom:0}" +
        "</style>";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>保护任务状态、运行记录与配置文件读写的锁。持锁期间不做文件 IO（SaveConfigLocked 除外，见调用点）。</summary>
    private static readonly object Gate = new();

    /// <summary>同一时刻只跑一个任务（调度器线程与 HTTP 请求线程用同一把闸门）。</summary>
    private static readonly object RunGate = new();

    private static readonly List<TaskState> Registry = new();
    private static readonly List<RunRecord> Runs = new();
    private static volatile bool _loaded;
    private static System.Threading.Timer? _timer;
    private static int _tickBusy;

    /// <summary>
    /// 注册阶段拿不到 AppCtx（IFeature.Register 只给 Router），
    /// 所以用前置钩子把第一次请求的 AppCtx 存下来：prune-cache 优先走 Meta.ListCachedVersions()，
    /// 拿不到时退回直接扫描 cache 目录（服务刚起来、还没人来访问管理台的情况）。
    /// </summary>
    private static volatile AppCtx? _app;

    public string Id => "tasks";

    public string Title => "定时任务";

    public void Register(FeatureRouter r)
    {
        EnsureLoaded();

        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("定时任务", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiList);
        r.Post(ApiConfig, ApiConfigHandler);
        r.Post(ApiRun, ApiRunHandler);
        r.Get(ApiHistory, ApiHistoryHandler);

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
    private sealed class TaskState
    {
        internal string Id = "";
        internal string Title = "";
        internal bool Enabled;

        /// <summary>间隔（分钟）。</summary>
        internal int IntervalMinutes;

        /// <summary>仅 prune-cache 使用：超过多少天的缓存文件算过期。</summary>
        internal int PruneDays;

        /// <summary>上次运行时间（unix 秒），0 = 从未运行。</summary>
        internal long LastRunAt;

        internal bool LastOk;
        internal string LastMessage = "";

        /// <summary>下次预计运行时间（unix 秒），0 = 未排程（停用）。</summary>
        internal long NextRunAt;

        internal int SuccessCount;
        internal int FailCount;
    }

    /// <summary>一条运行记录。</summary>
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

    private static string ConfigFile => Path.Combine(RunDir, "tasks.json");

    private static string BackupDir => Path.Combine(RunDir, "backups");

    private static string CacheDir => Path.Combine(RunDir, "cache");

    private static string AuditFile => Path.Combine(RunDir, "audit.jsonl");

    /// <summary>账号库路径：优先用 Accounts 自己的 FilePath（装配方式变了也还是对的）。</summary>
    private static string AccountFile
    {
        get
        {
            var app = _app;
            if (app is not null)
            {
                try { return app.Accounts.FilePath; }
                catch (Exception ex) { Log.Warn($"读取 Accounts.FilePath 失败，退回 users.json: {ex.Message}"); }
            }
            return Path.Combine(RunDir, "users.json");
        }
    }

    /// <summary>首次访问时按默认值建表并读回配置（幂等，任意线程可调）。</summary>
    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;

            var now = Now();
            Registry.Clear();
            Registry.Add(new TaskState
            {
                Id = "backup-users",
                Title = "账号库自动备份",
                Enabled = true,
                IntervalMinutes = 1440,
                PruneDays = 0,
                NextRunAt = now + 1440 * 60L,
            });
            Registry.Add(new TaskState
            {
                Id = "prune-cache",
                Title = "清理过期版本缓存",
                Enabled = false,
                IntervalMinutes = 10080,
                PruneDays = 30,
                NextRunAt = 0,
            });
            Registry.Add(new TaskState
            {
                Id = "compact-audit",
                Title = "审计文件轮转检查",
                Enabled = true,
                IntervalMinutes = 60,
                PruneDays = 0,
                NextRunAt = now + 60 * 60L,
            });

            LoadConfigLocked(now);
        }
    }

    /// <summary>读 tasks.json 覆盖默认值（调用方必须持有 Gate）。任何异常都只记警告。</summary>
    private static void LoadConfigLocked(long now)
    {
        try
        {
            var path = ConfigFile;
            if (!File.Exists(path)) return;

            var text = File.ReadAllText(path, Utf8NoBom);
            if (!Program.TryParseObject(text, out var root))
            {
                Log.Warn("tasks.json 不是合法 JSON 对象，改用默认任务配置");
                return;
            }
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;

            var applied = 0;
            foreach (var el in items.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!Program.TryString(el, "id", out var id)) continue;

                var t = Registry.FirstOrDefault(x => x.Id == id.Trim());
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
                if (el.TryGetProperty("pruneDays", out var pd) &&
                    pd.ValueKind == JsonValueKind.Number && pd.TryGetInt32(out var days) &&
                    days >= 1 && days <= 3650)
                {
                    t.PruneDays = days;
                }
                applied++;
            }

            // 重启后重新排程：不在启动瞬间补跑，统一从现在 + 间隔开始
            foreach (var t in Registry)
            {
                t.NextRunAt = t.Enabled ? now + t.IntervalMinutes * 60L : 0;
            }
            Log.Info($"已读取定时任务配置 tasks.json（{applied} 项）");
        }
        catch (Exception ex)
        {
            Log.Warn($"读取 tasks.json 失败，使用默认任务配置: {ex.Message}");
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
                    pruneDays = t.PruneDays,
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
            Log.Warn($"写入 tasks.json 失败（本次改动只在内存生效）: {ex.Message}");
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

                Log.Info($"定时任务调度器已启动（{TickSeconds} 秒轮询，任务 {Registry.Count} 个）");
            }
            catch (Exception ex)
            {
                Log.Error($"定时任务调度器启动失败（任务仍可手动运行）: {ex.Message}");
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
            Log.Error($"定时任务调度器异常: {ex.Message}");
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
            TaskState? t;
            lock (Gate) t = Registry.FirstOrDefault(x => x.Id == id);
            if (t is null) return (false, $"未知任务 id: {id}", 0);

            var sw = Stopwatch.StartNew();
            var ok = false;
            var message = "";
            try
            {
                (ok, message) = RunAction(id);
            }
            catch (Exception ex)
            {
                ok = false;
                message = "执行异常: " + ex.Message;
                Log.Error($"任务 {id} 执行异常: {ex}");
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

            if (ok) Log.Info($"任务 {id} 完成（{ms}ms）: {message}");
            else Log.Warn($"任务 {id} 失败（{ms}ms）: {message}");

            return (ok, message, ms);
        }
    }

    private static (bool Ok, string Message) RunAction(string id) => id switch
    {
        "backup-users" => BackupUsers(),
        "prune-cache" => PruneCache(),
        "compact-audit" => CompactAudit(),
        _ => (false, $"未知任务 id: {id}"),
    };

    /// <summary>
    /// 账号库备份：复制 users.json 到 backups/，然后按文件名（即时间戳）从旧到新裁剪到 30 份。
    /// 只有源文件完整读得到才算成功（File.Copy 失败会抛，由外层兜住记 fail）。
    /// </summary>
    private static (bool Ok, string Message) BackupUsers()
    {
        try
        {
            var src = AccountFile;
            if (!File.Exists(src)) return (false, "users.json 不存在，跳过备份");

            var dir = BackupDir;
            Directory.CreateDirectory(dir);
            var name = "auto-users-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json";
            var dst = Path.Combine(dir, name);
            File.Copy(src, dst, true);

            var bytes = new FileInfo(dst).Length;
            var pruned = PruneBackups(dir, MaxBackups);

            var message = $"已备份 {name}（{bytes} 字节）";
            if (pruned > 0) message += $"，并清理最旧 {pruned} 份";
            return (true, message);
        }
        catch (Exception ex)
        {
            Log.Error($"账号库备份失败: {ex}");
            return (false, "备份失败: " + ex.Message);
        }
    }

    /// <summary>把 backups 目录里的 auto-users-*.json 按文件名排序，只保留最新的 keep 份。返回删除数。
    /// 只碰 auto- 前缀（自己产出的），不删面板「备份与恢复」页手动创建的 users-*.json。</summary>
    private static int PruneBackups(string dir, int keep)
    {
        var files = new List<FileInfo>();
        foreach (var p in Directory.GetFiles(dir, "auto-users-*.json"))
        {
            try { files.Add(new FileInfo(p)); }
            catch (Exception ex) { Log.Warn($"读取备份文件信息失败 {Path.GetFileName(p)}: {ex.Message}"); }
        }
        if (files.Count <= keep) return 0;

        // 文件名格式固定为 users-yyyyMMdd-HHmmss.json，字典序 == 时间序
        files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        var remove = files.Count - keep;
        var deleted = 0;
        for (var i = 0; i < remove; i++)
        {
            try
            {
                files[i].Delete();
                deleted++;
            }
            catch (Exception ex)
            {
                Log.Warn($"删除旧备份失败 {files[i].Name}: {ex.Message}");
            }
        }
        return deleted;
    }

    /// <summary>
    /// 清理过期版本缓存：只删 cache/version_*.json 里 MtimeUnix 早于 (now - N 天) 的文件。
    /// 优先用 Meta.ListCachedVersions()（Meta 自己管 id 白名单与目录），
    /// 拿不到 AppCtx 时退回直接扫描 cache 目录（两条路径都只碰 version_*.json）。
    /// </summary>
    private static (bool Ok, string Message) PruneCache()
    {
        try
        {
            int days;
            lock (Gate)
            {
                var t = Registry.FirstOrDefault(x => x.Id == "prune-cache");
                days = t is { PruneDays: > 0 } ? t.PruneDays : 30;
            }

            var cutoff = Now() - days * 86400L;
            var deleted = 0;
            long freed = 0;
            var failed = 0;

            foreach (var (cacheId, mtime, path) in ListCacheEntries())
            {
                if (mtime <= 0 || mtime > cutoff) continue;
                try
                {
                    var size = new FileInfo(path).Length;
                    File.Delete(path);
                    deleted++;
                    freed += size;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn($"删除过期版本缓存失败 {cacheId}: {ex.Message}");
                }
            }

            if (failed > 0)
                return (false, $"已清理 {deleted} 个（释放 {Shell.Bytes(freed)}），{failed} 个删除失败");

            if (deleted == 0)
                return (true, $"没有超过 {days} 天的版本缓存需要清理");

            return (true, $"已清理 {deleted} 个超过 {days} 天的版本缓存（释放 {Shell.Bytes(freed)}）");
        }
        catch (Exception ex)
        {
            Log.Error($"清理过期缓存失败: {ex}");
            return (false, "清理失败: " + ex.Message);
        }
    }

    /// <summary>取出待检查的缓存条目（id、修改时间、文件路径）。</summary>
    private static List<(string Id, long MtimeUnix, string Path)> ListCacheEntries()
    {
        var list = new List<(string, long, string)>();
        var dir = CacheDir;
        var app = _app;

        if (app is not null)
        {
            try
            {
                foreach (var e in app.Meta.ListCachedVersions())
                {
                    list.Add((e.Id, e.MtimeUnix, Path.Combine(dir, "version_" + e.Id + ".json")));
                }
                return list;
            }
            catch (Exception ex)
            {
                Log.Warn($"Meta.ListCachedVersions 失败，改为扫描 cache 目录: {ex.Message}");
                list.Clear();
            }
        }

        try
        {
            if (!Directory.Exists(dir)) return list;
            foreach (var p in Directory.GetFiles(dir, "version_*.json"))
            {
                var name = Path.GetFileName(p);
                var id = name.Length > "version_".Length + ".json".Length
                    ? name["version_".Length..^".json".Length]
                    : name;
                var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(p)).ToUnixTimeSeconds();
                list.Add((id, mtime, p));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"扫描 cache 目录失败: {ex.Message}");
        }
        return list;
    }

    /// <summary>
    /// 审计文件轮转：audit.jsonl 超过 8MB 时移动成 audit.jsonl.1（覆盖旧的 .1）。
    /// 文件不存在视为无需处理（ok），不算失败。
    /// </summary>
    private static (bool Ok, string Message) CompactAudit()
    {
        try
        {
            var path = AuditFile;
            if (!File.Exists(path)) return (true, "audit.jsonl 不存在，跳过");

            var size = new FileInfo(path).Length;
            if (size <= AuditRotateBytes)
                return (true, $"audit.jsonl 当前 {Shell.Bytes(size)}，未超过 {Shell.Bytes(AuditRotateBytes)}，无需轮转");

            var target = path + ".1";
            File.Move(path, target, true);
            return (true, $"audit.jsonl（{Shell.Bytes(size)}）已轮转为 {Path.GetFileName(target)}");
        }
        catch (Exception ex)
        {
            Log.Error($"审计文件轮转失败: {ex}");
            return (false, "轮转失败: " + ex.Message);
        }
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/tasks —— 任务清单 + 服务器当前时间。</summary>
    private static async Task ApiList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        EnsureLoaded();
        string body;
        lock (Gate)
        {
            body = Json.Ok(new
            {
                items = Registry.Select(t => Dto(t)).ToArray(),
                now = Now(),
            });
        }
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>任务对象的对外形状（字段名与页面/文档一致）。</summary>
    private static object Dto(TaskState t) => new
    {
        id = t.Id,
        title = t.Title,
        enabled = t.Enabled,
        intervalMinutes = t.IntervalMinutes,
        lastRunAt = t.LastRunAt,
        lastOk = t.LastOk,
        lastMessage = t.LastMessage,
        nextRunAt = t.NextRunAt,
        successCount = t.SuccessCount,
        failCount = t.FailCount,
        retention = new
        {
            days = t.PruneDays,
            maxFiles = t.Id == "backup-users" ? MaxBackups : 0,
        },
    };

    /// <summary>
    /// POST /api/v1/admin/tasks/config —— 体 {"id":"...","enabled":true,"intervalMinutes":1440}。
    /// 两个字段都可选：只给 enabled 就只改启用状态，只给 intervalMinutes 就只改间隔。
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
            if (mins < MinInterval || mins > MaxInterval)
            {
                await BadRequest(ctx, $"intervalMinutes 越界：必须在 {MinInterval}-{MaxInterval} 之间（当前 {mins}）");
                return;
            }
            interval = mins;
        }

        EnsureLoaded();

        var found = false;
        object? dto = null;
        lock (Gate)
        {
            var t = Registry.FirstOrDefault(x => x.Id == id);
            if (t is not null)
            {
                found = true;
                var now = Now();
                if (enabled.HasValue)
                {
                    t.Enabled = enabled.Value;
                    t.NextRunAt = t.Enabled ? now + t.IntervalMinutes * 60L : 0;
                }
                if (interval.HasValue)
                {
                    t.IntervalMinutes = interval.Value;
                    t.NextRunAt = t.Enabled ? now + t.IntervalMinutes * 60L : 0;
                }
                if (enabled.HasValue || interval.HasValue) SaveConfigLocked();
                dto = Dto(t);
            }
        }

        if (!found)
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"任务不存在: {id}"));
            return;
        }
        await Resp.Json(ctx, 200, Json.Ok(dto));
    }

    /// <summary>
    /// POST /api/v1/admin/tasks/run —— 体 {"id":"..."}，立即执行一次。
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

    /// <summary>GET /api/v1/admin/tasks/history?limit=50 —— 最近运行记录（最新在前）。</summary>
    private static async Task ApiHistoryHandler(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        EnsureLoaded();
        var limit = 50;
        var raw = ctx.Request.Query["limit"].ToString();
        if (raw.Length > 0 && int.TryParse(raw, out var n)) limit = Math.Clamp(n, 1, MaxHistory);

        string body;
        lock (Gate)
        {
            var take = Math.Min(limit, Runs.Count);
            var items = new object[take];
            for (var i = 0; i < take; i++)
            {
                var r = Runs[Runs.Count - 1 - i];   // 最新的排在前面
                items[i] = new { at = r.At, id = r.Id, ok = r.Ok, message = r.Message, ms = r.Ms };
            }
            body = Json.Ok(new { items });
        }
        await Resp.Json(ctx, 200, body);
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
  <h1>定时任务与自动备份</h1>
  <p class="muted small">这些任务只做本地文件维护，不访问外网：备份账号库、清理过期的版本缓存文件、检查审计日志是否需要轮转。</p>
  <p class="muted small">调度器每 30 秒轮询一次，只执行"已启用且已到点"的任务；配置保存在运行目录的 tasks.json（原子写入）。</p>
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
  <div class="small mt muted">最多保留最近 200 条（仅内存，重启后清空）。</div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------
    // 卡片由 renderCards 动态生建；任何来自服务端的文本都走 textContent，不用 innerHTML 拼数据。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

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

  function resultBadge(t){
    if (!t.lastRunAt) return el('span', 'badge', '尚未运行');
    return el('span', 'badge ' + (t.lastOk ? 'ok' : 'err'), t.lastOk ? '上次成功' : '上次失败');
  }

  /* 一张任务卡：kv 明细 + 立即运行 / 启用停用 / 调整间隔 */
  function cardOf(t){
    var card = el('div', 'card');

    var head = el('div', 'flex');
    head.appendChild(el('h2', 'grow', t.title || t.id));
    head.appendChild(el('span', 'badge ' + (t.enabled ? 'ok' : ''), t.enabled ? '启用' : '停用'));
    head.appendChild(resultBadge(t));
    card.appendChild(head);

    var kv = el('div', 'kv');
    kvRow(kv, '任务 id', t.id, 'mono');
    kvRow(kv, '间隔', String(t.intervalMinutes) + ' 分钟');
    kvRow(kv, '上次运行', t.lastRunAt ? fmtTime(t.lastRunAt) : '从未运行');
    kvRow(kv, '上次结果', t.lastRunAt ? (t.lastOk ? '成功' : '失败') + '：' + (t.lastMessage || '(无消息)') : '-');
    kvRow(kv, '下次预计运行', (t.enabled && t.nextRunAt) ? fmtTime(t.nextRunAt) : '未排程（已停用）');
    kvRow(kv, '累计成功', String(t.successCount));
    kvRow(kv, '累计失败', String(t.failCount));
    card.appendChild(kv);

    var tb = el('div', 'toolbar');
    var runBtn = button('立即运行', 'primary');
    var tgBtn = button(t.enabled ? '停用' : '启用');

    var inp = document.createElement('input');
    inp.type = 'number';
    inp.min = '5';
    inp.max = '10080';
    inp.step = '1';
    inp.value = String(t.intervalMinutes);
    inp.style.width = '110px';
    inp.title = '间隔分钟数（5-10080）';

    var saveBtn = button('保存间隔');

    runBtn.onclick = function(){ runTask(t.id, runBtn); };
    tgBtn.onclick = function(){
      tgBtn.disabled = true;
      api('/api/v1/admin/tasks/config', {id: t.id, enabled: !t.enabled}).then(function(j){
        tgBtn.disabled = false;
        if (!j) return;
        if (!j.ok) { setMsg('修改启用状态失败：' + errText(j), 'err'); return; }
        setMsg((t.enabled ? '已停用 ' : '已启用 ') + (t.title || t.id), 'ok');
        load(true);
      });
    };
    saveBtn.onclick = function(){
      var v = parseInt(inp.value, 10);
      if (!isFinite(v) || String(v) !== String(inp.value).trim()) { setMsg('间隔必须是整数分钟', 'err'); return; }
      if (v < 5 || v > 10080) { setMsg('间隔必须在 5-10080 分钟之间', 'err'); return; }
      saveBtn.disabled = true;
      api('/api/v1/admin/tasks/config', {id: t.id, intervalMinutes: v}).then(function(j){
        saveBtn.disabled = false;
        if (!j) return;
        if (!j.ok) { setMsg('保存间隔失败：' + errText(j), 'err'); return; }
        setMsg((t.title || t.id) + ' 的间隔已改为 ' + v + ' 分钟', 'ok');
        load(true);
      });
    };

    tb.appendChild(runBtn);
    tb.appendChild(tgBtn);
    tb.appendChild(el('span', 'grow'));
    tb.appendChild(el('span', 'small muted', '间隔（分钟，5-10080）'));
    tb.appendChild(inp);
    tb.appendChild(saveBtn);
    card.appendChild(tb);

    return card;
  }

  function renderCards(list){
    cards.textContent = '';
    if (!list.length) {
      var c = el('div', 'card');
      var e = el('div', 'empty', '没有可显示的任务（服务端 tasks.json 可能已被改坏，重启后会恢复默认）');
      c.appendChild(e);
      cards.appendChild(c);
      return;
    }
    for (var i = 0; i < list.length; i++) cards.appendChild(cardOf(list[i]));
  }

  function runTask(id, btn){
    if (!atoken) { setMsg('尚未登录管理台，无法运行任务', 'err'); return; }
    btn.disabled = true;
    setMsg('正在运行 ' + id + ' …');
    api('/api/v1/admin/tasks/run', {id: id}).then(function(j){
      btn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('运行失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      setMsg((d.ok ? '任务成功' : '任务失败') + '：' + (d.message || '(无消息)') +
        '（耗时 ' + (Number(d.ms) || 0) + 'ms）', d.ok ? 'ok' : 'err');
      load(true);
    });
  }

  function loadHistory(){
    api('/api/v1/admin/tasks/history?limit=10').then(function(j){
      if (!j || !j.ok) return;
      var list = (j.data && j.data.items) || [];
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
    });
  }

  /* silent=true 时不覆盖调用方刚设置的结果消息 */
  function load(silent){
    return api('/api/v1/admin/tasks').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      var list = d.items || [];
      renderCards(list);
      if (!silent) {
        var on = 0;
        for (var i = 0; i < list.length; i++) if (list[i].enabled) on++;
        setMsg('共 ' + list.length + ' 个任务，已启用 ' + on + ' 个。');
      }
      loadHistory();
    });
  }

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    renderCards([]);
    hempty.classList.remove('hidden');
  }
})();
""";
}
