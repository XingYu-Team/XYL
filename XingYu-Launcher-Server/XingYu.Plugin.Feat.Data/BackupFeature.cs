// BackupFeature.cs —— 功能 backup：账号库备份/下载/恢复/删除（迁移自旧 FeatureBackup.cs）。
// 数据经 IStore：读 users.json，写 backups/users-<ts>.json（手动 ≤30 份，与 auto-users-* 同列）；
// 恢复经 IAccountStore.ReplaceUsersJson（写归 owner=platform），路径穿越双防护保持旧语义。
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Data;

internal sealed class BackupFeature
{
    private const string PagePath = "/admin/backup";
    private const string ApiPath = "/api/v1/admin/backup";
    private const string CreatePath = "/api/v1/admin/backup/create";
    private const string DownloadPath = "/api/v1/admin/backup/download";
    private const string RestorePath = "/api/v1/admin/backup/restore";
    private const string DeletePath = "/api/v1/admin/backup/delete";
    private const string UsersFileName = "users.json";
    private const int MaxBackups = 30;
    private const string ConfirmWord = "RESTORE";
    private const long MaxDbBytes = DataCommon.MaxDbBytes;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly DataServices _s;

    public BackupFeature(DataServices s) => _s = s;

    public void Register(IPluginContext ctx)
    {
        ctx.Feature("backup", "备份与恢复", PagePath);
        ctx.Nav("数据与备份", PagePath, "备份与恢复");
        ctx.Page(PagePath, "backup");
        ctx.Route("GET", ApiPath, ApiState);
        ctx.Route("POST", CreatePath, ApiCreate);
        ctx.Route("GET", DownloadPath, ApiDownload);
        ctx.Route("POST", RestorePath, ApiRestore);
        ctx.Route("POST", DeletePath, ApiDelete);
    }

    // ------------------------------ 备份 / 清理 ------------------------------

    private sealed record BackupEntry(string Name, long Bytes, long CreatedAt);

    private async Task<List<BackupEntry>> ListBackupsAsync()
    {
        var list = new List<BackupEntry>();
        var rels = await DataCommon.ListRelAsync(_s.Store, "backups", "*.json");
        foreach (var rel in rels)
        {
            var name = DataCommon.NameOf(rel);
            if (!DataCommon.BackupNamePattern.IsMatch(name)) continue;   // 目录里其他文件一律忽略
            byte[] data;
            try { data = await _s.Store.ReadBytesAsync(rel); }
            catch { continue; }
            if (data == null) continue;
            list.Add(new BackupEntry(name, data.LongLength, DataCommon.StampFromName(name)));
        }
        list.Sort((a, b) => string.CompareOrdinal(b.Name, a.Name));      // 新 → 旧
        return list;
    }

    /// <summary>把当前 users.json 复制进 backups/，成功后执行保留策略（失败不误删历史）。</summary>
    private async Task<(string Name, long Bytes, int Pruned, string Error)> MakeBackupAsync()
    {
        byte[] data;
        try { data = await _s.Store.ReadBytesAsync(UsersFileName); }
        catch (Exception ex) { return (null, 0, 0, "读取账号库失败：" + ex.Message); }
        if (data == null)
            return (null, 0, 0, "账号库文件不存在（服务尚未落盘任何账号），无法备份");

        string name = null;
        var stamp = DateTime.Now;
        try
        {
            for (var i = 0; i < 120; i++)
            {
                var candidate = "users-" + DataCommon.Stamp(stamp) + ".json";
                if (!await _s.Store.ExistsAsync("backups/" + candidate))
                {
                    name = candidate;
                    break;
                }
                stamp = stamp.AddSeconds(1);
            }
            if (name == null)
                return (null, 0, 0, "无法分配备份文件名（同一时刻备份过于频繁）");
            await _s.Store.WriteBytesAsync("backups/" + name, data);
        }
        catch (Exception ex)
        {
            return (null, 0, 0, "写入备份文件失败：" + ex.Message);
        }

        var pruned = await PruneOldBackupsAsync();
        return (name, data.LongLength, pruned, "");
    }

