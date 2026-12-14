// FeatureApiConsole.cs —— 面板功能：API 调试台
//
// 页面：GET /admin/apiconsole
// 接口：GET /api/v1/admin/apiconsole/info   页面所需的环境信息（常用端点、功能清单、是否 HTTPS）
//
// 核心设计（也是安全设计的全部依据）：
//   请求由**浏览器**用同源 fetch 直接发往本服务，令牌取自页面自身的 localStorage，
//   由浏览器自动带上 Authorization: Bearer。服务端**没有任何转发/代理接口**，
//   所以不存在 SSRF：本服务不会替任何人去访问任何地址，也不解析、不拼接用户给的 URL，
//   浏览器同源策略保证请求只能落回本服务自己（协议相对地址 //host 与绝对 URL 由前端拒绝）。
//
// 因此本模块只有：一个静态页面 + 一个只读 info 接口。没有 POST、没有副作用接口。
//
// 前端安全：页面 HTML 不含任何动态数据（占位符全是 "-"/空），
//   所有动态文本一律 createElement + textContent 写入，全程不碰 innerHTML。
namespace Xyl;

internal sealed class FeatureApiConsole : IFeature
{
    private const string PagePath = "/admin/apiconsole";
    private const string InfoPath = "/api/v1/admin/apiconsole/info";

    /// <summary>
    /// 常用端点清单：既提供给页面渲染快捷按钮，也作为本模块对"有哪些管理接口"的单一出处。
    /// 一律写成同源相对路径（不带协议与主机），换端口/域名后无需改动。
    /// </summary>
    private static readonly (string Label, string Method, string Path)[] Shortcuts =
    {
        ("健康检查", "GET", "/api/v1/health"),
        ("管理统计", "GET", "/api/v1/admin/stats"),
        ("功能清单", "GET", "/api/v1/admin/features"),
        ("用户列表", "GET", "/api/v1/admin/users/list?size=10"),
        ("在线会话", "GET", "/api/v1/admin/sessions"),
        ("审计日志", "GET", "/api/v1/admin/audit?limit=20"),
        ("版本缓存", "GET", "/api/v1/admin/cache"),
        ("安全配置", "GET", "/api/v1/admin/security"),
        ("公开状态", "GET", "/api/v1/status"),
        ("Yggdrasil 元数据", "GET", "/api/yggdrasil/"),
        ("版本清单", "GET", "/api/v1/meta/versions"),
    };

    /// <summary>本页专用微调样式（共享的 panel.css 不能改）。</summary>
    private const string Head =
        "<style>" +
        "#path{min-width:260px;flex:1;font-family:Consolas,\"Courier New\",monospace;font-size:13px}" +
        "#reqBody{width:100%;min-height:110px;padding:8px 10px;border:1px solid var(--line);" +
        "border-radius:6px;box-sizing:border-box;font-family:Consolas,\"Courier New\",monospace;" +
        "font-size:12px;line-height:1.5;background:#fff;resize:vertical}" +
        "#reqBody:focus{outline:2px solid rgba(31,111,235,.35);border-color:var(--accent)}" +
        "#shortcuts{display:flex;gap:8px;flex-wrap:wrap;margin-top:8px}" +
        "#shortcuts button{padding:4px 10px;font-size:12px;border-radius:12px}" +
        "#respBody{max-height:520px;margin-bottom:0}" +
        "#respHeaders{max-height:220px;overflow:auto;word-break:break-all}" +
        "#respHeaders .k{font-family:Consolas,\"Courier New\",monospace;font-size:12px}" +
        "#respHeaders .v{font-family:Consolas,\"Courier New\",monospace;font-size:12px;overflow-wrap:anywhere}" +
        "#histWrap{max-height:300px}" +
        "#histRows tr{cursor:pointer}" +
        "#envLine{margin-top:10px}" +
        "</style>";

    public string Id => "apiconsole";

