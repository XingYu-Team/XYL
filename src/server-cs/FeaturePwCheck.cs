// FeaturePwCheck.cs —— 面板功能：弱口令体检（唯一新增文件，不改任何既有文件）
//
// 背景（真实缺口）：
//   /api/v1/auth/login 对不存在的用户名**自动注册**，玩家随手填 123456 / 用户名+123；
//   现有功能里没有任何一处能发现"某个账号的密码就是常见弱口令"，撞库被盗后管理员完全无感知。
//
// 页面与接口：
//   GET  /admin/pwcheck                       页面（统计卡 + 开始扫描 + 进度 + 命中表）
//   GET  /api/v1/admin/pwcheck                分页扫描（offset/limit），返回本批命中
//   POST /api/v1/admin/pwcheck/reset          管理员为命中账号设置新密码（confirm 必须为 RESET）
//
// 判定方式：
//   账号库里只有 salt 与 hash，没有明文。所以本功能的做法是"复算摘要"：
//     hash = SHA256( UTF8( salt的hex字符串 + 明文密码 ) ) 的 lowercase hex（与 Accounts.HashPassword 完全一致）
//   对每个账号，拿**内置候选密码表 + 用户名相关规则**逐个复算 SHA256，与库里的 hash 常量时间比较；
//   命中即判定该账号的密码落在候选集里，并按候选的类型归类（纯数字 / 等于用户名 / 用户名加后缀 /
//   常见英文词 / 明显偏短）。
//
// 安全约定（红线）：
//   1) 候选明文密码只在**服务端内存**里参与哈希复算，绝不写进响应、页面源码或日志；
//      对外只暴露"命中类型"（kind）与一句不含任何明文的说明（detail）；
//   2) 只读 Accounts.FilePath（Accounts.Save 是 tmp + File.Move 原子替换，读到的必然是完整版本），
//      本模块**不写** accounts 文件；整改一律走 Accounts.ResetPassword；
//   3) 强制改密必须传 confirm 字面量 "RESET"（Ordinal 比较），且新密码**由管理员自己输入**，
//      本模块不生成密码、不回显密码、不在日志里记密码；
//   4) 两个接口第一行都是 Program.RequireAdmin；
//   5) 页面 HTML 不含任何账号数据（未登录也能拿到页面外壳），数据一律由浏览器带管理员 Bearer 调接口回填；
//   6) 前端只用 createElement + textContent，服务端拼接的动态文本一律 Shell.Esc；
//   7) 扫描按账号分页（默认一次最多 200 个），避免把 CPU 一次性打满。
//
// 已知局限（页面底部也写了，避免误读）：
//   命中 ≠ 账号已被盗；未命中 ≠ 密码安全。这只是一次低成本近似体检，不做完整字典攻击/暴力枚举，
//   也**不会联网**下载字典。
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>弱口令体检功能模块（反射装配，无参构造）。</summary>
internal sealed class FeaturePwCheck : IFeature
{
    /// <summary>一次最多扫描多少个账号（分页大小缺省值）。</summary>
    private const int DefaultLimit = 200;

    /// <summary>调用方显式指定 limit 时的上限，防止一次请求把整库算完。</summary>
    private const int MaxLimit = 500;

    /// <summary>库里的 hash 固定是 64 位小写 hex（SHA-256）；长度不符的记录直接跳过不判。</summary>
    private const int HashHexLength = 64;

    public string Id => "pwcheck";