    /// <summary>保留最新 MaxBackups 个；只删匹配备份名的那批（auto-users-* 也在内，与旧版一致）。</summary>
    private async Task<int> PruneOldBackupsAsync()
    {
        var list = await ListBackupsAsync();
        if (list.Count <= MaxBackups) return 0;

        var removed = 0;
        foreach (var old in list.Skip(MaxBackups))
        {
            try
            {
                if (await _s.Store.DeleteAsync("backups/" + old.Name)) removed++;
            }
            catch (Exception ex)
            {
                _s.Log.Warn($"清理旧备份失败 {old.Name}: {ex.Message}");
            }
        }
        if (removed > 0)
            _s.Log.Info($"备份保留策略：超出 {MaxBackups} 个上限，已删除最旧的 {removed} 个备份");
        return removed;
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/backup —— 账号库与备份清单快照。</summary>
    private async Task ApiState(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        long usersBytes = 0;
        try
        {
            var live = await _s.Store.ReadBytesAsync(UsersFileName);
            if (live != null) usersBytes = live.LongLength;
        }
        catch (Exception ex)
        {
            _s.Log.Warn($"读取账号库大小失败: {ex.Message}");
        }

        var backups = await ListBackupsAsync();
        long totalBytes = 0;
        foreach (var b in backups) totalBytes += b.Bytes;

        await req.WriteOkAsync(new
        {
            usersFile = UsersFileName,
            usersBytes,
            userCount = _s.Accounts?.UserCount ?? 0,
            backups = backups.Select(b => new
            {
                name = b.Name,
                bytes = b.Bytes,
                createdAt = b.CreatedAt,
            }),
            totalBytes,
        });
    }

    /// <summary>POST /api/v1/admin/backup/create —— 立即备份当前 users.json。</summary>
    private async Task ApiCreate(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var (name, bytes, pruned, error) = await MakeBackupAsync();
        if (name == null)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, error, 500);
            return;
        }

