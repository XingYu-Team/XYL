// FeatureSessions.cs —— 面板功能：会话与令牌管理（唯一新增文件，不改任何既有文件）
//
// 提供一个管理台页面 + 三个接口：
//   GET  /admin/sessions                     页面（统计卡片 / 明细视图 / 按用户聚合视图）
//   GET  /api/v1/admin/sessions              活跃令牌明细 + 按用户聚合
//   POST /api/v1/admin/sessions/revoke        按前缀吊销单个令牌
//   POST /api/v1/admin/sessions/revoke-all    吊销某用户全部令牌（或 confirm=ALL 吊销全部用户令牌）
//
// 安全约定（令牌就是凭据，泄露即等于别人能登录）：
//   1) 接口与页面上只出现前 8 位前缀，任何路径都不回传完整令牌；
//   2) 吊销按"唯一前缀匹配"定位令牌，匹配 0 条 404、多条 409（要求输入更长前缀），
//      唯一命中才用完整令牌调 Accounts.RevokeToken；
//   3) 管理员令牌保存在 AdminAuth 的独立表里，本模块的"全部下线"碰不到它；
//   4) 页面所有动态文本都用 createElement + textContent 写入，服务端动态文本过 Shell.Esc。
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>会话与令牌管理功能模块（反射装配，无参构造）。</summary>
internal sealed class FeatureSessions : IFeature
{
    /// <summary>脱敏前缀长度：令牌为 64 位 hex，8 位足够区分且无法还原。</summary>
    private const int PrefixLen = 8;

    /// <summary>吊销时允许的最短前缀：太短必然多条命中，没有操作价值。</summary>
    private const int MinPrefixLen = 4;

    public string Id => "sessions";

