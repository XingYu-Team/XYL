// FeatureSecurity.cs —— 面板功能：安全加固（登录失败限流 + 安全自检 + 管理员运行期改密）
//
// 为什么限流做成 Pre 钩子而不是去改 Program.cs：
//   框架在 AccessMiddleware 里、路由分发之前调用 Features.PreHandle，
//   返回 true 表示"响应已写完"，框架不再分发。于是本功能可以完全独立地
//   挂在登录类路径前面，既不改任何既有文件，也不影响未被保护的路径。
//
// 计数为什么放在 ctx.Response.OnCompleted：
//   Pre 阶段还不知道这次登录成败（handler 还没跑），若在此处就记一次失败，
//   会把正常登录也算进去。OnCompleted 在响应写完之后触发，此刻
//   ctx.Response.StatusCode 已是最终值，用它判断"失败 / 成功"才不会误伤。
//   因此 Pre 只做两件只读的事：判断是否已超限（超限直接 429 短路）与登记回调。
//
// 内存放大防护：
//   失败记录是 Dictionary<ip, Queue<timestamp>>，超过 2000 个 IP 时按"最旧一条失败"
//   淘汰；冷却表里过期的项在每次读写时顺手清掉。所有状态由单个 lock 保护，
//   锁内只做 O(1) 队列操作，绝不做 IO 或序列化。
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>一条自检项。severity 取 ok | warn | err；ok 与 severity 一致（ok=severity=="ok"）。</summary>
internal sealed record SecurityCheck(string Id, string Title, bool Ok, string Severity, string Detail);

/// <summary>一次被限流拦截的请求（页面只展示最近 20 条）。</summary>
internal sealed record BlockedHit(long At, string Ip, string Path, int RetryAfterSec);

/// <summary>限流器当前状态快照（供接口与自检项使用）。</summary>
internal sealed record LimitState(bool Enabled, int FailLimit, int WindowSec, int TrackedIps, int BlockedNow);

/// <summary>安全加固模块：限流前置钩子 + 自检清单页 + 三个管理接口。</summary>
internal sealed class FeatureSecurity : IFeature
{
    public string Id => "security";
    public string Title => "安全加固";

