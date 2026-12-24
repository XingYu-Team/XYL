// BackupDiffFeature.cs —— 功能 backupdiff：恢复前差异对比（只读，迁移自旧 FeatureBackupDiff.cs）。
// 只读：经 IStore 读 backups/*.json 与当前账号库（IAccountStore.ListUsers）；不写任何文件、不重载账号库。
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Data;

internal sealed class BackupDiffFeature
{
    private const string PagePath = "/admin/backupdiff";
    private const string ApiPath = "/api/v1/admin/backupdiff";
    private const int MaxOverviewBackups = 30;
    private const long MaxReadBytes = DataCommon.MaxDbBytes;

    private readonly DataServices _s;

    public BackupDiffFeature(DataServices s) => _s = s;

    public void Register(IPluginContext ctx)
    {
        ctx.Feature("backupdiff", "恢复差异", PagePath);
        ctx.Nav("数据与备份", PagePath, "恢复差异");
        ctx.Page(PagePath, "backupdiff");
        ctx.Route("GET", ApiPath, ApiDiff);
    }

    // ------------------------------ 只读枚举与解析 ------------------------------

    private sealed record BackupFile(string Name, long Bytes, long CreatedAt);
    private sealed record UserDiff(string Username, long CreatedAt);

    private async Task<List<BackupFile>> ListBackupFilesAsync()
    {
        var list = new List<BackupFile>();
        var rels = await DataCommon.ListRelAsync(_s.Store, "backups", "*.json");
        foreach (var rel in rels)
        {
            var name = DataCommon.NameOf(rel);
            if (!DataCommon.IsSafeDiffName(name)) continue;   // 目录里其他文件一律忽略
            byte[] data;
            try { data = await _s.Store.ReadBytesAsync(rel); }
            catch { continue; }
            if (data == null) continue;
            list.Add(new BackupFile(name, data.LongLength, DataCommon.StampFromName(name)));
        }
        list.Sort((a, b) => DataCommon.CompareNewestFirst(a.Name, b.Name));
        return list;
    }

    /// <summary>只读解析一份备份里的账号集合（用户名 → createdAt unix 秒）。</summary>
    private static bool TryReadUsers(byte[] data, out Dictionary<string, long> users, out string error)
    {
        users = new Dictionary<string, long>(StringComparer.Ordinal);
        error = "";
        if (data == null)
        {
            error = "读取备份文件失败";
            return false;
        }
        if (data.LongLength > MaxReadBytes)
        {
            error = $"备份文件过大（{DataCommon.Bytes(data.LongLength)}，上限 {DataCommon.Bytes(MaxReadBytes)}），已跳过解析";
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "备份根节点不是 JSON 对象";
                return false;
            }
            if (!doc.RootElement.TryGetProperty("users", out var usersEl) || usersEl.ValueKind != JsonValueKind.Object)
            {
                error = "备份缺少 users 对象";
                return false;
            }
            foreach (var prop in usersEl.EnumerateObject())
            {
                long created = 0;
                if (prop.Value.ValueKind == JsonValueKind.Object &&
                    prop.Value.TryGetProperty("createdAt", out var ca) &&
                    ca.ValueKind == JsonValueKind.Number)
                {
                    ca.TryGetInt64(out created);
                }
                users[prop.Name] = created;
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = "备份不是合法 JSON（" + ex.Message + "）";
            return false;
        }
    }

