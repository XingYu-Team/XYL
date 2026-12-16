// FeatureProbe.cs —— 面板功能：自由请求调试台（支持 POST）
//
// 页面：GET /admin/probe
// 接口：GET /api/v1/admin/probe/info   页面所需的快捷端点清单、危险方法清单、功能清单、是否 HTTPS
//
// 为什么单独做一个（而不是扩展 FeatureApiConsole）：
//   面板已有 20+ 个 POST 管理接口（users/delete、bans/add、messages/send、security/limit、
//   maintenance、schedule/run…），调试它们只能开终端；既有 API 调试台只有 GET 快捷按钮且明确不做 POST。
//   本模块不修改任何既有文件，靠 Features.Load() 反射装配自动生效。
//
// 安全模型（与 FeatureApiConsole 同一套，但因为开放了 POST，边界更严）：
//   1) 服务端零转发：本模块没有任何代理/转发接口。请求由**浏览器**用同源 fetch 直接发往本服务，
//      令牌取自页面自身的 localStorage['xyl_admin']，由浏览器自动带上 Authorization: Bearer。
//      服务端从不解析、不拼接、不访问用户给出的路径，因此不存在 SSRF。
//   2) 前端路径白名单式校验：必须是以单个 / 开头的同源相对路径；拒绝 //host、协议、反斜杠、
//      ..、空白与控制字符、# 片段 —— 浏览器不可能把请求发到本服务以外的地方。
//   3) 危险方法二次确认：POST 且命危险规则时要求手输 SEND 才真正发出。
//      规则 = 前端内置清单 ∪ /api/v1/admin/probe/info 下发的 dangerous 清单。
//   4) 请求体上限 64KB（前端拦，超限直接不发送）；任何请求都不自动重试。
//
// 前端安全：页面 HTML 不含任何动态数据（占位符全是字面量），
//   所有动态文本一律 createElement + textContent 写入，全程不碰 innerHTML；
//   curl 文本里的令牌用 $XYL_ADMIN_TOKEN 占位，绝不把真实令牌写进剪贴板。
namespace Xyl;

internal sealed class FeatureProbe : IFeature
{
    private const string PagePath = "/admin/probe";
    private const string InfoPath = "/api/v1/admin/probe/info";

    /// <summary>请求体上限（字节），与前端 BODY_LIMIT 保持一致，也和服务端 ReadBody 的 64KB 上限一致。</summary>
    private const int BodyLimit = 64 * 1024;