    private const string PagePath = "/admin/security";
    private const string ApiBase = "/api/v1/admin/security";
    private const string LimitPath = "/api/v1/admin/security/limit";
    private const string PasswordPath = "/api/v1/admin/password";

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        ".checkdetail{max-width:560px;white-space:normal}" +
        ".pathcell{max-width:300px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}" +
        ".kv .badge{font-size:12px}" +
        "</style>";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, app => Shell.Admin("安全加固", PagePath, BuildBody(app), Head, Script));
        r.Get(ApiBase, ApiOverview);
        r.Post(LimitPath, ApiLimit);
        r.Post(PasswordPath, ApiPassword);
        // 核心：登录失败限流。全局钩子，内部自己判路径/方法/开关，其余请求零影响。
        r.Pre(LoginGuard.Hook);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/security —— 限流状态 + 最近拦截记录 + 自检清单。</summary>
    private static async Task ApiOverview(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (state, recent) = LoginGuard.Snapshot();
        var checks = SecurityReport.Build(app, state);

        var body = Json.Ok(new
        {
            limit = new
            {
                enabled = state.Enabled,
                failLimit = state.FailLimit,
                windowSec = state.WindowSec,
                trackedIps = state.TrackedIps,
                blockedNow = state.BlockedNow,
            },
            blocked = recent.Select(b => new
            {
                at = b.At,
                ip = b.Ip,
                path = b.Path,
                retryAfterSec = b.RetryAfterSec,
            }),
            checks = checks.Select(c => new
            {
                id = c.Id,
                title = c.Title,
                ok = c.Ok,
                severity = c.Severity,
                detail = c.Detail,
            }),
            adminSessions = app.Admin.ActiveCount,
            adminEnabled = app.Config.AdminEnabled,
            bind = app.Config.Bind,
            port = app.Config.Port,
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>POST /api/v1/admin/security/limit —— 运行期调整阈值，成功即清空全部计数。</summary>
    private static async Task ApiLimit(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!LoginGuard.TryConfigure(root, out var error))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", error));
            return;
        }

        var (state, _) = LoginGuard.Snapshot();
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            enabled = state.Enabled,
            failLimit = state.FailLimit,
            windowSec = state.WindowSec,
            trackedIps = state.TrackedIps,
            blockedNow = state.BlockedNow,
            reset = true,
        }));
    }

    /// <summary>
    /// POST /api/v1/admin/password —— 管理员运行期改密。
    /// 成功后 AdminAuth.ChangePassword 会把**全部**管理员令牌清掉（含当前请求这一个）。
    /// </summary>
    private static async Task ApiPassword(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "oldPassword", out var oldPassword) ||
            !Program.TryString(root, "newPassword", out var newPassword))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "缺少字符串字段 oldPassword 或 newPassword"));
            return;
        }
        // 先校验新密码长度：长度非法属于参数问题（400），与凭据对错无关
        if (!Accounts.IsValidPassword(newPassword))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "新密码长度需为 1-64 位"));
            return;
        }
        if (!app.Admin.VerifyPassword(oldPassword))
        {
            await Resp.Json(ctx, 401, Json.Error("BAD_CREDENTIALS", "原密码错误"));
            return;
        }
        if (!app.Admin.ChangePassword(oldPassword, newPassword, out var error))
        {
            // VerifyPassword 已通过还失败，只可能是管理台未启用等运行期状态问题
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "修改管理员密码失败: " + error));
            return;
        }
        await Resp.Json(ctx, 200, Json.Ok(new { changed = true, revokedAdminTokens = true }));
    }

    // ------------------------------ 小工具 ------------------------------

    /// <summary>读并解析 JSON 对象请求体；失败时已写好 400 响应，调用方直接 return。</summary>
    private static async Task<(bool Ok, JsonElement Root)> ReadJsonObject(HttpContext ctx)
    {
        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "请求体超过 64KB 上限"));
            return (false, default);
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "请求体不是合法 JSON 对象"));
            return (false, default);
        }
        return (true, root);
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 页面主体模板。占位符只用于服务端已知的配置值（一律先过 Shell.Esc）；
    /// 限流状态、拦截记录、自检清单全部由脚本带管理员令牌回填。
    /// </summary>
    private const string BodyTemplate = """
<div class="card">
  <h1>安全加固</h1>
  <div class="kv">
    <div class="k">监听地址</div><div class="mono">__BIND__</div>
    <div class="k">管理台</div><div>__ADMIN__</div>
    <div class="k">进程启动时间</div><div>__STARTED__</div>
    <div class="k">管理员会话</div><div id="ovSessions">-</div>
  </div>
  <div class="small mt" style="color:var(--muted)">限流状态、拦截记录与自检结果由本页脚本实时向 /api/v1/admin/security 拉取。管理员令牌只存内存，进程重启即失效。</div>
</div>

<div class="grid">
  <div class="stat"><div class="k">失败阈值</div><div class="v" id="ovLimit">-</div><div class="sub" id="ovLimitSub">同一 IP 在窗口内的失败次数</div></div>
  <div class="stat"><div class="k">被拦截 IP</div><div class="v" id="ovBlocked">-</div><div class="sub">当前处于冷却期</div></div>
  <div class="stat"><div class="k">跟踪 IP</div><div class="v" id="ovTracked">-</div><div class="sub">窗口内有失败记录</div></div>
  <div class="stat"><div class="k">自检问题</div><div class="v" id="ovIssues">-</div><div class="sub" id="ovIssuesSub">warn + err 条数</div></div>
</div>

<div class="card">
  <h2>登录失败限流</h2>
  <div class="kv">
    <div class="k">状态</div><div id="lkEnabled">-</div>
    <div class="k">失败阈值</div><div id="lkLimit">-</div>
    <div class="k">统计窗口</div><div id="lkWindow">-</div>
    <div class="k">跟踪 IP 数</div><div id="lkTracked">-</div>
    <div class="k">当前被拦截</div><div id="lkBlocked">-</div>
    <div class="k">受保护路径</div><div class="mono small">/api/v1/auth/login、/api/v1/admin/login、/api/yggdrasil/authserver/authenticate、/api/v1/user/password（仅 POST）</div>
  </div>
  <div class="row mt">
    <span class="small">失败阈值</span>
    <input id="fLimit" type="number" min="1" max="100" step="1" value="5" style="width:110px">
    <span class="small">窗口（秒）</span>
    <input id="fWindow" type="number" min="10" max="3600" step="1" value="60" style="width:120px">
    <label class="small" style="margin:0;display:flex;align-items:center;gap:6px;color:#656d76">
      <input id="fEnabled" type="checkbox" checked style="width:auto;min-width:0">启用限流
    </label>
    <button class="primary" id="btnLimit" type="button">保存并清空计数</button>
  </div>
  <div id="limitMsg" class="msg"></div>
  <div class="small" style="color:var(--muted)">超过阈值后，同一 IP 对上述路径的 POST 一律直接返回 429 并带 Retry-After；配置一经调整，失败计数与冷却状态全部清空。</div>
</div>

<div class="card">
  <h2>被拦截记录（最近 20 条）</h2>
  <div class="table-wrap" id="blockedWrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">时间</th><th>IP</th><th>路径</th><th class="right nowrap">剩余冷却</th></tr></thead>
      <tbody id="blockedRows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="blockedEmpty">暂无拦截记录</div>
</div>

<div class="card">
  <h2>安全自检清单</h2>
  <div class="table-wrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">状态</th><th class="nowrap">检查项</th><th>说明</th></tr></thead>
      <tbody id="checkRows"></tbody>
    </table>
  </div>
  <div class="small mt" style="color:var(--muted)">ok = 已加固；warn = 建议处理；err = 必须立即处理。每次刷新都会重新计算（包含 users.json 的存储方式检查）。</div>
</div>

<div class="card">
  <h2>管理员改密</h2>
  <form id="pwForm" autocomplete="off">
    <div class="kv">
      <div class="k">原密码</div><div><input id="pwOld" type="password" maxlength="64" autocomplete="current-password" required></div>
      <div class="k">新密码</div><div><input id="pwNew" type="password" maxlength="64" autocomplete="new-password" required></div>
      <div class="k">确认新密码</div><div><input id="pwNew2" type="password" maxlength="64" autocomplete="new-password" required></div>
    </div>
    <div class="mt"><button class="primary" type="submit">修改密码</button></div>
  </form>
  <div id="pwMsg" class="msg"></div>
  <div class="small" style="color:var(--muted)">改密只作用于内存：server.json 里的 adminPassword 是明文，且不会随运行期改密回写（进程重启后仍以配置文件为准）。成功后全部管理员令牌（含当前这一个）立即吊销，需要重新登录。</div>
</div>
""";

    /// <summary>拼页面主体：服务端已知的动态文本一律 Shell.Esc 后填入。</summary>
    private static string BuildBody(AppCtx app)
    {
        var bind = Shell.Esc(app.Config.Bind) + ":" + app.Config.Port.ToString(CultureInfo.InvariantCulture);
        var admin = app.Config.AdminEnabled
            ? "<span class=\"badge ok\">已启用</span>"
            : "<span class=\"badge err\">未启用（管理接口一律 401）</span>";
        var started = Shell.Esc(Shell.Time(app.StartedAt));
        return BodyTemplate
            .Replace("__BIND__", bind)
            .Replace("__ADMIN__", admin)
            .Replace("__STARTED__", started);
    }

    /// <summary>页面脚本（ES5，无外部依赖；所有动态文本走 createElement + textContent）。</summary>
    private const string Script = """
(function(){
  'use strict';
  var TKEY='xyl_admin';
  var token=localStorage.getItem(TKEY);
  var limitMsg=document.getElementById('limitMsg');
  var pwMsg=document.getElementById('pwMsg');
  var blockedRows=document.getElementById('blockedRows');
  var blockedWrap=document.getElementById('blockedWrap');
  var blockedEmpty=document.getElementById('blockedEmpty');
  var checkRows=document.getElementById('checkRows');
  var fLimit=document.getElementById('fLimit');
  var fWindow=document.getElementById('fWindow');
  var fEnabled=document.getElementById('fEnabled');
  var btnLimit=document.getElementById('btnLimit');
  var pwForm=document.getElementById('pwForm');
  var pwOld=document.getElementById('pwOld');
  var pwNew=document.getElementById('pwNew');
  var pwNew2=document.getElementById('pwNew2');

  if(!token){location.href='/admin';return;}

  function hdr(){return {'Authorization':'Bearer '+token};}
  function hdrJson(){
    var h=hdr();
    h['Content-Type']='application/json';
    return h;
  }
  function setMsg(el,text,cls){
    if(!el)return;
    el.className='msg'+(cls?' '+cls:'');
    el.textContent=text||'';
  }
  function setText(id,v){
    var e=document.getElementById(id);
    if(e)e.textContent=(v===null||v===undefined)?'-':String(v);
  }
  function setBadge(id,on,onText,offText){
    var e=document.getElementById(id);
    if(!e)return;
    e.textContent='';
    var b=document.createElement('span');
    b.className='badge '+(on?'ok':'warn');
    b.textContent=on?onText:offText;
    e.appendChild(b);
  }
  function pad(n){return n<10?('0'+n):(''+n);}
  function fmtTime(ts){
    if(!ts)return '-';
    var d=new Date(ts*1000);
    return d.getFullYear()+'-'+pad(d.getMonth()+1)+'-'+pad(d.getDate())+' '+
           pad(d.getHours())+':'+pad(d.getMinutes())+':'+pad(d.getSeconds());
  }
  function errText(j){return (j&&j.error&&j.error.message)||'未知错误';}
  function cell(tr,text,cls){
    var td=document.createElement('td');
    if(cls)td.className=cls;
    td.textContent=(text===null||text===undefined)?'':String(text);
    tr.appendChild(td);
    return td;
  }

  function fail401(){
    token=null;
    try{localStorage.removeItem(TKEY);}catch(e){}
    setMsg(limitMsg,'管理员令牌无效或已过期，正在跳转登录…','err');
    setTimeout(function(){location.href='/admin';},900);
  }

  function renderLimit(l){
    l=l||{};
    setBadge('lkEnabled',!!l.enabled,'已启用','已关闭');
    setText('lkLimit',(l.failLimit===undefined||l.failLimit===null)?'-':(l.failLimit+' 次'));
    setText('lkWindow',(l.windowSec===undefined||l.windowSec===null)?'-':(l.windowSec+' 秒'));
    setText('lkTracked',l.trackedIps);
    setText('lkBlocked',l.blockedNow);

    setText('ovLimit',l.failLimit);
    setText('ovLimitSub',(l.windowSec===undefined||l.windowSec===null)?'同一 IP 在窗口内的失败次数':('窗口 '+l.windowSec+' 秒'));
    setText('ovBlocked',l.blockedNow);
    setText('ovTracked',l.trackedIps);

    // 回填表单，但不要打断正在输入的用户
    if(document.activeElement!==fLimit&&l.failLimit!==undefined&&l.failLimit!==null)fLimit.value=l.failLimit;
    if(document.activeElement!==fWindow&&l.windowSec!==undefined&&l.windowSec!==null)fWindow.value=l.windowSec;
    if(l.enabled!==undefined&&l.enabled!==null)fEnabled.checked=!!l.enabled;
  }

  function renderBlocked(items){
    items=items||[];
    blockedRows.textContent='';
    for(var i=0;i<items.length;i++){
      var b=items[i]||{};
      var tr=document.createElement('tr');
      cell(tr,fmtTime(b.at),'mono nowrap');
      cell(tr,b.ip,'mono');
      var pc=cell(tr,b.path,'mono small pathcell');
      pc.title=(b.path||'');
      cell(tr,(b.retryAfterSec===undefined||b.retryAfterSec===null?'-':b.retryAfterSec)+' 秒','mono right nowrap');
      blockedRows.appendChild(tr);
    }
    if(items.length){
      blockedWrap.classList.remove('hidden');
      blockedEmpty.classList.add('hidden');
    }else{
      blockedWrap.classList.add('hidden');
      blockedEmpty.classList.remove('hidden');
    }
  }

  function renderChecks(items){
    items=items||[];
    checkRows.textContent='';
    var issues=0;
    for(var i=0;i<items.length;i++){
      var c=items[i]||{};
      var sev=(c.severity==='err'||c.severity==='warn')?c.severity:'ok';
      if(sev!=='ok')issues++;
      var tr=document.createElement('tr');
      var sd=document.createElement('td');
      var b=document.createElement('span');
      b.className='badge '+sev;
      b.textContent=sev;
      sd.appendChild(b);
      tr.appendChild(sd);
      cell(tr,c.title||c.id||'-','');
      cell(tr,c.detail||'','small checkdetail');
      checkRows.appendChild(tr);
    }
    setText('ovIssues',issues);
    setText('ovIssuesSub',issues?('warn + err 共 '+issues+' 条'):'全部为 ok');
  }

  function load(quiet){
    if(!quiet)setMsg(limitMsg,'加载中…','');
    fetch('/api/v1/admin/security',{headers:hdr()}).then(function(r){
      if(r.status===401){fail401();return null;}
      if(!r.ok)throw new Error('HTTP '+r.status);
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){setMsg(limitMsg,'加载失败：'+errText(j),'err');return;}
      var d=j.data||{};
      renderLimit(d.limit);
      renderBlocked(d.blocked);
      renderChecks(d.checks);
      setText('ovSessions',d.adminSessions);
      if(!quiet)setMsg(limitMsg,'','');
    }).catch(function(err){
      setMsg(limitMsg,'网络错误：'+err,'err');
    });
  }

  function saveLimit(){
    var fl=parseInt(fLimit.value,10);
    var ws=parseInt(fWindow.value,10);
    if(!(fl>=1&&fl<=100)){setMsg(limitMsg,'失败阈值需在 1-100 之间','err');return;}
    if(!(ws>=10&&ws<=3600)){setMsg(limitMsg,'统计窗口需在 10-3600 秒之间','err');return;}
    setMsg(limitMsg,'保存中…','');
    fetch('/api/v1/admin/security/limit',{
      method:'POST',
      headers:hdrJson(),
      body:JSON.stringify({failLimit:fl,windowSec:ws,enabled:!!fEnabled.checked})
    }).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){setMsg(limitMsg,'保存失败：'+errText(j),'err');return;}
      setMsg(limitMsg,'已保存，失败计数与冷却状态全部清空','ok');
      load(true);
    }).catch(function(err){
      setMsg(limitMsg,'网络错误：'+err,'err');
    });
  }

  btnLimit.addEventListener('click',saveLimit);

  pwForm.addEventListener('submit',function(ev){
    if(ev&&ev.preventDefault)ev.preventDefault();
    var oldP=pwOld.value;
    var np=pwNew.value;
    var np2=pwNew2.value;
    if(!oldP){setMsg(pwMsg,'请填写原密码','err');return;}
    if(np.length<1||np.length>64){setMsg(pwMsg,'新密码长度需为 1-64 位','err');return;}
    if(np!==np2){setMsg(pwMsg,'两次输入的新密码不一致','err');return;}
    setMsg(pwMsg,'提交中…','');
    fetch('/api/v1/admin/password',{
      method:'POST',
      headers:hdrJson(),
      body:JSON.stringify({oldPassword:oldP,newPassword:np})
    }).then(function(r){
      if(r.status===401){
        return r.json().then(function(j){
          var code=(j&&j.error&&j.error.code)||'';
          if(code==='BAD_CREDENTIALS'){setMsg(pwMsg,'原密码错误','err');return null;}
          fail401();
          return null;
        });
      }
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){setMsg(pwMsg,'修改失败：'+errText(j),'err');return;}
      // 成功：全部管理员令牌已被吊销，本地这个也必须作废
      token=null;
      try{localStorage.removeItem(TKEY);}catch(e){}
      pwOld.value='';
      pwNew.value='';
      pwNew2.value='';
      setMsg(pwMsg,'密码已修改，全部管理员令牌已吊销，1.5 秒后回到登录页…','ok');
      setTimeout(function(){location.href='/admin';},1500);
    }).catch(function(err){
      setMsg(pwMsg,'网络错误：'+err,'err');
    });
  });

  load(false);
})();
""";
}

