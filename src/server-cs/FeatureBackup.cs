// FeatureBackup.cs —— 面板功能：账号库备份与恢复
//
// 页面：GET /admin/backup
// 接口：GET  /api/v1/admin/backup            账号库与备份列表快照
//       POST /api/v1/admin/backup/create     立即备份当前 users.json
//       GET  /api/v1/admin/backup/download   下载备份（或当前 users.json）
//       POST /api/v1/admin/backup/restore    从备份 / 当前文件 / 上传内容恢复
//       POST /api/v1/admin/backup/delete     删除一个备份文件
//
// 备份目录：<AppContext.BaseDirectory>/backups/，文件名 users-<yyyyMMdd-HHmmss>.json。
// 保留策略：最多 30 个，超出时删最旧的；**只在创建成功之后**清理（失败不误删历史）。
//
// 安全边界（重要）：
//   1) 所有涉及文件名的入口（下载/恢复/删除）都过同一个白名单函数 IsSafeName：
//      只接受字面量 users.json 或 ^users-[0-9]{8}-[0-9]{6}\.json$，
//      并且额外拒绝 ".."、路径分隔符、Windows 非法文件名字符与控制字符；
//      解析出完整路径后再用 Path.GetFullPath 双重确认父目录就是 backups/，
//      即使白名单被绕过也落不到目录外（防路径穿越）；
//   2) 恢复前先把当前账号库自动备份一次；恢复内容必须能被 JsonDocument 解析成
//      含 users 对象的根对象，校验失败时**不触碰任何现有文件**；
//   3) 写文件一律先写 .tmp 再 File.Move(..., overwrite:true)，避免写一半的坏库；
//   4) 页面本身不含任何账号数据，统计与列表全部由前端带管理员 Bearer 调接口取回，
//      能否看到备份清单完全由 RequireAdmin 把关；
//   5) 恢复会清空全部**用户**令牌（Accounts.ReloadFromDisk），管理员令牌由独立的
//      AdminAuth 管理，不受影响 —— 恢复后当前管理员会话仍可用。
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Xyl;

internal sealed class FeatureBackup : IFeature
{
    private const string PagePath = "/admin/backup";
    private const string ApiPath = "/api/v1/admin/backup";
    private const string CreatePath = "/api/v1/admin/backup/create";
    private const string DownloadPath = "/api/v1/admin/backup/download";
    private const string RestorePath = "/api/v1/admin/backup/restore";
    private const string DeletePath = "/api/v1/admin/backup/delete";

    /// <summary>账号库文件名（对外只暴露这个名字，绝不泄露绝对路径）。</summary>
    private const string UsersFileName = "users.json";

    /// <summary>备份保留上限：超出后删最旧的。</summary>
    private const int MaxBackups = 30;

    /// <summary>恢复操作的确认字面量（大小写敏感，必须手打）。</summary>
    private const string ConfirmWord = "RESTORE";

    /// <summary>单个账号库的大小上限：超过直接拒绝，避免把大文件读进内存。</summary>
    private const long MaxDbBytes = 8L * 1024 * 1024;

    /// <summary>
    /// 备份文件名严格白名单：
    ///   users-yyyyMMdd-HHmmss.json       —— 手动备份（本页「立即备份」生成的）
    ///   auto-users-yyyyMMdd-HHmmss.json  —— 定时任务（FeatureTasks）生成的自动备份
    /// 两者都在本页可见/可下载/可恢复，但各自只裁剪自己的那批，互不删除。
    /// </summary>
    private static readonly Regex BackupNamePattern =
        new(@"^(?:auto-)?users-[0-9]{8}-[0-9]{6}\.json$", RegexOptions.CultureInvariant);

    /// <summary>路径分隔与 Windows 非法文件名字符；出现任何一个都直接拒绝。</summary>
    private static readonly char[] BadNameChars = ['/', '\\', ':', '"', '<', '>', '|', '?', '*'];

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>本页专用微调样式（共享 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "#restoreWord{width:150px;font-family:ui-monospace,Consolas,monospace;letter-spacing:1px}" +
        "#fileInput{max-width:260px}" +
        "#rows .fn{overflow-wrap:anywhere}" +
        "</style>";

    public string Id => "backup";

