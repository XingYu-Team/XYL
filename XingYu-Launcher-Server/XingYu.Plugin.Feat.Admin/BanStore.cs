// BanStore.cs —— bans.json 存储与判定（feat.admin 自持，经 Provide<IBanStore> 供 bansx/doctor 只读）。
// schema 沿用旧版：{"version":1,"bans":[{username,reason,bannedAt,expiresAt,byIp}]}；expiresAt=0 永久；过期惰性清理。
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class BanStore : IBanStore
{
    internal const int MaxReasonLength = BanRules.MaxReasonLength;
    internal const int MinDurationMinutes = BanRules.MinDurationMinutes;
    internal const int MaxDurationMinutes = BanRules.MaxDurationMinutes;
    private const string FileName = "bans.json";

    internal sealed class Row
    {
        public string Username { get; set; } = "";
        public string Reason { get; set; } = "";
        public long BannedAt { get; set; }
        public long ExpiresAt { get; set; }
        public string ByIp { get; set; } = "";
    }

    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public List<Row> Bans { get; set; } = new();
    }

    private readonly IStore _store;
    private readonly ILog _log;
    private readonly object _gate = new();
    private List<Row> _items = new();
    private bool _loaded;

    internal BanStore(IStore store, ILog log)
    {
        _store = store;
        _log = log;
    }

    private static BanEntry ToEntry(Row row) => new()
    {
        Username = row.Username,
        Reason = row.Reason,
        ExpiresAt = row.ExpiresAt <= 0 ? null : DateTimeOffset.FromUnixTimeSeconds(row.ExpiresAt),
        CreatedAt = row.BannedAt <= 0 ? null : DateTimeOffset.FromUnixTimeSeconds(row.BannedAt),
        ByIp = row.ByIp ?? "",
    };

    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var text = AdminCommon.StoreRead(_store, FileName);
                if (string.IsNullOrWhiteSpace(text)) return;
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("bans", out var arr) || arr.ValueKind != JsonValueKind.Array)
                {
                    _log?.Warn("bans.json 结构不符合预期（缺少 bans 数组），按空封禁表处理");
                    return;
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var username = (AdminCommon.GetString(el, "username") ?? "").Trim();
                    if (username.Length == 0 || username.Length > 64) continue;
                    if (!seen.Add(username)) continue;
                    var reason = (AdminCommon.GetString(el, "reason") ?? "").Trim();
                    if (reason.Length > MaxReasonLength) reason = reason.Substring(0, MaxReasonLength);
                    long bannedAt = el.TryGetProperty("bannedAt", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var bv) ? bv : 0;
                    long expiresAt = el.TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var ev) ? ev : 0;
                    var byIp = (AdminCommon.GetString(el, "byIp") ?? "").Trim();
                    _items.Add(new Row { Username = username, Reason = reason, BannedAt = bannedAt, ExpiresAt = expiresAt, ByIp = byIp });
                }
                _log?.Info("已加载封禁 " + _items.Count + " 条");
            }
            catch (Exception ex)
            {
                _log?.Error("bans.json 加载失败（按空封禁表处理）: " + ex.Message);
                _items = new List<Row>();
            }
        }
    }

    private bool SaveLocked()
    {
        try
        {
            var sorted = _items.OrderBy(e => e.BannedAt).ThenBy(e => e.Username, StringComparer.Ordinal).ToList();
            var json = AdminCommon.ToJson(new FileModel { Version = 1, Bans = sorted });
            if (!AdminCommon.StoreWrite(_store, FileName, json))
            {
                _log?.Error("写入 bans.json 失败");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _log?.Error("写入 bans.json 失败: " + ex.Message);
            return false;
        }
    }

    internal static bool IsExpired(Row row, long now) => row.ExpiresAt > 0 && row.ExpiresAt <= now;
    internal static long RemainingSec(Row row, long now) => row.ExpiresAt <= 0 ? 0 : Math.Max(0, row.ExpiresAt - now);

    private void PruneLocked()
    {
        if (_items.Count == 0) return;
        var now = AdminCommon.NowSec();
        var alive = _items.Where(e => !IsExpired(e, now)).ToList();
        var removed = _items.Count - alive.Count;
        if (removed <= 0) return;
        var backup = _items;
        _items = alive;
        if (SaveLocked())
        {
            _log?.Info("封禁表已清理 " + removed + " 条过期记录");
            return;
        }
        _items = backup;
        _log?.Warn("封禁表有 " + removed + " 条过期记录未能落盘清理（保留内存，下次再试）");
    }

    /// <summary>当前生效封禁条目（内部 Row 形式，供 admin 接口/钩子使用）。</summary>
    internal Row FindActiveRow(string username)
    {
        EnsureLoaded();
        lock (_gate)
        {
            PruneLocked();
            var now = AdminCommon.NowSec();
            foreach (var row in _items)
            {
                if (string.Equals(row.Username, username, StringComparison.Ordinal) && !IsExpired(row, now)) return row;
            }
            return null;
        }
    }

    internal List<Row> Snapshot(out int expiredCount)
    {
        EnsureLoaded();
        lock (_gate)
        {
            PruneLocked();
            var now = AdminCommon.NowSec();
            expiredCount = _items.Count(e => IsExpired(e, now));
            return _items.OrderByDescending(e => e.BannedAt).ThenBy(e => e.Username, StringComparer.Ordinal).ToList();
        }
    }

    // ------------------------------ IBanStore 公开成员（供 bansx/doctor/admin 共用） ------------------------------

    public IReadOnlyList<BanEntry> List()
    {
        var rows = Snapshot(out _);
        var now = AdminCommon.NowSec();
        var result = new List<BanEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (IsExpired(row, now)) continue;
            result.Add(ToEntry(row));
        }
        return result;
    }

    public bool IsBanned(string username) => FindActiveRow(username) != null;

    public BanEntry? FindActive(string username)
    {
        var row = FindActiveRow(username);
        return row == null ? null : ToEntry(row);
    }

    public void Ban(string username, string reason, DateTimeOffset? expiresAt)
    {
        var now = AdminCommon.NowSec();
        var exp = expiresAt.HasValue ? expiresAt.Value.ToUnixTimeSeconds() : 0L;
        EnsureLoaded();
        lock (_gate)
        {
            PruneLocked();
            var next = _items.Where(old => !string.Equals(old.Username, username, StringComparison.Ordinal)).ToList();
            next.Add(new Row { Username = username ?? "", Reason = reason ?? "", BannedAt = now, ExpiresAt = exp, ByIp = "" });
            var backup = _items;
            _items = next;
            if (!SaveLocked()) _items = backup;
        }
    }

    public bool Unban(string username)
    {
        EnsureLoaded();
        lock (_gate)
        {
            PruneLocked();
            if (!_items.Any(e => string.Equals(e.Username, username, StringComparison.Ordinal))) return false;
            var next = _items.Where(e => !string.Equals(e.Username, username, StringComparison.Ordinal)).ToList();
            var backup = _items;
            _items = next;
            if (!SaveLocked())
            {
                _items = backup;
                return false;
            }
            return true;
        }
    }

    public bool TryAdd(string username, string reason, int durationMinutes, string byIp, out BanEntry? entry, out string error)
    {
        error = "";
        entry = null;
        EnsureLoaded();
        lock (_gate)
        {
            PruneLocked();
            var now = AdminCommon.NowSec();
            var expiresAt = durationMinutes <= 0 ? 0L : now + durationMinutes * 60L;
            var row = new Row { Username = username, Reason = reason, BannedAt = now, ExpiresAt = expiresAt, ByIp = byIp ?? "" };
            var next = _items.Where(old => !string.Equals(old.Username, username, StringComparison.Ordinal)).ToList();
            next.Add(row);
            var backup = _items;
            _items = next;
            if (!SaveLocked())
            {
                _items = backup;
                error = "写入 bans.json 失败";
                return false;
            }
            entry = ToEntry(row);
            return true;
        }
    }

    public bool TryLift(string username, out bool found, out string error)
    {
        error = "";
        found = false;
        EnsureLoaded();
        lock (_gate)
        {
            PruneLocked();
            var hit = _items.Any(e => string.Equals(e.Username, username, StringComparison.Ordinal));
            found = hit;
            if (!hit) return false;
            var next = _items.Where(e => !string.Equals(e.Username, username, StringComparison.Ordinal)).ToList();
            var backup = _items;
            _items = next;
            if (!SaveLocked())
            {
                _items = backup;
                error = "写入 bans.json 失败";
                return false;
            }
            return true;
        }
    }

    public bool TryExtend(string username, int extraMinutes, out BanEntry? entry, out bool found, out string error)
    {
        error = "";
        found = false;
        entry = null;
        EnsureLoaded();
        lock (_gate)
        {
            PruneLocked();
            var index = _items.FindIndex(e => string.Equals(e.Username, username, StringComparison.Ordinal));
            if (index < 0) return false;
            found = true;
            var old = _items[index];
            var updated = new Row
            {
                Username = old.Username,
                Reason = old.Reason,
                BannedAt = old.BannedAt,
                ExpiresAt = old.ExpiresAt <= 0 ? old.ExpiresAt : old.ExpiresAt + extraMinutes * 60L,
                ByIp = old.ByIp,
            };
            var next = new List<Row>(_items);
            next[index] = updated;
            var backup = _items;
            _items = next;
            if (!SaveLocked())
            {
                _items = backup;
                error = "写入 bans.json 失败";
                return false;
            }
            entry = ToEntry(updated);
            return true;
        }
    }
}
