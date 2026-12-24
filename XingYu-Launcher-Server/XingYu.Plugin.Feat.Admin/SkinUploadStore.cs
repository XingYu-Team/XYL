// SkinUploadStore.cs —— skinupload.json（皮肤自助上传开关与每日配额）；未配置 = 关闭（旧语义）。
using System.Globalization;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class SkinUploadStore
{
    internal const int DefaultMaxPerDay = 3;
    internal const int MinMaxPerDay = 1;
    internal const int MaxMaxPerDay = 20;
    private const string FileName = "skinupload.json";

    private readonly IStore _store;
    private readonly ILog _log;
    private readonly object _gate = new();
    private bool _loaded;
    private bool _enabled;
    private int _maxPerDay = DefaultMaxPerDay;
    private string _day = "";
    private Dictionary<string, int> _counts = new(StringComparer.Ordinal);

    internal SkinUploadStore(IStore store, ILog log)
    {
        _store = store;
        _log = log;
    }

    private static string LocalDay() => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void RollDayLocked()
    {
        var today = LocalDay();
        if (string.Equals(_day, today, StringComparison.Ordinal)) return;
        _day = today;
        _counts = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var text = AdminCommon.StoreRead(_store, FileName);
                if (string.IsNullOrWhiteSpace(text))
                {
                    _log?.Info("皮肤自助上传未配置（skinupload.json 不存在），按关闭处理");
                    return;
                }
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    _log?.Warn("skinupload.json 根节点不是对象，按关闭处理");
                    return;
                }
                _enabled = root.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
                _maxPerDay = Clamp(AdminCommon.TryInt(root, "maxPerDay", out var m) ? m : DefaultMaxPerDay);
                _day = AdminCommon.GetString(root, "day");
                if (root.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in counts.EnumerateObject())
                    {
                        if (!AdminCommon.IsValidUsername(p.Name)) continue;
                        if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out var n) || n <= 0) continue;
                        _counts[p.Name] = n;
                    }
                }
                RollDayLocked();
            }
            catch (Exception ex)
            {
                _log?.Error("skinupload.json 读取失败（按关闭处理）: " + ex.Message);
                _enabled = false;
                _maxPerDay = DefaultMaxPerDay;
                _day = "";
                _counts = new Dictionary<string, int>(StringComparer.Ordinal);
            }
        }
    }

    private static int Clamp(int value) => value < MinMaxPerDay ? MinMaxPerDay : (value > MaxMaxPerDay ? MaxMaxPerDay : value);

    private bool SaveLocked(out string error)
    {
        error = "";
        try
        {
            RollDayLocked();
            var json = AdminCommon.ToJson(new
            {
                version = 1,
                enabled = _enabled,
                maxPerDay = _maxPerDay,
                day = _day,
                counts = _counts.Where(kv => kv.Value > 0).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
            });
            if (!AdminCommon.StoreWrite(_store, FileName, json))
            {
                error = "写入 skinupload.json 失败";
                _log?.Error(error);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _log?.Error("写入 skinupload.json 失败: " + ex.Message);
            return false;
        }
    }

    internal (bool Enabled, int MaxPerDay, int UploadedToday) Snapshot(string username)
    {
        EnsureLoaded();
        lock (_gate)
        {
            RollDayLocked();
            return (_enabled, _maxPerDay, _counts.TryGetValue(username ?? "", out var n) ? n : 0);
        }
    }

    internal void Increment(string username)
    {
        EnsureLoaded();
        lock (_gate)
        {
            RollDayLocked();
            _counts[username] = (_counts.TryGetValue(username, out var n) ? n : 0) + 1;
            if (!SaveLocked(out var error))
                _log?.Warn("皮肤上传计数落盘失败（" + username + " 的计数仅存内存）: " + error);
        }
    }

    internal object AdminData()
    {
        EnsureLoaded();
        lock (_gate)
        {
            RollDayLocked();
            var today = _counts.Where(kv => kv.Value > 0)
                .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(10).Select(kv => new { username = kv.Key, count = kv.Value }).ToArray();
            var total = _counts.Values.Where(n => n > 0).Sum();
            return new { enabled = _enabled, maxPerDay = _maxPerDay, today, totalToday = total };
        }
    }

    internal bool TryConfigure(bool? enabled, int? maxPerDay, out string error)
    {
        error = "";
        EnsureLoaded();
        lock (_gate)
        {
            var oldEnabled = _enabled;
            var oldMax = _maxPerDay;
            if (enabled.HasValue) _enabled = enabled.Value;
            if (maxPerDay.HasValue) _maxPerDay = Clamp(maxPerDay.Value);
            if (SaveLocked(out var saveError))
            {
                _log?.Info("管理台更新皮肤自助上传配置: enabled=" + _enabled + "，maxPerDay=" + _maxPerDay);
                return true;
            }
            _enabled = oldEnabled;
            _maxPerDay = oldMax;
            error = "配置写入失败: " + saveError;
            return false;
        }
    }
}