        _s.Log.Info($"管理台创建账号库备份: {name}（{bytes} 字节）");
        await req.WriteOkAsync(new { created = true, name, bytes, pruned });
    }

    /// <summary>GET /api/v1/admin/backup/download?name=... —— 下载备份或当前 users.json。</summary>
    private async Task ApiDownload(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var raw = req.Query.TryGetValue("name", out var v) ? v : "";
        string rel;
        var name = (raw ?? "").Trim();
        if (name == UsersFileName)
        {
            rel = UsersFileName;
        }
        else if (DataCommon.IsSafeName(name, DataCommon.BackupNamePattern) &&
                 DataCommon.TryResolveBackupPath(name, out _, out var resolved))
        {
            rel = "backups/" + resolved;
            name = resolved;
        }
        else
        {
            await DataCommon.BadRequest(req, "文件名非法：只允许 users.json 或 users-<yyyyMMdd-HHmmss>.json");
            return;
        }

        byte[] data;
        try { data = await _s.Store.ReadBytesAsync(rel); }
        catch (Exception ex)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "读取文件失败：" + ex.Message, 500);
            return;
        }
        if (data == null)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, "文件不存在：" + name, 404);
            return;
        }

        req.SetHeader("Content-Disposition", "attachment; filename=\"" + name + "\"");
        await req.WriteBytesAsync(data, "application/json; charset=utf-8");
    }

    /// <summary>POST /api/v1/admin/backup/restore —— 确认串 → 来源 → 校验 → 自动备份 → 替换/重载。</summary>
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

        var hasContent = DataCommon.TryString(root, "content", out var contentText);
        string sourceLabel;
        byte[] data;
        bool overwriteLive;

        if (hasContent)
        {
            sourceLabel = "uploaded-file";
            data = Utf8NoBom.GetBytes(contentText);
            overwriteLive = true;
        }
        else
        {
            string rawName;
            if (!DataCommon.TryString(root, "name", out rawName) &&
                !DataCommon.TryString(root, "from", out rawName))
            {
                await DataCommon.BadRequest(req, "缺少字段：需要 name 或 from（示例：{\"confirm\":\"RESTORE\",\"from\":\"users.json\"}）");
                return;
            }
            rawName = (rawName ?? "").Trim();
            if (rawName == UsersFileName)
            {
                sourceLabel = UsersFileName;
                overwriteLive = false;
            }
            else if (DataCommon.IsSafeName(rawName, DataCommon.BackupNamePattern) &&
                     DataCommon.TryResolveBackupPath(rawName, out _, out var resolved))
            {
                sourceLabel = resolved;
                overwriteLive = true;
                rawName = resolved;
            }
            else
            {
                await DataCommon.BadRequest(req, "文件名非法：只允许 users.json 或 users-<yyyyMMdd-HHmmss>.json");
                return;
            }

            try { data = await _s.Store.ReadBytesAsync(overwriteLive ? "backups/" + sourceLabel : UsersFileName); }
            catch (Exception ex)
            {
                await req.WriteErrorAsync(ErrorCodes.Internal, "读取来源文件失败：" + ex.Message, 500);
                return;
            }
            if (data == null)
            {
                await req.WriteErrorAsync(ErrorCodes.NotFound, "来源文件不存在：" + sourceLabel, 404);
                return;
            }
        }

        if (data.Length == 0)
        {
            await DataCommon.BadRequest(req, "来源内容为空，拒绝恢复");
            return;
        }
        if (data.LongLength > MaxDbBytes)
        {
            await DataCommon.BadRequest(req, $"来源文件过大（{data.LongLength} 字节，上限 {MaxDbBytes} 字节）");
            return;
        }
        if (!LooksLikeAccountDb(data, out var why))
        {
            // 关键：校验失败绝不改动现有文件
            await req.WriteErrorAsync(ErrorCodes.BadRequest, "来源不是合法账号库：" + why, 400);
            return;
        }

        // 恢复前先给当前状态留一份安全备份，避免误操作直接毁库
        string backupFirst = "";
        bool liveExists;
        try { liveExists = await _s.Store.ExistsAsync(UsersFileName); }
        catch { liveExists = false; }
        if (liveExists)
        {
            var (made, _, _, backupError) = await MakeBackupAsync();
            if (made == null)
            {
                await req.WriteErrorAsync(ErrorCodes.Internal, "恢复前自动备份失败，已中止恢复：" + backupError, 500);
                return;
            }
            backupFirst = made;
        }

        if (_s.Accounts == null)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "账号服务不可用，无法恢复", 500);
            return;
        }

        if (overwriteLive)
        {
            var text = Utf8NoBom.GetString(data);
            if (!_s.Accounts.ReplaceUsersJson(text, out var replaceError))
            {
                await req.WriteErrorAsync(ErrorCodes.Internal, "写入账号库失败：" + replaceError, 500);
                return;
            }
        }
        else
        {
            if (!_s.Accounts.ReloadFromDisk())
            {
                await req.WriteErrorAsync(ErrorCodes.Internal, "重载账号库失败", 500);
                return;
            }
        }

        var count = _s.Accounts.UserCount;
        _s.Log.Warn($"管理台恢复了账号库：来源={sourceLabel}，恢复前备份={backupFirst}，当前账号数={count}，全部用户令牌已失效");
        await req.WriteOkAsync(new
        {
            restored = true,
            source = sourceLabel,
            backupBeforeRestore = backupFirst,
            userCount = count,
        });
    }

    /// <summary>POST /api/v1/admin/backup/delete —— 体 {"name":"..."}。</summary>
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
        if (name == UsersFileName)
        {
            await DataCommon.BadRequest(req, "不能删除当前账号库文件 users.json");
            return;
        }
        if (!DataCommon.IsSafeName(name, DataCommon.BackupNamePattern) ||
            !DataCommon.TryResolveBackupPath(name, out _, out var resolved))
        {
            await DataCommon.BadRequest(req, "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json");
            return;
        }

        bool exists;
        try { exists = await _s.Store.ExistsAsync("backups/" + resolved); }
        catch { exists = false; }
        if (!exists)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, "备份不存在：" + resolved, 404);
            return;
        }
        try
        {
            if (!await _s.Store.DeleteAsync("backups/" + resolved))
            {
                await req.WriteErrorAsync(ErrorCodes.NotFound, "备份不存在：" + resolved, 404);
                return;
            }
        }
        catch (Exception ex)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "删除备份失败：" + ex.Message, 500);
            return;
        }

        _s.Log.Info($"管理台删除账号库备份: {resolved}");
        await req.WriteOkAsync(new { deleted = 1 });
    }

    // ------------------------------ 小工具 ------------------------------

    /// <summary>账号库结构校验：根必须是对象且含 users 对象。</summary>
    private static bool LooksLikeAccountDb(byte[] data, out string error)
    {
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "根节点必须是 JSON 对象";
                return false;
            }
            if (!doc.RootElement.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Object)
            {
                error = "缺少 users 对象";
                return false;
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = "不是合法 JSON（" + ex.Message + "）";
            return false;
        }
    }
}
