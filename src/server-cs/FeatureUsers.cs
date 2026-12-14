// FeatureUsers.cs —— 面板功能：用户管理（唯一新增文件，不改任何既有文件）
//
// 页面与接口：
//   GET  /admin/users                     页面（工具条 + 表格 + 分页 + 内联新建表单）
//   GET  /api/v1/admin/users/list        列表（搜索 / 排序 / 分页）
//   POST /api/v1/admin/users/create      新建用户
//   POST /api/v1/admin/users/delete      删除单个用户（confirm 必须原样等于用户名）
//   POST /api/v1/admin/users/batch       批量踢下线 / 批量删除（delete 需 confirm=DELETE）
//   GET  /api/v1/admin/users/export.csv  导出 CSV（按 q 过滤）
//
// 注：表格里的"重置密码"复用内核既有的 POST /api/v1/admin/reset（body {username,newPassword}），
//     因此本模块不需要再注册一个撤销类端点，接口面保持最小。
//
// 安全约定：
//   1) 所有接口第一行都走 Program.RequireAdmin，未授权时 401 由内核写出；
//   2) 删除用户是整个面板唯一不可恢复的操作，服务端自己再判一次确认串，不信任前端：
//      单个删除要 confirm 原样等于用户名，批量删除要 confirm 字面量 "DELETE"；
//   3) 页面 HTML 不含任何用户数据（未登录也能取到该页面外壳），真实数据一律由浏览器带
//      管理员 Bearer 调接口后回填；
//   4) 前端写 DOM 只用 createElement + textContent；服务端拼接的动态文本一律 Shell.Esc；
//   5) 密码只进不出：任何响应都不回显密码或摘要，也不写进日志。
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>用户管理功能模块（反射装配，无参构造）。</summary>
internal sealed class FeatureUsers : IFeature
{
    /// <summary>每页条数缺省值与上限（与接口契约一致：size 1-100）。</summary>
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;

    /// <summary>批量接口一次最多处理的用户名数。</summary>
    private const int MaxBatch = 200;

    public string Id => "users";

    public string Title => "用户管理";

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/users", "用户管理");
        r.Page("/admin/users", BuildPage);
        r.Get("/api/v1/admin/users/list", List);
        r.Post("/api/v1/admin/users/create", Create);
        r.Post("/api/v1/admin/users/delete", Delete);
        r.Post("/api/v1/admin/users/batch", Batch);
        r.Get("/api/v1/admin/users/export.csv", ExportCsv);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>列表：q 模糊匹配用户名；sort = name/created/online；page 从 1；size 1-100。</summary>
    private static async Task List(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var query = ctx.Request.Query;
        var keyword = (query["q"].ToString() ?? "").Trim();
        var sort = NormSort(query["sort"].ToString());
        var size = ClampInt(query["size"].ToString(), DefaultPageSize, 1, MaxPageSize);
        var page = ClampInt(query["page"].ToString(), 1, 1, int.MaxValue);

        var counts = TokenCounts(app.Accounts.ListTokens());
        var ordered = Sort(app.Accounts.SearchUsers(keyword), sort);

        var total = ordered.Count;
        var pages = total == 0 ? 0 : (total + size - 1) / size;
        // 删掉最后一页最后一条后，前端仍可能带着旧 page 过来：回落到最后一页而不是回空页。
        if (pages > 0 && page > pages) page = pages;
        if (pages == 0) page = 1;

        var items = ordered
            .Skip((page - 1) * size)
            .Take(size)
            .Select(u => new
            {
                username = u.Username,
                uuid = u.Uuid,
                createdAt = u.CreatedAt,
                online = u.Online,
                tokenCount = CountOf(counts, u.Username),
            })
            .ToArray();

        await Resp.Json(ctx, 200, Json.Ok(new { items, total, page, size, pages }));
    }