/// <summary>
/// 登录失败限流：Pre 只读判断 + OnCompleted 记账。
/// 线程安全：全部状态由单个 Gate 保护；锁内只做字典/队列的 O(1) 操作。
/// </summary>
internal static class LoginGuard
{
    private const int DefaultFailLimit = 5;
    private const int DefaultWindowSec = 60;
    private const int MaxRecent = 20;
    private const int MaxTrackedIps = 2000;

    /// <summary>只对这四条路径的 POST 生效（登录类与改密类）。</summary>
    private static readonly HashSet<string> GuardedPaths = new(StringComparer.Ordinal)
    {
        "/api/v1/auth/login",
        "/api/v1/admin/login",
        "/api/yggdrasil/authserver/authenticate",
        "/api/v1/user/password",
    };

    private static readonly object Gate = new();

    /// <summary>ip → 窗口内的失败时间戳（升序）。空队列代表该 IP 已无可计失败。</summary>
    private static readonly Dictionary<string, Queue<long>> Fails = new(StringComparer.Ordinal);

    /// <summary>ip → 冷却截止时间（unix 秒）。到点即失效，下次访问时顺手移除。</summary>
    private static readonly Dictionary<string, long> BlockedUntil = new(StringComparer.Ordinal);

    /// <summary>最近被拦截的请求（环形，最多 20 条，新 → 旧由 Snapshot 反转）。</summary>
    private static readonly LinkedList<BlockedHit> Recent = new();

