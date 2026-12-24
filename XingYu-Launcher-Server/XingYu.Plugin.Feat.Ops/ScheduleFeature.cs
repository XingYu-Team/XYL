// ScheduleFeature.cs —— 维护计划：清理删号快照 / 清理孤儿皮肤 / 清理残留 .tmp（独立于 tasks 的调度器与配置）。
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

internal sealed class ScheduleFeature
{
    private const string PagePath = "/admin/schedule";
    private const string ApiPath = "/api/v1/admin/schedule";
    private const string ApiConfig = "/api/v1/admin/schedule/config";
    private const string ApiRun = "/api/v1/admin/schedule/run";
    private const string ConfigFile = "schedule.json";

    private const string TaskTrash = "prune-trash";
    private const string TaskSkins = "prune-skins";
    private const string TaskTmp = "sweep-tmp";

    private const int MinInterval = 5;
    private const int MaxInterval = 10080;
    private const int TrashMinDays = 1;
    private const int TrashMaxDays = 365;
    private const int TrashDefaultDays = 30;
    private const int TmpMinHours = 1;
    private const int TmpMaxHours = 720;
    private const int TmpDefaultHours = 24;
    private const int MaxHistory = 50;
    private const int TickSeconds = 30;
    private const int MaxMessage = 200;

    private readonly IPluginContext _ctx;
    private readonly object _gate = new();
    private readonly object _runGate = new();
    private readonly List<ScheduleTask> _registry = new();
    private readonly List<RunRecord> _runs = new();
    private bool _loaded;
    private int _tickBusy;

