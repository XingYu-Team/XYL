// DoctorFeature.cs —— 功能 doctor：数据体检（只报告，附可选孤儿皮肤修复；迁移自旧 FeatureDoctor.cs）。
// 默认只读；唯一写操作 POST /fix-orphan-skins 需 confirm:"FIX"，且账号库为空时拒绝执行。
// 跨插件只读经 IStore（messages.json/skins.json/users.json/cache/backups/trash）或 Resolve 服务（ISkinStore/IBanStore/IAccountStore）。
using System.Diagnostics;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Data;

internal sealed class DoctorFeature
{
    private const string PagePath = "/admin/doctor";
    private const string ApiPath = "/api/v1/admin/doctor";
    private const string FixSkinsPath = "/api/v1/admin/doctor/fix-orphan-skins";
    private const string ConfirmWord = "FIX";
    private const int MaxItemsPerCheck = DataCommon.MaxItemsPerCheck;
    private const long MaxReadBytes = 16L * 1024 * 1024;

    private readonly DataServices _s;

    public DoctorFeature(DataServices s) => _s = s;

    public void Register(IPluginContext ctx)
    {
        ctx.Feature("doctor", "数据体检", PagePath);
        ctx.Nav("数据与备份", PagePath, "数据体检");

        var baseDir = AppContext.BaseDirectory;
        var page = new PageData();
        page.Vars["usersPath"] = "users.json";
        page.Vars["baseDir"] = baseDir;
        page.Vars["messagesPath"] = Path.Combine(baseDir, "messages.json");
        page.Vars["trashPath"] = Path.Combine(baseDir, "trash");
        page.Vars["backupsPath"] = Path.Combine(baseDir, "backups");
        ctx.Page(PagePath, "doctor", page);

        ctx.Route("GET", ApiPath, ApiCheck);
        ctx.Route("POST", FixSkinsPath, ApiFixOrphanSkins);
    }

    // ------------------------------ 结果模型 ------------------------------

    private sealed record CheckResult(string Id, string Title, string Severity, string Detail, int Count, List<string> Items);

    // ------------------------------ 接口：体检 ------------------------------

    private async Task ApiCheck(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var sw = Stopwatch.StartNew();
        var users = _s.Accounts?.ListUsers() ?? Array.Empty<UserSummary>();
        var names = new HashSet<string>(users.Select(u => u.Username), StringComparer.Ordinal);

        var checks = new List<CheckResult>
        {
            CheckOrphanSkins(names),
            CheckOrphanTokens(names),
            CheckOrphanBans(names),
            await CheckOrphanMessagesAsync(names),
            await CheckSnapshotsAsync(),
            await CheckAccountFileAsync(),
            await CheckCacheOrphansAsync(),
            CheckSkinFiles(),
        };

        var errors = checks.Count(c => c.Severity == "err");
        var warnings = checks.Count(c => c.Severity == "warn");

        await req.WriteOkAsync(new
        {
            total = errors + warnings,
            errors,
            warnings,
            stats = new
            {
                accounts = _s.Accounts?.UserCount ?? 0,
                skins = SafeSkinCount(),
                tokens = _s.Accounts?.ActiveTokenCount ?? 0,
            },
            checks = checks.Select(c => new
            {
                id = c.Id,
                title = c.Title,
                severity = c.Severity,
                ok = c.Severity == "ok",
                detail = c.Detail,
                count = c.Count,
                items = c.Items,
            }),
            elapsedMs = sw.ElapsedMilliseconds,
        });
    }

    // ------------------------------ 检查：皮肤 ------------------------------