    /// <summary>
    /// 快捷端点清单：本模块对"面板有哪些管理接口"的单一出处（按 group 分组渲染按钮）。
    /// 路径一律写成同源相对路径（不带协议与主机），换端口/域名后无需改动。
    /// 每一条都核对过实际注册的路由（核心路由在 Program.cs，扩展路由在各 Feature*.cs）。
    /// </summary>
    private static readonly (string Group, string Label, string Method, string Path)[] Shortcuts =
    {
        // ---- 系统 ----
        ("系统", "健康检查", "GET", "/api/v1/health"),
        ("系统", "公开状态", "GET", "/api/v1/status"),
        ("系统", "管理统计", "GET", "/api/v1/admin/stats"),
        ("系统", "功能清单", "GET", "/api/v1/admin/features"),
        ("系统", "仪表盘指标", "GET", "/api/v1/admin/metrics"),
        ("系统", "版本元数据", "GET", "/api/v1/meta/versions"),
        ("系统", "生效配置", "GET", "/api/v1/admin/config"),
        ("系统", "关于", "GET", "/api/v1/admin/about"),
        ("系统", "存储余量", "GET", "/api/v1/admin/storage"),
        ("系统", "部署自检", "GET", "/api/v1/admin/deploy"),

        // ---- 用户 ----
        ("用户", "用户列表", "GET", "/api/v1/admin/users/list?size=20"),
        ("用户", "在线会话", "GET", "/api/v1/admin/sessions"),
        ("用户", "最近进服", "GET", "/api/v1/admin/online"),
        ("用户", "用户增长", "GET", "/api/v1/admin/growth"),
        ("用户", "创建用户", "POST", "/api/v1/admin/users/create"),
        ("用户", "删除用户", "POST", "/api/v1/admin/users/delete"),
        ("用户", "批量用户操作", "POST", "/api/v1/admin/users/batch"),
        ("用户", "吊销单个会话", "POST", "/api/v1/admin/sessions/revoke"),
        ("用户", "吊销全部会话", "POST", "/api/v1/admin/sessions/revoke-all"),

        // ---- 安全 ----
        ("安全", "安全概览", "GET", "/api/v1/admin/security"),
        ("安全", "访问控制", "GET", "/api/v1/admin/access"),
        ("安全", "审计日志", "GET", "/api/v1/admin/audit?limit=20"),
        ("安全", "访问报表", "GET", "/api/v1/admin/report"),
        ("安全", "封禁列表", "GET", "/api/v1/admin/bans"),
        ("安全", "调整限流", "POST", "/api/v1/admin/security/limit"),
        ("安全", "修改管理员密码", "POST", "/api/v1/admin/password"),
        ("安全", "重置用户密码", "POST", "/api/v1/admin/reset"),
        ("安全", "踢用户下线", "POST", "/api/v1/admin/kick"),
        ("安全", "新增封禁", "POST", "/api/v1/admin/bans/add"),
        ("安全", "解除封禁", "POST", "/api/v1/admin/bans/lift"),
        ("安全", "延长封禁", "POST", "/api/v1/admin/bans/extend"),

        // ---- 数据 ----
        ("数据", "版本缓存", "GET", "/api/v1/admin/cache"),
        ("数据", "数据体检", "GET", "/api/v1/admin/doctor"),
        ("数据", "备份列表", "GET", "/api/v1/admin/backup"),
        ("数据", "恢复差异", "GET", "/api/v1/admin/backupdiff"),
        ("数据", "整站导出预览", "GET", "/api/v1/admin/export"),
        ("数据", "删号快照", "GET", "/api/v1/admin/trash"),
        ("数据", "站内信列表", "GET", "/api/v1/admin/messages"),
        ("数据", "公告列表", "GET", "/api/v1/admin/notices"),
        ("数据", "皮肤池", "GET", "/api/v1/admin/skinpool"),
        ("数据", "皮肤列表", "GET", "/api/v1/admin/skins"),
        ("数据", "自助上传配置", "GET", "/api/v1/admin/skinupload"),
        ("数据", "预热版本缓存", "POST", "/api/v1/admin/cache/warm"),
        ("数据", "删除版本缓存", "POST", "/api/v1/admin/cache/delete"),
        ("数据", "修复孤儿皮肤", "POST", "/api/v1/admin/doctor/fix-orphan-skins"),
        ("数据", "创建备份", "POST", "/api/v1/admin/backup/create"),
        ("数据", "恢复备份", "POST", "/api/v1/admin/backup/restore"),
        ("数据", "快照内用户", "POST", "/api/v1/admin/trash/users"),
        ("数据", "恢复快照", "POST", "/api/v1/admin/trash/restore"),
        ("数据", "发送站内信", "POST", "/api/v1/admin/messages/send"),
        ("数据", "保存公告", "POST", "/api/v1/admin/notices/save"),
        ("数据", "应用默认皮肤", "POST", "/api/v1/admin/skinpool/apply-default"),

        // ---- 运维 ----
        ("运维", "维护模式", "GET", "/api/v1/admin/maintenance"),
        ("运维", "维护计划", "GET", "/api/v1/admin/schedule"),
        ("运维", "定时任务", "GET", "/api/v1/admin/tasks"),
        ("运维", "任务历史", "GET", "/api/v1/admin/tasks/history"),
        ("运维", "实时日志", "GET", "/api/v1/admin/logs?limit=50"),
        ("运维", "日志下载", "GET", "/api/v1/admin/logs/download"),
        ("运维", "审计导出", "GET", "/api/v1/admin/audit/export.csv"),
        ("运维", "执行维护计划", "POST", "/api/v1/admin/schedule/run"),
        ("运维", "执行定时任务", "POST", "/api/v1/admin/tasks/run"),
        ("运维", "Yggdrasil 自检", "POST", "/api/v1/admin/ygtest/run"),
    };