    private static bool _enabled = true;
    private static int _failLimit = DefaultFailLimit;
    private static int _windowSec = DefaultWindowSec;

    // ------------------------------ 前置钩子 ------------------------------

    /// <summary>
    /// Pre 钩子入口。返回 true = 已写完 429 响应，框架不再分发。
    /// 未启用、非受保护路径、非 POST 时立刻返回 false（零影响）。
    /// </summary>
    internal static async Task<bool> Hook(HttpContext ctx, AppCtx app)
    {
        var path = ctx.Request.Path.Value ?? "/";
        if (!GuardedPaths.Contains(path)) return false;
        if (!HttpMethods.IsPost(ctx.Request.Method)) return false;
        if (!_enabled) return false;

        var ip = Features.ClientIp(ctx);

        // 只读判断：是否仍在冷却期
        var wait = BlockRemaining(ip);
        if (wait > 0)
        {
            RecordBlocked(ip, path, wait);
            ctx.Response.Headers["Retry-After"] = wait.ToString(CultureInfo.InvariantCulture);
            await Resp.Json(ctx, 429,
                Json.Error("RATE_LIMITED", $"登录失败次数过多，请 {wait} 秒后再试"));
            return true;
        }

        // 记账推迟到响应结束：此刻状态码才是最终值，不会把成功登录误记成失败
        ctx.Response.OnCompleted(() =>
        {
            CountOutcome(ip, path, ctx.Response.StatusCode);
            return Task.CompletedTask;
        });
        return false;
    }

