// FeatureBackupDiff.cs —— 面板功能：备份/快照恢复前的差异对比（纯只读）
//
// 页面：GET /admin/backupdiff
// 接口：GET /api/v1/admin/backupdiff            总览：当前账号数 + 每份备份与当前库的差异摘要
//       GET /api/v1/admin/backupdiff?name=<文件名>  单份备份的详细差异
//
// 为什么需要它：
//   /admin/backup 的「恢复」是**整份覆盖 + ReloadFromDisk**，备份里没有的账号会被静默抹掉；
//   而备份列表只有 name / bytes / createdAt，看不出"这份备份比当前少了谁"。
//   本功能在恢复之前把"会丢谁、会多谁"逐条摊开，误点一次不再等于真丢号。
//
// 只读保证（本文件的核心边界）：
//   1) 全文件不出现任何写操作：不调用 File.Write*/File.Delete/Directory.CreateDirectory/
//      File.Move，不调用 Accounts.ReloadFromDisk，不调用 Accounts 的任何写入方法；
//   2) 读备份只用 FileStream(Access=Read, Share=ReadWrite|Delete)，既不改内容，
//      也不会把正在被定时任务写入的备份锁住；
//   3) 目录只用 Directory.EnumerateFiles / Directory.Exists 只读枚举，
//      目录不存在时返回空列表，绝不顺手创建；
//   4) 文件名白名单在本文件内独立实现（不改 FeatureBackup.cs）：
//      只接受 ^users-[0-9]{8}-[0-9]{6}(-[0-9]+)?\.json$ 与
//         ^auto-users-[0-9]{8}-[0-9]{6}\.json$，
//      并额外拒绝 ".."、路径分隔符、Windows 非法文件名字符与控制字符；
//      解析出绝对路径后用 Path.GetFullPath 再确认父目录就是 backups/，
//      白名单被绕过也落不到目录外（防路径穿越）；
//   5) 页面与接口本身不含账号密码摘要，只回传用户名与创建时间；
//      能不能看到差异完全由 Program.RequireAdmin 把关。
//
// 口径说明（与 Account 库一致）：
//   · 用户名比较一律 StringComparison.Ordinal（账号库的字典就是这个比较器）；
//   · missing = 当前有 & 备份没有 → 恢复后该账号将不存在（真丢号）；
//   · extra   = 备份有 & 当前没有 → 恢复后会被创建；
//   · 两份都有的账号会被备份里的密码摘要覆盖（同名覆盖），只计数不逐条列出。
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Xyl;

internal sealed class FeatureBackupDiff : IFeature
{
    private const string PagePath = "/admin/backupdiff";
    private const string ApiPath = "/api/v1/admin/backupdiff";

    /// <summary>总览里最多列多少份备份（备份目录本身有 30 份保留上限，这里再兜一层）。</summary>
    private const int MaxOverviewBackups = 30;

    /// <summary>单个备份的解析上限：超过就跳过解析并在总览里标记，避免把大文件读进内存。</summary>
    private const long MaxReadBytes = 8L * 1024 * 1024;

    /// <summary>文件名长度上限（正常命名最长约 30 字符，留足余量）。</summary>
    private const int MaxNameLength = 96;

    /// <summary>手动备份：users-yyyyMMdd-HHmmss.json，允许同一秒内重复备份时的 -序号 后缀。</summary>
    private static readonly Regex ManualNamePattern =
        new(@"^users-[0-9]{8}-[0-9]{6}(-[0-9]+)?\.json$", RegexOptions.CultureInvariant);

    /// <summary>定时任务（FeatureTasks）产出的自动备份：auto-users-yyyyMMdd-HHmmss.json。</summary>
    private static readonly Regex AutoNamePattern =
        new(@"^auto-users-[0-9]{8}-[0-9]{6}\.json$", RegexOptions.CultureInvariant);

    /// <summary>路径分隔与 Windows 非法文件名字符；出现任何一个都直接拒绝。</summary>
    private static readonly char[] BadNameChars = ['/', '\\', ':', '"', '<', '>', '|', '?', '*'];

    /// <summary>本页专用微调样式（共享 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "#selBackup{max-width:620px}" +
        "#rowsMissing .mono,#rowsExtra .mono{overflow-wrap:anywhere}" +
        "</style>";

    public string Id => "backupdiff";