    public string Title => "备份与恢复";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("备份与恢复", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiState);
        r.Post(CreatePath, ApiCreate);
        r.Get(DownloadPath, ApiDownload);
        r.Post(RestorePath, ApiRestore);
        r.Post(DeletePath, ApiDelete);
    }

    // ------------------------------ 路径与文件名 ------------------------------

    /// <summary>备份目录（绝对路径，仅服务端内部使用，绝不出现在响应里）。</summary>
    private static string BackupDir => Path.Combine(AppContext.BaseDirectory, "backups");

    /// <summary>
    /// 文件名白名单：只认字面量 users.json 或 users-YYYYMMDD-HHMMSS.json。
    /// 先做字符级排除（".."、分隔符、非法字符、控制字符），再用正则锚定整串，
    /// 这样 "..%2f.." 之类的编码串、绝对路径、多余扩展名都会被挡在门外。
    /// </summary>
    private static bool IsSafeName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Length > 64) return false;
        if (name == UsersFileName) return true;
        if (name.Contains("..", StringComparison.Ordinal)) return false;
        if (name.IndexOfAny(BadNameChars) >= 0) return false;
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i])) return false;
        }
        return BackupNamePattern.IsMatch(name);
    }

    /// <summary>
    /// 把白名单文件名解析成绝对路径：users.json 指向当前账号库，其余指向 backups/ 下的备份。
    /// 除了 IsSafeName，这里再用 GetFullPath 比对父目录，双重确保没有跳出 backups/。
    /// </summary>
    private static bool TryResolveSource(AppCtx app, string? rawName, out string fullPath)
    {
        fullPath = "";
        if (rawName is null) return false;
        var name = rawName.Trim();
        if (!IsSafeName(name)) return false;

        if (name == UsersFileName)
        {
            fullPath = app.Accounts.FilePath;
            return true;
        }

        var dir = Path.GetFullPath(BackupDir);
        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(dir, name));
        }
        catch
        {
            // 非法路径字符/过长等，一律当作非法文件名
            return false;
        }
        var parent = Path.GetDirectoryName(candidate);
        if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Path.GetFileName(candidate), name, StringComparison.Ordinal)) return false;
        fullPath = candidate;
        return true;
    }

    /// <summary>列出备份目录里符合命名规则的备份（新 → 旧；文件名含时间戳，按名字倒序即可）。</summary>
    private static List<BackupEntry> ListBackups()
    {
        var list = new List<BackupEntry>();
        var dir = BackupDir;
        try
        {
            if (!Directory.Exists(dir)) return list;
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                var name = Path.GetFileName(path) ?? "";
                if (!BackupNamePattern.IsMatch(name)) continue;   // 目录里放的其他文件一律忽略
                long bytes;
                long created;
                try
                {
                    var fi = new FileInfo(path);
                    bytes = fi.Length;
                    created = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
                }
                catch
                {
                    continue;   // 列目录期间被删/被占用，跳过即可
                }
                list.Add(new BackupEntry(name, bytes, created));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"读取备份目录失败: {ex.Message}");
            return list;
        }
        list.Sort((a, b) => string.CompareOrdinal(b.Name, a.Name));
        return list;
    }

    private sealed record BackupEntry(string Name, long Bytes, long CreatedAt);

    // ------------------------------ 备份 / 清理 ------------------------------

    /// <summary>
    /// 把当前 users.json 复制进 backups/，成功后执行保留策略。
    /// 成功返回备份文件名；失败返回 null 并给出可直接展示的中文错误。
    /// </summary>
    private static string? TryMakeBackup(AppCtx app, out long bytes, out int pruned, out string error)
    {
        bytes = 0;
        pruned = 0;
        error = "";

        var live = app.Accounts.FilePath;
        if (!File.Exists(live))
        {
            error = "账号库文件不存在（服务尚未落盘任何账号），无法备份";
            return null;
        }

        byte[] data;
        try
        {
            data = File.ReadAllBytes(live);
        }
        catch (Exception ex)
        {
            error = "读取账号库失败：" + ex.Message;
            return null;
        }

        var dir = BackupDir;
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            error = "无法创建备份目录：" + ex.Message;
            return null;
        }

        // 同一秒内重复备份时把时间戳顺延，保证文件名不冲突且格式不变
        string? name = null;
        var stamp = DateTime.Now;
        for (var i = 0; i < 120; i++)
        {
            var candidate = "users-" + stamp.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json";
            if (!File.Exists(Path.Combine(dir, candidate)))
            {
                name = candidate;
                break;
            }
            stamp = stamp.AddSeconds(1);
        }
        if (name is null)
        {
            error = "无法分配备份文件名（同一时刻备份过于频繁）";
            return null;
        }

        var dest = Path.Combine(dir, name);
        try
        {
            var tmp = dest + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, dest, overwrite: true);
        }
        catch (Exception ex)
        {
            error = "写入备份文件失败：" + ex.Message;
            return null;
        }

        bytes = data.LongLength;
        pruned = PruneOldBackups();
        return name;
    }

    /// <summary>保留策略：只保留最新的 MaxBackups 个，返回实际删除的数量。</summary>
    private static int PruneOldBackups()
    {
        var list = ListBackups();
        if (list.Count <= MaxBackups) return 0;

        var removed = 0;
        foreach (var old in list.Skip(MaxBackups))
        {
            try
            {
                File.Delete(Path.Combine(BackupDir, old.Name));
                removed++;
            }
            catch (Exception ex)
            {
                Log.Warn($"清理旧备份失败 {old.Name}: {ex.Message}");
            }
        }
        if (removed > 0)
            Log.Info($"备份保留策略：超出 {MaxBackups} 个上限，已删除最旧的 {removed} 个备份");
        return removed;
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/backup —— 账号库与备份清单快照。
    /// usersFile 只给文件名，绝对路径不外泄；backups 按时间新 → 旧。
    /// </summary>
    private static async Task ApiState(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        long usersBytes = 0;
        try
        {
            var live = app.Accounts.FilePath;
            if (File.Exists(live)) usersBytes = new FileInfo(live).Length;
        }
        catch (Exception ex)
        {
            Log.Warn($"读取账号库大小失败: {ex.Message}");
        }

        var backups = ListBackups();
        long totalBytes = 0;
        foreach (var b in backups) totalBytes += b.Bytes;

        var body = Json.Ok(new
        {
            usersFile = UsersFileName,
            usersBytes,
            userCount = app.Accounts.UserCount,
            backups = backups.Select(b => new
            {
                name = b.Name,
                bytes = b.Bytes,
                createdAt = b.CreatedAt,
            }),
            totalBytes,
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>POST /api/v1/admin/backup/create —— 立即备份当前 users.json。</summary>
    private static async Task ApiCreate(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var name = TryMakeBackup(app, out var bytes, out var pruned, out var error);
        if (name is null)
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", error));
            return;
        }

        Log.Info($"管理台创建账号库备份: {name}（{bytes} 字节）");
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            created = true,
            name,
            bytes,
            pruned,
        }));
    }

    /// <summary>
    /// GET /api/v1/admin/backup/download?name=users-20261214-180000.json
    /// name=users.json 表示下载当前线上账号库。文件名一律过白名单，防路径穿越。
    /// </summary>
    private static async Task ApiDownload(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var raw = ctx.Request.Query["name"].ToString();
        if (!TryResolveSource(app, raw, out var path))
        {
            await BadRequest(ctx, "文件名非法：只允许 users.json 或 users-<yyyyMMdd-HHmmss>.json");
            return;
        }
        if (!File.Exists(path))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "文件不存在：" + Path.GetFileName(path)));
            return;
        }

        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "读取文件失败：" + ex.Message));
            return;
        }

        // 必须在 Resp.Bytes 开始写正文之前设置响应头
        ctx.Response.Headers["Content-Disposition"] =
            "attachment; filename=\"" + Path.GetFileName(path) + "\"";
        await Resp.Bytes(ctx, 200, "application/json; charset=utf-8", data);
    }

    /// <summary>
    /// POST /api/v1/admin/backup/restore
    /// 体：{"confirm":"RESTORE","from":"users.json"}
    ///     {"confirm":"RESTORE","name":"users-20261214-180000.json"}
    ///     {"confirm":"RESTORE","content":"{...账号库全文...}"}（页面「从本地文件恢复」用）
    /// 流程：确认字面量 → 解析来源 → 校验内容 → 自动备份当前状态 → 原子写入 → 重载账号库。
    /// 校验失败时不会改动任何现有文件。
    /// </summary>
    private static async Task ApiRestore(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, ConfirmWord, StringComparison.Ordinal))
        {
            await Resp.Json(ctx, 400,
                Json.Error("CONFIRM_MISMATCH", "恢复操作必须传 {\"confirm\":\"RESTORE\"}（大小写敏感）"));
            return;
        }

        var livePath = app.Accounts.FilePath;
        var hasContent = Program.TryString(root, "content", out var contentText);

        string sourceLabel;
        byte[] data;
        bool overwriteLive;

        if (hasContent)
        {
            // 页面「从本地文件恢复」：内容来自浏览器读到的本地 JSON（受 64KB 请求体上限约束）
            sourceLabel = "uploaded-file";
            data = Utf8NoBom.GetBytes(contentText);
            overwriteLive = true;
        }
        else
        {
            string rawName;
            if (!Program.TryString(root, "name", out rawName) &&
                !Program.TryString(root, "from", out rawName))
            {
                await BadRequest(ctx, "缺少字段：需要 name 或 from（示例：{\"confirm\":\"RESTORE\",\"from\":\"users.json\"}）");
                return;
            }

            if (!TryResolveSource(app, rawName, out var srcPath))
            {
                await BadRequest(ctx, "文件名非法：只允许 users.json 或 users-<yyyyMMdd-HHmmss>.json");
                return;
            }
            if (!File.Exists(srcPath))
            {
                await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "来源文件不存在：" + Path.GetFileName(srcPath)));
                return;
            }

            try
            {
                data = File.ReadAllBytes(srcPath);
            }
            catch (Exception ex)
            {
                await Resp.Json(ctx, 500, Json.Error("INTERNAL", "读取来源文件失败：" + ex.Message));
                return;
            }

            sourceLabel = Path.GetFileName(srcPath) ?? "";
            // from:"users.json" 等价于"重载当前文件"：来源即目标，不写回
            overwriteLive = !string.Equals(sourceLabel, UsersFileName, StringComparison.Ordinal);
        }

        if (data.Length == 0)
        {
            await BadRequest(ctx, "来源内容为空，拒绝恢复");
            return;
        }
        if (data.LongLength > MaxDbBytes)
        {
            await BadRequest(ctx, $"来源文件过大（{data.LongLength} 字节，上限 {MaxDbBytes} 字节）");
            return;
        }
        if (!LooksLikeAccountDb(data, out var why))
        {
            // 关键：校验失败绝不改动现有文件
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "来源不是合法账号库：" + why));
            return;
        }

        // 恢复前先给当前状态留一份安全备份，避免误操作直接毁库
        string backupFirst = "";
        if (File.Exists(livePath))
        {
            var made = TryMakeBackup(app, out _, out _, out var backupError);
            if (made is null)
            {
                await Resp.Json(ctx, 500,
                    Json.Error("INTERNAL", "恢复前自动备份失败，已中止恢复：" + backupError));
                return;
            }
            backupFirst = made;
        }

        if (overwriteLive)
        {
            try
            {
                WriteAtomic(livePath, data);
            }
            catch (Exception ex)
            {
                await Resp.Json(ctx, 500, Json.Error("INTERNAL", "写入账号库失败：" + ex.Message));
                return;
            }
        }

        app.Accounts.ReloadFromDisk();
        var count = app.Accounts.UserCount;
        Log.Warn($"管理台恢复了账号库：来源={sourceLabel}，恢复前备份={backupFirst}，当前账号数={count}，" +
                 "全部用户令牌已失效");

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            restored = true,
            source = sourceLabel,
            backupBeforeRestore = backupFirst,
            userCount = count,
        }));
    }

    /// <summary>POST /api/v1/admin/backup/delete —— 体 {"name":"users-20261214-180000.json"}。</summary>
    private static async Task ApiDelete(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "name", out var rawName))
        {
            await BadRequest(ctx, "缺少字符串字段 name");
            return;
        }

        if (!TryResolveSource(app, rawName, out var path))
        {
            await BadRequest(ctx, "文件名非法：只允许 users.json 或 users-<yyyyMMdd-HHmmss>.json");
            return;
        }
        if (string.Equals(Path.GetFileName(path), UsersFileName, StringComparison.Ordinal))
        {
            await BadRequest(ctx, "不能删除当前账号库文件 users.json");
            return;
        }
        if (!File.Exists(path))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "备份不存在：" + Path.GetFileName(path)));
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "删除备份失败：" + ex.Message));
            return;
        }

        Log.Info($"管理台删除账号库备份: {Path.GetFileName(path)}");
        await Resp.Json(ctx, 200, Json.Ok(new { deleted = 1 }));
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
            if (!doc.RootElement.TryGetProperty("users", out var users) ||
                users.ValueKind != JsonValueKind.Object)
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

    /// <summary>原子写：先写 .tmp 再 rename 覆盖，避免中途失败留下半截文件。</summary>
    private static void WriteAtomic(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, overwrite: true);
    }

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
    // 注意：这里只有占位符 "-"，所有真实数字与条目都由脚本经鉴权接口取回后写入。

    private const string Body = """
<div class="card">
  <h1>账号库备份与恢复</h1>
  <p class="muted small">备份文件位于服务端程序目录下的 <span class="mono">backups/</span>，文件名形如
    <span class="mono">users-20261214-180000.json</span>；自动保留最近 30 个，超出时删除最旧的。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">账号总数</div>
      <div class="v" id="s-users">-</div>
      <div class="sub">当前内存中的账号数</div>
    </div>
    <div class="stat">
      <div class="k">备份文件数</div>
      <div class="v" id="s-count">-</div>
      <div class="sub">backups/ 下的备份（上限 30）</div>
    </div>
    <div class="stat">
      <div class="k">备份总占用</div>
      <div class="v" id="s-bytes">-</div>
      <div class="sub">全部备份文件字节合计</div>
    </div>
    <div class="stat">
      <div class="k">最近一次备份</div>
      <div class="v" id="s-last">-</div>
      <div class="sub">服务器本地时区</div>
    </div>
  </div>
</div>

<div class="card">
  <h2>手动备份</h2>
  <div class="toolbar">
    <button id="btnCreate" type="button" class="primary">立即备份</button>
    <button id="btnDlLive" type="button">下载当前 users.json</button>
    <button id="btnRefresh" type="button">刷新</button>
    <span class="grow"></span>
    <span class="small muted" id="liveInfo">-</span>
  </div>
  <div id="msg" class="msg"></div>
  <p class="muted small mt">「立即备份」把当前 users.json 复制进 backups/；只有创建成功后才执行保留策略。
    备份与恢复都需要管理员令牌：请先在 <a href="/admin">/admin</a> 用管理员密码登录。</p>
</div>

<div class="card">
  <h2>从本地文件恢复</h2>
  <p class="muted small">选择一份结构与 users.json 相同的账号库文件，在输入框里<b>手打 RESTORE</b> 后才能提交。
    恢复前会自动为当前状态再备份一次；恢复后<b>全部用户令牌失效</b>，需重新登录（管理员令牌不受影响）。</p>
  <div class="toolbar">
    <input id="fileInput" type="file" accept=".json">
    <input id="restoreWord" type="text" placeholder="输入 RESTORE" autocomplete="off" spellcheck="false">
    <button id="btnRestoreFile" type="button" class="danger" disabled>从文件恢复</button>
  </div>
  <div class="small muted mt">请求体上限 64KB，故本地文件需小于 48KB（一般可容纳数百个账号）。
    更大的账号库请先放到服务端 backups/ 目录，再用下方列表恢复。</div>
</div>

<div class="card">
  <h2>备份列表</h2>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr><th>文件名</th><th>大小</th><th>时间</th><th class="right">操作</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">暂无备份文件</div>
  <div class="small mt muted">「恢复到此处」会用该备份覆盖当前账号库（先自动备份当前状态）；
    「删除」只删这一个备份文件，不影响当前账号库。</div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------
    // 不拼 innerHTML：文件名与消息一律 textContent 赋值，天然免疫注入。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var wrap = document.getElementById('wrap');
  var rowsEl = document.getElementById('rows');
  var empty = document.getElementById('empty');
  var createBtn = document.getElementById('btnCreate');
  var fileInput = document.getElementById('fileInput');
  var restoreWord = document.getElementById('restoreWord');
  var fileBtn = document.getElementById('btnRestoreFile');

  var backups = [];   // 最近一次接口返回的备份条目：{name, bytes, createdAt}

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function setText(id, text){
    var el = document.getElementById(id);
    if (el) el.textContent = text;
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  function fmtTime(ts){
    if (!ts) return '-';
    var d = new Date(ts * 1000);
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + ' ' +
      pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

  function one(x){ return String(Math.round(x * 10) / 10); }
  function two(x){ return String(Math.round(x * 100) / 100); }

  /* 与 Shell.Bytes 同格式：B / KB / MB / GB */
  function fmtBytes(b){
    var v = Number(b);
    if (!isFinite(v) || v < 0) v = 0;
    if (v < 1024) return v + ' B';
    if (v < 1048576) return one(v / 1024) + ' KB';
    if (v < 1073741824) return one(v / 1048576) + ' MB';
    return two(v / 1073741824) + ' GB';
  }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  /* 统一请求：401 就地提示并清掉本地令牌；解析失败返回 null */
  function api(url, payload){
    var opt = {headers: hdr(), cache: 'no-store'};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    });
  }

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = (text === null || text === undefined) ? '' : String(text);
    tr.appendChild(td);
    return td;
  }

  function actionBtn(td, label, act, name, danger){
    var btn = document.createElement('button');
    btn.type = 'button';
    btn.className = danger ? 'danger' : '';
    btn.textContent = label;
    btn.setAttribute('data-act', act);
    btn.setAttribute('data-name', name);
    td.appendChild(btn);
    td.appendChild(document.createTextNode(' '));
  }

  /* 一行备份：下载 / 恢复到此处 / 删除，全部走事件委托 */
  function rowOf(b){
    var tr = document.createElement('tr');
    cell(tr, b.name, 'mono fn');
    cell(tr, fmtBytes(b.bytes), 'mono nowrap');
    cell(tr, fmtTime(b.createdAt), 'nowrap');
    var td = cell(tr, '', 'right nowrap');
    actionBtn(td, '下载', 'dl', b.name, false);
    actionBtn(td, '恢复到此处', 'restore', b.name, false);
    actionBtn(td, '删除', 'del', b.name, true);
    return tr;
  }

  function render(){
    rowsEl.textContent = '';
    for (var i = 0; i < backups.length; i++) rowsEl.appendChild(rowOf(backups[i]));
    if (backups.length) {
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    } else {
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
      empty.textContent = '暂无备份文件';
    }
  }

  function load(){
    return api('/api/v1/admin/backup').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var list = d.backups || [];
      backups = [];
      for (var i = 0; i < list.length; i++) {
        backups.push({
          name: String(list[i].name || ''),
          bytes: Number(list[i].bytes) || 0,
          createdAt: Number(list[i].createdAt) || 0
        });
      }

      setText('s-users', String(Number(d.userCount) || 0));
      setText('s-count', String(backups.length));
      setText('s-bytes', fmtBytes(d.totalBytes));
      setText('s-last', backups.length ? fmtTime(backups[0].createdAt) : '尚无备份');
      setText('liveInfo', '当前账号库 ' + String(d.usersFile || 'users.json') + ' ' +
        fmtBytes(d.usersBytes) + '，共 ' + (Number(d.userCount) || 0) + ' 个账号');

      render();
      setMsg('共 ' + backups.length + ' 个备份文件');
    });
  }

  function doCreate(){
    if (!atoken) { setMsg('尚未登录管理台，无法备份', 'err'); return; }
    createBtn.disabled = true;
    setMsg('正在备份…');
    api('/api/v1/admin/backup/create', {}).then(function(j){
      createBtn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('备份失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      var extra = (Number(d.pruned) || 0) > 0 ? ('，已清理 ' + d.pruned + ' 个旧备份') : '';
      setMsg('已创建备份 ' + String(d.name || '') + '（' + fmtBytes(d.bytes) + '）' + extra, 'ok');
      load();
    });
  }

  /* 下载：带 Bearer 取 blob，再用 <a download> 落盘（直接跳链带不上令牌） */
  function download(name){
    if (!atoken) { setMsg('尚未登录管理台，无法下载', 'err'); return; }
    setMsg('正在准备下载 ' + name + ' …');
    var cd = '';
    fetch('/api/v1/admin/backup/download?name=' + encodeURIComponent(name),
      {headers: hdr(), cache: 'no-store'}).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      if (!r.ok) {
        return r.json().then(function(j){
          setMsg('下载失败：' + errText(j), 'err');
          return null;
        }, function(){
          setMsg('下载失败：HTTP ' + r.status, 'err');
          return null;
        });
      }
      cd = r.headers.get('Content-Disposition') || '';
      return r.blob();
    }).then(function(b){
      if (!b) return;
      var m = /filename="([^"]+)"/.exec(cd);
      var fname = (m && m[1]) ? m[1] : name;
      var url = URL.createObjectURL(b);
      var a = document.createElement('a');
      a.href = url;
      a.download = fname;
      document.body.appendChild(a);
      a.click();
      setTimeout(function(){
        if (a.parentNode) a.parentNode.removeChild(a);
        URL.revokeObjectURL(url);
      }, 2000);
      setMsg('已开始下载 ' + fname, 'ok');
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
    });
  }

  function afterRestore(d){
    var src = d.source === 'uploaded-file' ? '本地文件' : String(d.source || '-');
    var bk = d.backupBeforeRestore ? String(d.backupBeforeRestore) : '（无，原本无账号库）';
    setMsg('已恢复（来源 ' + src + '，恢复前已备份为 ' + bk + '，当前账号数 ' +
      (Number(d.userCount) || 0) + '）。已恢复，全部用户令牌已失效，请重新登录；' +
      '管理员令牌不受影响，当前管理台仍可用。', 'ok');
    restoreWord.value = '';
    syncFileBtn();
    fileInput.value = '';
    load();
  }

  function restoreBackup(name){
    if (!atoken) { setMsg('尚未登录管理台，无法恢复', 'err'); return; }
    var answer = window.prompt('将用备份 ' + name + ' 覆盖当前账号库。\n' +
      '恢复前会自动为当前状态再备份一次；恢复后全部用户令牌失效（管理员令牌不受影响）。\n' +
      '确认请输入 RESTORE（全大写）：', '');
    if (answer === null) return;
    if (answer !== 'RESTORE') { setMsg('未执行恢复：输入不是 RESTORE', 'err'); return; }

    setMsg('正在恢复…');
    api('/api/v1/admin/backup/restore', {confirm: 'RESTORE', name: name}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('恢复失败：' + errText(j), 'err'); return; }
      afterRestore(j.data || {});
    });
  }

  function delBackup(name){
    if (!atoken) { setMsg('尚未登录管理台，无法删除', 'err'); return; }
    if (!window.confirm('确认删除备份 ' + name + ' ？此操作不可撤销（当前账号库不受影响）。')) return;
    api('/api/v1/admin/backup/delete', {name: name}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('删除失败：' + errText(j), 'err'); return; }
      setMsg('已删除备份 ' + name, 'ok');
      load();
    });
  }

  function syncFileBtn(){
    var ok = (restoreWord.value === 'RESTORE');
    fileBtn.disabled = !ok;
    fileBtn.className = ok ? 'danger' : '';
  }

  function restoreFromFile(){
    if (!atoken) { setMsg('尚未登录管理台，无法恢复', 'err'); return; }
    if (restoreWord.value !== 'RESTORE') {
      setMsg('请先在输入框里手打 RESTORE 再提交', 'err');
      return;
    }
    var f = (fileInput.files && fileInput.files[0]) ? fileInput.files[0] : null;
    if (!f) { setMsg('请先选择要恢复的 .json 文件', 'err'); return; }
    if (f.size > 48 * 1024) {
      setMsg('文件过大（' + fmtBytes(f.size) + '）：请求体上限 64KB，请选择小于 48KB 的账号库文件', 'err');
      return;
    }

    var reader = new FileReader();
    reader.onerror = function(){ setMsg('读取本地文件失败', 'err'); };
    reader.onload = function(){
      var text = String(reader.result || '');
      fileBtn.disabled = true;
      setMsg('正在从文件恢复…');
      api('/api/v1/admin/backup/restore', {confirm: 'RESTORE', content: text}).then(function(j){
        syncFileBtn();
        if (!j) return;
        if (!j.ok) { setMsg('恢复失败：' + errText(j), 'err'); return; }
        afterRestore(j.data || {});
      });
    };
    reader.readAsText(f, 'utf-8');
  }

  /* ---------------- 事件绑定 ---------------- */

  createBtn.onclick = doCreate;
  document.getElementById('btnRefresh').onclick = function(){ load(); };
  document.getElementById('btnDlLive').onclick = function(){ download('users.json'); };
  restoreWord.oninput = syncFileBtn;
  fileBtn.onclick = restoreFromFile;

  /* 行内按钮走事件委托：重绘后无需重新绑定 */
  rowsEl.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== rowsEl) {
      if (t.getAttribute) {
        var act = t.getAttribute('data-act');
        if (act) {
          var name = t.getAttribute('data-name') || '';
          if (act === 'dl') download(name);
          else if (act === 'restore') restoreBackup(name);
          else if (act === 'del') delBackup(name);
          return;
        }
      }
      t = t.parentNode;
    }
  };

  syncFileBtn();

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    wrap.classList.add('hidden');
    empty.classList.remove('hidden');
    empty.textContent = '未登录管理台，无法读取备份清单';
  }
})();
""";
}