    public string Title => "弱口令体检";

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/pwcheck", "弱口令体检");
        r.Page("/admin/pwcheck", BuildPage);
        r.Get("/api/v1/admin/pwcheck", Scan);
        r.Post("/api/v1/admin/pwcheck/reset", Reset);
    }

    // ============================================================================================
    // 判定用的候选集
    // ============================================================================================
    //
    // 全部候选都是"公开的常见弱口令清单"级别的常量，不含任何从库里读出来的东西；
    // 真正的明文密码永远不会出现在这里的反方向（我们只有 hash，只能正向试）。

    /// <summary>常见纯数字弱口令（长度通常已 ≥ 4，归为 numeric 而不是"偏短"）。</summary>
    private static readonly string[] NumericGuesses =
    {
        "123456", "12345678", "123456789", "111111", "000000", "666666", "888888",
        "123123", "112233", "5201314",
    };

    /// <summary>常见英文/键盘序列弱口令。</summary>
    private static readonly string[] CommonGuesses =
    {
        "password", "passw0rd", "abc123", "qwerty", "qwerty123", "admin", "admin123",
        "minecraft", "iloveyou", "letmein", "woaini",
    };

    /// <summary>
    /// "长度明显偏短"的近似探测：不对长度做真正的暴力枚举（那不可能也不该做），
    /// 只试少量高频短串。命中任何一个就把该账号标成 too-short。
    /// "" 与单字符也放进来——虽然 Login 要求密码 ≥ 1 位，但历史数据/手工改库都可能出现。
    /// </summary>
    private static readonly string[] ShortGuesses =
    {
        "", "a", "0", "1", "11", "12", "123", "0000", "1111", "1234", "12345",
    };

    /// <summary>
    /// kind → 对外说明。这里是**唯一**会把命中原因写进响应的地方，
    /// 所以文本里只描述"类型"，绝不出现任何候选明文（例如不写"用户名+123"这种能直接反推出密码的措辞）。
    /// </summary>
    private static readonly Dictionary<string, string> KindDetail = new(StringComparer.Ordinal)
    {
        ["equal-username"] = "密码与用户名完全相同（类型：等于用户名）",
        ["username-suffix"] = "密码在用户名后面追加了常见数字后缀（类型：用户名加后缀）",
        ["numeric"] = "命中高频弱口令（类型：纯数字）",
        ["common"] = "命中高频弱口令（类型：常见英文或键盘序列）",
        ["too-short"] = "命中高频短串（类型：长度明显偏短）",
    };

    /// <summary>
    /// 单个账号要复算的候选序列。顺序即优先级：先试最"特异"的规则，再试通用字典，
    /// 这样"用户名本身就是 password"的账号会归到 equal-username 而不是 common。
    /// </summary>
    private static IEnumerable<KeyValuePair<string, string>> CandidatesFor(string username)
    {
        yield return new KeyValuePair<string, string>(username, "equal-username");
        yield return new KeyValuePair<string, string>(username + "123", "username-suffix");
        yield return new KeyValuePair<string, string>(username + "1", "username-suffix");
        foreach (var s in NumericGuesses) yield return new KeyValuePair<string, string>(s, "numeric");
        foreach (var s in CommonGuesses) yield return new KeyValuePair<string, string>(s, "common");
        foreach (var s in ShortGuesses) yield return new KeyValuePair<string, string>(s, "too-short");
    }

    // ============================================================================================
    // 扫描会话状态（进程内，单管理员场景；offset=0 或账号总数变化时自动重置）
    // ============================================================================================
    //
    // 为什么需要它：接口按页返回，但页面要显示"已扫描 N / 总数 M""命中数""风险等级"这些累计值，
    // 而单次响应只能看到自己这一页。这里只存**命中元数据**（用户名/类型/说明），不含任何明文。

    private static readonly object Gate = new();
    private static readonly List<ScanHit> SessionHits = new();
    private static readonly HashSet<string> SessionHitNames = new(StringComparer.Ordinal);
    private static int SessionTotal = -1;

    /// <summary>一条命中记录（对外字段：username / kind / detail）。</summary>
    private sealed record ScanHit(string Username, string Kind, string Detail);

    /// <summary>账号库里的一条原始记录（salt 与 hash 都是库里的原样字符串，不含明文）。</summary>
    private sealed record Entry(string Username, string SaltHex, string HashHex);

    // ============================================================================================
    // 接口 1：分页扫描
    // ============================================================================================

    /// <summary>
    /// GET /api/v1/admin/pwcheck?offset=0&amp;limit=200
    /// 一次只处理 [offset, offset+limit) 这一段的账号，done 表示是否已扫到末尾。
    /// </summary>
    private static async Task Scan(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var sw = Stopwatch.StartNew();
        var query = ctx.Request.Query;
        var offset = ClampInt(query["offset"].ToString(), 0, 0, int.MaxValue);
        var limit = ClampInt(query["limit"].ToString(), DefaultLimit, 1, MaxLimit);

        if (!TryReadAccounts(app.Accounts.FilePath, out var all, out var readError))
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "读取账号库失败：" + readError));
            return;
        }

        var total = all.Count;
        if (offset > total) offset = total;
        var end = Math.Min(offset + limit, total);

        // 只在这一个窄窗口里做哈希复算，绝不持有 Accounts 的锁（Accounts 内部有自己的一把锁）
        var batch = new List<ScanHit>();
        for (var i = offset; i < end; i++)
        {
            var entry = all[i];
            var hit = CheckOne(entry);
            if (hit is not null) batch.Add(hit);
        }

        int hitsTotal;
        lock (Gate)
        {
            // offset=0 代表"从头开始"；账号总数变了（扫描期间有人注册/删除）也重开会话，
            // 避免累计值和新库对不上。
            if (offset == 0 || SessionTotal != total)
            {
                SessionHits.Clear();
                SessionHitNames.Clear();
                SessionTotal = total;
            }
            foreach (var h in batch)
            {
                // 同一用户名在会话里只记一次（调用方理论上不会回退 offset，但这里兜住）
                if (SessionHitNames.Add(h.Username)) SessionHits.Add(h);
            }
            hitsTotal = SessionHits.Count;
        }

        var hits = batch
            .Select(h => new { username = h.Username, kind = h.Kind, detail = h.Detail })
            .ToArray();

        Log.Info($"弱口令体检：扫描账号 {offset}-{end}/{total}，本批命中 {hits.Length} 个（累计 {hitsTotal} 个）");

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            total,
            scanned = end,
            offset,
            limit,
            done = end >= total,
            hits,
            hitsTotal,
            elapsedMs = (int)sw.ElapsedMilliseconds,
        }));
    }

    /// <summary>
    /// 判定单个账号：按候选顺序逐个复算摘要并做常量时间比较，命中即返回。
    /// 返回值只带类型，不带明文。
    /// </summary>
    private static ScanHit? CheckOne(Entry entry)
    {
        foreach (var c in CandidatesFor(entry.Username))
        {
            if (!HashMatches(entry.SaltHex, entry.HashHex, c.Key)) continue;
            var detail = KindDetail.TryGetValue(c.Value, out var d) ? d : "命中高频弱口令";
            return new ScanHit(entry.Username, c.Value, detail);
        }
        return null;
    }

    /// <summary>
    /// 与 Accounts.HashPassword 逐位一致的摘要计算 + 常量时间比较。
    /// 注意：候选密码只在本函数栈上存在，函数返回后就不可达。
    /// </summary>
    private static bool HashMatches(string saltHex, string hashHexLower, string password)
    {
        // hash = lowercase_hex( SHA256( UTF8(saltHex + password) ) )
        var digestHex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(saltHex + password)));
        var a = Encoding.ASCII.GetBytes(digestHex);
        var b = Encoding.ASCII.GetBytes(hashHexLower);
        // 长度不同时 FixedTimeEquals 直接返回 false，不会抛异常
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    // ============================================================================================
    // 接口 2：重置密码（整改）
    // ============================================================================================

    /// <summary>
    /// POST /api/v1/admin/pwcheck/reset  {"username","newPassword","confirm":"RESET"}
    /// 新密码由管理员指定；成功后该用户全部令牌立即失效（Accounts.ResetPassword 内部吊销）。
    /// </summary>
    private static async Task Reset(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await Resp.Json(ctx, 413, Json.Error("PAYLOAD_TOO_LARGE", "请求体超过 64KB 上限"));
            return;
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "请求体不是合法 JSON 对象"));
            return;
        }
        if (!Program.TryString(root, "username", out var rawUsername))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "缺少字符串字段 username"));
            return;
        }
        if (!Program.TryString(root, "newPassword", out var newPassword))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "缺少字符串字段 newPassword"));
            return;
        }

        // 强制改密是不可逆操作：确认串由服务端自己校验，不信任前端（Ordinal，不做忽略大小写）
        if (!Program.TryString(root, "confirm", out var rawConfirm) ||
            !string.Equals(rawConfirm.Trim(), "RESET", StringComparison.Ordinal))
        {
            await Resp.Json(ctx, 400,
                Json.Error("CONFIRM_MISMATCH", "重置弱口令账号必须传 {\"confirm\":\"RESET\"}（大小写敏感）"));
            return;
        }

        var username = rawUsername.Trim();
        if (!Accounts.IsValidPassword(newPassword))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "新密码长度需为 1-64 位"));
            return;
        }
        if (!app.Accounts.TryGetUser(username, out var before))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"账号不存在: {username}"));
            return;
        }

        // 先记下重置前该用户的活跃令牌数（ResetPassword 会把它们全部吊销）
        var revoked = before.TokenCount;
        if (!app.Accounts.ResetPassword(username, newPassword))
        {
            // 走到这里只有两种可能：账号在预检查与写入之间被删掉了，或者落盘失败
            if (!app.Accounts.UserExists(username))
            {
                await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"账号不存在: {username}"));
                return;
            }
            await Resp.Json(ctx, 500,
                Json.Error("INTERNAL", "重置密码失败（写入账号库失败），请查看服务端日志"));
            return;
        }

        // 只记用户名与吊销数，绝不含密码
        Log.Info($"弱口令体检：管理员重置了 {username} 的密码，吊销 {revoked} 个令牌");

        // 该账号已整改，从本次扫描会话的命中列表里摘掉，刷新页面时不再出现
        lock (Gate)
        {
            if (SessionHitNames.Remove(username))
                SessionHits.RemoveAll(h => string.Equals(h.Username, username, StringComparison.Ordinal));
        }

        await Resp.Json(ctx, 200, Json.Ok(new { reset = true, username, revokedTokens = revoked }));
    }

    // ============================================================================================
    // 读账号库（只读，不写）
    // ============================================================================================

    /// <summary>
    /// 从 users.json 读出 (用户名, salt, hash)。只读：Accounts.Save 用 tmp + Move 原子替换，
    /// 因此读到的必然是某个完整版本（不会读到写了一半的文件）。
    /// 文件不存在按"空库"处理（不是错误）。
    /// </summary>
    private static bool TryReadAccounts(string path, out List<Entry> list, out string error)
    {
        list = new List<Entry>();
        error = "";

        if (!File.Exists(path)) return true;   // 还没人登录过：没有账号可查，不算失败

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("users", out var users) ||
                users.ValueKind != JsonValueKind.Object)
            {
                error = "账号库缺少 users 对象";
                return false;
            }
            foreach (var u in users.EnumerateObject())
            {
                if (u.Value.ValueKind != JsonValueKind.Object) continue;
                var salt = u.Value.TryGetProperty("salt", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString()
                    : null;
                var hash = u.Value.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String
                    ? h.GetString()
                    : null;
                if (string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(hash) ||
                    hash!.Length != HashHexLength)
                {
                    // 格式不完整的记录（与 Accounts.Load 的跳过策略一致）不参与判定
                    Log.Warn($"弱口令体检：跳过格式不完整的账号记录 {u.Name}");
                    continue;
                }
                list.Add(new Entry(u.Name, salt!, hash.ToLowerInvariant()));
            }
        }
        catch (JsonException ex)
        {
            error = "账号库不是合法 JSON：" + ex.Message;
            return false;
        }

        // 按用户名序号排序，保证分页切片的边界在多次请求之间稳定
        list.Sort((a, b) => string.CompareOrdinal(a.Username, b.Username));
        return true;
    }

    // ============================================================================================
    // 页面
    // ============================================================================================

    /// <summary>
    /// 页面外壳。这里**不渲染任何账号数据** —— 未登录也能取到这段 HTML，
    /// 真实数据一律由浏览器带管理员 Bearer 调接口后回填。
    /// </summary>
    private static string BuildPage(AppCtx app)
    {
        var enabled = app.Admin.Enabled;
        var note = enabled
            ? "候选密码只在服务端内存里逐个复算摘要后比对，不会出现在响应、页面或日志中；本功能不联网、不读取任何外部字典。"
            : "管理台未启用（server.json 未配置 adminPassword），本页数据接口一律返回 401。";

        var body = new StringBuilder(8192);
        body.Append("<div class=\"card\"><div class=\"flex\">");
        body.Append("<span class=\"badge ").Append(enabled ? "info" : "err").Append("\">")
            .Append(Shell.Esc(enabled ? "管理员专用" : "管理台未启用"))
            .Append("</span>");
        body.Append("<span class=\"grow small\" style=\"color:#656d76\">")
            .Append(Shell.Esc(note))
            .Append("</span>");
        body.Append("</div></div>");
        body.Append(Body);
        return Shell.Admin("弱口令体检", "/admin/pwcheck", body.ToString(), head: Head, script: Script);
    }

    /// <summary>
    /// 本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）：
    /// panel.css 只有 .msg.err / .msg.ok，这里补一个 .msg.warn 让"部分命中"的提示更显眼。
    /// </summary>
    private const string Head = """
<style>
.msg.warn{color:#9a6700}
</style>
""";

    /// <summary>页面主体（纯静态骨架，不含任何账号数据）。</summary>
    private const string Body = """
  <div class="grid">
    <div class="stat">
      <div class="k">账号总数</div>
      <div class="v" id="stTotal">-</div>
      <div class="sub" id="subTotal">开始扫描后显示</div>
    </div>
    <div class="stat">
      <div class="k">已扫描</div>
      <div class="v" id="stScanned">0</div>
      <div class="sub" id="subScanned">尚未开始</div>
    </div>
    <div class="stat">
      <div class="k">命中数</div>
      <div class="v" id="stHits">0</div>
      <div class="sub" id="subHits">尚未开始</div>
    </div>
    <div class="stat">
      <div class="k">风险等级</div>
      <div class="v" id="stRisk">-</div>
      <div class="sub" id="subRisk">按命中数估算</div>
    </div>
  </div>

  <div class="card">
    <h2>扫描</h2>
    <div class="toolbar">
      <button id="start" type="button" class="primary">开始扫描</button>
      <button id="stop" type="button" disabled>停止</button>
      <span id="progress" class="small">未开始（每次最多处理 200 个账号，逐页推进，避免占满 CPU）</span>
      <span class="grow"></span>
      <span id="riskBadge" class="badge">未扫描</span>
    </div>
    <div id="msg" class="msg"></div>
    <div class="table-wrap">
      <table class="zebra">
        <thead><tr>
          <th>用户名</th>
          <th>命中类型</th>
          <th>建议</th>
          <th class="right">操作</th>
        </tr></thead>
        <tbody id="rows"></tbody>
      </table>
    </div>
    <div class="small mt" style="color:#656d76">
      说明：命中只代表"密码落在常见弱口令候选集里"，不等于账号已被盗；未命中的账号也可能是弱口令
      （本工具只做低成本近似体检，不做完整字典攻击或暴力枚举）。重置密码后该用户全部令牌立即失效，
      新密码只由你输入，服务端不回显、不写日志。
    </div>
  </div>
""";

    /// <summary>页面脚本（ES5，无外部依赖；所有动态文本一律 textContent）。</summary>
    private const string Script = """
(function () {
  'use strict';
  var LIMIT = 200;
  var atoken = localStorage.getItem('xyl_admin') || '';
  var msg = document.getElementById('msg');
  var rows = document.getElementById('rows');
  var startBtn = document.getElementById('start');
  var stopBtn = document.getElementById('stop');
  var progress = document.getElementById('progress');
  var stTotal = document.getElementById('stTotal');
  var stScanned = document.getElementById('stScanned');
  var stHits = document.getElementById('stHits');
  var stRisk = document.getElementById('stRisk');
  var subTotal = document.getElementById('subTotal');
  var subScanned = document.getElementById('subScanned');
  var subHits = document.getElementById('subHits');
  var subRisk = document.getElementById('subRisk');
  var riskBadge = document.getElementById('riskBadge');

  var scanning = false;
  var offset = 0;
  var total = 0;
  var scanned = 0;
  var elapsed = 0;
  var hits = [];          // [{username, kind, detail, reset:false}]
  var hitSet = {};        // username -> 1，去重用

  function hdr() { return { 'Authorization': 'Bearer ' + atoken }; }

  function setMsg(text, cls) {
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function errText(j) {
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function fail401() {
    atoken = '';
    try { localStorage.removeItem('xyl_admin'); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  // 统一请求：401 就地提示并清掉本地令牌；解析失败返回 null
  function api(url, payload) {
    var opt = { headers: hdr() };
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function (r) {
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function (j) { return j; }, function () { return null; });
    }, function () { return null; });
  }

  function riskOf(n) {
    if (n <= 0) return { label: '无', cls: 'ok' };
    if (n <= 2) return { label: '低', cls: 'info' };
    if (n <= 9) return { label: '中', cls: 'warn' };
    return { label: '高', cls: 'err' };
  }

  function renderStats() {
    stTotal.textContent = total > 0 ? String(total) : (scanned > 0 ? '0' : '-');
    subTotal.textContent = total > 0 ? '来自 users.json' : (scanned > 0 ? '账号库为空' : '开始扫描后显示');

    stScanned.textContent = String(scanned);
    subScanned.textContent = total > 0 ? ('共 ' + total + ' 个，剩余 ' + Math.max(0, total - scanned)) : '尚未开始';

    stHits.textContent = String(hits.length);
    subHits.textContent = hits.length > 0 ? '建议逐个重置密码' : (scanned > 0 ? '未发现候选命中' : '尚未开始');

    var r = riskOf(hits.length);
    stRisk.textContent = scanned > 0 ? r.label : '-';
    subRisk.textContent = hits.length > 0 ? ('命中 ' + hits.length + ' 个账号') : '按命中数估算';

    riskBadge.className = 'badge' + (scanned > 0 ? ' ' + r.cls : '');
    riskBadge.textContent = scanned > 0 ? ('风险：' + r.label) : '未扫描';
  }

  function emptyRow(text) {
    var tr = document.createElement('tr');
    var td = document.createElement('td');
    td.colSpan = 4;
    td.className = 'empty';
    td.textContent = text;
    tr.appendChild(td);
    rows.appendChild(tr);
  }

  function cell(tr, text, cls) {
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = text;
    tr.appendChild(td);
    return td;
  }

  function resetUser(name) {
    var p1 = prompt('为账号 ' + name + ' 设置新密码（1-64 位）。\n重置后该用户全部令牌立即失效。');
    if (p1 === null) return;
    if (!p1.length || p1.length > 64) { setMsg('新密码长度需为 1-64 位，已取消。', 'err'); return; }
    var p2 = prompt('再次输入新密码以确认：');
    if (p2 === null) return;
    if (p2 !== p1) { setMsg('两次输入的新密码不一致，已取消。', 'err'); return; }

    api('/api/v1/admin/pwcheck/reset', { username: name, newPassword: p1, confirm: 'RESET' })
      .then(function (j) {
        if (!j) return;
        if (!j.ok) { setMsg(errText(j), 'err'); return; }
        setMsg('已重置 ' + j.data.username + ' 的密码，吊销 ' + j.data.revokedTokens
          + ' 个令牌。请通过安全渠道告知用户新密码。', 'ok');
        for (var i = 0; i < hits.length; i++) {
          if (hits[i].username === name) { hits[i].reset = true; }
        }
        renderRows();
        renderStats();
      });
  }

  function bindReset(name) {
    return function () { resetUser(name); };
  }

  // kind（机器可读）→ 中文展示；说明（detail）只作为悬停提示，本身也不含明文
  function kindLabel(kind, detail) {
    var m = {
      'equal-username': '等于用户名',
      'username-suffix': '用户名加后缀',
      'numeric': '纯数字',
      'common': '常见英文词',
      'too-short': '长度明显偏短'
    };
    return m[kind] || detail || kind || '-';
  }

  function addRow(hit) {
    var tr = document.createElement('tr');
    cell(tr, String(hit.username || '-'), 'mono nowrap');
    var tdKind = cell(tr, hit.reset ? '已重置，建议复扫' : kindLabel(hit.kind, hit.detail), 'nowrap');
    if (!hit.reset && hit.detail) tdKind.title = String(hit.detail);
    cell(tr, hit.reset ? '请通知用户新密码' : '建议重置为强密码', 'small');
    var act = cell(tr, '', 'right nowrap');
    var b = document.createElement('button');
    b.type = 'button';
    b.textContent = '重置密码';
    b.disabled = !!hit.reset;
    b.onclick = bindReset(String(hit.username || ''));
    act.appendChild(b);
    rows.appendChild(tr);
  }

  function renderRows() {
    rows.textContent = '';
    if (hits.length === 0) {
      if (scanning) emptyRow('扫描中…');
      else if (scanned > 0) emptyRow('本次扫描未发现命中候选字典的弱口令（这不代表所有账号都安全）。');
      else emptyRow('尚未扫描。点击「开始扫描」按 200 个账号一页逐页推进。');
      return;
    }
    for (var i = 0; i < hits.length; i++) addRow(hits[i]);
  }

  function setBusy(on) {
    scanning = on;
    startBtn.disabled = on;
    stopBtn.disabled = !on;
  }

  function finish(text) {
    setBusy(false);
    setMsg(text, hits.length > 0 ? 'warn' : 'ok');
  }

  function scanPage() {
    if (!scanning) return;
    api('/api/v1/admin/pwcheck?offset=' + offset + '&limit=' + LIMIT).then(function (j) {
      if (!scanning) return;             // 用户中途点了「停止」
      if (!j) { setBusy(false); setMsg('请求失败（网络或服务端异常）。', 'err'); return; }
      if (!j.ok) { setBusy(false); setMsg(errText(j), 'err'); return; }

      var d = j.data || {};
      total = typeof d.total === 'number' ? d.total : 0;
      scanned = typeof d.scanned === 'number' ? d.scanned : 0;
      elapsed += typeof d.elapsedMs === 'number' ? d.elapsedMs : 0;

      var list = d.hits || [];
      for (var i = 0; i < list.length; i++) {
        var h = list[i];
        if (!h || !h.username) continue;
        if (hitSet[h.username]) continue;
        hitSet[h.username] = 1;
        hits.push({ username: h.username, kind: h.kind, detail: h.detail, reset: false });
      }

      progress.textContent = '已扫描 ' + scanned + ' / ' + total + '（本批 ' + list.length + ' 个命中）';
      renderRows();
      renderStats();

      if (d.done || scanned >= total) {
        finish('扫描完成：共 ' + total + ' 个账号，命中 ' + hits.length + ' 个可疑弱口令，累计耗时 '
          + elapsed + 'ms。');
        return;
      }
      offset = scanned;
      scanPage();                        // 继续下一页
    });
  }

  startBtn.onclick = function () {
    if (scanning) return;
    if (!atoken) { setMsg('请先在 /admin 用管理员密码登录（需要管理员令牌）。', 'err'); return; }
    hits = [];
    hitSet = {};
    offset = 0;
    total = 0;
    scanned = 0;
    elapsed = 0;
    progress.textContent = '正在读取账号库…';
    setMsg('', '');
    setBusy(true);
    renderRows();
    renderStats();
    scanPage();
  };

  stopBtn.onclick = function () {
    if (!scanning) return;
    setBusy(false);
    setMsg('已停止：已扫描 ' + scanned + ' / ' + total + '，命中 ' + hits.length
      + ' 个。再次点击「开始扫描」会从头重扫。', 'warn');
    renderRows();
  };

  renderRows();
  renderStats();
})();
""";

    // ============================================================================================
    // 小工具
    // ============================================================================================

    /// <summary>把 query 里的字符串转成限定范围内的整数；非法/缺省时用 fallback。</summary>
    private static int ClampInt(string? raw, int fallback, int min, int max)
    {
        if (!int.TryParse((raw ?? "").Trim(), out var v)) return fallback;
        if (v < min) return min;
        if (v > max) return max;
        return v;
    }
}