    /// <summary>
    /// 危险方法清单：供前端判断"是否要手输 SEND 确认"，与前端内置规则取并集。
    /// 只做**提示与拦截**，不做权限判断（真正的鉴权在 RequireAdmin）。
    /// </summary>
    private static readonly (string Method, string PathContains, string Reason)[] Dangerous =
    {
        ("POST", "/delete", "会删除数据且通常不可撤销"),
        ("POST", "/revoke", "会立即让会话/令牌失效"),
        ("POST", "/batch", "批量操作会一次影响多个用户"),
        ("POST", "/fix-", "会写盘修改线上数据"),
        ("POST", "/restore", "会用备份或快照覆盖当前数据"),
        ("POST", "/kick", "会踢掉在线用户"),
        ("POST", "/reset", "会重置用户密码"),
        ("POST", "/apply-default", "会把整站皮肤切到默认值"),
        ("POST", "/password", "会修改密码凭据"),
        ("POST", "/run", "会立即执行一次任务或计划"),
        ("POST", "/create", "会写入新数据"),
        ("POST", "/add", "会写入新数据"),
        ("POST", "/save", "会覆盖保存内容"),
        ("POST", "/send", "会向用户投递消息"),
        ("POST", "/limit", "会改变限流配置"),
        ("POST", "/lift", "会解除封禁"),
        ("POST", "/extend", "会延长封禁"),
    };

    /// <summary>本页专用微调样式（共享的 panel.css 不能改；panel.css 里也没有 .muted/.msg.warn）。</summary>
    private const string Head = """
<style>
.muted{color:var(--muted)}
.msg.warn{color:#9a6700}
#path{min-width:260px;flex:1;font-family:Consolas,"Courier New",monospace;font-size:13px}
#reqBody{width:100%;min-height:120px;padding:8px 10px;border:1px solid var(--line);
border-radius:6px;box-sizing:border-box;font-family:Consolas,"Courier New",monospace;
font-size:12px;line-height:1.5;background:#fff;resize:vertical}
#reqBody:focus{outline:2px solid rgba(31,111,235,.35);border-color:var(--accent)}
#bodyInfo{margin-top:4px}
#bodyInfo.over{color:var(--err);font-weight:600}
#shortcuts{margin-top:6px}
#shortcuts .sgroup{margin-top:10px}
#shortcuts .sgroup-h{font-size:12px;color:var(--muted);margin-bottom:6px}
#shortcuts .srow{display:flex;gap:8px;flex-wrap:wrap}
#shortcuts .srow button{padding:4px 10px;font-size:12px;border-radius:12px}
#respBody{max-height:520px;margin-bottom:0}
#respHeaders{max-height:220px;overflow:auto;word-break:break-all}
#respHeaders .k{font-family:Consolas,"Courier New",monospace;font-size:12px}
#respHeaders .v{font-family:Consolas,"Courier New",monospace;font-size:12px;overflow-wrap:anywhere}
#histWrap{max-height:300px}
#histRows tr{cursor:pointer}
#envLine{margin-top:10px}
</style>
""";

    public string Id => "probe";

