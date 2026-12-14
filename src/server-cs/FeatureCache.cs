// FeatureCache.cs —— 面板功能：版本元数据缓存管理
//
// 页面：GET /admin/cache
// 接口：GET  /api/v1/admin/cache          缓存状态快照
//       POST /api/v1/admin/cache/warm     主动预热若干版本 id（串行，最多 10 个）
//       POST /api/v1/admin/cache/delete   删除单条缓存，或带 confirm 清空全部单版本缓存
//
// 职责：把 Meta 管理的 cache 目录（version_manifest.json + version_<id>.json）可视化并可操作。
//
// 安全边界（重要）：
//   1) 页面 HTML 里**不含任何缓存数据**：数字与条目一律由前端带管理员 Bearer 调
//      /api/v1/admin/cache 取。框架里页面本身不鉴权，只有接口鉴权，
//      所以"能看到缓存明细"这件事完全由 RequireAdmin 把关，页面源码不泄露版本清单；
//   2) 删除只走 Meta.ListCachedVersions + Meta.DeleteCachedVersion，
//      即只可能命中 version_<id>.json 单版本文件，**version_manifest.json 永不删除**
//      （Meta 内部的 id 白名单也挡住了路径穿越）；
//   3) 清空全部必须显式传 {"all":true,"confirm":"DELETE"}，缺 confirm 或值不对一律 400，
//      前端还额外要求手输 DELETE，双击按钮不会误删；
//   4) 没有定时轮询：只在打开页面与用户点击动作后各拉一次数据。
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureCache : IFeature
{
    private const string PagePath = "/admin/cache";
    private const string ApiPath = "/api/v1/admin/cache";
    private const string WarmPath = "/api/v1/admin/cache/warm";
    private const string DeletePath = "/api/v1/admin/cache/delete";

    /// <summary>单次预热请求的版本 id 上限：每个 id 都可能回源上游（最长约 30s），
    /// 一次塞太多会把一个 HTTP 请求拖到超时，且对上游不友好。</summary>
    private const int MaxWarmIds = 10;

    /// <summary>全部清空的确认字面量（大小写敏感）。</summary>
    private const string ConfirmWord = "DELETE";

    /// <summary>Meta.IsSafeVersionId 的长度上限，超长的 id 必然非法，直接忽略。</summary>
    private const int MaxIdLength = 64;

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "#warmIds{width:100%;min-height:76px;padding:8px;border:1px solid #d0d7de;border-radius:6px;" +
        "font-family:ui-monospace,Consolas,monospace;font-size:12px;line-height:1.5;box-sizing:border-box}" +
        "#warmList .wrow{padding:2px 0}" +
        "#warmList .mono{overflow-wrap:anywhere}" +
        "</style>";

    public string Id => "cache";

    public string Title => "版本缓存";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("版本元数据缓存", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiState);
        r.Post(WarmPath, ApiWarm);
        r.Post(DeletePath, ApiDelete);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/cache —— 缓存状态快照。
    /// manifest.ageSec 在未落盘时为 -1（前端显示"未落盘"）；items 按缓存时间新 → 旧。
    /// 只读文件元信息（FileInfo/Directory），不触发上游访问，因此能在毫秒级返回。
    /// </summary>
    private static async Task ApiState(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (manifestCached, ageSec, manifestBytes, manifestVersions) = app.Meta.ManifestInfo();
        var (count, totalBytes) = app.Meta.CacheUsage();
        var entries = app.Meta.ListCachedVersions();

        var body = Json.Ok(new
        {
            manifest = new
            {
                cached = manifestCached,
                ageSec,
                bytes = manifestBytes,
                versions = manifestVersions,
            },
            usage = new
            {
                count,
                bytes = totalBytes,
            },
            items = entries.Select(e => new
            {
                id = e.Id,
                bytes = e.Bytes,
                mtime = e.MtimeUnix,
            }),
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>
    /// POST /api/v1/admin/cache/warm —— 体 {"ids":["1.20.1","1.21"]}。
    /// 去重后处理，逐条把结果带回来（单条失败不影响其他条）。
    /// 服务端是串行的：Meta 自己有全局闸门，并发调用只会互相排队，
    /// 串行反而让每条的状态更可解释；前端也按 id 逐个发请求，避免长请求被浏览器超时掐断。
    /// </summary>
    private static async Task ApiWarm(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!root.TryGetProperty("ids", out var idsEl) || idsEl.ValueKind != JsonValueKind.Array)
        {
            await BadRequest(ctx, "缺少数组字段 ids（示例：{\"ids\":[\"1.20.1\"]}）");
            return;
        }

        // 去重 + 丢弃空串/超长项；真正非法的字符留给 Meta 逐条判 400，能给出更精确的单条结果
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in idsEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String) continue;
            var id = (el.GetString() ?? "").Trim();
            if (id.Length == 0 || id.Length > MaxIdLength) continue;
            if (!seen.Add(id)) continue;
            ids.Add(id);
        }

        if (ids.Count == 0)
        {
            await BadRequest(ctx, "ids 不能为空（去掉重复项与空串后没有任何版本 id）");
            return;
        }
        if (ids.Count > MaxWarmIds)
        {
            await BadRequest(ctx, $"一次最多预热 {MaxWarmIds} 个版本 id（去重后 {ids.Count} 个），请分批提交");
            return;
        }

        var results = new List<(string Id, int Status, string Message)>(ids.Count);
        foreach (var id in ids)
        {
            var (status, message) = await app.Meta.WarmVersionAsync(id);
            results.Add((id, status, message));
        }

        var body = Json.Ok(new
        {
            results = results.Select(r => new
            {
                id = r.Id,
                status = r.Status,
                message = r.Message,
            }),
            success = results.Count(r => r.Status is >= 200 and < 300),
            failed = results.Count(r => r.Status is < 200 or >= 300),
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>
    /// POST /api/v1/admin/cache/delete —— 体 {"id":"1.20.1"} 或 {"all":true,"confirm":"DELETE"}。
    /// 两个字段都给时 all 优先（前端只会二选一，这里只是让语义确定）。
    /// 只删 version_&lt;id&gt;.json；manifest 属于"清单"而非"单版本缓存"，任何路径都不删它。
    /// </summary>
    private static async Task ApiDelete(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        var all = root.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.True;
        if (all)
        {
            if (!Program.TryString(root, "confirm", out var confirm) ||
                !string.Equals(confirm, ConfirmWord, StringComparison.Ordinal))
            {
                await Resp.Json(ctx, 400,
                    Json.Error("CONFIRM_MISMATCH", "清空全部缓存必须传 {\"all\":true,\"confirm\":\"DELETE\"}"));
                return;
            }

            // 只按清单逐个删单版本文件，manifest 永远不在这个清单里
            var deleted = 0;
            foreach (var entry in app.Meta.ListCachedVersions())
            {
                if (app.Meta.DeleteCachedVersion(entry.Id)) deleted++;
            }
            Log.Info($"管理台清空版本缓存: 删除 {deleted} 个单版本文件（manifest 保留）");
            await Resp.Json(ctx, 200, Json.Ok(new { deleted }));
            return;
        }

        if (!Program.TryString(root, "id", out var rawId))
        {
            await BadRequest(ctx, "缺少字符串字段 id（或传 {\"all\":true,\"confirm\":\"DELETE\"}）");
            return;
        }
        var id = rawId.Trim();
        if (id.Length == 0)
        {
            await BadRequest(ctx, "id 不能为空字符串");
            return;
        }

        if (!app.Meta.DeleteCachedVersion(id))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"版本缓存不存在或 id 非法: {id}"));
            return;
        }

        await Resp.Json(ctx, 200, Json.Ok(new { deleted = 1 }));
    }

    // ------------------------------ 请求体小工具 ------------------------------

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
  <h1>版本元数据缓存</h1>
  <p class="muted small">Mojang 版本元数据的本地缓存情况：清单（manifest）缓存 10 分钟，单个版本文件长期保留，可在此预热或清理。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">已缓存版本数</div>
      <div class="v" id="c-versions">-</div>
      <div class="sub">cache/version_&lt;id&gt;.json 文件数</div>
    </div>
    <div class="stat">
      <div class="k">缓存总占用</div>
      <div class="v" id="c-usage">-</div>
      <div class="sub">cache 目录内 json 文件总字节（含 manifest）</div>
    </div>
    <div class="stat">
      <div class="k">manifest 年龄</div>
      <div class="v" id="c-age">-</div>
      <div class="sub">超过 10 分钟将回源上游</div>
    </div>
    <div class="stat">
      <div class="k">manifest 版本数</div>
      <div class="v" id="c-mversions">-</div>
      <div class="sub">清单里列出的版本条目数</div>
    </div>
  </div>
</div>

<div class="card">
  <h2>manifest 状态</h2>
  <div class="kv">
    <span class="k">是否落盘</span><span class="badge" id="kv-cached">-</span>
    <span class="k">年龄</span><span class="mono" id="kv-age">-</span>
    <span class="k">大小</span><span class="mono" id="kv-bytes">-</span>
    <span class="k">版本数</span><span class="mono" id="kv-versions">-</span>
  </div>
  <p class="muted small mt">manifest 落盘后 10 分钟内命中文件缓存、不再回源上游；只有超过 10 分钟或文件缺失时才会重新拉取。</p>
</div>

<div class="card">
  <h2>已缓存版本</h2>
  <div class="toolbar">
    <input id="q" type="search" placeholder="按版本 id 搜索…" autocomplete="off" style="min-width:180px">
    <select id="sort">
      <option value="time-desc" selected>缓存时间 新 → 旧</option>
      <option value="time-asc">缓存时间 旧 → 新</option>
      <option value="size-desc">体积 大 → 小</option>
      <option value="size-asc">体积 小 → 大</option>
    </select>
    <button id="btnRefresh" type="button">刷新</button>
    <span class="grow"></span>
    <button id="btnPurge" type="button" class="danger">全部清理</button>
  </div>
  <div id="msg" class="msg"></div>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr><th>版本 id</th><th>大小</th><th>缓存时间</th><th class="right">操作</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">暂无已缓存版本</div>
  <div class="small mt muted">删除只影响 cache/version_&lt;id&gt;.json；被删的版本下次被请求时会自动回源重建。"全部清理"会保留 manifest。</div>
</div>

<div class="card">
  <h2>预热版本缓存</h2>
  <p class="muted small">填入一个或多个版本 id（逗号或换行分隔，一次最多 10 个）。前端会<b>串行逐个</b>请求，逐条显示结果，避免同时打上游。</p>
  <textarea id="warmIds" placeholder="1.20.1, 1.21&#10;1.21.1"></textarea>
  <div class="toolbar">
    <button id="btnWarm" type="button" class="primary">开始预热</button>
    <button id="btnWarmClear" type="button">清空</button>
  </div>
  <div id="warmSum" class="msg"></div>
  <div id="warmList"></div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------
    // 不用 innerHTML 拼任何数据；条目 id/消息一律 textContent 赋值，天然免疫注入。
    // 排序与搜索都在本地数组上做，不发请求；只有刷新/删除/预热后才重新拉数据。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var wrap = document.getElementById('wrap');
  var rowsEl = document.getElementById('rows');
  var empty = document.getElementById('empty');
  var q = document.getElementById('q');
  var sortSel = document.getElementById('sort');
  var purgeBtn = document.getElementById('btnPurge');
  var warmIds = document.getElementById('warmIds');
  var warmBtn = document.getElementById('btnWarm');
  var warmClear = document.getElementById('btnWarmClear');
  var warmList = document.getElementById('warmList');
  var warmSum = document.getElementById('warmSum');

  var items = [];       // 最近一次接口返回的条目：{id, bytes, mtime}
  var warming = false;  // 预热进行中，防止重复点击导致并发打上游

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

  /* 与 Shell.Time 同格式：服务器本地时区 yyyy-MM-dd HH:mm:ss（这里用浏览器本地时区） */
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

  /* 与 Shell.Duration 同格式：1d02h03m04s / 2h03m04s / 3m04s / 4s */
  function fmtDur(sec){
    var t = Math.floor(Number(sec));
    if (!isFinite(t) || t < 0) t = 0;
    var d = Math.floor(t / 86400), h = Math.floor(t % 86400 / 3600);
    var m = Math.floor(t % 3600 / 60), s = t % 60;
    if (d > 0) return d + 'd' + pad(h) + 'h' + pad(m) + 'm' + pad(s) + 's';
    if (h > 0) return h + 'h' + pad(m) + 'm' + pad(s) + 's';
    if (m > 0) return m + 'm' + pad(s) + 's';
    return s + 's';
  }

  function clip(text, max){
    var s = String(text || '');
    return s.length > max ? s.slice(0, max) + '…' : s;
  }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  /* 统一请求：401 就地提示并清掉本地令牌；解析失败返回 null（调用方按"网络/解析错误"处理） */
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

  function cmpId(a, b){
    if (a.id < b.id) return -1;
    if (a.id > b.id) return 1;
    return 0;
  }

  /* 一行条目：删除按钮用 data-act/data-id + 事件委托，避免逐个绑 onclick */
  function rowOf(it){
    var tr = document.createElement('tr');
    cell(tr, it.id, 'mono');
    cell(tr, fmtBytes(it.bytes), 'mono nowrap');
    cell(tr, fmtTime(it.mtime), 'nowrap');
    var td = cell(tr, '', 'right nowrap');
    var btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'danger';
    btn.textContent = '删除';
    btn.setAttribute('data-act', 'del');
    btn.setAttribute('data-id', it.id);
    td.appendChild(btn);
    return tr;
  }

  /* 搜索 + 排序 + 重绘（纯本地，不请求服务端） */
  function render(){
    var kw = (q.value || '').trim().toLowerCase();
    var mode = sortSel.value;
    var show = [];
    for (var i = 0; i < items.length; i++) {
      if (kw && String(items[i].id).toLowerCase().indexOf(kw) < 0) continue;
      show.push(items[i]);
    }
    show.sort(function(a, b){
      if (mode === 'size-desc') return (b.bytes - a.bytes) || cmpId(a, b);
      if (mode === 'size-asc') return (a.bytes - b.bytes) || cmpId(a, b);
      if (mode === 'time-asc') return (a.mtime - b.mtime) || cmpId(a, b);
      return (b.mtime - a.mtime) || cmpId(a, b);
    });

    rowsEl.textContent = '';
    for (var k = 0; k < show.length; k++) rowsEl.appendChild(rowOf(show[k]));

    if (show.length) {
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    } else {
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
      empty.textContent = items.length ? '没有匹配的版本 id' : '暂无已缓存版本';
    }
    return show.length;
  }

  function load(){
    return api('/api/v1/admin/cache').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var m = d.manifest || {};
      var u = d.usage || {};
      var list = d.items || [];

      items = [];
      for (var i = 0; i < list.length; i++) {
        items.push({
          id: String(list[i].id || ''),
          bytes: Number(list[i].bytes) || 0,
          mtime: Number(list[i].mtime) || 0
        });
      }

      var cached = (m.cached === true);
      setText('c-versions', String(u.count === undefined ? items.length : Number(u.count) || 0));
      setText('c-usage', fmtBytes(u.bytes));
      setText('c-age', cached ? fmtDur(m.ageSec) : '未落盘');
      setText('c-mversions', String(Number(m.versions) || 0));

      var badge = document.getElementById('kv-cached');
      if (badge) {
        badge.className = 'badge ' + (cached ? 'ok' : 'warn');
        badge.textContent = cached ? '已落盘' : '未落盘（下次请求会回源）';
      }
      setText('kv-age', cached ? fmtDur(m.ageSec) : '-');
      setText('kv-bytes', cached ? fmtBytes(m.bytes) : '-');
      setText('kv-versions', String(Number(m.versions) || 0));

      var shown = render();
      setMsg('共 ' + items.length + ' 个已缓存版本' + (shown === items.length ? '' : '（当前筛选显示 ' + shown + ' 个）'));
    });
  }

  function delOne(id){
    if (!id) return;
    if (!atoken) { setMsg('尚未登录管理台，无法删除', 'err'); return; }
    api('/api/v1/admin/cache/delete', {id: id}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('删除失败：' + errText(j), 'err'); return; }
      setMsg('已删除缓存 ' + id, 'ok');
      load(); // 重新拉取统计与条目
    });
  }

  function purgeAll(){
    var answer = window.prompt('警告：这会删除全部已缓存的单版本元数据（version_*.json），manifest 会保留。\n确认请输入 DELETE（全大写）：', '');
    if (answer === null) return;
    if (answer !== 'DELETE') { setMsg('未执行全部清理：输入不是 DELETE', 'err'); return; }
    if (!atoken) { setMsg('尚未登录管理台，无法清理', 'err'); return; }

    purgeBtn.disabled = true;
    setMsg('正在清理…');
    api('/api/v1/admin/cache/delete', {all: true, confirm: 'DELETE'}).then(function(j){
      purgeBtn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('清理失败：' + errText(j), 'err'); return; }
      var n = (j.data && j.data.deleted) ? Number(j.data.deleted) : 0;
      setMsg('已清理 ' + n + ' 个版本缓存（manifest 保留）', 'ok');
      load();
    });
  }

  /* 逗号（半角/全角/分号）或换行分隔 */
  function splitIds(text){
    var parts = String(text || '').split(/[\s,，;；]+/);
    var out = [];
    for (var i = 0; i < parts.length; i++) {
      var v = parts[i].replace(/^[\s,，;；]+|[\s,，;；]+$/g, '');
      if (v) out.push(v);
    }
    return out;
  }

  function dedupe(list){
    var out = [], seen = {};
    for (var i = 0; i < list.length; i++) {
      var v = list[i];
      if (Object.prototype.hasOwnProperty.call(seen, v)) continue;
      seen[v] = true;
      out.push(v);
    }
    return out;
  }

  function addWarmRow(id){
    var row = document.createElement('div');
    row.className = 'flex small wrow';
    var name = document.createElement('span');
    name.className = 'mono grow';
    name.textContent = id;
    var badge = document.createElement('span');
    badge.className = 'badge';
    badge.textContent = '等待';
    row.appendChild(name);
    row.appendChild(badge);
    warmList.appendChild(row);
    return badge;
  }

  function setWarm(badge, cls, text){
    if (!badge) return;
    badge.className = 'badge ' + cls;
    badge.textContent = text;
  }

  /* 串行预热：一次只发一个 id，逐条更新状态，最后汇总成功/失败 */
  function warm(){
    if (warming) return;

    var ids = dedupe(splitIds(warmIds.value));
    if (!ids.length) { setMsg('请先填写要预热的版本 id（逗号或换行分隔）', 'err'); return; }
    if (ids.length > 10) { setMsg('一次最多预热 10 个版本 id，当前输入 ' + ids.length + ' 个', 'err'); return; }
    if (!atoken) { setMsg('尚未登录管理台，无法预热', 'err'); return; }

    warming = true;
    warmBtn.disabled = true;
    warmList.textContent = '';
    warmSum.className = 'msg';
    warmSum.textContent = '预热中…（0/' + ids.length + '）';
    setMsg('');

    var badges = [];
    for (var i = 0; i < ids.length; i++) badges.push(addWarmRow(ids[i]));

    var idx = 0, success = 0, failed = 0;

    function next(){
      if (idx >= ids.length) { done(); return; }
      var at = idx;
      var id = ids[at];
      setWarm(badges[at], 'info', '进行中…');
      warmSum.textContent = '预热中…（' + (at + 1) + '/' + ids.length + '）';

      api('/api/v1/admin/cache/warm', {ids: [id]}).then(function(j){
        if (!j) {
          failed++;
          setWarm(badges[at], 'err', '失败：网络错误');
        } else if (!j.ok) {
          failed++;
          setWarm(badges[at], 'err', '失败：' + clip(errText(j), 100));
        } else {
          var r = (j.data && j.data.results) ? j.data.results[0] : null;
          var st = r ? Number(r.status) : 0;
          if (st >= 200 && st < 300) {
            success++;
            setWarm(badges[at], 'ok', '成功：' + clip(r.message || '已就绪', 100));
          } else {
            failed++;
            setWarm(badges[at], 'err', '失败：HTTP ' + st + ' ' + clip(r ? r.message : '未知错误', 100));
          }
        }
        idx = at + 1;
        next();
      });
    }

    function done(){
      warming = false;
      warmBtn.disabled = false;
      warmSum.className = 'msg ' + (failed ? 'err' : 'ok');
      warmSum.textContent = '预热完成：成功 ' + success + ' 个，失败 ' + failed + ' 个';
      load();
    }

    next();
  }

  /* ---------------- 事件绑定（无定时器：只在用户动作后拉数据） ---------------- */

  q.oninput = function(){ render(); };
  sortSel.onchange = function(){ render(); };
  document.getElementById('btnRefresh').onclick = function(){ load(); };
  purgeBtn.onclick = purgeAll;
  warmBtn.onclick = warm;
  warmClear.onclick = function(){
    warmIds.value = '';
    warmList.textContent = '';
    warmSum.className = 'msg';
    warmSum.textContent = '';
    warmIds.focus();
  };

  /* 删除按钮走事件委托：重绘后无需重新绑定，也不会泄漏闭包 */
  rowsEl.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== rowsEl) {
      if (t.getAttribute && t.getAttribute('data-act') === 'del') {
        delOne(t.getAttribute('data-id'));
        return;
      }
      t = t.parentNode;
    }
  };

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    render();
    wrap.classList.add('hidden');
    empty.classList.remove('hidden');
    empty.textContent = '未登录管理台，无法读取缓存清单';
  }
})();
""";
}