    /// <summary>
    /// 响应结束后的记账。>=400 记一次失败（429 由限流器自己产生，不算新失败），
    /// 成功则清空该 IP 的失败记录。任何异常都自己吞掉——绝不影响已写完的响应。
    /// </summary>
    private static void CountOutcome(string ip, string path, int status)
    {
        try
        {
            var now = Now();
            lock (Gate)
            {
                if (status == 429) return;

                if (status >= 400)
                {
                    var queue = GetOrAddQueue(ip);
                    Prune(queue, now);
                    queue.Enqueue(now);
                    if (queue.Count >= _failLimit)
                    {
                        BlockedUntil[ip] = now + _windowSec;
                        Log.Warn($"登录失败限流触发: {ip} 在 {_windowSec} 秒内失败 {queue.Count} 次，最后路径 {path}，冷却 {_windowSec} 秒");
                    }
                    TrimLocked(now);
                }
                else
                {
                    // 成功即视为解除嫌疑：失败计数与冷却一并清空
                    Fails.Remove(ip);
                    BlockedUntil.Remove(ip);
                }
            }
        }
        catch (Exception ex)
        {
            try { Log.Warn("限流记账失败（已忽略）: " + ex.Message); } catch { }
        }
    }

    // ------------------------------ 状态维护 ------------------------------

    /// <summary>剩余冷却秒数；0 表示未拦截。过期的冷却项在这里顺手清掉。</summary>
    private static int BlockRemaining(string ip)
    {
        var now = Now();
        lock (Gate)
        {
            if (!BlockedUntil.TryGetValue(ip, out var until)) return 0;
            if (until > now)
            {
                var left = until - now;
                return left > int.MaxValue ? int.MaxValue : (int)left;
            }
            BlockedUntil.Remove(ip);
            if (Fails.TryGetValue(ip, out var queue)) Prune(queue, now);
            return 0;
        }
    }