    public string Title => "恢复差异";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("恢复差异", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiDiff);
    }

    // ------------------------------ 路径与文件名白名单 ------------------------------

    /// <summary>备份目录（绝对路径，仅服务端内部使用，绝不出现在响应里）。</summary>
    private static string BackupDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "backups"));

    /// <summary>
    /// 文件名白名单（本文件独立实现一份，刻意不复用 FeatureBackup 的私有函数）：
    /// 先做字符级排除（".."、分隔符、Windows 非法字符、控制字符），再用正则锚定整串，
    /// 这样 "..%2f.."、绝对路径、多余扩展名、UNC 路径都会被挡在门外。
    /// </summary>
    private static bool IsSafeName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Length > MaxNameLength) return false;
        if (name.Contains("..", StringComparison.Ordinal)) return false;
        if (name.IndexOfAny(BadNameChars) >= 0) return false;
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i])) return false;
        }
        return ManualNamePattern.IsMatch(name) || AutoNamePattern.IsMatch(name);
    }

    /// <summary>
    /// 把白名单文件名解析成 backups/ 下的绝对路径。
    /// 除了 IsSafeName，这里再用 GetFullPath 比对父目录与文件名，双重确保没有跳出 backups/。
    /// </summary>
    private static bool TryResolveBackupPath(string? rawName, out string fullPath)
    {
        fullPath = "";
        if (rawName is null) return false;
        var name = rawName.Trim();
        if (!IsSafeName(name)) return false;

        var dir = BackupDir;
        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(dir, name));
        }
        catch
        {
            // 非法路径字符 / 过长等，一律当作非法文件名
            return false;
        }
        var parent = Path.GetDirectoryName(candidate);
        if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Path.GetFileName(candidate), name, StringComparison.Ordinal)) return false;
        fullPath = candidate;
        return true;
    }

    // ------------------------------ 只读枚举与解析 ------------------------------

    private sealed record BackupFile(string Name, long Bytes, long CreatedAt);

    /// <summary>一份账号库里的一个账号（用户名 + 创建时间）。</summary>
    private sealed record UserDiff(string Username, long CreatedAt);

    /// <summary>
    /// 列出 backups/ 下符合白名单的备份（新 → 旧；文件名含时间戳，按名字倒序即可）。
    /// 只读枚举：目录不存在时返回空列表，绝不创建目录。
    /// </summary>
    private static List<BackupFile> ListBackupFiles()
    {
        var list = new List<BackupFile>();
        var dir = BackupDir;
        try
        {
            if (!Directory.Exists(dir)) return list;
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                var name = Path.GetFileName(path) ?? "";
                if (!IsSafeName(name)) continue;   // 目录里的其他文件一律忽略
                try
                {
                    var fi = new FileInfo(path);
                    list.Add(new BackupFile(name, fi.Length,
                        new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds()));
                }
                catch
                {
                    continue;   // 列目录期间被删 / 被占用，跳过即可
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"恢复差异：读取备份目录失败: {ex.Message}");
            return list;
        }
        list.Sort((a, b) => string.CompareOrdinal(b.Name, a.Name));
        return list;
    }

    /// <summary>
    /// 只读解析一份备份里的账号集合（用户名 → createdAt）。
    /// 结构与 users.json 一致：根对象含 users 对象，users 下每个键是用户名。
    /// 任何异常都只是"这份备份没解析成功"，绝不影响现有文件。
    /// </summary>
    private static bool TryReadUsers(string path, out Dictionary<string, long> users, out string error)
    {
        users = new Dictionary<string, long>(StringComparer.Ordinal);
        error = "";

        byte[] data;
        try
        {
            // 只读 + 允许他人读写：备份可能正被定时任务写入或正被别处下载，这里不能造成锁
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MaxReadBytes)
            {
                error = $"备份文件过大（{Shell.Bytes(fs.Length)}，上限 {Shell.Bytes(MaxReadBytes)}），已跳过解析";
                return false;
            }
            var len = (int)fs.Length;
            data = new byte[len];
            var read = 0;
            while (read < len)
            {
                var n = fs.Read(data, read, len - read);
                if (n <= 0) break;
                read += n;
            }
            if (read != len)
            {
                error = "读取备份文件不完整（可能正在被写入）";
                return false;
            }
        }
        catch (Exception ex)
        {
            error = "读取备份文件失败：" + ex.Message;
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
            if (!doc.RootElement.TryGetProperty("users", out var usersEl) ||
                usersEl.ValueKind != JsonValueKind.Object)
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
    private static Dictionary<string, long> CurrentUsers(AppCtx app)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var u in app.Accounts.ListUsers()) map[u.Username] = u.CreatedAt;
        return map;
    }

    /// <summary>比对当前账号库与一份备份，给出四个集合与结论码。</summary>
    private static (List<UserDiff> Missing, List<UserDiff> Extra, int Same, string Verdict) Compare(
        Dictionary<string, long> current, Dictionary<string, long> backup)
    {
        var missing = new List<UserDiff>();
        var extra = new List<UserDiff>();
        var same = 0;

        // 当前有 & 备份没有 → 恢复就丢
        foreach (var kv in current.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (backup.ContainsKey(kv.Key))
            {
                same++;
                continue;
            }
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

    /// <summary>
    /// GET /api/v1/admin/backupdiff?name=users-20261216-210000.json
    /// 不传 name（或传空）时返回总览，传 name 时返回该备份的逐条差异。
    /// </summary>
    private static async Task ApiDiff(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var raw = ctx.Request.Query["name"].ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            await ApiOverview(ctx, app);
            return;
        }

        var name = raw.Trim();
        if (!TryResolveBackupPath(name, out var path))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST",
                "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json 或 auto-users-<yyyyMMdd-HHmmss>.json"));
            return;
        }
        if (!File.Exists(path))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "备份不存在：" + name));
            return;
        }

        long bytes = 0;
        long createdAt = 0;
        try
        {
            var fi = new FileInfo(path);
            bytes = fi.Length;
            createdAt = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
        }
        catch (Exception ex)
        {
            Log.Warn($"恢复差异：读取备份元信息失败 {name}: {ex.Message}");
        }

        if (!TryReadUsers(path, out var backupUsers, out var readError))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "无法解析该备份：" + readError));
            return;
        }

        var current = CurrentUsers(app);
        var (missing, extra, same, verdict) = Compare(current, backupUsers);

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            name,
            bytes,
            createdAt,
            backupUsers = backupUsers.Count,
            currentUsers = current.Count,
            missing = missing.Select(m => new { username = m.Username, createdAt = m.CreatedAt }),
            extra = extra.Select(e => new { username = e.Username, createdAt = e.CreatedAt }),
            same,
            verdict,
        }));
    }

    /// <summary>
    /// GET /api/v1/admin/backupdiff —— 总览：当前账号数 + 每份备份的账号数与"会丢多少个"。
    /// 最多列 MaxOverviewBackups 份；单份超过 MaxReadBytes 或解析失败时 userCount/missingCount
    /// 记为 -1（前端显示"未解析"），并在 tooLarge / note 里说明原因。
    /// </summary>
    private static async Task ApiOverview(HttpContext ctx, AppCtx app)
    {
        var current = CurrentUsers(app);
        var files = ListBackupFiles();

        var items = new List<OverviewItem>();
        var shown = 0;
        foreach (var f in files)
        {
            if (shown >= MaxOverviewBackups) break;
            shown++;

            if (f.Bytes > MaxReadBytes)
            {
                items.Add(new OverviewItem
                {
                    Name = f.Name,
                    Bytes = f.Bytes,
                    CreatedAt = f.CreatedAt,
                    UserCount = -1,
                    MissingCount = -1,
                    TooLarge = true,
                    Note = "过大，已跳过解析",
                });
                continue;
            }

            if (!TryReadUsers(Path.Combine(BackupDir, f.Name), out var backupUsers, out var error))
            {
                items.Add(new OverviewItem
                {
                    Name = f.Name,
                    Bytes = f.Bytes,
                    CreatedAt = f.CreatedAt,
                    UserCount = -1,
                    MissingCount = -1,
                    TooLarge = false,
                    Note = error,
                });
                continue;
            }

            var missingCount = 0;
            foreach (var key in current.Keys)
            {
                if (!backupUsers.ContainsKey(key)) missingCount++;
            }
            items.Add(new OverviewItem
            {
                Name = f.Name,
                Bytes = f.Bytes,
                CreatedAt = f.CreatedAt,
                UserCount = backupUsers.Count,
                MissingCount = missingCount,
                TooLarge = false,
                Note = "",
            });
        }

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            currentUsers = current.Count,
            total = files.Count,
            truncated = files.Count > MaxOverviewBackups,
            backups = items,
        }));
    }

    /// <summary>
    /// 总览里的一份备份。字段名即 JSON 字段名（用小写属性名，避免依赖序列化命名策略）。
    /// userCount / missingCount 为 -1 表示"未解析"（过大或读取失败），此时 note 给出原因。
    /// </summary>
    private sealed class OverviewItem
    {
        [JsonPropertyName("name")] public string Name { get; init; } = "";
        [JsonPropertyName("bytes")] public long Bytes { get; init; }
        [JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
        [JsonPropertyName("userCount")] public int UserCount { get; init; }
        [JsonPropertyName("missingCount")] public int MissingCount { get; init; }
        [JsonPropertyName("tooLarge")] public bool TooLarge { get; init; }
        [JsonPropertyName("note")] public string Note { get; init; } = "";
    }

    // ------------------------------ 页面骨架 ------------------------------
    // 这里只有静态骨架与占位符 "-"，所有真实数字与条目都由脚本经鉴权接口取回后写入。

    private const string Body = """
<div class="card">
  <h1>恢复前的差异对比</h1>
  <p class="muted small">恢复会用备份<b>整份覆盖</b>当前账号库并重载：备份里没有的账号会被静默抹掉。
    本页<b>纯只读</b>，只读取备份文件做比对，不会修改任何文件，也不会触发恢复。</p>
  <div class="toolbar">
    <span class="small muted">备份文件</span>
    <select id="selBackup">
      <option value="">（正在加载…）</option>
    </select>
    <button id="btnRefresh" type="button">刷新备份列表</button>
    <button id="btnCopy" type="button" disabled>复制差异清单为文本</button>
  </div>
  <div id="msg" class="msg"></div>
  <div class="small muted mt">备份位于服务端程序目录下的 <span class="mono">backups/</span>，
    文件名形如 <span class="mono">users-20261216-210000.json</span> 或
    <span class="mono">auto-users-20261216-030000.json</span>（定时任务产出）。</div>
</div>

<div class="card">
  <h2>差异概览</h2>
  <div class="grid">
    <div class="stat">
      <div class="k">备份账号数</div>
      <div class="v" id="s-backup">-</div>
      <div class="sub">该备份文件里解析到的账号</div>
    </div>
    <div class="stat">
      <div class="k">当前账号数</div>
      <div class="v" id="s-current">-</div>
      <div class="sub">内存中的账号库</div>
    </div>
    <div class="stat">
      <div class="k">恢复后会丢失</div>
      <div class="v" id="s-missing">-</div>
      <div class="sub">当前有、备份没有</div>
    </div>
    <div class="stat">
      <div class="k">恢复后会新增</div>
      <div class="v" id="s-extra">-</div>
      <div class="sub">备份有、当前没有</div>
    </div>
  </div>
  <div id="verdict" class="msg muted"></div>
  <div class="small muted mt">两份都有的账号共 <span class="mono" id="s-same">-</span> 个：
    恢复后它们的密码摘要会被备份里的旧值覆盖（同名覆盖），用户名与 UUID 不变。</div>
</div>

<div class="card">
  <h2>会丢失的账号 <span class="badge err" id="cntMissing">0</span></h2>
  <p class="muted small">这些账号<b>当前存在</b>、备份里没有。执行恢复后它们将<b>永久消失</b>：
    恢复是整份覆盖，不会合并，也不会保留备份之外的任何账号。</p>
  <div class="table-wrap" id="wrapMissing">
    <table class="zebra">
      <thead><tr><th>用户名</th><th>创建时间</th><th>提示</th></tr></thead>
      <tbody id="rowsMissing"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="emptyMissing">没有会丢失的账号</div>
</div>

<div class="card">
  <h2>会新增 / 会覆盖的账号 <span class="badge info" id="cntExtra">0</span></h2>
  <p class="muted small">这些账号在<b>备份里存在</b>、当前账号库没有，恢复后会被创建出来。
    上表为空的账号名不会因为恢复而消失，但它们的密码会回退到备份里的旧摘要。</p>
  <div class="table-wrap" id="wrapExtra">
    <table class="zebra">
      <thead><tr><th>用户名</th><th>备份里的创建时间</th><th>提示</th></tr></thead>
      <tbody id="rowsExtra"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="emptyExtra">没有会新增的账号</div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------
    // 不拼 innerHTML：用户名、文件名、消息一律 textContent 赋值，天然免疫注入。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var API = '/api/v1/admin/backupdiff';
  var atoken = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var sel = document.getElementById('selBackup');
  var btnCopy = document.getElementById('btnCopy');
  var lastDiff = null;   // 最近一次详细差异（复制清单用）
  var overview = null;   // 最近一次总览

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
    if (!ts || Number(ts) <= 0) return '-';
    var d = new Date(Number(ts) * 1000);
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
  function api(url){
    return fetch(url, {headers: hdr(), cache: 'no-store'}).then(function(r){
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

  function badge(td, text, cls){
    var s = document.createElement('span');
    s.className = 'badge ' + cls;
    s.textContent = text;
    td.appendChild(s);
  }

  /* ---------------- 两份表 ---------------- */

  function renderMissing(list){
    var tb = document.getElementById('rowsMissing');
    tb.textContent = '';
    for (var i = 0; i < list.length; i++) {
      var row = list[i] || {};
      var tr = document.createElement('tr');
      cell(tr, String(row.username || ''), 'mono');
      cell(tr, fmtTime(row.createdAt), 'nowrap');
      badge(cell(tr, '', ''), '恢复后该账号将不存在', 'err');
      tb.appendChild(tr);
    }
    var wrap = document.getElementById('wrapMissing');
    var empty = document.getElementById('emptyMissing');
    if (list.length) { wrap.classList.remove('hidden'); empty.classList.add('hidden'); }
    else { wrap.classList.add('hidden'); empty.classList.remove('hidden'); }
    document.getElementById('cntMissing').textContent = String(list.length);
  }

  function renderExtra(list){
    var tb = document.getElementById('rowsExtra');
    tb.textContent = '';
    for (var i = 0; i < list.length; i++) {
      var row = list[i] || {};
      var tr = document.createElement('tr');
      cell(tr, String(row.username || ''), 'mono');
      cell(tr, fmtTime(row.createdAt), 'nowrap');
      badge(cell(tr, '', ''), '恢复后会被创建', 'info');
      tb.appendChild(tr);
    }
    var wrap = document.getElementById('wrapExtra');
    var empty = document.getElementById('emptyExtra');
    if (list.length) { wrap.classList.remove('hidden'); empty.classList.add('hidden'); }
    else { wrap.classList.add('hidden'); empty.classList.remove('hidden'); }
    document.getElementById('cntExtra').textContent = String(list.length);
  }

  /* ---------------- 结论 ---------------- */

  function verdictText(d){
    var m = (d.missing || []).length;
    var e = (d.extra || []).length;
    if (d.verdict === 'identical') return '该备份与当前账号库一致，恢复无风险。';
    if (d.verdict === 'will_lose') return '恢复将永久丢失 ' + m + ' 个账号，请先导出或另存备份。';
    if (d.verdict === 'will_add') return '该备份比当前账号库多 ' + e + ' 个账号：恢复后会创建它们，当前账号不会丢。';
    return '恢复将永久丢失 ' + m + ' 个账号，同时新增 ' + e + ' 个账号；请先导出或另存备份。';
  }

  function renderVerdict(d){
    var el = document.getElementById('verdict');
    var cls = 'muted';
    if (d.verdict === 'identical') cls = 'ok';
    else if (d.verdict === 'will_lose' || d.verdict === 'mixed') cls = 'err';
    else if (d.verdict === 'will_add') cls = 'info';
    el.className = 'msg ' + cls;
    el.textContent = verdictText(d);
  }

  function clearDiff(){
    lastDiff = null;
    btnCopy.disabled = true;
    setText('s-backup', '-');
    setText('s-current', '-');
    setText('s-missing', '-');
    setText('s-extra', '-');
    setText('s-same', '-');
    renderMissing([]);
    renderExtra([]);
    var el = document.getElementById('verdict');
    el.className = 'msg muted';
    el.textContent = '请选择一份备份以查看差异';
  }

  function renderDiff(d){
    lastDiff = d;
    setText('s-backup', String(Number(d.backupUsers) || 0));
    setText('s-current', String(Number(d.currentUsers) || 0));
    setText('s-missing', String((d.missing || []).length));
    setText('s-extra', String((d.extra || []).length));
    setText('s-same', String(Number(d.same) || 0));
    renderMissing(d.missing || []);
    renderExtra(d.extra || []);
    renderVerdict(d);
    btnCopy.disabled = false;
  }

  /* ---------------- 下拉 ---------------- */

  function fillSelect(){
    var list = (overview && overview.backups) ? overview.backups : [];
    var prev = sel.value;
    sel.textContent = '';

    if (!list.length) {
      var none = document.createElement('option');
      none.value = '';
      none.textContent = '（backups/ 下没有可用备份）';
      sel.appendChild(none);
      sel.disabled = true;
      return false;
    }

    sel.disabled = false;
    for (var i = 0; i < list.length; i++) {
      var b = list[i] || {};
      var opt = document.createElement('option');
      opt.value = String(b.name || '');
      var t = String(b.name || '') + ' · ' + fmtBytes(b.bytes) + ' · ' + fmtTime(b.createdAt) + ' · ';
      if (Number(b.userCount) < 0) {
        t += (b.tooLarge ? '过大未解析' : '未解析');
      } else {
        t += (Number(b.userCount) || 0) + ' 个账号';
      }
      if (Number(b.missingCount) > 0) t += ' · 会丢 ' + Number(b.missingCount) + ' 个';
      opt.textContent = t;
      sel.appendChild(opt);
    }

    /* 尽量保持原来选中的那一条（刷新后不跳掉用户的选择） */
    for (var k = 0; k < sel.options.length; k++) {
      if (sel.options[k].value === prev) { sel.value = prev; break; }
    }
    return true;
  }

  function loadDiff(name){
    if (!name) { clearDiff(); return; }
    return api(API + '?name=' + encodeURIComponent(name)).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载差异失败：' + errText(j), 'err'); clearDiff(); return; }
      renderDiff(j.data || {});
      setMsg('已对比备份 ' + name, '');
    });
  }

  function load(){
    return api(API).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载备份列表失败：' + errText(j), 'err'); return; }

      overview = j.data || {};
      var hasAny = fillSelect();
      if (!hasAny) {
        setMsg('backups/ 下没有符合条件的备份文件', '');
        clearDiff();
        return;
      }
      var extra = '';
      if (overview.truncated) extra = '（共 ' + (Number(overview.total) || 0) + ' 份，仅列出最新 ' + (overview.backups || []).length + ' 份）';
      setMsg('当前账号数 ' + (Number(overview.currentUsers) || 0) + '，已加载 ' +
        (overview.backups || []).length + ' 份备份' + extra, '');
      var name = sel.value || '';
      if (!name) return;
      loadDiff(name);
    });
  }

  /* ---------------- 复制清单 ---------------- */

  function diffText(d){
    var lines = [];
    var missing = d.missing || [];
    var extra = d.extra || [];
    lines.push('备份文件：' + String(d.name || ''));
    lines.push('大小：' + fmtBytes(d.bytes) + '，时间：' + fmtTime(d.createdAt));
    lines.push('备份账号数：' + (Number(d.backupUsers) || 0) +
      '，当前账号数：' + (Number(d.currentUsers) || 0) +
      '，两份都有：' + (Number(d.same) || 0));
    lines.push('恢复后会丢失：' + missing.length + ' 个');
    for (var i = 0; i < missing.length; i++) {
      lines.push('  - ' + String((missing[i] || {}).username || '') +
        '（创建于 ' + fmtTime((missing[i] || {}).createdAt) + '）');
    }
    lines.push('恢复后会新增：' + extra.length + ' 个');
    for (var j = 0; j < extra.length; j++) {
      lines.push('  + ' + String((extra[j] || {}).username || '') +
        '（创建于 ' + fmtTime((extra[j] || {}).createdAt) + '）');
    }
    lines.push('结论：' + verdictText(d));
    return lines.join('\n');
  }

  function fallbackCopy(text){
    var ta = document.createElement('textarea');
    ta.value = text;
    ta.style.position = 'fixed';
    ta.style.left = '-9999px';
    document.body.appendChild(ta);
    ta.select();
    var ok = false;
    try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
    if (ta.parentNode) ta.parentNode.removeChild(ta);
    setMsg(ok ? '差异清单已复制到剪贴板' : '复制失败：请手动选择页面上的清单复制', ok ? 'ok' : 'err');
  }

  function copyDiff(){
    if (!lastDiff) { setMsg('尚未选择备份，没有可复制的内容', 'err'); return; }
    var text = diffText(lastDiff);
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(function(){
        setMsg('差异清单已复制到剪贴板', 'ok');
      }, function(){
        fallbackCopy(text);
      });
    } else {
      fallbackCopy(text);
    }
  }

  /* ---------------- 事件绑定 ---------------- */

  sel.onchange = function(){ loadDiff(sel.value); };
  document.getElementById('btnRefresh').onclick = function(){ load(); };
  btnCopy.onclick = copyDiff;

  clearDiff();

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    sel.disabled = true;
    document.getElementById('verdict').className = 'msg err';
    document.getElementById('verdict').textContent = '未登录管理台，无法读取备份差异';
  }
})();
""";
}
