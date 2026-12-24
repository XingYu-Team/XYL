// TrashFeature.cs —— 功能 trash：删号前自动快照 + 单用户恢复（迁移自旧 FeatureTrash.cs）。
// 数据经 IStore：读 users.json，写 trash/users-<ts>.json（≤50 份）；恢复经 IAccountStore.TryMergeUserJson。
// 前置钩子只在「带有效管理员令牌的删号 POST」前留快照，永不短路、永不读请求体；快照失败不阻止删号。
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Data;

internal sealed class TrashFeature
{
    private const string PagePath = "/admin/trash";
    private const string ApiPath = "/api/v1/admin/trash";
    private const string SnapshotPath = "/api/v1/admin/trash/snapshot";
    private const string UsersPath = "/api/v1/admin/trash/users";
    private const string RestorePath = "/api/v1/admin/trash/restore";
    private const string DeletePath = "/api/v1/admin/trash/delete";
    private const string UsersDeletePath = "/api/v1/admin/users/delete";
    private const string UsersBatchPath = "/api/v1/admin/users/batch";
    private const string ConfirmWord = "RESTORE";
    private const int MaxSnapshots = 50;
    private const long MaxSnapshotBytes = DataCommon.MaxDbBytes;

    private readonly DataServices _s;

    public TrashFeature(DataServices s) => _s = s;

    public void Register(IPluginContext ctx)
    {
        ctx.Feature("trash", "删号快照", PagePath);
        ctx.Nav("数据与备份", PagePath, "删号快照");
        ctx.Page(PagePath, "trash");
        ctx.Route("GET", ApiPath, ApiState);
        ctx.Route("POST", SnapshotPath, ApiSnapshot);
        ctx.Route("POST", UsersPath, ApiUsers);
        ctx.Route("POST", RestorePath, ApiRestore);
        ctx.Route("POST", DeletePath, ApiDelete);
        ctx.Pre(Hook);
    }

    // ------------------------------ 前置钩子 ------------------------------

