// TasksFeature.cs —— 定时任务：账号库自动备份 / 清理过期版本缓存 / 审计文件轮转检查。
// 30s 轮询调度（经 Task.System 登记）；配置 tasks.json；自动备份前缀 auto-users- 保留 30 份。
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

internal sealed class TasksFeature
{
    private const string PagePath = "/admin/tasks";
    private const string ApiPath = "/api/v1/admin/tasks";
    private const string ApiConfig = "/api/v1/admin/tasks/config";
    private const string ApiRun = "/api/v1/admin/tasks/run";
    private const string ApiHistory = "/api/v1/admin/tasks/history";
    private const string ConfigFile = "tasks.json";

    private const int MinInterval = 5;
    private const int MaxInterval = 10080;
    private const int MaxBackups = 30;
    private const long AuditRotateBytes = 1536L * 1024;
    private const int MaxHistory = 200;
    private const int TickSeconds = 30;
    private const int MaxMessage = 200;

    private readonly IPluginContext _ctx;
    private readonly object _gate = new();
    private readonly object _runGate = new();
    private readonly List<TaskState> _registry = new();
    private readonly List<RunRecord> _runs = new();
    private bool _loaded;
    private int _tickBusy;

    internal TasksFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        EnsureLoaded();
        _ctx.Nav("运维", PagePath, "定时任务");
        _ctx.Page(PagePath, "tasks.html");
        _ctx.Route("GET", ApiPath, ApiList);
        _ctx.Route("POST", ApiConfig, ApiConfigHandler);
        _ctx.Route("POST", ApiRun, ApiRunHandler);
        _ctx.Route("GET", ApiHistory, ApiHistoryHandler);
        OpsCommon.ScheduleEvery(_ctx, "ops-tasks-tick", TickSeconds, Tick);
    }

    private sealed class TaskState
    {
        internal string Id = "";
        internal string Title = "";
        internal bool Enabled;
        internal int IntervalMinutes;
        internal int PruneDays;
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

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            var now = Now();
            _registry.Clear();
            _registry.Add(new TaskState { Id = "backup-users", Title = "账号库自动备份", Enabled = true, IntervalMinutes = 1440, NextRunAt = now + 1440 * 60L });
            _registry.Add(new TaskState { Id = "prune-cache", Title = "清理过期版本缓存", Enabled = false, IntervalMinutes = 10080, PruneDays = 30, NextRunAt = 0 });
            _registry.Add(new TaskState { Id = "compact-audit", Title = "审计文件轮转检查", Enabled = true, IntervalMinutes = 60, NextRunAt = now + 60 * 60L });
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
                if (OpsCommon.TryInt(el, "pruneDays", out var days)) t.PruneDays = Math.Clamp(days, 1, 365);
                t.NextRunAt = t.Enabled ? Now() + t.IntervalMinutes * 60L : 0;
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("tasks.json 读取失败，使用默认任务配置: " + ex.Message);
        }
    }

    private void SaveConfigLocked()
    {
        try
        {
            var payload = OpsCommon.ToJson(new
            {
                version = 1,
                items = _registry.Select(t => new { id = t.Id, enabled = t.Enabled, intervalMinutes = t.IntervalMinutes, pruneDays = t.PruneDays }).ToArray(),
                savedAt = Now(),
            });
            if (OpsCommon.StoreWriteText(_ctx, ConfigFile, payload)) return;
            _ctx.Log?.Warn("tasks.json 写入失败");
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("tasks.json 写入失败: " + ex.Message);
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
                    if (t is not null)
                        t.NextRunAt = t.Enabled ? Now() + t.IntervalMinutes * 60L : 0;
                }
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error("定时任务调度异常: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _tickBusy, 0);
        }
    }

    /// <summary>执行一个任务；返回 (成功, 消息, 毫秒)。同一时刻只允许一个任务在跑。</summary>
    private (bool Ok, string Message, long Ms) Execute(string id)
    {
        lock (_runGate)
        {
            var sw = Stopwatch.StartNew();
            string message;
            bool ok;
            try
            {
                ok = id switch
                {
                    "backup-users" => RunBackup(out message),
                    "prune-cache" => RunPruneCache(out message),
                    "compact-audit" => RunCompactAudit(out message),
                    _ => Fail(out message, "未知任务: " + id),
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
            if (ok) _ctx.Log?.Info("任务 " + id + " 完成: " + message);
            else _ctx.Log?.Warn("任务 " + id + " 失败: " + message);
            return (ok, message, sw.ElapsedMilliseconds);
        }
    }

    private static bool Fail(out string message, string text)
    {
        message = text;
        return false;
    }

    private bool RunBackup(out string message)
    {
        var users = OpsCommon.StoreReadText(_ctx, "users.json");
        if (string.IsNullOrEmpty(users))
        {
            return Fail(out message, "users.json 不存在或为空，跳过自动备份");
        }
        Directory.CreateDirectory(OpsCommon.DataPath("backups"));
        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = "backups/auto-users-" + stamp + ".json";
        var target = OpsCommon.DataPath(name);
        var n = 2;
        while (File.Exists(target) && n < 100)
        {
            name = "backups/auto-users-" + stamp + "-" + n.ToString(CultureInfo.InvariantCulture) + ".json";
            target = OpsCommon.DataPath(name);
            n++;
        }
        if (!OpsCommon.StoreWriteText(_ctx, name, users))
        {
            return Fail(out message, "写入自动备份失败: " + name);
        }
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow);

        var autos = OpsCommon.StoreList(_ctx, "backups", "auto-users-*.json")
            .Select(f => Path.GetFileName(f) ?? f)
            .Where(f => f.StartsWith("auto-users-", StringComparison.OrdinalIgnoreCase))
            .Select(f => new { Name = f, Time = OpsCommon.LastWriteUtc("backups/" + f) })
            .OrderByDescending(x => x.Time)
            .ThenByDescending(x => x.Name, StringComparer.Ordinal)
            .ToList();
        var deleted = 0;
        foreach (var old in autos.Skip(MaxBackups))
        {
            if (OpsCommon.StoreDelete(_ctx, "backups/" + old.Name)) deleted++;
        }
        message = "已备份 " + users.Length + " 字节到 " + name + "；自动备份共 " + Math.Min(autos.Count, MaxBackups) + " 份" + (deleted > 0 ? "（清理旧备份 " + deleted + " 份）" : "");
        return true;
    }

    private bool RunPruneCache(out string message)
    {
        int days;
        lock (_gate)
        {
            var t = _registry.FirstOrDefault(x => x.Id == "prune-cache");
            days = t?.PruneDays ?? 30;
        }
        var cutoff = DateTime.UtcNow.AddDays(-days);
        var files = OpsCommon.StoreList(_ctx, "cache", "version_*.json")
            .Select(f => Path.GetFileName(f) ?? f)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var deleted = 0;
        foreach (var f in files)
        {
            var mtime = OpsCommon.LastWriteUtc("cache/" + f);
            if (mtime == DateTime.MinValue || mtime >= cutoff) continue;
            if (OpsCommon.StoreDelete(_ctx, "cache/" + f)) deleted++;
        }
        message = deleted > 0
            ? "已清理 " + deleted + " 个超过 " + days + " 天的版本缓存文件（共扫描 " + files.Count + " 个）"
            : "没有超过 " + days + " 天的版本缓存文件（共扫描 " + files.Count + " 个）";
        return true;
    }

    private bool RunCompactAudit(out string message)
    {
        var audit = OpsCommon.DataPath("audit.jsonl");
        long size;
        try { size = new FileInfo(audit).Exists ? new FileInfo(audit).Length : 0; }
        catch { size = 0; }
        if (size < AuditRotateBytes)
        {
            message = "审计文件 " + (size / 1024) + "KB，未达轮转阈值 " + (AuditRotateBytes / 1024) + "KB";
            return true;
        }
        var bytes = OpsCommon.StoreReadBytes(_ctx, "audit.jsonl");
        if (bytes is null || bytes.Length == 0)
        {
            return Fail(out message, "读取 audit.jsonl 失败，跳过轮转");
        }
        if (!OpsCommon.StoreWriteBytes(_ctx, "audit.jsonl.1", bytes))
        {
            return Fail(out message, "写入 audit.jsonl.1 失败，保留原审计文件");
        }
        if (!OpsCommon.StoreDelete(_ctx, "audit.jsonl"))
        {
            return Fail(out message, "audit.jsonl.1 已写出，但删除原 audit.jsonl 失败（请手动检查）");
        }
        message = "审计文件 " + (size / 1024) + "KB 已轮转为 audit.jsonl.1";
        return true;
    }

    // ------------------------------ 接口 ------------------------------
    private async Task ApiList(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        EnsureLoaded();
        object[] items;
        lock (_gate) items = _registry.Select(Dto).ToArray();
        await req.WriteOkAsync(new { items, now = Now() });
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
        int? pruneDays = null;
        if (body.TryGetProperty("pruneDays", out var pdEl))
        {
            if (pdEl.ValueKind != JsonValueKind.Number || !pdEl.TryGetInt32(out var pv) || pv < 1 || pv > 365)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "pruneDays 需在 1-365 之间", 400);
                return;
            }
            pruneDays = pv;
        }

        EnsureLoaded();
        object dto;
        lock (_gate)
        {
            var task = _registry.FirstOrDefault(t => t.Id == id);
            if (task is null)
            {
                dto = null;
            }
            else
            {
                if (enabled.HasValue) { task.Enabled = enabled.Value; task.NextRunAt = task.Enabled ? Now() + task.IntervalMinutes * 60L : 0; }
                if (interval.HasValue) { task.IntervalMinutes = interval.Value; task.NextRunAt = task.Enabled ? Now() + task.IntervalMinutes * 60L : 0; }
                if (pruneDays.HasValue) task.PruneDays = pruneDays.Value;
                if (enabled.HasValue || interval.HasValue || pruneDays.HasValue) SaveConfigLocked();
                dto = Dto(task);
            }
        }
        if (dto is null)
        {
            await req.WriteErrorAsync("NOT_FOUND", "任务不存在: " + id, 404);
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

    private async Task ApiHistoryHandler(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        EnsureLoaded();
        var limit = 50;
        var raw = OpsCommon.Query(req, "limit");
        if (raw.Length > 0 && int.TryParse(raw, out var n)) limit = Math.Clamp(n, 1, MaxHistory);
        object[] items;
        lock (_gate)
        {
            var take = Math.Min(limit, _runs.Count);
            items = new object[take];
            for (var i = 0; i < take; i++)
            {
                var r = _runs[_runs.Count - 1 - i];
                items[i] = new { at = r.At, id = r.Id, ok = r.Ok, message = r.Message, ms = r.Ms };
            }
        }
        await req.WriteOkAsync(new { items });
    }

    private object Dto(TaskState t) => new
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
        retention = new { days = t.PruneDays, maxFiles = t.Id == "backup-users" ? MaxBackups : 0 },
    };
}