    private CheckResult CheckOrphanSkins(HashSet<string> names)
    {
        const string id = "orphan-skins";
        const string title = "孤儿皮肤";
        List<SkinInfo> skins;
        try { skins = _s.Skins?.List()?.ToList() ?? new List<SkinInfo>(); }
        catch (Exception ex) { return new CheckResult(id, title, "err", $"读取皮肤库失败：{ex.Message}", 0, new List<string>()); }

        var bad = new List<string>();
        foreach (var s in skins)
        {
            if (names.Contains(s.Username)) continue;
            bad.Add($"{s.Username}（{s.Model}，{DataCommon.Bytes(s.Bytes)}，更新于 {DataCommon.TimeOf(s.UpdatedAt)}）");
        }

        var detail = skins.Count == 0
            ? "皮肤库为空，无需检查"
            : $"皮肤 {skins.Count} 个，其中 {bad.Count} 个的用户名已不在账号库。" +
              "这类皮肤不会被任何角色用到，纹理接口也查不到人。定时任务页的 prune-skins 会按期直接删除，本页只报告。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    private CheckResult CheckSkinFiles()
    {
        const string id = "skin-files";
        const string title = "皮肤文件缺失";
        List<SkinInfo> skins;
        try { skins = _s.Skins?.List()?.ToList() ?? new List<SkinInfo>(); }
        catch (Exception ex) { return new CheckResult(id, title, "err", $"读取皮肤库失败：{ex.Message}", 0, new List<string>()); }

        var bad = new List<string>();
        foreach (var s in skins)
        {
            byte[] bytes;
            try { bytes = _s.Skins.ReadBytes(s.Uuid); }
            catch (Exception ex) { bad.Add($"{s.Username}：读取异常（{ex.Message}）"); continue; }
            if (bytes == null || bytes.Length == 0)
                bad.Add($"{s.Username}（应有 skins/{DataCommon.StripDashes(s.Uuid)}.png，{DataCommon.Bytes(s.Bytes)}）");
        }

        var detail = skins.Count == 0
            ? "皮肤库为空，无需检查"
            : $"皮肤 {skins.Count} 个，其中 {bad.Count} 个的元数据在、PNG 文件缺失或为空（纹理请求会 404）。" +
              "修复方式：让该玩家重新上传皮肤（SkinStore.Set 会重建文件），或删掉这条元数据。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 检查：令牌 ------------------------------

    private CheckResult CheckOrphanTokens(HashSet<string> names)
    {
        const string id = "orphan-tokens";
        const string title = "孤儿令牌";
        IReadOnlyList<TokenView> tokens;
        try { tokens = _s.Accounts?.ListTokens() ?? Array.Empty<TokenView>(); }
        catch (Exception ex) { return new CheckResult(id, title, "err", $"读取令牌表失败：{ex.Message}", 0, new List<string>()); }

        var bad = new List<string>();
        foreach (var t in tokens)
        {
            if (names.Contains(t.Username)) continue;
            bad.Add($"{t.Username}（签发于 {DataCommon.TimeOf(t.IssuedAt)}，令牌 {DataCommon.MaskToken(t.Token)}，uuid {t.Uuid}）");
        }

        var detail = tokens.Count == 0
            ? "当前没有活跃令牌"
            : $"活跃令牌 {tokens.Count} 个，其中 {bad.Count} 个的持有者已不在账号库。" +
              "正常情况下删号会连带吊销令牌，出现即说明有路径绕过了 Accounts.DeleteUser；重启进程即可清空。";
        return Make(id, title, bad.Count, "err", detail, bad);
    }

    // ------------------------------ 检查：封禁 ------------------------------

    private CheckResult CheckOrphanBans(HashSet<string> names)
    {
        const string id = "orphan-bans";
        const string title = "封禁指向不存在账号";
        IReadOnlyList<BanEntry> bans;
        try { bans = _s.Bans?.List() ?? Array.Empty<BanEntry>(); }
        catch (Exception ex) { return new CheckResult(id, title, "err", $"读取封禁表失败：{ex.Message}", 0, new List<string>()); }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var bad = new List<string>();
        foreach (var b in bans)
        {
            if (names.Contains(b.Username)) continue;
            string remain;
            if (b.ExpiresAt == null || b.ExpiresAt.Value.ToUnixTimeSeconds() <= 0)
            {
                remain = "永久";
            }
            else
            {
                var exp = b.ExpiresAt.Value.ToUnixTimeSeconds();
                remain = $"{DataCommon.Time(exp)}（{DataCommon.Duration(Math.Max(0, exp - now))}后到期）";
            }
            bad.Add($"{b.Username}（原因：{DataCommon.Clip(b.Reason, 40)}；{remain}）");
        }

        var detail = bans.Count == 0
            ? "封禁表为空"
            : $"封禁 {bans.Count} 条，其中 {bad.Count} 条指向不存在的账号（多半是删号后没解封）。" +
              "本页不提供修复接口：bans.json 由封禁功能的内存态独占，外部直接改文件会让下一次写入把旧状态整体覆盖回去。" +
              "手工修复：在封禁页对同名条目解封后重新封禁目标，或停服后编辑 bans.json 再启动。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 检查：私信 ------------------------------

    private async Task<CheckResult> CheckOrphanMessagesAsync(HashSet<string> names)
    {
        const string id = "orphan-messages";
        const string title = "私信指向不存在账号";

        string text;
        try { text = await _s.Store.ReadTextAsync("messages.json"); }
        catch (Exception ex) { return new CheckResult(id, title, "warn", $"读取 messages.json 失败：{ex.Message}", 0, new List<string>()); }
        if (text == null)
            return new CheckResult(id, title, "ok", "messages.json 不存在（还没有人收发过私信）", 0, new List<string>());
        if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxReadBytes)
            return new CheckResult(id, title, "warn", $"messages.json 体积超过 {DataCommon.Bytes(MaxReadBytes)} 上限，本次跳过解析", 0, new List<string>());

        var bad = new List<string>();
        var total = 0;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new CheckResult(id, title, "warn", "messages.json 根节点不是 JSON 对象，无法解析收件人", 0, new List<string>());
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return new CheckResult(id, title, "warn", "messages.json 缺少 items 数组，无法解析收件人", 0, new List<string>());

            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                total++;
                var to = el.TryGetProperty("to", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "").Trim() : "";
                if (to.Length == 0)
                {
                    bad.Add($"第 {total} 条：缺少收件人字段（本功能与私信页在读取时都会丢弃该条）");
                    continue;
                }
                if (names.Contains(to)) continue;
                var title2 = el.TryGetProperty("title", out var ti) && ti.ValueKind == JsonValueKind.String ? (ti.GetString() ?? "").Trim() : "";
                bad.Add($"第 {total} 条 → {to}（标题：{DataCommon.Clip(title2, 30)}）");
            }
        }
        catch (JsonException ex)
        {
            return new CheckResult(id, title, "warn",
                $"messages.json 不是合法 JSON（{ex.Message}）；私信页读取时会把整份文件当空列表处理", 0, new List<string>());
        }

        var detail = total == 0
            ? "messages.json 里没有条目"
            : $"解析到 {total} 条私信，其中 {bad.Count} 条的收件人已不在账号库。" +
              "这些信永远不会被投递成功，收件箱也看不到归属人；可选做法是让私信页清理，或直接从 messages.json 删除。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 检查：快照 / 备份 ------------------------------

    private async Task<CheckResult> CheckSnapshotsAsync()
    {
        const string id = "snapshots";
        const string title = "快照 / 备份可用性";
        var dirs = new[] { "trash", "backups" };

        var bad = new List<string>();
        var total = 0;
        foreach (var dir in dirs)
        {
            var rels = await DataCommon.ListRelAsync(_s.Store, dir, "*.json");
            foreach (var rel in rels)
            {
                total++;
                var name = DataCommon.NameOf(rel);
                byte[] data;
                try { data = await _s.Store.ReadBytesAsync(rel); }
                catch (Exception ex)
                {
                    bad.Add($"{dir}/{name}：读取失败（{ex.Message}）");
                    continue;
                }
                if (data == null)
                {
                    bad.Add($"{dir}/{name}：文件不存在");
                    continue;
                }
                var (ok, error, records, broken) = InspectAccountFile(data);
                if (!ok) bad.Add($"{dir}/{name}：{error}");
                else if (broken > 0) bad.Add($"{dir}/{name}：{records} 条记录里 {broken} 条缺少 salt/hash");
            }
        }

        var detail = total == 0
            ? "trash/ 与 backups/ 下没有 JSON 文件（还未产生快照或备份）"
            : $"扫描 {total} 份快照/备份，其中 {bad.Count} 份无法当作合法账号库使用。" +
              "这类文件恢复后会让部分账号凭空消失（Accounts.Load 只 Warn 后跳过），恢复前务必先核对。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 检查：账号库结构 ------------------------------

    private async Task<CheckResult> CheckAccountFileAsync()
    {
        const string id = "account-file";
        const string title = "账号库结构";
        var live = _s.Accounts?.UserCount ?? 0;

        string text;
        try { text = await _s.Store.ReadTextAsync("users.json"); }
        catch (Exception ex)
        {
            return new CheckResult(id, title, "err", $"users.json 读取失败：{ex.Message}", 0, new List<string>());
        }

        if (text == null)
        {
            var sev = live == 0 ? "ok" : "err";
            var why = live == 0
                ? "users.json 不存在，账号库为空（正常：还没有人登录过）"
                : $"users.json 不存在，但内存里有 {live} 个账号（文件可能被外部移动或删除）";
            return new CheckResult(id, title, sev, why, 0, new List<string>());
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var (ok, error, records, broken) = InspectAccountFile(bytes);
        if (!ok)
        {
            return new CheckResult(id, title, "err",
                $"users.json 解析失败：{error}。Accounts.Load 遇到这种情况会按空库处理" +
                (live > 0 ? $"（当前内存仍有 {live} 个账号，因为启动后没有重新加载）" : ""),
                0, new List<string>());
        }

        var items = new List<string>();
        var count = broken;
        if (records != live)
        {
            count += Math.Abs(records - live);
            items.Add($"users.json 记录 {records} 条，内存账号 {live} 个，差 {records - live} 条：" +
                      "有记录在加载时被跳过，或文件被外部改动过");
        }
        if (broken > 0)
            items.Add($"缺失 salt/hash 的记录 {broken} 条：这些账号无法登录，需要手工补字段或删除");

        var severity = records != live ? "err" : (broken > 0 ? "warn" : "ok");
        var detail = $"users.json 记录 {records} 条，内存账号 {live} 个，缺失 salt/hash {broken} 条";
        return new CheckResult(id, title, severity, detail, count, items);
    }

    // ------------------------------ 检查：版本缓存 ------------------------------

    private async Task<CheckResult> CheckCacheOrphansAsync()
    {
        const string id = "cache-orphans";
        const string title = "版本缓存空文件";
        var rels = await DataCommon.ListRelAsync(_s.Store, "cache", "version_*.json");
        var bad = new List<string>();
        foreach (var rel in rels)
        {
            byte[] data = null;
            try { data = await _s.Store.ReadBytesAsync(rel); }
            catch { /* 视为不可读 */ }
            if (data != null && data.Length > 0) continue;
            bad.Add(DataCommon.NameOf(rel) + "（0 字节或不可读）");
        }

        var detail = rels.Count == 0
            ? "没有已缓存的版本元数据"
            : $"已缓存 {rels.Count} 个版本，其中 {bad.Count} 个是 0 字节或不可读。" +
              "这类条目请求时会当作未命中并回源重建，也可以在版本缓存页删掉。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 接口：修复孤儿皮肤 ------------------------------

    private async Task ApiFixOrphanSkins(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var (ok, root) = await DataCommon.ReadJsonObjectAsync(req);
        if (!ok) return;

        if (!DataCommon.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, ConfirmWord, StringComparison.Ordinal))
        {
            await DataCommon.BadRequest(req, $"缺少确认字段：必须传 {{\"confirm\":\"{ConfirmWord}\"}}（大小写敏感）");
            return;
        }

        var users = _s.Accounts?.ListUsers() ?? Array.Empty<UserSummary>();
        if (users.Count == 0)
        {
            // 账号库为空时，"所有皮肤都是孤儿"这个结论可推导但不可接受：宁可失败也不动手
            await DataCommon.BadRequest(req, "账号库为空，拒绝执行（否则会把全部皮肤当成孤儿删掉）");
            return;
        }
        var names = new HashSet<string>(users.Select(u => u.Username), StringComparer.Ordinal);

        var deleted = 0;
        var failed = 0;
        var skipped = 0;
        var errors = new List<string>();
        List<SkinInfo> skins;
        try { skins = _s.Skins?.List()?.ToList() ?? new List<SkinInfo>(); }
        catch (Exception ex)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "读取皮肤库失败：" + ex.Message, 500);
            return;
        }

        foreach (var s in skins)
        {
            if (names.Contains(s.Username)) continue;
            // 复核一次：从体检到点击之间可能刚建好同名账号
            if (_s.Accounts.UserExists(s.Username))
            {
                skipped++;
                continue;
            }
            bool done;
            try { done = _s.Skins.Delete(s.Uuid); }
            catch (Exception ex)
            {
                failed++;
                if (errors.Count < MaxItemsPerCheck) errors.Add($"{s.Username}：{ex.Message}");
                continue;
            }
            if (done) deleted++;
            else
            {
                failed++;
                if (errors.Count < MaxItemsPerCheck) errors.Add($"{s.Username}：删除失败（条目可能已被并发删除）");
            }
        }

        _s.Log.Info($"数据体检：删除孤儿皮肤 {deleted} 个（失败 {failed}，跳过 {skipped}）");
        await req.WriteOkAsync(new
        {
            deleted,
            failed,
            skipped,
            errors,
            note = "只删除了用户名不在账号库的皮肤条目与 PNG；账号、令牌、封禁、私信均未改动。" +
                   "玩家重新上传皮肤即可恢复。",
        });
    }

    // ------------------------------ 只读解析工具 ------------------------------

    /// <summary>把一份 JSON 当作账号库解析。Records = users 记录总数，Broken = 缺 salt/hash 或非对象数。</summary>
    private static (bool Ok, string Error, int Records, int Broken) InspectAccountFile(byte[] data)
    {
        var records = 0;
        var broken = 0;
        try
        {
            if (data == null || data.Length == 0) return (false, "文件为空", 0, 0);
            if (data.LongLength > MaxReadBytes)
                return (false, $"文件过大（{DataCommon.Bytes(data.LongLength)}，上限 {DataCommon.Bytes(MaxReadBytes)}）", 0, 0);

            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, "根节点不是 JSON 对象", 0, 0);
            if (!doc.RootElement.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Object)
                return (false, "缺少 users 对象", 0, 0);

            foreach (var u in users.EnumerateObject())
            {
                records++;
                if (u.Value.ValueKind != JsonValueKind.Object)
                {
                    broken++;
                    continue;
                }
                var salt = u.Value.TryGetProperty("salt", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                var hash = u.Value.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                if (string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(hash)) broken++;
            }
            return (true, "", records, broken);
        }
        catch (JsonException ex)
        {
            return (false, "不是合法 JSON（" + ex.Message + "）", records, broken);
        }
        catch (Exception ex)
        {
            return (false, "读取失败：" + ex.Message, records, broken);
        }
    }

    // ------------------------------ 小工具 ------------------------------

    private static CheckResult Make(string id, string title, int badCount, string severityWhenBad,
        string detail, List<string> allItems)
    {
        var severity = badCount == 0 ? "ok" : severityWhenBad;
        var items = new List<string>();
        for (var i = 0; i < allItems.Count && i < MaxItemsPerCheck; i++) items.Add(allItems[i]);
        if (allItems.Count > MaxItemsPerCheck)
            items.Add($"还有 {allItems.Count - MaxItemsPerCheck} 条未列出");
        return new CheckResult(id, title, severity, detail, badCount, items);
    }

    private int SafeSkinCount()
    {
        try { return _s.Skins?.List().Count ?? 0; }
        catch { return 0; }
    }
}
