// AccessStore.cs —— access.json（注册开关与白/黑名单）；旧 schema：{"version":1,"mode":...,"list":[...]}。
// 语义：open 自动注册；closed 仅已有账号；whitelist 已有且在名单；blacklist 名单内禁止、其余按 open。
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal static class AccessModes
{
    internal const string Open = "open";
    internal const string Closed = "closed";
    internal const string Whitelist = "whitelist";
    internal const string Blacklist = "blacklist";
    internal static readonly string[] All = { Open, Closed, Whitelist, Blacklist };
    internal static bool IsKnown(string mode) => mode is Open or Closed or Whitelist or Blacklist;
    internal static string Zh(string mode) => mode switch
    {
        Closed => "关闭注册",
        Whitelist => "白名单",
        Blacklist => "黑名单",
        _ => "开放注册",
    };
}

internal enum AccessDecision
{
    Allow,
    RegistrationClosed,
    NotInWhitelist,
    Blocked,
}

internal sealed class AccessStore
{
    internal const int MaxListEntries = 200;
    private const string FileName = "access.json";

    internal sealed record State(string Mode, string[] List);
    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public State State { get; set; } = new(AccessModes.Open, Array.Empty<string>());
    }

    private readonly IStore _store;
    private readonly ILog _log;
    private readonly object _gate = new();
    private State _state = new(AccessModes.Open, Array.Empty<string>());
    private bool _loaded;

    internal AccessStore(IStore store, ILog log)
    {
        _store = store;
        _log = log;
    }

    internal State Current
    {
        get
        {
            EnsureLoaded();
            lock (_gate) return _state;
        }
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
                    _log?.Info("access.json 不存在，访问控制按 open（允许自动注册）运行");
                    return;
                }
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    _log?.Error("access.json 根节点不是 JSON 对象，按 open 处理");
                    return;
                }
                var mode = AccessModes.Open;
                if (root.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String)
                {
                    var raw = (modeEl.GetString() ?? "").Trim().ToLowerInvariant();
                    if (AccessModes.IsKnown(raw)) mode = raw;
                    else _log?.Warn("access.json 的 mode 取值非法（" + raw + "），已按 open 处理");
                }
                var list = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("list", out var listEl) && listEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in listEl.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.String) continue;
                        var name = (el.GetString() ?? "").Trim();
                        if (name.Length == 0) continue;
                        if (!AdminCommon.IsValidUsername(name))
                        {
                            _log?.Warn("access.json 名单里丢弃非法用户名: " + name);
                            continue;
                        }
                        if (!seen.Add(name)) continue;
                        list.Add(name);
                        if (list.Count >= MaxListEntries) break;
                    }
                }
                _state = new State(mode, list.ToArray());
                _log?.Info("已加载访问控制: mode=" + mode + " 名单 " + list.Count + " 个");
            }
            catch (Exception ex)
            {
                _log?.Error("access.json 加载失败（按 open + 空名单处理）: " + ex.Message);
                _state = new State(AccessModes.Open, Array.Empty<string>());
            }
        }
    }

    internal static bool InList(State state, string username)
    {
        foreach (var name in state.List)
            if (string.Equals(name, username, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static AccessDecision Decide(State state, bool userExists, string username)
    {
        switch (state.Mode)
        {
            case AccessModes.Closed: return userExists ? AccessDecision.Allow : AccessDecision.RegistrationClosed;
            case AccessModes.Whitelist:
                if (!userExists) return AccessDecision.RegistrationClosed;
                return InList(state, username) ? AccessDecision.Allow : AccessDecision.NotInWhitelist;
            case AccessModes.Blacklist: return InList(state, username) ? AccessDecision.Blocked : AccessDecision.Allow;
            default: return AccessDecision.Allow;
        }
    }

    internal static bool TryNormalizeList(IEnumerable<string> raw, out string[] list, out string error)
    {
        list = Array.Empty<string>();
        error = "";
        if (raw == null)
        {
            error = "缺少名单内容";
            return false;
        }
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var item in raw)
        {
            index++;
            var name = (item ?? "").Trim();
            if (name.Length == 0) continue;
            if (!AdminCommon.IsValidUsername(name))
            {
                error = "第 " + index + " 行不是合法用户名（需 3-16 位，仅允许字母、数字和下划线）: " + name;
                return false;
            }
            if (!seen.Add(name)) continue;
            result.Add(name);
            if (result.Count > MaxListEntries)
            {
                error = "名单最多 " + MaxListEntries + " 个用户名（当前已超过）";
                return false;
            }
        }
        list = result.ToArray();
        return true;
    }

    internal bool TryUpdate(string mode, string[] list, out string error)
    {
        error = "";
        EnsureLoaded();
        lock (_gate)
        {
            var next = new State(mode ?? _state.Mode, list ?? _state.List);
            try
            {
                var json = AdminCommon.ToJson(new { version = 1, mode = next.Mode, list = next.List });
                if (!AdminCommon.StoreWrite(_store, FileName, json))
                {
                    error = "写入 access.json 失败";
                    _log?.Error(error);
                    return false;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _log?.Error("写入 access.json 失败: " + ex.Message);
                return false;
            }
            _state = next;
            _log?.Info("访问控制已更新: mode=" + next.Mode + " 名单 " + next.List.Length + " 个");
            return true;
        }
    }
}