    /// <summary>记录一次被拦截的请求（只保留最近 20 条）。</summary>
    private static void RecordBlocked(string ip, string path, int wait)
    {
        lock (Gate)
        {
            Recent.AddLast(new BlockedHit(Now(), ip, path, wait));
            while (Recent.Count > MaxRecent) Recent.RemoveFirst();
        }
    }

    /// <summary>
    /// 清理：先移除已过冷却期的 IP；失败桶超过上限时按"最旧一条失败"逐个淘汰，
    /// 避免被大量伪造来源 IP 的请求把内存撑大。
    /// </summary>
    private static void TrimLocked(long now)
    {
        if (BlockedUntil.Count > 0)
        {
            foreach (var key in BlockedUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
            {
                BlockedUntil.Remove(key);
            }
        }

        while (Fails.Count > MaxTrackedIps)
        {
            string? oldestKey = null;
            var oldestTs = long.MaxValue;
            foreach (var kv in Fails)
            {
                if (kv.Value.Count == 0) { oldestKey = kv.Key; break; }
                var ts = kv.Value.Peek();
                if (ts < oldestTs) { oldestTs = ts; oldestKey = kv.Key; }
            }
            if (oldestKey is null) break;
            Fails.Remove(oldestKey);
        }
    }

    /// <summary>丢掉窗口外的失败时间戳。</summary>
    private static void Prune(Queue<long> queue, long now)
    {
        var cutoff = now - _windowSec;
        while (queue.Count > 0 && queue.Peek() <= cutoff) queue.Dequeue();
    }

    private static Queue<long> GetOrAddQueue(string ip)
    {
        if (!Fails.TryGetValue(ip, out var queue))
        {
            queue = new Queue<long>(8);
            Fails[ip] = queue;
        }
        return queue;
    }

    // ------------------------------ 对外查询 / 调整 ------------------------------

    /// <summary>读一份状态快照（顺带清理过期冷却项）。recent 为新 → 旧。</summary>
    internal static (LimitState State, BlockedHit[] Recent) Snapshot()
    {
        var now = Now();
        lock (Gate)
        {
            if (BlockedUntil.Count > 0)
            {
                foreach (var key in BlockedUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                {
                    BlockedUntil.Remove(key);
                }
            }
            var tracked = 0;
            foreach (var kv in Fails)
            {
                if (kv.Value.Count > 0) tracked++;
            }
            var state = new LimitState(_enabled, _failLimit, _windowSec, tracked, BlockedUntil.Count);
            return (state, Recent.Reverse().ToArray());
        }
    }

    /// <summary>
    /// 运行期调整阈值。字段可缺省（缺省即保持当前值），出现即必须合法：
    /// failLimit 1-100、windowSec 10-3600、enabled 为布尔。
    /// 成功即清空全部计数（含冷却表），避免旧桶在新阈值下立刻触发。
    /// </summary>
    internal static bool TryConfigure(JsonElement root, out string error)
    {
        error = "";
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "请求体不是 JSON 对象";
            return false;
        }

        var failLimit = _failLimit;
        var windowSec = _windowSec;
        var enabled = _enabled;

        var hasFailLimit = root.TryGetProperty("failLimit", out var fl);
        var hasWindow = root.TryGetProperty("windowSec", out var we);
        var hasEnabled = root.TryGetProperty("enabled", out var en);
        if (!hasFailLimit && !hasWindow && !hasEnabled)
        {
            error = "至少提供 failLimit / windowSec / enabled 之一";
            return false;
        }

        if (hasFailLimit)
        {
            if (fl.ValueKind != JsonValueKind.Number || !fl.TryGetInt32(out failLimit))
            {
                error = "failLimit 必须是整数";
                return false;
            }
            if (failLimit is < 1 or > 100)
            {
                error = "failLimit 需在 1-100 之间";
                return false;
            }
        }

        if (hasWindow)
        {
            if (we.ValueKind != JsonValueKind.Number || !we.TryGetInt32(out windowSec))
            {
                error = "windowSec 必须是整数";
                return false;
            }
            if (windowSec is < 10 or > 3600)
            {
                error = "windowSec 需在 10-3600 之间";
                return false;
            }
        }

        if (hasEnabled)
        {
            if (en.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "enabled 必须是 true 或 false";
                return false;
            }
            enabled = en.ValueKind == JsonValueKind.True;
        }

        lock (Gate)
        {
            _failLimit = failLimit;
            _windowSec = windowSec;
            _enabled = enabled;
            // 调整后清空所有计数（含冷却表），否则旧桶会按新阈值立刻把 IP 拉黑
            Fails.Clear();
            BlockedUntil.Clear();
            Recent.Clear();
        }
        Log.Info($"登录失败限流配置已更新: enabled={enabled} failLimit={failLimit} windowSec={windowSec}（全部计数已清空）");
        return true;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

/// <summary>安全自检清单：固定检查项，每次读接口时现算（不看缓存）。
/// 实际项数：基础 9 项；HTTPS 启用时额外追加 https-protocol，共 10 项。</summary>
internal static class SecurityReport
{
    /// <summary>出厂测试密码：server.json 里若还是这个值，等于管理台对外敞开。</summary>
    internal const string FactoryPassword = "adminpw-test";

    internal static SecurityCheck[] Build(AppCtx app, LimitState limit)
    {
        var cfg = app.Config;
        var sessions = app.Admin.ActiveCount;
        var list = new List<SecurityCheck>(10);

        // ① 出厂测试密码
        if (cfg.AdminPassword.Length == 0)
        {
            list.Add(new SecurityCheck("default-admin-password", "管理员密码不是出厂默认值", false, "warn",
                "未配置管理员凭据：管理台整体关闭，没有可用的管理入口"));
        }
        else if (cfg.AdminPasswordIsHashed)
        {
            list.Add(new SecurityCheck("default-admin-password", "管理员密码不是出厂默认值", true, "ok",
                "密码以 PBKDF2-SHA256 哈希存储，无法反查明文；只要不是用出厂值生成的哈希即可"));
        }
        else if (string.Equals(cfg.AdminPassword, FactoryPassword, StringComparison.Ordinal))
        {
            list.Add(new SecurityCheck("default-admin-password", "管理员密码不是出厂默认值", false, "err",
                $"管理员密码仍是出厂测试值 {FactoryPassword}，知道该值的人都能登录管理台；" +
                "请用 `xyl_server.exe --hash-password <新密码>` 生成哈希串替换（或改用 adminPasswordFile）"));
        }
        else
        {
            list.Add(new SecurityCheck("default-admin-password", "管理员密码不是出厂默认值", true, "ok",
                "管理员密码已改为自定义值；运行期改密不回写文件，重启后仍以配置文件为准"));
        }

        // ② 管理台是否启用
        list.Add(new SecurityCheck("admin-enabled", "管理台已启用", cfg.AdminEnabled,
            cfg.AdminEnabled ? "ok" : "warn",
            cfg.AdminEnabled
                ? $"管理台已启用，当前活跃管理员令牌 {sessions} 个"
                : "未配置管理员凭据，/admin 与 /api/v1/admin/* 一律返回 401"));

        // ③ 是否绑定通配地址
        var bind = cfg.Bind;
        var wildcard = bind is "0.0.0.0" or "::" or "[::]" or "*" or "+";
        list.Add(new SecurityCheck("bind-wildcard", "监听地址不是通配地址", !wildcard,
            wildcard ? "warn" : "ok",
            wildcard
                ? $"当前监听 {bind}:{cfg.Port}，面板与全部 API 对所有网卡开放；建议改回 127.0.0.1，或前置反向代理并配置防火墙"
                : $"当前只监听 {bind}:{cfg.Port}，仅本机可访问"));

        // ④ 限流是否启用
        var proxies = TrustedProxies.Addresses;
        list.Add(new SecurityCheck("login-rate-limit", "登录失败限流已启用", limit.Enabled,
            limit.Enabled ? "ok" : "warn",
            limit.Enabled
                ? $"已启用：同一 IP 在 {limit.WindowSec} 秒内失败 {limit.FailLimit} 次后拦截。" +
                  (proxies.Count == 0
                      ? "分桶依据连接对端地址（不采信 X-Forwarded-For），伪造该头无法绕过"
                      : $"分桶依据受信代理链（受信: {string.Join(", ", proxies)}）")
                : "限流已关闭：登录接口可被无限次暴力尝试"));

        // ⑤ 管理员令牌 TTL（可配置，属预期行为）
        list.Add(new SecurityCheck("admin-token-ttl", "管理员令牌有效期不过长", app.Admin.TtlMinutes <= 240,
            app.Admin.TtlMinutes <= 240 ? "ok" : "warn",
            $"当前 TTL = {app.Admin.TtlMinutes} 分钟（server.json 的 adminTokenMinutes，可配 5-1440）；" +
            $"令牌只存内存，进程重启即失效。当前活跃 {sessions} 个"));

        // ⑥ 凭据存储方式
        var users = InspectUsersFile();
        var plaintext = cfg.AdminPassword.Length > 0 && !cfg.AdminPasswordIsHashed;
        var storageNote = cfg.AdminPasswordSource switch
        {
            "hash" => "管理员密码以 PBKDF2-SHA256 哈希存储（推荐）",
            "file" => "管理员密码来自 adminPasswordFile（独立文件，请限制 ACL 且不要提交进版本库）",
            "plain" => "管理员密码以明文存在 server.json，建议用 --hash-password 生成哈希串替换",
            _ => "未配置管理员凭据",
        };
        list.Add(new SecurityCheck("secret-storage", "凭据不以明文保存",
            !plaintext && users.HashOnly,
            plaintext ? "warn" : "ok",
            storageNote + "；" + users.Note));

        // ⑦ 传输加密（结合启动时那次真实的 TLS 1.2 握手自检结果）
        var probe = HttpsProbe.State;
        var tlsOk = cfg.HttpsEnabled && probe == true;
        var tlsSeverity = !cfg.HttpsEnabled ? "warn" : (probe == false ? "err" : "ok");
        list.Add(new SecurityCheck("tls", "使用 TLS 加密传输", tlsOk, tlsSeverity,
            !cfg.HttpsEnabled
                ? $"全部入口均为明文 HTTP（{bind}:{cfg.Port}），密码与 Bearer 令牌在链路上可被嗅探；" +
                  "可在 server.json 配 https:{enabled:true,certPath:...}，或用 --gen-cert 生成自签证书，或置于 HTTPS 反向代理之后"
                : probe switch
                {
                    true => $"HTTPS 已启用（端口 {cfg.HttpsPort}），启动自检实测本机可用 {HttpsProbe.Protocol}",
                    false => $"HTTPS 端口在监听，但本机 SChannel 无法提供 TLS 1.2（{HttpsProbe.Error}）。" +
                             "现代浏览器已彻底移除 TLS 1.0/1.1，浏览器访问会报 ERR_SSL_VERSION_OR_CIPHER_MISMATCH；" +
                             "请改由反向代理（nginx 等自带 OpenSSL）终结 TLS，或仅在本机使用 HTTP",
                    _ => $"HTTPS 已启用（端口 {cfg.HttpsPort}），但启动自检未完成",
                }));

        // ⑦b 协议版本明细：专治"看起来启用了 HTTPS、浏览器其实连不上"的假安全
        if (cfg.HttpsEnabled)
        {
            list.Add(new SecurityCheck("https-protocol", "HTTPS 协议版本符合现代要求",
                probe == true, probe == false ? "err" : "warn",
                probe == true
                    ? $"实测协商协议 {HttpsProbe.Protocol}，现代浏览器可接受"
                    : (cfg.AllowLegacyTls
                        ? "已设 allowLegacyTls=true：允许降级到 TLS 1.0（不安全，浏览器多半仍拒绝）"
                        : "仅允许 TLS 1.2") +
                      (probe == false ? "；但本机 SChannel 不支持 TLS 1.2 服务端，浏览器无法访问" : "；自检未完成")));
        }

        // ⑧ X-Forwarded-For 的信任边界
        list.Add(new SecurityCheck("trusted-proxies", "X-Forwarded-For 只在受信代理下采信",
            !(wildcard && proxies.Count > 0 && proxies.Contains("0.0.0.0")),
            proxies.Count == 0 ? "ok" : (wildcard ? "warn" : "ok"),
            proxies.Count == 0
                ? "未配置受信代理：完全忽略 X-Forwarded-For，一律取连接对端地址，攻击者伪造该头无法绕过限流"
                : $"受信代理: {string.Join(", ", proxies)}；仅这些地址发来的 X-Forwarded-For 被采信" +
                  (wildcard ? "。当前绑定通配地址，请确认该列表没有把不可信网段算进去" : "")));

        // ⑨ 安全响应头
        list.Add(new SecurityCheck("security-headers", "已附加安全响应头",
            cfg.SecurityHeaders, cfg.SecurityHeaders ? "ok" : "warn",
            cfg.SecurityHeaders
                ? "已发送 CSP / X-Frame-Options / X-Content-Type-Options / Referrer-Policy；HTTPS 下另加 HSTS"
                : "securityHeaders 已被关闭：页面缺少 CSP 与防点击劫持头"));

        return list.ToArray();
    }

    /// <summary>
    /// 检查 users.json 是否只存 salt+hash（不存明文密码）。
    /// 返回给自检清单用的说明文字与"是否已确认为安全存储"。
    /// 只读文件、限制体积，任何异常都降级成说明文本，绝不抛给调用方。
    /// </summary>
    private static (string Note, bool HashOnly) InspectUsersFile()
    {
        const int MaxBytes = 4 * 1024 * 1024;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "users.json");
            if (!File.Exists(path))
            {
                return ("users.json 尚未生成（首次登录才会创建），账号库为空", true);
            }
            var info = new FileInfo(path);
            if (info.Length > MaxBytes)
            {
                return ("users.json 体积异常（超过 4MB），跳过内容检查", false);
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("users", out var users) ||
                users.ValueKind != JsonValueKind.Object)
            {
                return ("users.json 结构不符合预期（缺少 users 对象），未能确认存储方式", false);
            }

            var count = 0;
            var bad = 0;
            foreach (var user in users.EnumerateObject())
            {
                count++;
                var hasSalt = user.Value.ValueKind == JsonValueKind.Object &&
                              user.Value.TryGetProperty("salt", out var salt) &&
                              salt.ValueKind == JsonValueKind.String &&
                              (salt.GetString() ?? "").Length > 0;
                var hasHash = user.Value.ValueKind == JsonValueKind.Object &&
                              user.Value.TryGetProperty("hash", out var hash) &&
                              hash.ValueKind == JsonValueKind.String &&
                              (hash.GetString() ?? "").Length > 0;
                if (!hasSalt || !hasHash) bad++;
            }

            if (bad > 0)
            {
                return ($"users.json 共 {count} 个账号，其中 {bad} 个缺少 salt/hash 字段，存储方式需人工确认", false);
            }
            return ($"users.json 只存 salt+hash（已检查 {count} 个账号，无明文密码字段）", true);
        }
        catch (Exception ex)
        {
            return ("无法读取 users.json（" + ex.Message + "），未能确认存储方式", false);
        }
    }
}