    public string Title => "API 调试台";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("API 调试台", PagePath, Body, Head, Script));
        r.Get(InfoPath, ApiInfo);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/apiconsole/info —— 页面需要的环境信息，避免前端硬编码。
    /// 只输出"本来就在页面里公开可见"的内容：同源相对基准、是否启用 HTTPS、
    /// 固定的常用端点清单、已装配功能的 id/title（/api/v1/admin/features 同样能拿到）。
    /// 不含绑定地址、端口、密码、令牌、文件路径等任何敏感配置。
    /// </summary>
    private static async Task ApiInfo(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var body = Json.Ok(new
        {
            // 请求一律以同源相对路径发出，所以基准是 "/"（浏览器自动补上当前 origin）
            origin = "/",
            httpsEnabled = app.Config.HttpsEnabled,
            shortcuts = Shortcuts.Select(s => new
            {
                label = s.Label,
                method = s.Method,
                path = s.Path,
            }),
            features = Features.All.Select(f => new
            {
                id = f.Id,
                title = f.Title,
            }),
        });
        await Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 页面骨架 ------------------------------
    // 这里只有静态标记，没有任何服务端数据；所有结果与列表都由脚本在浏览器里取回后写入。

    private const string Body = """
<div class="card">
  <h1>API 调试台</h1>
  <p class="muted small">在本面板里直接向本服务发请求并查看响应。请求由浏览器用<b>同源 fetch</b> 发出并自动带上管理员 Bearer 令牌，服务端<b>没有任何转发接口</b>，因此不存在 SSRF 风险。</p>
  <div class="toolbar">
    <select id="method" title="请求方法">
      <option value="GET" selected>GET</option>
      <option value="POST">POST</option>
    </select>
    <input id="path" type="text" value="/api/v1/health" spellcheck="false" autocomplete="off"
           placeholder="/api/v1/health">
    <button id="btnSend" type="button" class="primary">发送</button>
    <button id="btnCurl" type="button">复制为 curl</button>
    <button id="btnClearBody" type="button">清空请求体</button>
  </div>
  <div id="bodyWrap" class="hidden">
    <div class="small muted mt">请求体（JSON；留空则不发送正文）</div>
    <textarea id="reqBody" spellcheck="false" placeholder="{&quot;ids&quot;:[&quot;1.20.1&quot;]}"></textarea>
  </div>
  <div id="reqMsg" class="msg"></div>
  <div class="mt small muted">常用端点（点一下填入路径）：</div>
  <div id="shortcuts"></div>
  <div id="envLine" class="small muted"></div>
  <div class="mt small muted">注意：<span class="mono">POST</span> 到 <span class="mono">/api/yggdrasil/...</span> 之类的写端点会产生<b>真实副作用</b>（登录、签发令牌、刷新会话等），发送前请确认路径与请求体。</div>
</div>

<div class="card">
  <h2>响应</h2>
  <div class="toolbar">
    <span id="respStatus" class="badge">尚未发送</span>
    <span id="respMs" class="small muted">-</span>
    <span class="grow"></span>
    <span id="respTarget" class="mono small muted">-</span>
  </div>
  <div id="respMsg" class="msg"></div>
  <details id="hdrBox">
    <summary class="small muted">响应头（<span id="hdrCount">0</span>）</summary>
    <div class="kv mt" id="respHeaders"></div>
  </details>
  <pre class="code mt" id="respBody">发送请求后这里显示响应体</pre>
</div>

<div class="card">
  <h2>历史记录</h2>
  <div class="toolbar">
    <span class="small muted">最近 20 条，保存在本标签页的 sessionStorage；点击任意一行可回填请求。</span>
    <span class="grow"></span>
    <button id="btnHistClear" type="button">清空历史</button>
  </div>
  <div class="table-wrap" id="histWrap">
    <table class="zebra">
      <thead>
        <tr><th>时间</th><th>方法</th><th>路径</th><th>状态码</th><th class="right">耗时</th></tr>
      </thead>
      <tbody id="histRows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="histEmpty">暂无历史记录</div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------
    // 没有定时器：只在页面加载、用户点击后动作。令牌只从 localStorage 读取用于发请求，
    // 绝不写进历史记录、不进 curl 文本（curl 里用 $XYL_ADMIN_TOKEN 占位）。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';            // 管理台令牌的存储键（与 /admin 页面一致）
  var HKEY = 'xyl_apiconsole_hist';  // 历史记录存储键（sessionStorage，跟随标签页）
  var MAX_HIST = 20;                 // 历史条数上限
  var MAX_SHOW = 200000;             // 响应体最多展示的字符数，避免超长正文卡死页面
  var MAX_KEEP_BODY = 4000;          // 历史里保留的请求体长度上限

  var elMethod = document.getElementById('method');
  var elPath = document.getElementById('path');
  var elBody = document.getElementById('reqBody');
  var elBodyWrap = document.getElementById('bodyWrap');
  var elSend = document.getElementById('btnSend');
  var elCurl = document.getElementById('btnCurl');
  var elClearBody = document.getElementById('btnClearBody');
  var elReqMsg = document.getElementById('reqMsg');
  var elShortcuts = document.getElementById('shortcuts');
  var elRespStatus = document.getElementById('respStatus');
  var elRespMs = document.getElementById('respMs');
  var elRespTarget = document.getElementById('respTarget');
  var elRespMsg = document.getElementById('respMsg');
  var elHdrBox = document.getElementById('hdrBox');
  var elHdrCount = document.getElementById('hdrCount');
  var elRespHeaders = document.getElementById('respHeaders');
  var elRespBody = document.getElementById('respBody');
  var elHistRows = document.getElementById('histRows');
  var elHistWrap = document.getElementById('histWrap');
  var elHistEmpty = document.getElementById('histEmpty');

  var busy = false;   // 请求进行中，防止重复发送

  /* ------------------------------ 小工具 ------------------------------ */

  function token(){
    var t = null;
    try { t = localStorage.getItem(TKEY); } catch (e) { t = null; }
    return t || null;
  }

  function authHdr(){
    var t = token();
    return t ? {'Authorization': 'Bearer ' + t} : {};
  }

  function setMsg(node, text, cls){
    if (!node) return;
    node.className = cls ? 'msg ' + cls : 'msg';
    node.textContent = text || '';
  }

  function setText(id, text){
    var el = document.getElementById(id);
    if (el) el.textContent = text === null || text === undefined ? '-' : String(text);
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  function fmtClock(ts){
    var d = new Date(ts);
    return pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + ' ' +
      pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

  function fmtMs(ms){
    var v = Number(ms);
    if (!isFinite(v) || v < 0) v = 0;
    return v < 1000 ? v + ' ms' : (Math.round(v / 100) / 10) + ' s';
  }

  function statusCls(status){
    var s = Number(status);
    if (s >= 200 && s < 300) return 'ok';
    if (s >= 400 && s < 500) return 'warn';
    if (s >= 500) return 'err';
    return 'info';
  }

  function clip(text, max){
    var s = String(text == null ? '' : text);
    return s.length > max ? s.slice(0, max) + '\n…（已截断，原文共 ' + s.length + ' 字符）' : s;
  }

  function clearNode(node){
    if (node) node.textContent = '';
  }

  /* 方法切换：只有 POST 才显示请求体输入框 */
  function syncBody(){
    if (elMethod.value === 'POST') elBodyWrap.classList.remove('hidden');
    else elBodyWrap.classList.add('hidden');
  }

  /*
   * 前端路径校验：只接受以单个 / 开头的同源相对路径。
   * 拒绝 //host（协议相对地址，会指向别的主机）、带协议/主机的绝对 URL、反斜杠、..
   * —— 这样浏览器不可能把请求发到本服务以外的地方，是"无 SSRF"在客户端一侧的保障。
   */
  function normalizePath(raw){
    var p = String(raw == null ? '' : raw);
    p = p.replace(/^\s+|\s+$/g, '');
    if (!p) return {ok: false, error: '路径不能为空'};
    if (p.charAt(0) !== '/') {
      return {ok: false, error: '路径必须以 / 开头，只允许同源相对路径（例如 /api/v1/health）'};
    }
    if (p.length > 1 && p.charAt(1) === '/') {
      return {ok: false, error: '不允许 // 开头的协议相对地址（那会指向其他主机）'};
    }
    if (p.indexOf('\\') >= 0) return {ok: false, error: '路径里不能包含反斜杠'};
    if (p.indexOf('..') >= 0) return {ok: false, error: '路径里不能包含 ..'};
    if (/[\s\u0000-\u001f]/.test(p)) return {ok: false, error: '路径里不能包含空白或控制字符'};
    if (p.indexOf('#') >= 0) return {ok: false, error: '路径里不能带 # 片段'};
    if (p.length > 2000) return {ok: false, error: '路径过长'};
    return {ok: true, path: p};
  }

  function tokenHint(){
    return '尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。';
  }

  /* ---------------- 常用端点（来自 info 接口，不在前端硬编码） ---------------- */

  function renderShortcuts(list){
    clearNode(elShortcuts);
    for (var i = 0; i < list.length; i++) {
      var it = list[i] || {};
      var btn = document.createElement('button');
      btn.type = 'button';
      btn.textContent = String(it.label == null ? '' : it.label);
      btn.title = String(it.method == null ? 'GET' : it.method) + ' ' + String(it.path == null ? '' : it.path);
      btn.setAttribute('data-path', String(it.path == null ? '' : it.path));
      btn.setAttribute('data-method', String(it.method == null ? 'GET' : it.method));
      elShortcuts.appendChild(btn);
    }
  }

  function loadInfo(){
    if (!token()) {
      setMsg(elReqMsg, tokenHint(), 'err');
      var hint = document.createElement('span');
      hint.className = 'small muted';
      hint.textContent = '登录管理台后这里会显示常用端点。';
      elShortcuts.appendChild(hint);
      return;
    }
    fetch(InfoPath(), {headers: authHdr(), cache: 'no-store'}).then(function(r){
      if (r.status === 401) {
        try { localStorage.removeItem(TKEY); } catch (e) { }
        setMsg(elReqMsg, '管理员令牌无效或已过期，请到 /admin 重新登录。', 'err');
        return null;
      }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg(elReqMsg, '网络错误：无法连接服务端（环境信息加载失败）', 'err');
      return null;
    }).then(function(j){
      if (!j) return;
      if (!j.ok) {
        setMsg(elReqMsg, '环境信息加载失败：' + errText(j), 'err');
        return;
      }
      var d = j.data || {};
      renderShortcuts(d.shortcuts || []);
      var n = (d.features && d.features.length) ? d.features.length : 0;
      setText('envLine', '同源相对基准：' + String(d.origin || '/') +
        ' · HTTPS：' + (d.httpsEnabled ? '已启用' : '未启用') +
        ' · 已装配功能：' + n + ' 个');
    });
  }

  function InfoPath(){ return '/api/v1/admin/apiconsole/info'; }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  /* ---------------- 发送请求（同源 fetch，浏览器自带令牌） ---------------- */

  function send(){
    if (busy) return;

    var v = normalizePath(elPath.value);
    if (!v.ok) { setMsg(elReqMsg, v.error, 'err'); elPath.focus(); return; }

    var method = elMethod.value === 'POST' ? 'POST' : 'GET';
    var bodyText = elBody.value;

    /* 写端点二次确认：POST 到 /api/yggdrasil/ 与 /delete、/revoke 之类会产生真实副作用 */
    if (method === 'POST') {
      var risky = v.path.indexOf('/api/yggdrasil/') === 0 ||
                  v.path.indexOf('/delete') >= 0 ||
                  v.path.indexOf('/revoke') >= 0;
      if (risky) {
        var answer = window.prompt('这是一次写操作，可能产生真实副作用。\n确认请输入 SEND（全大写）：', '');
        if (answer === null) { setMsg(elReqMsg, '已取消发送'); return; }
        if (answer !== 'SEND') { setMsg(elReqMsg, '未发送：输入不是 SEND', 'err'); return; }
      }
    }

    var headers = authHdr();
    var opt = {method: method, headers: headers, cache: 'no-store', credentials: 'same-origin'};
    if (method === 'POST' && bodyText.replace(/\s+/g, '').length > 0) {
      headers['Content-Type'] = 'application/json';
      opt.body = bodyText;
    }

    busy = true;
    elSend.disabled = true;
    setMsg(elReqMsg, '请求中…');
    setMsg(elRespMsg, '');
    elHdrBox.open = false;  // 每次新请求收拢头信息，避免上一次的头留在展开状态

    var t0 = Date.now();
    fetch(v.path, opt).then(function(r){
      var took = Date.now() - t0;
      var hdrs = [];
      try {
        r.headers.forEach(function(value, key){ hdrs.push([key, value]); });
      } catch (e) { /* 某些老浏览器无 Headers.forEach，忽略头即可 */ }
      return r.text().then(function(text){
        return {status: r.status, hdrs: hdrs, text: text, ms: took, method: method, path: v.path};
      }, function(){
        return {status: r.status, hdrs: hdrs, text: '', ms: took, method: method, path: v.path};
      });
    }, function(e){
      throw (e || new Error('网络错误'));
    }).then(function(res){
      busy = false;
      elSend.disabled = false;
      showResponse(res);
      pushHistory(res);
      if (res.status === 401) {
        setMsg(elRespMsg, '401：管理员令牌缺失或已过期。若本页确实需要管理员权限，请到 /admin 重新登录后重试。', 'err');
      } else {
        setMsg(elReqMsg, '');
      }
    }).catch(function(e){
      busy = false;
      elSend.disabled = false;
      setMsg(elReqMsg, '请求失败：' + (e && e.message ? e.message : '无法连接服务端（请求未完成，可能跨域被拒绝或服务已停止）'), 'err');
    });
  }

  function contentTypeOf(hdrs){
    for (var i = 0; i < hdrs.length; i++) {
      if (String(hdrs[i][0]).toLowerCase() === 'content-type') return String(hdrs[i][1]);
    }
    return '';
  }

  function showResponse(res){
    elRespStatus.className = 'badge ' + statusCls(res.status);
    elRespStatus.textContent = 'HTTP ' + res.status;
    elRespMs.textContent = '耗时 ' + fmtMs(res.ms);
    elRespTarget.textContent = res.method + ' ' + res.path;

    /* 响应头：全部列出（同名头已由 Headers 合并），按键名排序便于查找 */
    clearNode(elRespHeaders);
    var hdrs = res.hdrs.slice(0);
    hdrs.sort(function(a, b){
      var x = String(a[0]).toLowerCase(), y = String(b[0]).toLowerCase();
      return x < y ? -1 : (x > y ? 1 : 0);
    });
    for (var i = 0; i < hdrs.length; i++) {
      var k = document.createElement('span');
      k.className = 'k';
      k.textContent = hdrs[i][0];
      var val = document.createElement('span');
      val.className = 'v';
      val.textContent = hdrs[i][1];
      elRespHeaders.appendChild(k);
      elRespHeaders.appendChild(val);
    }
    elHdrCount.textContent = String(hdrs.length);

    showBody(res.text, contentTypeOf(res.hdrs));
  }

  function showBody(text, ctype){
    var ct = String(ctype || '').toLowerCase();
    if (!text) { elRespBody.textContent = '（空响应体）'; return; }

    if (/^(image|audio|video|font)\/|application\/octet-stream/.test(ct)) {
      elRespBody.textContent = '（二进制响应，content-type: ' + ct + '，' + text.length + ' 字符，未展示正文）';
      return;
    }

    /* JSON 尽量美化；美化失败（比如超大正文/非法 JSON）就显示原文 */
    if (text.length <= 2 * MAX_SHOW && (ct.indexOf('json') >= 0 || /^\s*[\[{]/.test(text))) {
      try {
        elRespBody.textContent = clip(JSON.stringify(JSON.parse(text), null, 2), MAX_SHOW);
        return;
      } catch (e) { /* 落到下面的原文显示 */ }
    }
    elRespBody.textContent = clip(text, MAX_SHOW);
  }

  /* ---------------- 复制为 curl ---------------- */

  function singleQuote(s){
    return "'" + String(s).replace(/'/g, "'\\''") + "'";
  }

  function curlText(){
    var v = normalizePath(elPath.value);
    if (!v.ok) { setMsg(elReqMsg, v.error, 'err'); return null; }
    var method = elMethod.value === 'POST' ? 'POST' : 'GET';

    var lines = [];
    lines.push('curl -i -X ' + method + ' ' + singleQuote(location.origin + v.path));
    /* 用占位变量而非真实令牌：避免把管理员令牌落到剪贴板与 shell 历史里 */
    lines.push('  -H ' + singleQuote('Authorization: Bearer $XYL_ADMIN_TOKEN'));
    if (method === 'POST') {
      var bodyText = elBody.value;
      if (bodyText.replace(/\s+/g, '').length > 0) {
        lines.push('  -H ' + singleQuote('Content-Type: application/json'));
        lines.push('  --data-binary ' + singleQuote(bodyText));
      }
    }
    return lines.join(' \\\n') + '\n';
  }

  function copyText(text, okMsg){
    var done = function(ok){
      setMsg(elReqMsg, ok ? okMsg : '复制失败：浏览器拒绝访问剪贴板，请手动选中文本复制', ok ? 'ok' : 'err');
    };
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(function(){ done(true); }, function(){ done(fallbackCopy(text)); });
      return;
    }
    done(fallbackCopy(text));
  }

  /* 剪贴板 API 在非安全上下文不可用，退回 textarea + execCommand */
  function fallbackCopy(text){
    var ta = document.createElement('textarea');
    ta.value = text;
    ta.setAttribute('readonly', 'readonly');
    ta.style.position = 'fixed';
    ta.style.left = '-9999px';
    document.body.appendChild(ta);
    ta.select();
    var ok = false;
    try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
    document.body.removeChild(ta);
    return ok;
  }

  /* ---------------- 历史记录（sessionStorage，最多 20 条） ---------------- */

  function loadHist(){
    var raw = null;
    try { raw = sessionStorage.getItem(HKEY); } catch (e) { raw = null; }
    if (!raw) return [];
    var arr = null;
    try { arr = JSON.parse(raw); } catch (e) { arr = null; }
    if (!arr || Object.prototype.toString.call(arr) !== '[object Array]') return [];
    var out = [];
    for (var i = 0; i < arr.length && out.length < MAX_HIST; i++) {
      var it = arr[i];
      if (!it || typeof it !== 'object') continue;
      out.push({
        t: Number(it.t) || 0,
        m: String(it.m || 'GET'),
        p: String(it.p || ''),
        s: Number(it.s) || 0,
        ms: Number(it.ms) || 0,
        b: String(it.b || '')
      });
    }
    return out;
  }

  function saveHist(arr){
    try { sessionStorage.setItem(HKEY, JSON.stringify(arr.slice(0, MAX_HIST))); } catch (e) { /* 隐私模式写不进去，忽略 */ }
  }

  function pushHistory(res){
    var arr = loadHist();
    var keepBody = res.method === 'POST' && elBody.value ? String(elBody.value).slice(0, MAX_KEEP_BODY) : '';
    arr.unshift({
      t: Date.now(),
      m: res.method,
      p: res.path,
      s: res.status,
      ms: res.ms,
      b: keepBody
    });
    saveHist(arr);
    renderHist();
  }

  function renderHist(){
    var arr = loadHist();
    clearNode(elHistRows);

    for (var i = 0; i < arr.length; i++) {
      var it = arr[i];
      var tr = document.createElement('tr');
      tr.setAttribute('data-idx', String(i));

      var tdTime = document.createElement('td');
      tdTime.className = 'nowrap small';
      tdTime.textContent = fmtClock(it.t);
      tr.appendChild(tdTime);

      var tdMethod = document.createElement('td');
      tdMethod.className = 'mono small nowrap';
      tdMethod.textContent = it.m;
      tr.appendChild(tdMethod);

      var tdPath = document.createElement('td');
      tdPath.className = 'mono small';
      tdPath.textContent = it.p;
      tdPath.style.overflowWrap = 'anywhere';
      tr.appendChild(tdPath);

      var tdStatus = document.createElement('td');
      var badge = document.createElement('span');
      badge.className = 'badge ' + statusCls(it.s);
      badge.textContent = String(it.s);
      tdStatus.appendChild(badge);
      tr.appendChild(tdStatus);

      var tdMs = document.createElement('td');
      tdMs.className = 'right nowrap small';
      tdMs.textContent = fmtMs(it.ms);
      tr.appendChild(tdMs);

      elHistRows.appendChild(tr);
    }

    if (arr.length) {
      elHistWrap.classList.remove('hidden');
      elHistEmpty.classList.add('hidden');
    } else {
      elHistWrap.classList.add('hidden');
      elHistEmpty.classList.remove('hidden');
    }
  }

  function refill(idx){
    var arr = loadHist();
    var it = arr[idx];
    if (!it) return;
    elMethod.value = (it.m === 'POST') ? 'POST' : 'GET';
    syncBody();
    elPath.value = it.p;
    if (it.b) elBody.value = it.b;
    setMsg(elReqMsg, '已回填历史记录第 ' + (idx + 1) + ' 条，可直接再次发送。', 'ok');
  }

  /* ---------------- 事件绑定 ---------------- */

  elMethod.onchange = syncBody;

  elSend.onclick = send;

  elPath.onkeydown = function(ev){
    var e = ev || window.event;
    if (e && e.keyCode === 13) { send(); }
  };

  elCurl.onclick = function(){
    var text = curlText();
    if (text === null) return;
    copyText(text, '已复制 curl 命令（令牌用 $XYL_ADMIN_TOKEN 占位，请自行替换后执行）');
  };

  elClearBody.onclick = function(){
    elBody.value = '';
    elBody.focus();
  };

  /* 常用端点：事件委托，重绘后无需重新绑定 */
  elShortcuts.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== elShortcuts) {
      if (t.getAttribute && t.getAttribute('data-path')) {
        elPath.value = t.getAttribute('data-path');
        elMethod.value = t.getAttribute('data-method') === 'POST' ? 'POST' : 'GET';
        syncBody();
        setMsg(elReqMsg, '已填入：' + (t.getAttribute('data-method') === 'POST' ? 'POST ' : 'GET ') +
          t.getAttribute('data-path'), 'ok');
        return;
      }
      t = t.parentNode;
    }
  };

  /* 历史行点击回填（事件委托） */
  elHistRows.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== elHistRows) {
      if (t.getAttribute && t.getAttribute('data-idx') !== null) {
        refill(Number(t.getAttribute('data-idx')));
        return;
      }
      t = t.parentNode;
    }
  };

  document.getElementById('btnHistClear').onclick = function(){
    try { sessionStorage.removeItem(HKEY); } catch (e) { }
    renderHist();
    setMsg(elReqMsg, '已清空历史记录', 'ok');
  };

  /* ---------------- 初始化 ---------------- */

  syncBody();
  renderHist();
  loadInfo();
})();
""";
}