    public string Title => "会话管理";

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/sessions", "会话管理");
        r.Page("/admin/sessions", BuildPage);
        r.Get("/api/v1/admin/sessions", ListSessions);
        r.Post("/api/v1/admin/sessions/revoke", RevokeOne);
        r.Post("/api/v1/admin/sessions/revoke-all", RevokeAll);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>活跃令牌明细 + 按用户聚合。令牌只给前缀，绝不回传完整串。</summary>
    private static async Task ListSessions(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tokens = app.Accounts.ListTokens();   // 已按签发时间新 → 旧

        var items = tokens.Select(t => new
        {
            tokenPrefix = PrefixOf(t.Token),
            username = t.Username,
            uuid = t.Uuid,
            issuedAt = t.IssuedAt,
            ageSec = AgeOf(t.IssuedAt, now),
        }).ToArray();

        // 聚合：令牌数降序，再按用户名升序，保证同样数据每次输出顺序稳定
        var byUser = tokens
            .GroupBy(t => t.Username, StringComparer.Ordinal)
            .Select(g => new
            {
                username = g.Key,
                tokens = g.Count(),
                earliestIssuedAt = g.Min(t => t.IssuedAt),
            })
            .OrderByDescending(g => g.tokens)
            .ThenBy(g => g.username, StringComparer.Ordinal)
            .ToArray();

        long avgAge = tokens.Count == 0
            ? 0
            : (long)Math.Round(tokens.Average(t => (double)AgeOf(t.IssuedAt, now)));
        long uptime = Math.Max(0, now - app.StartedAt);

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            total = tokens.Count,
            users = byUser.Length,
            adminSessions = app.Admin.ActiveCount,
            uptimeSec = uptime,
            avgAgeSec = avgAge,
            items,
            byUser,
        }));
    }

    /// <summary>按前缀吊销单个令牌：0 条 404、多条 409、唯一命中才真正吊销。</summary>
    private static async Task RevokeOne(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var parsed = await ReadJsonObject(ctx);
        if (!parsed.Ok) return;
        var root = parsed.Root;

        if (!Program.TryString(root, "tokenPrefix", out var rawPrefix))
        {
            await BadRequest(ctx, "缺少字符串字段 tokenPrefix");
            return;
        }

        // 容忍前端带过来的省略号与首尾空白（但绝不放宽成"接受完整令牌"）
        var needle = rawPrefix.Trim().TrimEnd('…', '.');
        if (needle.Length < MinPrefixLen)
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", $"令牌前缀至少 {MinPrefixLen} 位"));
            return;
        }

        var matches = app.Accounts.ListTokens()
            .Where(t => t.Token.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // 回显只给截断后的前缀，避免把调用方误贴进来的长串（可能含完整令牌）写进响应与日志
        var echo = Shorten(needle);
        if (matches.Count == 0)
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"没有匹配的活跃令牌: {echo}"));
            return;
        }
        if (matches.Count > 1)
        {
            await Resp.Json(ctx, 409,
                Json.Error("AMBIGUOUS", $"前缀 {echo} 匹配到 {matches.Count} 个令牌，请输入更长的前缀"));
            return;
        }

        var hit = matches[0];
        if (!app.Accounts.RevokeToken(hit.Token))
        {
            // 竞态：列表快照与吊销之间，该令牌已被别的请求或用户自己登出清掉
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "该令牌已失效，请刷新后重试"));
            return;
        }
        Log.Info($"会话管理：强制下线 {hit.Username} 的一个令牌（前缀 {PrefixOf(hit.Token)}）");
        await Resp.Json(ctx, 200, Json.Ok(new { revoked = 1, username = hit.Username }));
    }

    /// <summary>
    /// 带 username = 只吊销该用户；不带 username 必须 confirm == "ALL"，否则 400 CONFIRM_MISMATCH。
    /// 管理员令牌在 AdminAuth 独立表内，不受影响。
    /// </summary>
    private static async Task RevokeAll(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var parsed = await ReadJsonObject(ctx);
        if (!parsed.Ok) return;
        var root = parsed.Root;

        var hasUsername = Program.TryString(root, "username", out var rawUsername);
        var username = hasUsername ? rawUsername.Trim() : "";
        if (hasUsername && username.Length == 0)
        {
            // 显式给了空 username：拒绝，绝不因空值退化成"全部下线"
            await BadRequest(ctx, "username 不能为空（要全部下线请传 {\"confirm\":\"ALL\"}）");
            return;
        }

        if (username.Length > 0)
        {
            var revokedForUser = app.Accounts.RevokeAllForUser(username);
            Log.Info($"会话管理：强制下线用户 {username} 的 {revokedForUser} 个令牌");
            await Resp.Json(ctx, 200, Json.Ok(new { revoked = revokedForUser, username }));
            return;
        }

        if (!Program.TryString(root, "confirm", out var rawConfirm) ||
            !string.Equals(rawConfirm.Trim(), "ALL", StringComparison.Ordinal))
        {
            await Resp.Json(ctx, 400,
                Json.Error("CONFIRM_MISMATCH", "不带 username 时必须传 {\"confirm\":\"ALL\"} 才执行全部下线"));
            return;
        }

        var allUsers = app.Accounts.ListTokens()
            .Select(t => t.Username)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var total = app.Accounts.RevokeAllForUsers(allUsers);
        Log.Info($"会话管理：全部用户令牌已下线（{total} 个，涉及 {allUsers.Length} 个用户；管理员令牌不受影响）");
        await Resp.Json(ctx, 200, Json.Ok(new { revoked = total, all = true }));
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 页面外壳。注意：这里不渲染任何真实统计数字 —— 该 HTML 在未登录时也能拿到，
    /// 数据一律由浏览器带管理员 Bearer 调接口后再填，避免未授权泄露。
    /// </summary>
    private static string BuildPage(AppCtx app)
    {
        var enabled = app.Admin.Enabled;
        var note = enabled
            ? "令牌是登录凭据：本页只显示前缀（前 8 位），不显示也不回传完整令牌；吊销立即生效，客户端需重新登录。"
            : "管理台未启用（server.json 未配置 adminPassword），本页数据接口一律返回 401。";

        var body = new StringBuilder(4096);
        body.Append("<div class=\"card\"><div class=\"flex small\">");
        body.Append("<span class=\"badge ").Append(enabled ? "info" : "err").Append("\">")
            .Append(Shell.Esc(enabled ? "只显示令牌前缀" : "管理台未启用"))
            .Append("</span>");
        body.Append("<span class=\"grow\" style=\"color:#656d76\">")
            .Append(Shell.Esc(note))
            .Append("</span>");
        body.Append("</div></div>");
        body.Append(Body);
        return Shell.Admin("会话管理", "/admin/sessions", body.ToString(), script: Script);
    }

    /// <summary>页面主体（不含统计数字，全部由脚本带管理员令牌回填）。</summary>
    private const string Body = """
  <div class="grid">
    <div class="stat">
      <div class="k">活跃用户令牌</div>
      <div class="v" id="stTokens">-</div>
      <div class="sub" id="stTokensSub">加载中…</div>
    </div>
    <div class="stat">
      <div class="k">去重用户数</div>
      <div class="v" id="stUsers">-</div>
      <div class="sub" id="stUsersSub">有活跃令牌的账号</div>
    </div>
    <div class="stat">
      <div class="k">管理员令牌</div>
      <div class="v" id="stAdmin">-</div>
      <div class="sub" id="stAdminSub">与用户令牌分表统计</div>
    </div>
    <div class="stat">
      <div class="k">平均存活时长</div>
      <div class="v" id="stAvg">-</div>
      <div class="sub" id="stAvgSub">按当前活跃令牌计算</div>
    </div>
  </div>

  <div class="card">
    <div class="toolbar">
      <span class="pill on" id="pillDetail">明细</span>
      <span class="pill" id="pillUser">按用户</span>
      <input id="q" type="search" placeholder="搜索用户名…" autocomplete="off" style="min-width:180px">
      <label class="small" style="margin:0;display:flex;align-items:center;gap:6px;color:#656d76">
        <input id="auto" type="checkbox" checked style="width:auto;min-width:0">自动刷新（5 秒）
      </label>
      <button id="refresh" type="button">刷新</button>
      <span class="grow"></span>
      <button id="revokeAll" type="button" class="danger">全部下线</button>
    </div>
    <div id="msg" class="msg"></div>

    <div id="detailView">
      <div class="table-wrap">
        <table class="zebra">
          <thead><tr><th>令牌前缀</th><th>用户名</th><th>UUID</th><th>签发时间</th><th>存活时长</th><th class="right">操作</th></tr></thead>
          <tbody id="detailBody"></tbody>
        </table>
      </div>
    </div>

    <div id="userView" class="hidden">
      <div class="table-wrap">
        <table class="zebra">
          <thead><tr><th>用户名</th><th>令牌数</th><th>最早签发时间</th><th class="right">操作</th></tr></thead>
          <tbody id="userBody"></tbody>
        </table>
      </div>
    </div>
  </div>
""";

    /// <summary>页面脚本（ES5，无外部依赖；所有文本走 textContent）。</summary>
    private const string Script = """
(function(){
  'use strict';
  var atoken = localStorage.getItem('xyl_admin');
  var msg = document.getElementById('msg');
  var q = document.getElementById('q');
  var auto = document.getElementById('auto');
  var detailView = document.getElementById('detailView');
  var userView = document.getElementById('userView');
  var detailBody = document.getElementById('detailBody');
  var userBody = document.getElementById('userBody');
  var pillDetail = document.getElementById('pillDetail');
  var pillUser = document.getElementById('pillUser');
  var data = null;      // 最近一次接口返回的 data
  var view = 'detail';  // detail | user
  var timer = null;

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  // 与服务端 Shell.Duration 保持一致的秒数格式
  function dur(sec){
    var v = Math.floor(Number(sec) || 0);
    if (v < 0) v = 0;
    var d = Math.floor(v / 86400), h = Math.floor(v % 86400 / 3600);
    var m = Math.floor(v % 3600 / 60), s = v % 60;
    if (d > 0) return d + 'd' + pad(h) + 'h' + pad(m) + 'm' + pad(s) + 's';
    if (h > 0) return h + 'h' + pad(m) + 'm' + pad(s) + 's';
    if (m > 0) return m + 'm' + pad(s) + 's';
    return s + 's';
  }

  function time(ts){ return ts ? new Date(ts * 1000).toLocaleString() : '-'; }

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = text;
    tr.appendChild(td);
    return td;
  }

  function emptyRow(tb, cols, text){
    var tr = document.createElement('tr');
    var td = document.createElement('td');
    td.colSpan = cols;
    td.className = 'empty';
    td.textContent = text;
    tr.appendChild(td);
    tb.appendChild(tr);
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function stopTimer(){ if (timer) { window.clearInterval(timer); timer = null; } }
  function startTimer(){ stopTimer(); if (auto.checked) timer = window.setInterval(load, 5000); }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem('xyl_admin'); } catch (e) { }
    auto.checked = false;
    stopTimer();
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  // 统一请求：401 就地提示并清掉本地令牌；成功返回信封对象，解析失败返回 null
  function api(url, payload){
    var opt = {headers: hdr()};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    });
  }

  function setStat(id, value, sub){
    var el = document.getElementById(id);
    if (el) el.textContent = value;
    if (sub !== undefined) {
      var s = document.getElementById(id + 'Sub');
      if (s) s.textContent = sub;
    }
  }

  function renderStats(){
    if (!data) return;
    setStat('stTokens', String(data.total), '服务已运行 ' + dur(data.uptimeSec));
    setStat('stUsers', String(data.users), '有活跃令牌的账号数');
    setStat('stAdmin', String(data.adminSessions), '与用户令牌分表统计');
    setStat('stAvg', dur(data.avgAgeSec), data.total ? ('共 ' + data.total + ' 个令牌的平均值') : '暂无活跃令牌');
  }

  function applyView(){
    detailView.className = view === 'detail' ? '' : 'hidden';
    userView.className = view === 'user' ? '' : 'hidden';
    pillDetail.className = view === 'detail' ? 'pill on' : 'pill';
    pillUser.className = view === 'user' ? 'pill on' : 'pill';
  }

  function bindRevoke(prefix, name){
    return function(){ revokeOne(prefix, name); };
  }

  function bindRevokeUser(name){
    return function(){ revokeUser(name); };
  }

  function renderTokens(keyword){
    detailBody.textContent = '';
    var list = (data && data.items) ? data.items : [];
    var shown = 0;
    for (var i = 0; i < list.length; i++) {
      var it = list[i];
      var name = String(it.username || '');
      if (keyword && name.toLowerCase().indexOf(keyword) < 0) continue;
      var prefix = String(it.tokenPrefix || '');
      shown++;
      var tr = document.createElement('tr');
      cell(tr, prefix ? prefix + '…' : '（已隐藏）', 'mono nowrap');
      cell(tr, name || '-');
      cell(tr, String(it.uuid || '-'), 'mono small');
      cell(tr, time(it.issuedAt), 'nowrap');
      cell(tr, dur(it.ageSec), 'nowrap');
      var actions = cell(tr, '', 'right nowrap');
      var btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'danger';
      btn.textContent = '强制下线';
      if (prefix.length >= 4) {
        btn.onclick = bindRevoke(prefix, name);
      } else {
        btn.disabled = true;   // 前缀不足 4 位无法定位，禁止操作
      }
      actions.appendChild(btn);
      detailBody.appendChild(tr);
    }
    if (!shown) emptyRow(detailBody, 6, list.length ? '没有匹配的用户名' : '暂无活跃用户令牌');
  }

  function renderUsers(keyword){
    userBody.textContent = '';
    var list = (data && data.byUser) ? data.byUser : [];
    var shown = 0;
    for (var i = 0; i < list.length; i++) {
      var g = list[i];
      var name = String(g.username || '');
      if (keyword && name.toLowerCase().indexOf(keyword) < 0) continue;
      shown++;
      var tr = document.createElement('tr');
      cell(tr, name || '-');
      cell(tr, String(g.tokens));
      cell(tr, time(g.earliestIssuedAt), 'nowrap');
      var actions = cell(tr, '', 'right nowrap');
      var btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'danger';
      btn.textContent = '全部下线';
      btn.onclick = bindRevokeUser(name);
      actions.appendChild(btn);
      userBody.appendChild(tr);
    }
    if (!shown) emptyRow(userBody, 4, list.length ? '没有匹配的用户名' : '当前没有用户令牌');
  }

  // 两个视图共用同一份数据，切换视图与搜索都只重绘、不重新请求
  function render(){
    var keyword = q.value ? q.value.trim().toLowerCase() : '';
    renderTokens(keyword);
    renderUsers(keyword);
    applyView();
  }

  function load(){
    if (!atoken) {
      setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
      stopTimer();
      return null;
    }
    return api('/api/v1/admin/sessions').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }
      data = j.data;
      renderStats();
      render();
      setMsg('');
    }).catch(function(err){
      setMsg('网络错误：' + err, 'err');
    });
  }

  function revokeOne(prefix, name){
    if (!prefix || prefix.length < 4) return;
    api('/api/v1/admin/sessions/revoke', {tokenPrefix: prefix}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('下线失败：' + errText(j), 'err'); return; }
      setMsg('已强制下线「' + name + '」的令牌 ' + prefix + '…', 'ok');
      return load();
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  function revokeUser(name){
    if (!name) return;
    api('/api/v1/admin/sessions/revoke-all', {username: name}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('下线失败：' + errText(j), 'err'); return; }
      setMsg('已让「' + name + '」的全部会话下线（' + j.data.revoked + ' 个令牌）', 'ok');
      return load();
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  function revokeAll(){
    if (!window.confirm('确定让全部用户的会话立即失效？\n所有用户令牌都会被吊销（管理员登录不受影响），用户需要重新登录。')) return;
    api('/api/v1/admin/sessions/revoke-all', {confirm: 'ALL'}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('全部下线失败：' + errText(j), 'err'); return; }
      setMsg('已让全部用户令牌下线（共 ' + j.data.revoked + ' 个）', 'ok');
      return load();
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  pillDetail.onclick = function(){ view = 'detail'; render(); };
  pillUser.onclick = function(){ view = 'user'; render(); };
  q.oninput = function(){ render(); };
  auto.onchange = function(){
    if (auto.checked) { startTimer(); load(); }
    else { stopTimer(); }
  };
  document.getElementById('refresh').onclick = function(){ load(); };
  document.getElementById('revokeAll').onclick = revokeAll;
  window.addEventListener('beforeunload', stopTimer);

  if (atoken) {
    load();
    startTimer();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
  }
})();
""";

    // ------------------------------ 小工具 ------------------------------

    /// <summary>脱敏前缀：只给前 8 位。令牌本身固定为 64 位 hex（Accounts.NewTokenHex），
    /// 8 位既够区分也不可能还原整串；万一将来出现不超过 8 位的令牌，宁可返回空串也不整串吐出。</summary>
    private static string PrefixOf(string token) =>
        token.Length > PrefixLen ? token[..PrefixLen] : "";

    /// <summary>把调用方传进来的长串截断成前缀，避免回显/日志里出现完整令牌。</summary>
    private static string Shorten(string text) =>
        text.Length > PrefixLen ? text[..PrefixLen] + "…" : text;

    /// <summary>存活秒数；签发时间异常（缺失或时钟回拨到未来）按 0 处理，不显示负数。</summary>
    private static long AgeOf(long issuedAt, long now) =>
        issuedAt <= 0 || issuedAt > now ? 0 : now - issuedAt;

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
}