    internal ScheduleFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        EnsureLoaded();
        _ctx.Nav("运维", PagePath, "维护计划");
        _ctx.Page(PagePath, "schedule.html");
        _ctx.Route("GET", ApiPath, ApiList);
        _ctx.Route("POST", ApiConfig, ApiConfigHandler);
        _ctx.Route("POST", ApiRun, ApiRunHandler);
        OpsCommon.ScheduleEvery(_ctx, "ops-schedule-tick", TickSeconds, Tick);
    }

    private sealed class ScheduleTask
    {
        internal string Id = "";
        internal string Name = "";
        internal string Scope = "";
        internal bool Enabled;
        internal int IntervalMinutes;
        internal int Param;
        internal long LastRunAt;
        internal bool LastOk;
        internal string LastMessage = "";
        internal long NextRunAt;
        internal int SuccessCount;
        internal int FailCount;
    }

    private sealed class RunRecord
    {
        internal long At;
        internal string Id = "";
        internal bool Ok;
        internal string Message = "";
        internal long Ms;
    }

    private static long Now() => OpsCommon.Now();

    private static bool HasParam(string id) => id == TaskTrash || id == TaskTmp;

    private static (int Min, int Max) ParamRange(string id) => id switch
    {
        TaskTrash => (TrashMinDays, TrashMaxDays),
        TaskTmp => (TmpMinHours, TmpMaxHours),
        _ => (0, 0),
    };

    private static string ParamName(string id) => id switch
    {
        TaskTrash => "保留天数",
        TaskTmp => "保留小时数",
        _ => "参数",
    };

    private static string ParamUnit(string id) => id switch
    {
        TaskTrash => "天",
        TaskTmp => "小时",
        _ => "",
    };

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            _registry.Clear();
            _registry.Add(new ScheduleTask
            {
                Id = TaskTrash, Name = "清理删号快照",
                Scope = "运行目录 trash/ 下的 users-*.json（只删修改时间早于保留天数的快照）",
                Enabled = false, IntervalMinutes = 1440, Param = TrashDefaultDays, NextRunAt = 0,
            });
            _registry.Add(new ScheduleTask
            {
                Id = TaskSkins, Name = "清理孤儿皮肤",
                Scope = "skins.json 里有、账号库 users.json 里已不存在的皮肤（经 SkinStore 删除）",
                Enabled = false, IntervalMinutes = 1440, Param = 0, NextRunAt = 0,
            });
            _registry.Add(new ScheduleTask
            {
                Id = TaskTmp, Name = "清理残留临时文件",
                Scope = "运行目录根下修改时间早于保留小时数的 *.tmp（不递归）",
                Enabled = false, IntervalMinutes = 1440, Param = TmpDefaultHours, NextRunAt = 0,
            });
            LoadConfigLocked();
        }
    }

    private void LoadConfigLocked()
    {
        try
        {
            if (!OpsCommon.StoreExists(_ctx, ConfigFile)) return;
            var root = OpsCommon.ParseObject(OpsCommon.StoreReadText(_ctx, ConfigFile));
            if (root is null) return;
            if (!root.Value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
            foreach (var el in items.EnumerateArray())
            {
                var id = OpsCommon.GetString(el, "id");
                var t = _registry.FirstOrDefault(x => x.Id == id);
                if (t is null) continue;
                if (OpsCommon.TryBool(el, "enabled", out var enabled)) t.Enabled = enabled;
                if (OpsCommon.TryInt(el, "intervalMinutes", out var interval)) t.IntervalMinutes = Math.Clamp(interval, MinInterval, MaxInterval);
                if (OpsCommon.TryInt(el, "param", out var param))
                {
                    var (lo, hi) = ParamRange(id);
                    t.Param = HasParam(id) ? Math.Clamp(param, lo, hi) : 0;
                }
                t.NextRunAt = t.Enabled ? Now() + t.IntervalMinutes * 60L : 0;
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("schedule.json 读取失败，使用默认计划配置: " + ex.Message);
        }
    }

    private void SaveConfigLocked()
    {
        try
        {
            var payload = OpsCommon.ToJson(new
            {
                version = 1,
                items = _registry.Select(t => new { id = t.Id, enabled = t.Enabled, intervalMinutes = t.IntervalMinutes, param = t.Param }).ToArray(),
                savedAt = Now(),
            });
            if (OpsCommon.StoreWriteText(_ctx, ConfigFile, payload)) return;
            _ctx.Log?.Warn("schedule.json 写入失败");
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("schedule.json 写入失败: " + ex.Message);
        }
    }

    // ------------------------------ 调度 ------------------------------
    private void Tick()
    {
        if (Interlocked.Exchange(ref _tickBusy, 1) == 1) return;
        try
        {
            var now = Now();
            List<string> due;
            lock (_gate)
            {
                due = _registry.Where(t => t.Enabled && t.NextRunAt > 0 && t.NextRunAt <= now).Select(t => t.Id).ToList();
            }
            foreach (var id in due)
            {
                Execute(id);
                lock (_gate)
                {
                    var t = _registry.FirstOrDefault(x => x.Id == id);
                    if (t is not null) t.NextRunAt = t.Enabled ? Now() + t.IntervalMinutes * 60L : 0;
                }
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error("维护计划调度异常: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _tickBusy, 0);
        }
    }

    private (bool Ok, string Message, long Ms) Execute(string id)
    {
        lock (_runGate)
        {
            var sw = Stopwatch.StartNew();
            int param;
            lock (_gate) param = _registry.FirstOrDefault(x => x.Id == id)?.Param ?? 0;
            string message;
            bool ok;
            try
            {
                ok = id switch
                {
                    TaskTrash => RunPruneTrash(param, out message),
                    TaskSkins => RunPruneSkins(out message),
                    TaskTmp => RunSweepTmp(param, out message),
                    _ => Fail(out message, "未知计划任务: " + id),
                };
            }
            catch (Exception ex)
            {
                ok = Fail(out message, ex.Message);
            }
            sw.Stop();
            message = OpsCommon.Clip(message, MaxMessage);
            var now = Now();
            lock (_gate)
            {
                var t = _registry.FirstOrDefault(x => x.Id == id);
                if (t is not null)
                {
                    t.LastRunAt = now;
                    t.LastOk = ok;
                    t.LastMessage = message;
                    if (ok) t.SuccessCount++; else t.FailCount++;
                    t.NextRunAt = t.Enabled ? now + t.IntervalMinutes * 60L : 0;
                }
                _runs.Add(new RunRecord { At = now, Id = id, Ok = ok, Message = message, Ms = sw.ElapsedMilliseconds });
                while (_runs.Count > MaxHistory) _runs.RemoveAt(0);
            }
            if (ok) _ctx.Log?.Info("维护计划 " + id + " 完成: " + message);
            else _ctx.Log?.Warn("维护计划 " + id + " 失败: " + message);
            return (ok, message, sw.ElapsedMilliseconds);
        }
    }

    private static bool Fail(out string message, string text)
    {
        message = text;
        return false;
    }

    private bool RunPruneTrash(int days, out string message)
    {
        days = Math.Clamp(days, TrashMinDays, TrashMaxDays);
        var cutoff = DateTime.UtcNow.AddDays(-days);
        var files = OpsCommon.StoreList(_ctx, "trash", "users-*.json")
            .Select(f => Path.GetFileName(f) ?? f)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var deleted = 0;
        foreach (var f in files)
        {
            var mtime = OpsCommon.LastWriteUtc("trash/" + f);
            if (mtime == DateTime.MinValue || mtime >= cutoff) continue;
            if (OpsCommon.StoreDelete(_ctx, "trash/" + f)) deleted++;
        }
        message = deleted > 0
            ? "已删除 " + deleted + " 个超过 " + days + " 天的删号快照（共扫描 " + files.Count + " 个）"
            : "没有超过 " + days + " 天的删号快照（共扫描 " + files.Count + " 个）";
        return true;
    }

    /// <summary>孤儿皮肤：ISkinStore 有、IAccountStore 已无该用户名；删除经 ISkinStore.Delete(uuid)。</summary>
    private bool RunPruneSkins(out string message)
    {
        ISkinStore skinStore;
        IAccountStore accounts;
        try
        {
            skinStore = _ctx.Resolve<ISkinStore>();
            accounts = _ctx.Resolve<IAccountStore>();
        }
        catch (Exception ex)
        {
            return Fail(out message, "无法取得 SkinStore/AccountStore 服务，跳过孤儿皮肤清理: " + ex.Message);
        }
        if (skinStore == null || accounts == null) return Fail(out message, "SkinStore/AccountStore 服务不可用，跳过孤儿皮肤清理");

        var skins = skinStore.List() ?? Array.Empty<SkinInfo>();
        var users = new HashSet<string>(
            (accounts.ListUsers() ?? Array.Empty<UserSummary>()).Select(u => u.Username),
            StringComparer.Ordinal);
        if (users.Count == 0 && OpsCommon.StoreExists(_ctx, "users.json"))
            return Fail(out message, "账号库为空或尚未加载，跳过孤儿皮肤清理（避免误删）");

        var orphans = skins.Where(s => !string.IsNullOrEmpty(s.Uuid) && !users.Contains(s.Username)).ToList();
        if (orphans.Count == 0)
        {
            message = "没有孤儿皮肤（账号 " + users.Count + " 个，皮肤 " + skins.Count + " 个）";
            return true;
        }
        var deleted = 0;
        foreach (var s in orphans)
        {
            try { if (skinStore.Delete(s.Uuid)) deleted++; }
            catch (Exception ex) { _ctx.Log?.Warn("删除孤儿皮肤失败 " + s.Username + ": " + ex.Message); }
        }
        message = "已删除 " + deleted + "/" + orphans.Count + " 个孤儿皮肤";
        return true;
    }

    private HashSet<string> ReadUsernames()
    {
        try
        {
            if (!OpsCommon.StoreExists(_ctx, "users.json")) return null;
            var root = OpsCommon.ParseObject(OpsCommon.StoreReadText(_ctx, "users.json"));
            if (root is null) return null;
            if (!root.Value.TryGetProperty("users", out var usersEl) || usersEl.ValueKind != JsonValueKind.Object) return null;
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in usersEl.EnumerateObject()) set.Add(p.Name);
            return set;
        }
        catch
        {
            return null;
        }
    }

    private List<string> ReadSkinNames()
    {
        try
        {
            if (!OpsCommon.StoreExists(_ctx, "skins.json")) return new List<string>();
            var root = OpsCommon.ParseObject(OpsCommon.StoreReadText(_ctx, "skins.json"));
            if (root is null) return null;
            var list = new List<string>();
            foreach (var p in root.Value.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object) list.Add(p.Name);
            return list;
        }
        catch
        {
            return null;
        }
    }

    private bool RunSweepTmp(int hours, out string message)
    {
        hours = Math.Clamp(hours, TmpMinHours, TmpMaxHours);
        var cutoff = DateTime.UtcNow.AddHours(-hours);
        var files = OpsCommon.StoreList(_ctx, "", "*.tmp")
            .Select(f => Path.GetFileName(f) ?? f)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => !string.Equals(f, "schedule.json.tmp", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(f, "tasks.json.tmp", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var deleted = 0;
        foreach (var f in files)
        {
            var mtime = OpsCommon.LastWriteUtc(f);
            if (mtime == DateTime.MinValue || mtime >= cutoff) continue;
            if (OpsCommon.StoreDelete(_ctx, f)) deleted++;
        }
        message = deleted > 0
            ? "已删除 " + deleted + " 个超过 " + hours + " 小时的残留临时文件（共扫描 " + files.Count + " 个）"
            : "没有超过 " + hours + " 小时的残留临时文件（共扫描 " + files.Count + " 个）";
        return true;
    }

    // ------------------------------ 接口 ------------------------------
    private async Task ApiList(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        EnsureLoaded();
        object[] items, history;
        lock (_gate)
        {
            items = _registry.Select(Dto).ToArray();
            var take = Math.Min(50, _runs.Count);
            history = new object[take];
            for (var i = 0; i < take; i++)
            {
                var r = _runs[_runs.Count - 1 - i];
                history[i] = new { at = r.At, id = r.Id, ok = r.Ok, message = r.Message, ms = r.Ms };
            }
        }
        await req.WriteOkAsync(new { now = Now(), items, history });
    }

    private async Task ApiConfigHandler(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        var root = OpsCommon.ParseObject(req.BodyText);
        if (root is null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var body = root.Value;
        if (!OpsCommon.TryString(body, "id", out var rawId) || rawId.Trim().Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 id", 400);
            return;
        }
        var id = rawId.Trim();
        bool? enabled = null;
        if (body.TryGetProperty("enabled", out var enabledEl))
        {
            if (enabledEl.ValueKind == JsonValueKind.True) enabled = true;
            else if (enabledEl.ValueKind == JsonValueKind.False) enabled = false;
            else { await req.WriteErrorAsync("BAD_REQUEST", "enabled 必须是布尔值", 400); return; }
        }
        int? interval = null;
        if (body.TryGetProperty("intervalMinutes", out var intervalEl))
        {
            if (intervalEl.ValueKind != JsonValueKind.Number || !intervalEl.TryGetInt32(out var iv))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "intervalMinutes 必须是整数", 400);
                return;
            }
            if (iv < MinInterval || iv > MaxInterval)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "intervalMinutes 越界：必须在 " + MinInterval + "-" + MaxInterval + " 之间（当前 " + iv + "）", 400);
                return;
            }
            interval = iv;
        }
        int? param = null;
        if (body.TryGetProperty("param", out var paramEl))
        {
            if (paramEl.ValueKind != JsonValueKind.Number || !paramEl.TryGetInt32(out var pv))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "param 必须是整数", 400);
                return;
            }
            param = pv;
        }

        EnsureLoaded();
        object dto = null;
        string error = null;
        int errorStatus = 400;
        lock (_gate)
        {
            var task = _registry.FirstOrDefault(t => t.Id == id);
            if (task is null)
            {
                error = "任务不存在: " + id;
                errorStatus = 404;
            }
            else
            {
                if (param.HasValue)
                {
                    if (!HasParam(id))
                    {
                        error = "任务 " + id + " 不接受参数";
                    }
                    else
                    {
                        var (lo, hi) = ParamRange(id);
                        if (param.Value < lo || param.Value > hi)
                            error = ParamName(id) + " 越界：" + id + " 的 " + ParamName(id) + " 必须在 " + lo + "-" + hi + " " + ParamUnit(id) + "之间（当前 " + param.Value + "）";
                    }
                }
                if (error is null)
                {
                    if (enabled.HasValue) { task.Enabled = enabled.Value; task.NextRunAt = task.Enabled ? Now() + task.IntervalMinutes * 60L : 0; }
                    if (interval.HasValue) { task.IntervalMinutes = interval.Value; task.NextRunAt = task.Enabled ? Now() + task.IntervalMinutes * 60L : 0; }
                    if (param.HasValue) task.Param = param.Value;
                    if (enabled.HasValue || interval.HasValue || param.HasValue) SaveConfigLocked();
                    dto = Dto(task);
                }
            }
        }
        if (error is not null)
        {
            await req.WriteErrorAsync(errorStatus == 404 ? "NOT_FOUND" : "BAD_REQUEST", error, errorStatus);
            return;
        }
        await req.WriteOkAsync(dto);
    }

    private async Task ApiRunHandler(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        var root = OpsCommon.ParseObject(req.BodyText);
        if (root is null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        if (!OpsCommon.TryString(root.Value, "id", out var rawId) || rawId.Trim().Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 id", 400);
            return;
        }
        var id = rawId.Trim();
        EnsureLoaded();
        bool exists;
        lock (_gate) exists = _registry.Any(t => t.Id == id);
        if (!exists)
        {
            await req.WriteErrorAsync("NOT_FOUND", "任务不存在: " + id, 404);
            return;
        }
        var (doneOk, message, ms) = await Task.Run(() => Execute(id));
        await req.WriteOkAsync(new { id, ok = doneOk, message, ranAt = Now(), ms });
    }

    private object Dto(ScheduleTask t)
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
}