    public string Title => "请求调试台";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("请求调试台", PagePath, Body, Head, Script));
        r.Get(InfoPath, ApiInfo);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/probe/info —— 页面需要的清单，避免前端硬编码。
    /// 只输出"页面本来就要展示"的内容：同源相对基准、是否启用 HTTPS、快捷端点清单、
    /// 危险方法规则、已装配功能的 id/title（/api/v1/admin/features 同样能拿到）。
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
            bodyLimit = BodyLimit,
            shortcuts = Shortcuts.Select(s => new
            {
                group = s.Group,
                label = s.Label,
                method = s.Method,
                path = s.Path,
            }),
            features = Features.All.Select(f => new
            {
                id = f.Id,
                title = f.Title,
            }),
            dangerous = Dangerous.Select(d => new
            {
                method = d.Method,
                pathContains = d.PathContains,
                reason = d.Reason,
            }),
        });
        await Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 页面骨架 ------------------------------
    // 这里只有静态标记，没有任何服务端数据；所有清单与结果都由脚本在浏览器里取回后写入。

    private const string Body = """
<div class="card">
  <h1>请求调试台</h1>
  <p class="muted small">服务端不代发请求；这是浏览器对你的本服务发起的同源请求。请求由同源 <span class="mono">fetch</span> 发出并自动带上管理员 Bearer 令牌（取自本页面的 localStorage），本模块<b>没有任何转发或代理接口</b>，因此不存在 SSRF。</p>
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
    <label for="reqBody">请求体（JSON；留空则不发送正文）</label>
    <textarea id="reqBody" spellcheck="false" placeholder="{&quot;name&quot;:&quot;users-20261216-203600.json&quot;}"></textarea>
    <div id="bodyInfo" class="small muted">0 字节 / 上限 65536 字节</div>
  </div>
  <div id="reqMsg" class="msg"></div>
  <div id="dangerHint" class="small muted hidden">危险方法会二次确认：<span class="mono">POST</span> 到 <span class="mono">/delete</span>、<span class="mono">/revoke</span>、<span class="mono">/kick</span>、<span class="mono">/run</span> 等路径时，必须手输 <span class="mono">SEND</span> 才会真正发出。</div>
  <div class="mt small muted">快捷按钮（点一下只填入方法与路径，不会自动发送）：</div>
  <div id="shortcuts"></div>
  <div id="envLine" class="small muted"></div>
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
    // 没有定时器、没有自动重试：只在页面加载与用户点击后动作。
    // 令牌只从 localStorage 读取用于发请求，绝不写进历史记录、绝不进 curl 文本。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';          // 管理台令牌的存储键（与 /admin 页面一致）
  var HKEY = 'xyl_probe_hist';     // 历史记录存储键（sessionStorage，跟随标签页）
  var INFO_PATH = '/api/v1/admin/probe/info';
  var MAX_HIST = 20;               // 历史条数上限
  var MAX_SHOW = 200000;           // 响应体最多展示的字符数，避免超长正文卡死页面
  var MAX_KEEP_BODY = 4000;        // 历史里保留的请求体长度上限
  var BODY_LIMIT = 65536;          // 请求体上限 64KB（前端拦，超限不发送）

  /* 前端内置危险规则：命中即要求手输 SEND。与 info 接口下发的 dangerous 清单取并集。 */
  var DANGER_PATTERNS = ['/delete', '/revoke', '/batch', '/fix-', '/restore', '/kick',
                         '/reset', '/apply-default', '/password', '/run'];
  var dangerRules = [];            // [{method, pathContains, reason}]

  var elMethod = document.getElementById('method');
  var elPath = document.getElementById('path');
  var elBody = document.getElementById('reqBody');
  var elBodyWrap = document.getElementById('bodyWrap');
  var elBodyInfo = document.getElementById('bodyInfo');
  var elSend = document.getElementById('btnSend');
  var elCurl = document.getElementById('btnCurl');
  var elClearBody = document.getElementById('btnClearBody');
  var elReqMsg = document.getElementById('reqMsg');
  var elDangerHint = document.getElementById('dangerHint');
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

  /* 按 UTF-8 计算字节数（请求体上限按字节算，不是按字符算） */
  function utf8Bytes(s){
    var n = 0;
    for (var i = 0; i < s.length; i++) {
      var c = s.charCodeAt(i);
      if (c < 0x80) n += 1;
      else if (c < 0x800) n += 2;
      else if (c >= 0xD800 && c <= 0xDBFF) { n += 4; i++; }
      else n += 3;
    }
    return n;
  }

  /* 方法切换：只有 POST 才显示请求体输入框与危险操作提示 */
  function syncBody(){
    if (elMethod.value === 'POST') {
      elBodyWrap.classList.remove('hidden');
      elDangerHint.classList.remove('hidden');
    } else {
      elBodyWrap.classList.add('hidden');
      elDangerHint.classList.add('hidden');
    }
    updateBodyInfo();
  }

  function updateBodyInfo(){
    if (!elBodyInfo) return;
    var n = utf8Bytes(elBody.value || '');
    elBodyInfo.textContent = n + ' 字节 / 上限 ' + BODY_LIMIT + ' 字节';
    if (n > BODY_LIMIT) elBodyInfo.className = 'small over';
    else elBodyInfo.className = 'small muted';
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
    if (p.indexOf('//') >= 0) {
      return {ok: false, error: '路径里不允许出现 //（会形成协议相对地址或被解析成别的主机）'};
    }
    if (p.indexOf('://') >= 0) {
      return {ok: false, error: '路径不能带协议（http://、https:// 一律禁止）'};
    }
    if (p.indexOf('\\') >= 0) return {ok: false, error: '路径里不能包含反斜杠'};
    if (p.indexOf('..') >= 0) return {ok: false, error: '路径里不能包含 ..'};
    if (/[\s\u0000-\u001f\u007f]/.test(p)) return {ok: false, error: '路径里不能包含空白或控制字符'};
    if (p.indexOf('#') >= 0) return {ok: false, error: '路径里不能带 # 片段'};
    if (p.length > 2000) return {ok: false, error: '路径过长'};
    return {ok: true, path: p};
  }

  function tokenHint(){
    return '尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。';
  }

  /* ---------------- 危险方法判定（内置规则 ∪ info 下发规则） ---------------- */

  function isDangerous(method, path){
    if (String(method).toUpperCase() !== 'POST') return false;
    var p = String(path == null ? '' : path).toLowerCase();
    var i;
    for (i = 0; i < DANGER_PATTERNS.length; i++) {
      if (p.indexOf(DANGER_PATTERNS[i]) >= 0) return true;
    }
    for (i = 0; i < dangerRules.length; i++) {
      var r = dangerRules[i] || {};
      if (String(r.method || 'POST').toUpperCase() !== 'POST') continue;
      var pc = String(r.pathContains == null ? '' : r.pathContains).toLowerCase();
      if (pc && p.indexOf(pc) >= 0) return true;
    }
    return false;
  }

  function dangerReason(method, path){
    var p = String(path == null ? '' : path).toLowerCase();
    var i;
    for (i = 0; i < dangerRules.length; i++) {
      var r = dangerRules[i] || {};
      if (String(r.method || 'POST').toUpperCase() !== 'POST') continue;
      var pc = String(r.pathContains == null ? '' : r.pathContains).toLowerCase();
      if (pc && p.indexOf(pc) >= 0) {
        return String(r.reason == null ? '命中危险方法规则' : r.reason);
      }
    }
    for (i = 0; i < DANGER_PATTERNS.length; i++) {
      if (p.indexOf(DANGER_PATTERNS[i]) >= 0) return '命中前端内置危险规则 ' + DANGER_PATTERNS[i];
    }
    return '命中危险方法规则';
  }

  /* ---------------- 快捷端点（来自 info 接口，按 group 分组渲染） ---------------- */

  function renderShortcuts(list){
    clearNode(elShortcuts);
    var order = [];
    var groups = {};
    var i;
    for (i = 0; i < list.length; i++) {
      var it = list[i] || {};
      var g = String(it.group == null ? '其他' : it.group);
      if (!groups[g]) { groups[g] = []; order.push(g); }
      groups[g].push(it);
    }
    for (i = 0; i < order.length; i++) {
      var gname = order[i];
      var box = document.createElement('div');
      box.className = 'sgroup';

      var h = document.createElement('div');
      h.className = 'sgroup-h';
      h.textContent = gname;
      box.appendChild(h);

      var row = document.createElement('div');
      row.className = 'srow';

      var items = groups[gname];
      for (var j = 0; j < items.length; j++) {
        var item = items[j];
        var method = String(item.method == null ? 'GET' : item.method).toUpperCase();
        var path = String(item.path == null ? '' : item.path);

        var btn = document.createElement('button');
        btn.type = 'button';
        btn.textContent = String(item.label == null ? path : item.label);
        btn.title = method + ' ' + path + (isDangerous(method, path) ? '（危险，需手输 SEND 确认）' : '');
        btn.setAttribute('data-path', path);
        btn.setAttribute('data-method', method === 'POST' ? 'POST' : 'GET');
        if (isDangerous(method, path)) btn.className = 'danger';
        row.appendChild(btn);
      }
      box.appendChild(row);
      elShortcuts.appendChild(box);
    }
  }

  function loadInfo(){
    if (!token()) {
      setMsg(elReqMsg, tokenHint(), 'err');
      var hint = document.createElement('span');
      hint.className = 'small muted';
      hint.textContent = '登录管理台后这里会显示快捷按钮。';
      elShortcuts.appendChild(hint);
      return;
    }
    fetch(INFO_PATH, {headers: authHdr(), cache: 'no-store', credentials: 'same-origin'}).then(function(r){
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
      dangerRules = d.dangerous || [];
      /* 上限以服务端下发的为准（缺省沿用本地常量），保证与服务端 ReadBody 的 64KB 一致 */
      if (d.bodyLimit) BODY_LIMIT = Number(d.bodyLimit) || BODY_LIMIT;
      updateBodyInfo();
      renderShortcuts(d.shortcuts || []);
      var n = (d.features && d.features.length) ? d.features.length : 0;
      var sc = (d.shortcuts && d.shortcuts.length) ? d.shortcuts.length : 0;
      setText('envLine', '同源相对基准：' + String(d.origin || '/') +
        ' · HTTPS：' + (d.httpsEnabled ? '已启用' : '未启用') +
        ' · 快捷端点：' + sc + ' 个 · 已装配功能：' + n + ' 个');
    });
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  /* ---------------- 发送请求（同源 fetch，浏览器自带令牌，不自动重试） ---------------- */

  function send(){
    if (busy) return;

    var v = normalizePath(elPath.value);
    if (!v.ok) { setMsg(elReqMsg, v.error, 'err'); elPath.focus(); return; }

    var method = elMethod.value === 'POST' ? 'POST' : 'GET';
    var bodyText = method === 'POST' ? elBody.value : '';
    var hasBody = method === 'POST' && bodyText.replace(/\s+/g, '').length > 0;

    /* 请求体上限 64KB：超限直接不发 */
    if (hasBody) {
      var bytes = utf8Bytes(bodyText);
      if (bytes > BODY_LIMIT) {
        setMsg(elReqMsg, '请求体 ' + bytes + ' 字节，超过 ' + BODY_LIMIT + ' 字节上限，请精简后再发。', 'err');
        return;
      }
    }

    /* 危险方法二次确认：必须手输 SEND（全大写）才真正发出 */
    if (isDangerous(method, v.path)) {
      var reason = dangerReason(method, v.path);
      var answer = window.prompt(
        '这是一次危险写操作，可能产生真实且不可撤销的副作用。\n\n' +
        '请求：' + method + ' ' + v.path + '\n' +
        '影响：' + reason + '\n\n' +
        '确认请输入 SEND（全大写）：', '');
      if (answer === null) { setMsg(elReqMsg, '已取消发送'); return; }
      if (answer !== 'SEND') { setMsg(elReqMsg, '未发送：输入不是 SEND', 'err'); return; }
    }

    var headers = authHdr();
    if (hasBody) headers['Content-Type'] = 'application/json';

    var opt = {method: method, headers: headers, cache: 'no-store', credentials: 'same-origin'};
    if (hasBody) opt.body = bodyText;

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
      pushHistory(res, hasBody ? bodyText : '');
      if (res.status === 401) {
        setMsg(elRespMsg, '401：管理员令牌缺失或已过期。若该接口需要管理员权限，请到 /admin 重新登录后重试。', 'err');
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

    /* JSON 尽量美化；美化失败（超大正文/非法 JSON）就显示原文 */
    if (text.length <= 2 * MAX_SHOW && (ct.indexOf('json') >= 0 || /^\s*[\[{]/.test(text))) {
      try {
        elRespBody.textContent = clip(JSON.stringify(JSON.parse(text), null, 2), MAX_SHOW);
        return;
      } catch (e) { /* 落到下面的原文显示 */ }
    }
    elRespBody.textContent = clip(text, MAX_SHOW);
  }

  /* ---------------- 复制为 curl（令牌用占位变量，绝不写真实令牌） ---------------- */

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
        if (utf8Bytes(bodyText) > BODY_LIMIT) {
          setMsg(elReqMsg, '请求体超过 ' + BODY_LIMIT + ' 字节上限，无法生成 curl。', 'err');
          return null;
        }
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

  function pushHistory(res, bodyText){
    var arr = loadHist();
    arr.unshift({
      t: Date.now(),
      m: res.method,
      p: res.path,
      s: res.status,
      ms: res.ms,
      b: bodyText ? String(bodyText).slice(0, MAX_KEEP_BODY) : ''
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
    updateBodyInfo();
    setMsg(elReqMsg, '已回填历史记录第 ' + (idx + 1) + ' 条，可直接再次发送。', 'ok');
  }

  /* ---------------- 事件绑定 ---------------- */

  elMethod.onchange = syncBody;

  elSend.onclick = send;

  elBody.oninput = updateBodyInfo;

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
    updateBodyInfo();
    elBody.focus();
  };

  /* 快捷按钮：事件委托，重绘后无需重新绑定 */
  elShortcuts.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== elShortcuts) {
      if (t.getAttribute && t.getAttribute('data-path')) {
        var m = t.getAttribute('data-method') === 'POST' ? 'POST' : 'GET';
        elMethod.value = m;
        elPath.value = t.getAttribute('data-path');
        syncBody();
        setMsg(elReqMsg, '已填入 ' + m + ' ' + t.getAttribute('data-path') +
          (isDangerous(m, t.getAttribute('data-path')) ? '（危险方法：发送时需手输 SEND）' : ''), 'ok');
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