    /// <summary>当前账号库快照：用户名 → createdAt（与账号库同用 Ordinal 比较器）。</summary>
    private Dictionary<string, long> CurrentUsers()
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        if (_s.Accounts == null) return map;
        foreach (var u in _s.Accounts.ListUsers())
            map[u.Username] = u.CreatedAt.ToUnixTimeSeconds();
        return map;
    }

    private static (List<UserDiff> Missing, List<UserDiff> Extra, int Same, string Verdict) Compare(
        Dictionary<string, long> current, Dictionary<string, long> backup)
    {
        var missing = new List<UserDiff>();
        var extra = new List<UserDiff>();
        var same = 0;

        // 当前有 & 备份没有 → 恢复就丢
        foreach (var kv in current.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (backup.ContainsKey(kv.Key)) { same++; continue; }
            missing.Add(new UserDiff(kv.Key, kv.Value));
        }
        // 备份有 & 当前没有 → 恢复后新增
        foreach (var kv in backup.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (current.ContainsKey(kv.Key)) continue;
            extra.Add(new UserDiff(kv.Key, kv.Value));
        }

        string verdict;
        if (missing.Count == 0) verdict = extra.Count == 0 ? "identical" : "will_add";
        else verdict = extra.Count == 0 ? "will_lose" : "mixed";
        return (missing, extra, same, verdict);
    }

    // ------------------------------ 接口 ------------------------------

    private async Task ApiDiff(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var raw = req.Query.TryGetValue("name", out var v) ? v : "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            await ApiOverview(req);
            return;
        }

        var name = raw.Trim();
        if (!DataCommon.IsSafeDiffName(name) || !DataCommon.TryResolveDiffPath(name, out _, out var resolved))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest,
                "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json 或 auto-users-<yyyyMMdd-HHmmss>.json", 400);
            return;
        }

        byte[] data;
        try { data = await _s.Store.ReadBytesAsync("backups/" + resolved); }
        catch (Exception ex)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "读取备份文件失败：" + ex.Message, 500);
            return;
        }
        if (data == null)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, "备份不存在：" + resolved, 404);
            return;
        }

        if (!TryReadUsers(data, out var backupUsers, out var readError))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, "无法解析该备份：" + readError, 400);
            return;
        }

        var current = CurrentUsers();
        var (missing, extra, same, verdict) = Compare(current, backupUsers);

        await req.WriteOkAsync(new
        {
            name = resolved,
            bytes = data.LongLength,
            createdAt = DataCommon.StampFromName(resolved),
            backupUsers = backupUsers.Count,
            currentUsers = current.Count,
            missing = missing.Select(m => new { username = m.Username, createdAt = m.CreatedAt }),
            extra = extra.Select(e => new { username = e.Username, createdAt = e.CreatedAt }),
            same,
            verdict,
        });
    }

    private async Task ApiOverview(ReqCtx req)
    {
        var current = CurrentUsers();
        var files = await ListBackupFilesAsync();

        var items = new List<object>();
        var shown = 0;
        foreach (var f in files)
        {
            if (shown >= MaxOverviewBackups) break;
            shown++;

            byte[] data = null;
            try { data = await _s.Store.ReadBytesAsync("backups/" + f.Name); }
            catch { /* 读取失败 → 未解析 */ }

            if (f.Bytes > MaxReadBytes)
            {
                items.Add(new OverviewItem
                {
                    Name = f.Name, Bytes = f.Bytes, CreatedAt = f.CreatedAt,
                    UserCount = -1, MissingCount = -1, TooLarge = true, Note = "过大，已跳过解析",
                });
                continue;
            }

            Dictionary<string, long> backupUsers = null;
            var error = "";
            var parsed = data != null && TryReadUsers(data, out backupUsers, out error);
            if (!parsed)
            {
                items.Add(new OverviewItem
                {
                    Name = f.Name, Bytes = f.Bytes, CreatedAt = f.CreatedAt,
                    UserCount = -1, MissingCount = -1, TooLarge = false,
                    Note = data == null ? "读取备份文件失败" : (string.IsNullOrEmpty(error) ? "解析失败" : error),
                });
                continue;
            }

            var missingCount = 0;
            foreach (var key in current.Keys)
                if (!backupUsers.ContainsKey(key)) missingCount++;
            items.Add(new OverviewItem
            {
                Name = f.Name, Bytes = f.Bytes, CreatedAt = f.CreatedAt,
                UserCount = backupUsers.Count, MissingCount = missingCount, TooLarge = false, Note = "",
            });
        }

        await req.WriteOkAsync(new
        {
            currentUsers = current.Count,
            total = files.Count,
            truncated = files.Count > MaxOverviewBackups,
            backups = items,
        });
    }

    /// <summary>总览里的一份备份；userCount / missingCount 为 -1 表示未解析。</summary>
    private sealed class OverviewItem
    {
        [System.Text.Json.Serialization.JsonPropertyName("name")] public string Name { get; init; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("bytes")] public long Bytes { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("userCount")] public int UserCount { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("missingCount")] public int MissingCount { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("tooLarge")] public bool TooLarge { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("note")] public string Note { get; init; } = "";
    }
}