    /// <summary>删号前自动快照。本功能永远返回 false（不参与放行/拦截）。</summary>
    private async Task<bool> Hook(ReqCtx req)
    {
        try
        {
            if (!string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase)) return false;

            var path = (req.Path ?? "").TrimEnd('/');
            if (!string.Equals(path, UsersDeletePath, StringComparison.Ordinal)
                && !string.Equals(path, UsersBatchPath, StringComparison.Ordinal)) return false;

            // 只给确实带有效管理员令牌的请求留快照（未授权删除注定 401，不该消耗 50 份额度）
            if (_s.Admin == null || !_s.Admin.IsEnabled || !_s.Admin.IsAdminToken(req.BearerToken))
                return false;

            var (name, bytes, pruned, error) = await MakeSnapshotAsync();
            if (name == null)
                _s.Log.Warn($"删号前自动快照失败（本次删除没有快照，删除流程照常继续）：{error}");
            else
                _s.Log.Info($"删号前自动快照: {name}（{bytes} 字节）" + (pruned > 0 ? $"，已清理 {pruned} 个最旧快照" : ""));
        }
        catch (Exception ex)
        {
            _s.Log.Warn($"删号前自动快照钩子异常（本次删除没有快照）：{ex.Message}");
        }
        return false;
    }

    // ------------------------------ 快照清单 ------------------------------

    private sealed record SnapshotEntry(string Name, long Bytes, long CreatedAt, int UserCount);

    private async Task<List<SnapshotEntry>> ListSnapshotsAsync(bool withCounts)
    {
        var list = new List<SnapshotEntry>();
        var rels = await DataCommon.ListRelAsync(_s.Store, "trash", "users-*.json");
        foreach (var rel in rels)
        {
            var name = DataCommon.NameOf(rel);
            if (!DataCommon.TrashNamePattern.IsMatch(name)) continue;
            byte[] data;
            try { data = await _s.Store.ReadBytesAsync(rel); }
            catch { continue; }
            if (data == null) continue;
            var count = withCounts ? CountUsers(data) : -1;
            list.Add(new SnapshotEntry(name, data.LongLength, DataCommon.StampFromName(name), count));
        }
        list.Sort((a, b) => DataCommon.CompareNewestFirst(a.Name, b.Name));
        return list;
    }

    /// <summary>数一份快照里的账号数；读不出/结构不对/过大都返回 -1。</summary>
    private static int CountUsers(byte[] data)
    {
        if (data == null || data.LongLength > MaxSnapshotBytes) return -1;
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return -1;
            if (!doc.RootElement.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Object) return -1;
            var n = 0;
            foreach (var u in users.EnumerateObject())
                if (u.Value.ValueKind == JsonValueKind.Object) n++;
            return n;
        }
        catch
        {
            return -1;
        }
    }

    // ------------------------------ 快照 / 清理 ------------------------------

    private async Task<(string Name, long Bytes, int Pruned, string Error)> MakeSnapshotAsync()
    {
        byte[] data;
        try { data = await _s.Store.ReadBytesAsync("users.json"); }
        catch (Exception ex) { return (null, 0, 0, "读取账号库失败：" + ex.Message); }
        if (data == null)
            return (null, 0, 0, "账号库文件不存在（服务尚未落盘任何账号），无需快照");

        string name = null;
        var baseName = "users-" + DataCommon.Stamp(DateTime.Now);
        try
        {
            if (!await _s.Store.ExistsAsync("trash/" + baseName + ".json"))
            {
                name = baseName + ".json";
            }
            else
            {
                for (var i = 2; i <= 99; i++)
                {
                    var candidate = baseName + "-" + i + ".json";
                    if (!await _s.Store.ExistsAsync("trash/" + candidate))
                    {
                        name = candidate;
                        break;
                    }
                }
            }
            if (name == null)
                return (null, 0, 0, "无法分配快照文件名（同一秒内快照过于频繁）");
            await _s.Store.WriteBytesAsync("trash/" + name, data);
        }
        catch (Exception ex)
        {
            return (null, 0, 0, "写入快照文件失败：" + ex.Message);
        }

        var pruned = await PruneOldSnapshotsAsync();
        return (name, data.LongLength, pruned, "");
    }

    private async Task<int> PruneOldSnapshotsAsync()
    {
        var list = await ListSnapshotsAsync(false);
        if (list.Count <= MaxSnapshots) return 0;

        var removed = 0;
        foreach (var old in list.Skip(MaxSnapshots))
        {
            try
            {
                if (await _s.Store.DeleteAsync("trash/" + old.Name)) removed++;
            }
            catch (Exception ex)
            {
                _s.Log.Warn($"清理旧快照失败 {old.Name}: {ex.Message}");
            }
        }
        if (removed > 0)
            _s.Log.Info($"快照保留策略：超出 {MaxSnapshots} 份上限，已删除最旧的 {removed} 份");
        return removed;
    }

    // ------------------------------ 快照读取 ------------------------------

    private sealed record SnapshotUser(string Salt, string Hash, long CreatedAt);

    private static bool TryReadSnapshot(byte[] data, out Dictionary<string, SnapshotUser> users, out string error)
    {
        users = new Dictionary<string, SnapshotUser>(StringComparer.Ordinal);
        error = "";
        if (data == null)
        {
            error = "读取快照失败";
            return false;
        }
        if (data.LongLength > MaxSnapshotBytes)
        {
            error = $"快照文件过大（{data.LongLength} 字节，上限 {MaxSnapshotBytes} 字节）";
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "根节点必须是 JSON 对象";
                return false;
            }
            if (!doc.RootElement.TryGetProperty("users", out var node) || node.ValueKind != JsonValueKind.Object)
            {
                error = "缺少 users 对象";
                return false;
            }
            foreach (var u in node.EnumerateObject())
            {
                if (u.Value.ValueKind != JsonValueKind.Object) continue;
                var salt = u.Value.TryGetProperty("salt", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "" : "";
                var hash = u.Value.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() ?? "" : "";
                long createdAt = 0;
                if (u.Value.TryGetProperty("createdAt", out var c) && c.ValueKind == JsonValueKind.Number)
                    c.TryGetInt64(out createdAt);
                users[u.Name] = new SnapshotUser(salt, hash, createdAt);
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = "不是合法 JSON（" + ex.Message + "）";
            return false;
        }
        catch (Exception ex)
        {
            error = "读取快照失败：" + ex.Message;
            return false;
        }
    }

    // ------------------------------ 接口 ------------------------------

    private async Task ApiState(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var items = await ListSnapshotsAsync(true);
        long totalBytes = 0;
        foreach (var s in items) totalBytes += s.Bytes;

        await req.WriteOkAsync(new
        {
            count = items.Count,
            totalBytes,
            items = items.Select(s => new
            {
                name = s.Name,
                bytes = s.Bytes,
                createdAt = s.CreatedAt,
                userCount = s.UserCount,
            }),
        });
    }

    private async Task ApiSnapshot(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var (name, bytes, pruned, error) = await MakeSnapshotAsync();
        if (name == null)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, error, 500);
            return;
        }

        _s.Log.Info($"管理台手动创建删号快照: {name}（{bytes} 字节）");
        await req.WriteOkAsync(new { created = true, name, bytes, pruned });
    }

    private async Task ApiUsers(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var (ok, root) = await DataCommon.ReadJsonObjectAsync(req);
        if (!ok) return;

        if (!DataCommon.TryString(root, "name", out var rawName))
        {
            await DataCommon.BadRequest(req, "缺少字符串字段 name");
            return;
        }
        var name = (rawName ?? "").Trim();
        if (!DataCommon.IsSafeName(name, DataCommon.TrashNamePattern) ||
            !DataCommon.TryResolveTrashPath(name, out _, out var resolved))
        {
            await DataCommon.BadRequest(req, "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json");
            return;
        }

        byte[] data;
        try { data = await _s.Store.ReadBytesAsync("trash/" + resolved); }
        catch (Exception ex)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "读取快照失败：" + ex.Message, 500);
            return;
        }
        if (data == null)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, "快照不存在：" + resolved, 404);
            return;
        }

        // 只回用户名，salt/hash 一律不出这个进程
        if (!TryReadSnapshot(data, out var users, out var error))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, "快照无法解析：" + error, 400);
            return;
        }

        var names = users.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        await req.WriteOkAsync(new { name = resolved, users = names });
    }

    private async Task ApiRestore(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var (ok, root) = await DataCommon.ReadJsonObjectAsync(req);
        if (!ok) return;

        if (!DataCommon.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, ConfirmWord, StringComparison.Ordinal))
        {
            await req.WriteErrorAsync("CONFIRM_MISMATCH", "恢复操作必须传 {\"confirm\":\"RESTORE\"}（大小写敏感）", 400);
            return;
        }

        if (!DataCommon.TryString(root, "name", out var rawName))
        {
            await DataCommon.BadRequest(req, "缺少字符串字段 name");
            return;
        }
        if (!DataCommon.TryString(root, "username", out var rawUser))
        {
            await DataCommon.BadRequest(req, "缺少字符串字段 username");
            return;
        }

        var name = (rawName ?? "").Trim();
        if (!DataCommon.IsSafeName(name, DataCommon.TrashNamePattern) ||
            !DataCommon.TryResolveTrashPath(name, out _, out var resolved))
        {
            await DataCommon.BadRequest(req, "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json");
            return;
        }

        byte[] data;
        try { data = await _s.Store.ReadBytesAsync("trash/" + resolved); }
        catch (Exception ex)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "读取快照失败：" + ex.Message, 500);
            return;
        }
        if (data == null)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, "快照不存在：" + resolved, 404);
            return;
        }

        // 1) 快照必须能解析成合法账号库
        if (!TryReadSnapshot(data, out var users, out var parseError))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, "快照不是合法账号库：" + parseError, 400);
            return;
        }

        // 2) 目标用户名合法且确实在这份快照里
        var username = (rawUser ?? "").Trim();
        if (!DataCommon.IsValidUsername(username))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, "用户名需为 3-16 位，仅允许字母、数字和下划线", 400);
            return;
        }
        if (!users.TryGetValue(username, out var acc))
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, $"该快照里没有用户：{username}", 404);
            return;
        }

        // 3) 记录本身必须完整（salt/hash 非空字符串）
        if (string.IsNullOrWhiteSpace(acc.Salt) || string.IsNullOrWhiteSpace(acc.Hash))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, $"快照中该用户的记录不完整（salt/hash 缺失）：{username}", 400);
            return;
        }

        // 4) 绝不覆盖现有账号
        if (_s.Accounts == null)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "账号服务不可用，无法恢复", 500);
            return;
        }
        if (_s.Accounts.UserExists(username))
        {
            await req.WriteErrorAsync("ALREADY_EXISTS", $"当前账号库已存在同名用户 {username}，不覆盖现有账号", 400);
            return;
        }

        // 5) 经 owner（platform）合并写回并重载；feat.data 不直接写 users.json
        try
        {
            if (!_s.Accounts.TryMergeUserJson(username, acc.Salt, acc.Hash, acc.CreatedAt, out var mergeError))
            {
                await req.WriteErrorAsync(ErrorCodes.BadRequest, "合并失败：" + mergeError, 400);
                return;
            }
        }
        catch (Exception ex)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "写入账号库失败：" + ex.Message, 500);
            return;
        }

        _s.Log.Warn($"管理台从删号快照恢复了用户 {username}（快照 {resolved}）；全部用户令牌已失效");
        await req.WriteOkAsync(new { restored = true, username, name = resolved });
    }

    private async Task ApiDelete(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var (ok, root) = await DataCommon.ReadJsonObjectAsync(req);
        if (!ok) return;

        if (!DataCommon.TryString(root, "name", out var rawName))
        {
            await DataCommon.BadRequest(req, "缺少字符串字段 name");
            return;
        }
        var name = (rawName ?? "").Trim();
        if (!DataCommon.IsSafeName(name, DataCommon.TrashNamePattern) ||
            !DataCommon.TryResolveTrashPath(name, out _, out var resolved))
        {
            await DataCommon.BadRequest(req, "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json");
            return;
        }

        bool exists;
        try { exists = await _s.Store.ExistsAsync("trash/" + resolved); }
        catch { exists = false; }
        if (!exists)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, "快照不存在：" + resolved, 404);
            return;
        }
        try
        {
            if (!await _s.Store.DeleteAsync("trash/" + resolved))
            {
                await req.WriteErrorAsync(ErrorCodes.NotFound, "快照不存在：" + resolved, 404);
                return;
            }
        }
        catch (Exception ex)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "删除快照失败：" + ex.Message, 500);
            return;
        }

        _s.Log.Info($"管理台删除删号快照: {resolved}");
        await req.WriteOkAsync(new { deleted = true });
    }
}