    /// <summary>新建用户：参数非法 400 BAD_REQUEST，重名 400 USER_EXISTS。</summary>
    private static async Task Create(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var parsed = await ReadJsonObject(ctx);
        if (!parsed.Ok) return;
        var root = parsed.Root;

        if (!Program.TryString(root, "username", out var rawName))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }
        if (!Program.TryString(root, "password", out var password))
        {
            await BadRequest(ctx, "缺少字符串字段 password");
            return;
        }

        var username = rawName.Trim();
        if (!Accounts.IsValidUsername(username))
        {
            await Resp.Json(ctx, 400,
                Json.Error("BAD_REQUEST", "用户名需为 3-16 位，仅允许字母、数字和下划线"));
            return;
        }
        if (!Accounts.IsValidPassword(password))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "密码长度需为 1-64 位"));
            return;
        }
        if (app.Accounts.UserExists(username))
        {
            await UserExists(ctx, username);
            return;
        }

        if (!app.Accounts.CreateUser(username, password, out var error))
        {
            // 预检查与真正入库之间可能被并发登录（自动注册）抢注了同名账号
            if (app.Accounts.UserExists(username))
            {
                await UserExists(ctx, username);
                return;
            }
            // CreateUser 只有失败在"落盘"时才是 500，其余都是参数问题
            var writeFailed = error.Contains("入库失败", StringComparison.Ordinal);
            await Resp.Json(ctx, writeFailed ? 500 : 400,
                Json.Error(writeFailed ? "INTERNAL" : "BAD_REQUEST", error));
            return;
        }

        Log.Info($"用户管理：创建用户 {username}");
        var uuid = Accounts.OfflineUuid(username);
        if (app.Accounts.TryGetUser(username, out var detail)) uuid = detail.Uuid;
        await Resp.Json(ctx, 200, Json.Ok(new { created = true, username, uuid }));
    }

    /// <summary>删除单个用户：confirm 必须原样等于用户名，否则 400 CONFIRM_MISMATCH。</summary>
    private static async Task Delete(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var parsed = await ReadJsonObject(ctx);
        if (!parsed.Ok) return;
        var root = parsed.Root;

        if (!Program.TryString(root, "username", out var rawName))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }
        if (!Program.TryString(root, "confirm", out var rawConfirm))
        {
            await Resp.Json(ctx, 400,
                Json.Error("CONFIRM_MISMATCH", "缺少 confirm 字段：需原样输入要删除的用户名"));
            return;
        }

        var username = rawName.Trim();
        if (username.Length == 0)
        {
            await BadRequest(ctx, "username 不能为空");
            return;
        }
        // 二次确认：只接受"原样用户名"（仅忽略首尾空白），不接受任何其他写法
        if (!string.Equals(rawConfirm.Trim(), username, StringComparison.Ordinal))
        {
            await Resp.Json(ctx, 400, Json.Error("CONFIRM_MISMATCH", "confirm 与用户名不一致，删除已取消"));
            return;
        }
        if (!app.Accounts.TryGetUser(username, out var detail))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"用户不存在: {username}"));
            return;
        }
        // detail.TokenCount 是删除前的快照；DeleteUser 在同一把锁内把该用户的令牌一并吊销，
        // 因此它等于本次真正被丢弃的令牌数（除非删前一刻恰好有新登录，属可接受误差）。
        if (!app.Accounts.DeleteUser(username))
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", $"删除用户失败（已回滚）: {username}"));
            return;
        }

        Log.Info($"用户管理：删除用户 {username}（连带吊销 {detail.TokenCount} 个令牌）");
        await Resp.Json(ctx, 200, Json.Ok(new { deleted = true, revokedTokens = detail.TokenCount }));
    }

    /// <summary>批量操作：action = kick（吊销全部令牌）| delete（删号）；失败项进 failed。</summary>
    private static async Task Batch(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var parsed = await ReadJsonObject(ctx);
        if (!parsed.Ok) return;
        var root = parsed.Root;

        if (!Program.TryString(root, "action", out var rawAction))
        {
            await BadRequest(ctx, "缺少字符串字段 action（kick 或 delete）");
            return;
        }
        var action = rawAction.Trim().ToLowerInvariant();
        if (action != "kick" && action != "delete")
        {
            await BadRequest(ctx, "action 只能是 kick 或 delete");
            return;
        }
        if (!TryReadStringArray(root, "usernames", out var raw))
        {
            await BadRequest(ctx, "缺少字符串数组字段 usernames（元素必须是字符串）");
            return;
        }
        if (raw.Count == 0)
        {
            await BadRequest(ctx, "usernames 不能为空");
            return;
        }
        if (raw.Count > MaxBatch)
        {
            await BadRequest(ctx, $"一次最多处理 {MaxBatch} 个用户（本次 {raw.Count} 个）");
            return;
        }
        if (action == "delete" &&
            (!Program.TryString(root, "confirm", out var rawConfirm) ||
             !string.Equals(rawConfirm.Trim(), "DELETE", StringComparison.Ordinal)))
        {
            await Resp.Json(ctx, 400,
                Json.Error("CONFIRM_MISMATCH", "批量删除必须传 {\"confirm\":\"DELETE\"}"));
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var failed = new List<string>();
        var affected = 0;
        var revoked = 0;

        foreach (var name in raw)
        {
            var username = (name ?? "").Trim();
            if (username.Length == 0)
            {
                failed.Add(name ?? "");   // 原样回传空/空白项，便于调用方定位是哪一条不合法
                continue;
            }
            if (!seen.Add(username)) continue;   // 重复项只处理一次，也不算失败
            if (!app.Accounts.TryGetUser(username, out var detail))
            {
                failed.Add(username);
                continue;
            }

            if (action == "kick")
            {
                revoked += app.Accounts.RevokeAllForUser(username);
                affected++;
                continue;
            }

            if (!app.Accounts.DeleteUser(username))
            {
                failed.Add(username);   // 落盘失败已由 DeleteUser 回滚，账号与令牌都还在
                continue;
            }
            revoked += detail.TokenCount;
            affected++;
        }

        Log.Info($"用户管理：批量 {action} 影响 {affected} 个用户（吊销 {revoked} 个令牌，失败 {failed.Count} 个）");
        await Resp.Json(ctx, 200, Json.Ok(new { action, affected, revokedTokens = revoked, failed }));
    }

    /// <summary>导出 CSV：按 q 过滤，用户名/UUID/创建时间/在线/令牌数。</summary>
    private static async Task ExportCsv(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var keyword = (ctx.Request.Query["q"].ToString() ?? "").Trim();
        var counts = TokenCounts(app.Accounts.ListTokens());
        var users = app.Accounts.SearchUsers(keyword);   // 已按用户名升序

        var sb = new StringBuilder(16 * 1024);
        sb.Append("用户名,UUID,创建时间,在线,令牌数\r\n");
        foreach (var u in users)
        {
            sb.Append(Csv(u.Username)).Append(',')
              .Append(Csv(u.Uuid)).Append(',')
              .Append(Csv(Shell.Time(u.CreatedAt))).Append(',')
              .Append(u.Online ? "是" : "否").Append(',')
              .Append(CountOf(counts, u.Username)).Append("\r\n");
        }

        var name = "xyl-users-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv";
        // 必须在 Resp.Text 开始写正文之前设置响应头
        ctx.Response.Headers["Content-Disposition"] = "attachment; filename=\"" + name + "\"";
        await Resp.Text(ctx, 200, "text/csv; charset=utf-8", sb.ToString());
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 页面外壳。这里不渲染任何真实用户数据 —— 该 HTML 在未登录时也能取到，
    /// 数据一律由浏览器带管理员 Bearer 调接口后再填，避免未授权泄露。
    /// </summary>
    private static string BuildPage(AppCtx app)
    {
        var enabled = app.Admin.Enabled;
        var note = enabled
            ? "删除用户不可恢复：账号会被移除且其全部令牌立即失效。单个删除需原样输入用户名，批量删除需输入 DELETE。"
            : "管理台未启用（server.json 未配置 adminPassword），本页数据接口一律返回 401。";

        var body = new StringBuilder(8192);
        body.Append("<div class=\"card\"><div class=\"flex small\">");
        body.Append("<span class=\"badge ").Append(enabled ? "info" : "err").Append("\">")
            .Append(Shell.Esc(enabled ? "管理员专用" : "管理台未启用"))
            .Append("</span>");
        body.Append("<span class=\"grow\" style=\"color:#656d76\">")
            .Append(Shell.Esc(note))
            .Append("</span>");
        body.Append("</div></div>");
        body.Append(Body);
        return Shell.Admin("用户管理", "/admin/users", body.ToString(), script: Script);
    }

    /// <summary>页面主体（静态骨架，不含任何用户数据）。</summary>
    private const string Body = """
  <div class="card hidden" id="createCard">
    <h2>新建用户</h2>
    <div class="toolbar">
      <input id="newName" type="text" placeholder="用户名（3-16 位字母数字下划线）" autocomplete="off" style="min-width:240px">
      <input id="newPass" type="text" placeholder="密码（1-64 位）" autocomplete="off" style="min-width:200px">
      <button id="newSubmit" type="button" class="primary">创建</button>
      <button id="newCancel" type="button">取消</button>
    </div>
    <div class="small" style="color:#656d76">密码只在创建时提交一次，接口不回显也不写日志；请通过安全渠道告知用户。</div>
  </div>

  <div class="card">
    <div class="toolbar">
      <input id="q" type="search" placeholder="搜索用户名…" autocomplete="off" style="min-width:180px">
      <select id="sort">
        <option value="name">按用户名</option>
        <option value="created">按创建时间（新→旧）</option>
        <option value="online">在线优先</option>
      </select>
      <select id="size">
        <option value="10">每页 10</option>
        <option value="25" selected>每页 25</option>
        <option value="50">每页 50</option>
        <option value="100">每页 100</option>
      </select>
      <button id="refresh" type="button">刷新</button>
      <button id="create" type="button">新建用户</button>
      <span class="grow"></span>
      <button id="kickSel" type="button">批量踢下线</button>
      <button id="delSel" type="button" class="danger">批量删除</button>
      <button id="export" type="button">导出 CSV</button>
    </div>
    <div id="msg" class="msg"></div>

    <div class="table-wrap">
      <table class="zebra">
        <thead><tr>
          <th style="width:36px"><input id="all" type="checkbox" style="width:auto;min-width:0" title="全选当前页"></th>
          <th>用户名</th>
          <th>UUID</th>
          <th>创建时间</th>
          <th>在线</th>
          <th class="right">令牌数</th>
          <th class="right">操作</th>
        </tr></thead>
        <tbody id="rows"></tbody>
      </table>
    </div>

    <div class="pager">
      <button id="first" type="button">首页</button>
      <button id="prev" type="button">上一页</button>
      <span id="pageInfo" class="small">-</span>
      <button id="next" type="button">下一页</button>
      <button id="last" type="button">末页</button>
      <span class="grow"></span>
      <span id="selInfo" class="small">未选择</span>
    </div>
  </div>
""";

    /// <summary>页面脚本（ES5，无外部依赖；所有动态文本走 textContent）。</summary>
    private const string Script = """
(function(){
  'use strict';
  var atoken = localStorage.getItem('xyl_admin');
  var msg = document.getElementById('msg');
  var q = document.getElementById('q');
  var sortSel = document.getElementById('sort');
  var sizeSel = document.getElementById('size');
  var rows = document.getElementById('rows');
  var all = document.getElementById('all');
  var pageInfo = document.getElementById('pageInfo');
  var selInfo = document.getElementById('selInfo');
  var createCard = document.getElementById('createCard');
  var newName = document.getElementById('newName');
  var newPass = document.getElementById('newPass');
  var firstBtn = document.getElementById('first');
  var prevBtn = document.getElementById('prev');
  var nextBtn = document.getElementById('next');
  var lastBtn = document.getElementById('last');
  var data = null;
  var sel = {};        // 当前页已勾选：用户名 → 1（翻页/筛选后清空，不提心吊胆删到看不见的行）
  var rowChecks = [];  // 当前页复选框 DOM，供全选用
  var state = {q: '', sort: 'name', size: 25, page: 1};
  var timer = null;

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  function time(ts){ return ts ? new Date(ts * 1000).toLocaleString() : '-'; }

  function stamp(){
    var d = new Date();
    return '' + d.getFullYear() + pad(d.getMonth() + 1) + pad(d.getDate()) + '-'
      + pad(d.getHours()) + pad(d.getMinutes()) + pad(d.getSeconds());
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function failedText(list){
    if (!list || !list.length) return '';
    return '；失败 ' + list.length + ' 个：' + list.join('、');
  }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem('xyl_admin'); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  // 统一请求：401 就地提示并清掉本地令牌；其余返回信封对象，解析失败返回 null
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

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = text;
    tr.appendChild(td);
    return td;
  }

  function emptyRow(cols, text){
    var tr = document.createElement('tr');
    var td = document.createElement('td');
    td.colSpan = cols;
    td.className = 'empty';
    td.textContent = text;
    tr.appendChild(td);
    rows.appendChild(tr);
  }

  function onlineCell(tr, online){
    var td = document.createElement('td');
    td.className = 'nowrap';
    var dot = document.createElement('span');
    dot.className = online ? 'dot on' : 'dot';
    td.appendChild(dot);
    td.appendChild(document.createTextNode(online ? '在线' : '离线'));
    tr.appendChild(td);
  }

  function button(label, cls, handler){
    var b = document.createElement('button');
    b.type = 'button';
    if (cls) b.className = cls;
    b.textContent = label;
    b.onclick = handler;
    return b;
  }

  function bindToggle(name, chk){
    return function(){
      if (chk.checked) sel[name] = 1; else delete sel[name];
      updateSel();
    };
  }

  function bindReset(name){ return function(){ resetPassword(name); }; }
  function bindKick(name){ return function(){ kick([name]); }; }
  function bindDelete(name){ return function(){ deleteUser(name); }; }

  function updateSel(){
    var n = 0, k;
    for (k in sel) { if (sel.hasOwnProperty(k)) n++; }
    selInfo.textContent = n ? ('已选 ' + n + ' 个') : '未选择';
  }

  function selectedNames(){ return Object.keys(sel); }

  function renderPager(){
    var total = data ? data.total : 0;
    var pages = data ? data.pages : 0;
    var page = data ? data.page : 1;
    pageInfo.textContent = pages
      ? ('第 ' + page + ' / ' + pages + ' 页，共 ' + total + ' 个用户')
      : (total ? ('共 ' + total + ' 个用户') : '暂无用户');
    firstBtn.disabled = page <= 1;
    prevBtn.disabled = page <= 1;
    nextBtn.disabled = !pages || page >= pages;
    lastBtn.disabled = !pages || page >= pages;
  }

  function addRow(it){
    var name = String(it.username || '');
    var tr = document.createElement('tr');

    var tdChk = document.createElement('td');
    var chk = document.createElement('input');
    chk.type = 'checkbox';
    chk.style.width = 'auto';
    chk.style.minWidth = '0';
    chk.checked = !!sel[name];
    chk.onchange = bindToggle(name, chk);
    tdChk.appendChild(chk);
    tr.appendChild(tdChk);
    rowChecks.push(chk);

    cell(tr, name, 'mono nowrap');
    cell(tr, String(it.uuid || '-'), 'mono small nowrap');
    cell(tr, time(it.createdAt), 'nowrap');
    onlineCell(tr, !!it.online);
    cell(tr, String(it.tokenCount === undefined ? 0 : it.tokenCount), 'right nowrap');

    var actions = cell(tr, '', 'right nowrap');
    var bReset = button('重置密码', '', bindReset(name));
    bReset.style.marginLeft = '4px';
    var bKick = button('踢下线', '', bindKick(name));
    bKick.style.marginLeft = '4px';
    var bDel = button('删除', 'danger', bindDelete(name));
    bDel.style.marginLeft = '4px';
    actions.appendChild(bReset);
    actions.appendChild(bKick);
    actions.appendChild(bDel);

    rows.appendChild(tr);
  }

  function render(){
    rows.textContent = '';
    rowChecks = [];
    var items = (data && data.items) ? data.items : [];
    for (var i = 0; i < items.length; i++) addRow(items[i]);
    if (!items.length) emptyRow(7, state.q ? '没有匹配的用户名' : '暂无用户');
    renderPager();
    updateSel();
  }

  function load(){
    if (!atoken) {
      setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
      return null;
    }
    var url = '/api/v1/admin/users/list?q=' + encodeURIComponent(state.q)
            + '&sort=' + encodeURIComponent(state.sort)
            + '&page=' + state.page
            + '&size=' + state.size;
    return api(url).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }
      data = j.data;
      state.page = data.page;
      state.size = data.size;
      // 每次重新加载都清空勾选：避免把"上一页/上一筛选条件下选中、现在已经看不见"的行一起删掉
      sel = {};
      if (all) all.checked = false;
      render();
      setMsg('');
    }).catch(function(err){
      setMsg('网络错误：' + err, 'err');
    });
  }

  function reload(resetPage){
    if (resetPage) state.page = 1;
    sel = {};
    if (all) all.checked = false;
    return load();
  }

  // ---- 新建用户 ----

  function showCreate(){
    createCard.className = 'card';
    newName.value = '';
    newPass.value = '';
    setMsg('');
    newName.focus();
  }

  function hideCreate(){ createCard.className = 'card hidden'; }

  function submitCreate(){
    var name = newName.value ? newName.value.replace(/^\s+|\s+$/g, '') : '';
    var pw = newPass.value ? newPass.value : '';
    if (!/^[A-Za-z0-9_]{3,16}$/.test(name)) {
      setMsg('用户名需为 3-16 位，仅允许字母、数字和下划线', 'err');
      return;
    }
    if (pw.length < 1 || pw.length > 64) {
      setMsg('密码长度需为 1-64 位', 'err');
      return;
    }
    api('/api/v1/admin/users/create', {username: name, password: pw}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('创建失败：' + errText(j), 'err'); return; }
      hideCreate();
      setMsg('已创建用户「' + j.data.username + '」（UUID ' + j.data.uuid + '）', 'ok');
      return reload(true);
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  // ---- 重置密码（复用内核既有 POST /api/v1/admin/reset）----

  function resetPassword(name){
    var pw = window.prompt('输入「' + name + '」的新密码（1-64 位）：', '');
    if (pw === null) return;
    if (pw.length < 1 || pw.length > 64) { setMsg('新密码长度需为 1-64 位', 'err'); return; }
    if (!window.confirm('重置后「' + name + '」的全部令牌立即失效，需要重新登录。继续？')) return;
    api('/api/v1/admin/reset', {username: name, newPassword: pw}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('重置密码失败：' + errText(j), 'err'); return; }
      setMsg('已重置「' + name + '」的密码（吊销 ' + j.data.revokedTokens + ' 个令牌）', 'ok');
      return reload(false);
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  // ---- 踢下线 ----

  function kick(names){
    if (!names || !names.length) { setMsg('请先勾选要踢下线的用户', 'err'); return; }
    var tip = names.length === 1
      ? ('确定让「' + names[0] + '」的全部令牌立即失效？')
      : ('确定让选中的 ' + names.length + ' 个用户的全部令牌立即失效？');
    if (!window.confirm(tip)) return;
    api('/api/v1/admin/users/batch', {action: 'kick', usernames: names}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('踢下线失败：' + errText(j), 'err'); return; }
      var failed = j.data.failed || [];
      setMsg('已踢下线 ' + j.data.affected + ' 个用户（吊销 ' + j.data.revokedTokens + ' 个令牌）'
        + failedText(failed), failed.length ? 'err' : 'ok');
      return reload(false);
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  // ---- 删除 ----

  function deleteUser(name){
    var typed = window.prompt('删除不可恢复。请原样输入用户名「' + name + '」以确认：', '');
    if (typed === null) return;
    if (typed.replace(/^\s+|\s+$/g, '') !== name) {
      setMsg('输入的用户名与「' + name + '」不一致，已取消删除。', 'err');
      return;
    }
    api('/api/v1/admin/users/delete', {username: name, confirm: typed}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('删除失败：' + errText(j), 'err'); return; }
      setMsg('已删除「' + name + '」（连带吊销 ' + j.data.revokedTokens + ' 个令牌）', 'ok');
      return reload(false);
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  function deleteSelected(){
    var names = selectedNames();
    if (!names.length) { setMsg('请先勾选要删除的用户', 'err'); return; }
    var typed = window.prompt('批量删除 ' + names.length + ' 个用户且不可恢复。请输入 DELETE 确认：', '');
    if (typed === null) return;
    if (typed.replace(/^\s+|\s+$/g, '') !== 'DELETE') {
      setMsg('未输入 DELETE，已取消批量删除。', 'err');
      return;
    }
    api('/api/v1/admin/users/batch', {action: 'delete', usernames: names, confirm: 'DELETE'}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('批量删除失败：' + errText(j), 'err'); return; }
      var failed = j.data.failed || [];
      setMsg('已删除 ' + j.data.affected + ' 个用户（吊销 ' + j.data.revokedTokens + ' 个令牌）'
        + failedText(failed), failed.length ? 'err' : 'ok');
      return reload(false);
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  // ---- 导出 CSV ----

  function exportCsv(){
    if (!atoken) { setMsg('尚未登录管理台，无法导出。', 'err'); return; }
    var url = '/api/v1/admin/users/export.csv?q=' + encodeURIComponent(state.q);
    fetch(url, {headers: hdr()}).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      if (!r.ok) {
        return r.json().then(function(j){
          setMsg('导出失败：' + errText(j), 'err');
          return null;
        }, function(){
          setMsg('导出失败：HTTP ' + r.status, 'err');
          return null;
        });
      }
      var cd = r.headers.get('Content-Disposition') || '';
      var m = /filename\s*=\s*"?([^";]+)"?/i.exec(cd);
      var name = m ? m[1] : ('xyl-users-' + stamp() + '.csv');
      return r.blob().then(function(b){
        var a = document.createElement('a');
        a.href = URL.createObjectURL(b);
        a.download = name;
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        setMsg('已导出 ' + name, 'ok');
      });
    }).catch(function(err){ setMsg('网络错误：' + err, 'err'); });
  }

  // ---- 事件绑定 ----

  // 搜索防抖 300ms：输入暂停后才发一次请求
  q.oninput = function(){
    if (timer) window.clearTimeout(timer);
    timer = window.setTimeout(function(){
      timer = null;
      state.q = q.value ? q.value.replace(/^\s+|\s+$/g, '') : '';
      reload(true);
    }, 300);
  };

  sortSel.onchange = function(){ state.sort = sortSel.value || 'name'; reload(true); };

  sizeSel.onchange = function(){
    var v = parseInt(sizeSel.value, 10);
    state.size = (v === 10 || v === 25 || v === 50 || v === 100) ? v : 25;
    reload(true);
  };

  all.onchange = function(){
    var items = (data && data.items) ? data.items : [];
    sel = {};
    for (var i = 0; i < items.length; i++) {
      if (all.checked) sel[String(items[i].username || '')] = 1;
    }
    for (var j = 0; j < rowChecks.length; j++) rowChecks[j].checked = all.checked;
    updateSel();
  };

  document.getElementById('refresh').onclick = function(){ reload(false); };
  document.getElementById('create').onclick = showCreate;
  document.getElementById('newCancel').onclick = hideCreate;
  document.getElementById('newSubmit').onclick = submitCreate;
  document.getElementById('kickSel').onclick = function(){ kick(selectedNames()); };
  document.getElementById('delSel').onclick = deleteSelected;
  document.getElementById('export').onclick = exportCsv;

  firstBtn.onclick = function(){ state.page = 1; load(); };
  prevBtn.onclick = function(){ if (state.page > 1) { state.page = state.page - 1; load(); } };
  nextBtn.onclick = function(){ state.page = state.page + 1; load(); };
  lastBtn.onclick = function(){ if (data && data.pages) { state.page = data.pages; load(); } };

  newPass.onkeydown = function(e){ if (e.keyCode === 13) submitCreate(); };
  newName.onkeydown = function(e){ if (e.keyCode === 13) submitCreate(); };

  if (atoken) load();
  else setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
})();
""";

    // ------------------------------ 小工具 ------------------------------

    /// <summary>用户名 → 活跃令牌数：一次遍历令牌表算好，避免每个用户各加一次锁。</summary>
    private static Dictionary<string, int> TokenCounts(List<Accounts.TokenView> tokens)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in tokens) map[t.Username] = CountOf(map, t.Username) + 1;
        return map;
    }

    private static int CountOf(Dictionary<string, int> map, string username) =>
        map.TryGetValue(username, out var n) ? n : 0;

    /// <summary>排序：name（默认）/ created（新→旧）/ online（在线优先再按名字）。</summary>
    private static List<Accounts.UserSummary> Sort(List<Accounts.UserSummary> users, string sort)
    {
        switch (sort)
        {
            case "created":
                return users.OrderByDescending(u => u.CreatedAt)
                            .ThenBy(u => u.Username, StringComparer.Ordinal)
                            .ToList();
            case "online":
                return users.OrderByDescending(u => u.Online)
                            .ThenBy(u => u.Username, StringComparer.Ordinal)
                            .ToList();
            default:
                return users.OrderBy(u => u.Username, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>未知的 sort 值一律回落 name，不报错（前端下拉里只有三个合法值）。</summary>
    private static string NormSort(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return s is "created" or "online" ? s : "name";
    }

    /// <summary>CSV 字段转义：含逗号/引号/换行的按 RFC 4180 加引号，内部引号双写。</summary>
    private static string Csv(string? value)
    {
        var v = value ?? "";
        var needQuote = false;
        for (var i = 0; i < v.Length; i++)
        {
            var c = v[i];
            if (c == ',' || c == '"' || c == '\r' || c == '\n')
            {
                needQuote = true;
                break;
            }
        }
        if (!needQuote) return v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>读整数 query 参数并夹到 [min,max]；缺失或非法用缺省值。</summary>
    private static int ClampInt(string? raw, int def, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return def;
        if (!int.TryParse(raw.Trim(), out var v)) return def;
        return Math.Clamp(v, min, max);
    }

    /// <summary>读 usernames 数组：任一元素不是字符串就整体拒绝，避免悄悄丢项。</summary>
    private static bool TryReadStringArray(JsonElement obj, string key, out List<string> values)
    {
        values = new List<string>();
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
            values.Add(item.GetString() ?? "");
        }
        return true;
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

    private static Task UserExists(HttpContext ctx, string username) =>
        Resp.Json(ctx, 400, Json.Error("USER_EXISTS", $"用户已存在: {username}"));
}
