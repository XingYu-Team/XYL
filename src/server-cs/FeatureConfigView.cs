// FeatureConfigView.cs —— 面板功能：生效配置只读视图（GET /admin/config + GET /api/v1/admin/config）
//
// 定位：给服主核对"进程现在真正用的是哪套配置"。只读，不提供任何写入能力。
//
// 安全红线（本功能最怕泄露凭据，逐条落实）：
//   1) 绝不输出 AdminPassword / CertPassword 的值，也不输出任何令牌（管理员令牌只给条数）；
//   2) 密码只输出"形态"（none / plain / hash / file），不输出长度、前缀、哈希片段；
//   3) 证书只输出文件名（Path.GetFileName）与是否存在，绝不输出完整路径与口令；
//   4) 其余具体值只输出非敏感项：bind / 端口 / 布尔 / 分钟数 / 证书文件名 / 运行目录 / 受信代理列表；
//      users.json 只输出"是否存在 + 字节数"，不输出内容；备份只输出"*.json 文件个数"。
//
// 生效方式：ServerConfig 全部是 private init，启动时一次性从 server.json 加载，
//   因此这里的每一项都标注"需重启生效"；真正能在运行期改的只有 /admin/security 上的
//   登录失败限流阈值与管理员改密，单独成一节给出入口。
//
// 页面本身不含任何配置数据（页面在框架里不鉴权）：所有数值由前端带管理员 Bearer
//   调 /api/v1/admin/config 回填，未授权时脚本直接跳回 /admin 登录页。
namespace Xyl;

internal sealed class FeatureConfigView : IFeature
{
    /// <summary>所有配置项的生效方式：ServerConfig 只读，改了 server.json 必须重启进程。</summary>
    private static readonly string[] RestartRequired =
    {
        "bind", "port", "https.*", "adminPassword", "adminTokenMinutes", "trustedProxies", "securityHeaders",
    };

    public string Id => "configview";

    public string Title => "生效配置";

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/config", "生效配置");
        r.Get("/api/v1/admin/config", ApiConfig);
        r.Page("/admin/config", Page);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/config —— 只读配置快照（字段名与文档/前端严格一致）。</summary>
    private static async Task ApiConfig(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;
        await Resp.Json(ctx, 200, Json.Ok(Snapshot(app)));
    }

    /// <summary>组装快照。这里刻意没有读取 AdminPassword / CertPassword 这两个属性。</summary>
    private static object Snapshot(AppCtx app)
    {
        var cfg = app.Config;
        var now = Now();

        var usersPath = Path.Combine(AppContext.BaseDirectory, "users.json");
        var (usersExists, usersBytes) = FileProbe(usersPath);
        var (cacheFiles, cacheBytes) = app.Meta.CacheUsage();
        var (certFile, certExists) = CertInfo(cfg.CertPath);

        return new
        {
            network = new
            {
                bind = cfg.Bind,
                port = cfg.Port,
                httpsEnabled = cfg.HttpsEnabled,
                httpsPort = cfg.HttpsPort,
                allowLegacyTls = cfg.AllowLegacyTls,
            },
            security = new
            {
                adminEnabled = cfg.AdminEnabled,
                // 只有来源枚举（none / plain / hash / file），不是密码本身
                adminPasswordSource = cfg.AdminPasswordSource,
                adminPasswordIsHashed = cfg.AdminPasswordIsHashed,
                adminTokenMinutes = cfg.AdminTokenMinutes,
                // 只给"有几条令牌"，绝不给出令牌串
                adminActiveTokens = app.Admin.ActiveCount,
                trustedProxies = cfg.TrustedProxies.ToArray(),
                securityHeaders = cfg.SecurityHeaders,
                certFile,
                certExists,
            },
            storage = new
            {
                baseDir = AppContext.BaseDirectory,
                usersFileExists = usersExists,
                usersBytes,
                skins = SkinStore.Count,
                cacheBytes,
                cacheFiles,
                backups = BackupCount(),
            },
            runtime = new
            {
                startedAt = app.StartedAt,
                uptimeSec = Uptime(now, app.StartedAt),
                origin = cfg.Origin,
                rewriteHost = cfg.RewriteHost,
            },
            restartRequired = RestartRequired,
        };
    }

    // ------------------------------ 小工具 ------------------------------

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>运行秒数；系统时间被回拨时钳到 0。</summary>
    private static long Uptime(long now, long startedAt)
    {
        var up = now - startedAt;
        return up < 0 ? 0 : up;
    }

    /// <summary>文件是否存在 + 字节数（不存在或读不到一律 0，绝不抛）。</summary>
    private static (bool Exists, long Bytes) FileProbe(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return (false, 0L);
            return (true, fi.Length);
        }
        catch
        {
            return (false, 0L);
        }
    }

    /// <summary>证书信息：只把完整路径裁成文件名；是否配置/存在单独给布尔。</summary>
    private static (string File, bool Exists) CertInfo(string certPath)
    {
        if (string.IsNullOrWhiteSpace(certPath)) return ("", false);
        var name = "";
        try
        {
            name = Path.GetFileName(certPath) ?? "";
        }
        catch
        {
            name = "";
        }
        var exists = false;
        try
        {
            exists = File.Exists(certPath);
        }
        catch
        {
            exists = false;
        }
        return (name, exists);
    }

    /// <summary>backups/ 下 *.json 的个数；目录不存在或不可读按 0 计。</summary>
    private static int BackupCount()
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "backups");
            if (!Directory.Exists(dir)) return 0;
            return Directory.GetFiles(dir, "*.json").Length;
        }
        catch
        {
            return 0;
        }
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 页面骨架：只有静态标签与占位 id，**不含任何配置数据**。
    /// 所有数值由脚本带管理员令牌拉接口后用 textContent 回填。
    /// </summary>
    private static string Page(AppCtx app) =>
        Shell.Admin("生效配置", "/admin/config", Body, script: Script);

    private const string Body = """
<div class="card">
  <h1>生效配置</h1>
  <p class="small" style="color:var(--muted)">只读视图：展示本进程<b>当前真正生效</b>的配置项名称、是否设置与值的形态。
    <b>不展示任何密码、证书口令或令牌</b>；证书只给文件名，账号库只给是否存在与大小。</p>
  <div class="toolbar">
    <button id="btnReload" type="button">刷新</button>
    <button id="btnCopy" type="button">复制为 JSON</button>
    <span class="small" id="lastAt" style="color:var(--muted)">-</span>
  </div>
  <div id="msg" class="msg"></div>
  <div class="flex mt" id="riskBar"></div>
</div>

<div class="grid">
  <div class="stat"><div class="k">监听地址</div><div class="v mono" id="stBind">-</div><div class="sub" id="stBindSub">bind:port</div></div>
  <div class="stat"><div class="k">HTTPS</div><div class="v" id="stHttps">-</div><div class="sub" id="stHttpsSub">-</div></div>
  <div class="stat"><div class="k">运行时长</div><div class="v mono" id="stUptime">-</div><div class="sub" id="stUptimeSub">-</div></div>
  <div class="stat"><div class="k">活跃管理员令牌</div><div class="v" id="stTokens">-</div><div class="sub">只给条数，不展示令牌</div></div>
</div>

<div class="card">
  <h2>网络</h2>
  <div class="table-wrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">项目</th><th>当前值</th><th class="nowrap">生效</th><th>说明</th></tr></thead>
      <tbody id="tbNetwork"></tbody>
    </table>
  </div>
</div>

<div class="card">
  <h2>安全</h2>
  <div class="table-wrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">项目</th><th>当前值</th><th class="nowrap">生效</th><th>说明</th></tr></thead>
      <tbody id="tbSecurity"></tbody>
    </table>
  </div>
</div>

<div class="card">
  <h2>存储</h2>
  <div class="table-wrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">项目</th><th>当前值</th><th class="nowrap">生效</th><th>说明</th></tr></thead>
      <tbody id="tbStorage"></tbody>
    </table>
  </div>
</div>

<div class="card">
  <h2>运行</h2>
  <div class="table-wrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">项目</th><th>当前值</th><th class="nowrap">生效</th><th>说明</th></tr></thead>
      <tbody id="tbRuntime"></tbody>
    </table>
  </div>
</div>

<div class="card">
  <h2>运行期可改（无需重启）</h2>
  <div class="kv">
    <div class="k">登录失败限流阈值</div><div>在 <a href="/admin/security">安全加固</a> 页调整，保存后立即生效</div>
    <div class="k">管理员改密</div><div>在 <a href="/admin/security">安全加固</a> 页修改；只改内存，重启后仍以 server.json 为准</div>
    <div class="k">其余配置项</div><div>均为进程启动时一次性加载（<span class="mono">private init</span>），改 server.json 后需要<b>重启进程</b></div>
  </div>
  <div class="small mt" style="color:var(--muted)">接口 <span class="mono">GET /api/v1/admin/config</span> 返回的 <span class="mono">restartRequired</span> 列出了必须重启才生效的字段。</div>
</div>
""";

    /// <summary>页面脚本（ES5，无外部依赖；所有动态文本走 createElement + textContent）。</summary>
    private const string Script = """
(function(){
  'use strict';
  var TKEY='xyl_admin';
  var token=localStorage.getItem(TKEY);
  if(!token){location.href='/admin';return;}

  var msgEl=document.getElementById('msg');
  var riskBar=document.getElementById('riskBar');
  var lastAt=document.getElementById('lastAt');
  var btnReload=document.getElementById('btnReload');
  var btnCopy=document.getElementById('btnCopy');
  var tbNetwork=document.getElementById('tbNetwork');
  var tbSecurity=document.getElementById('tbSecurity');
  var tbStorage=document.getElementById('tbStorage');
  var tbRuntime=document.getElementById('tbRuntime');
  var lastData=null;

  function hdr(){return {'Authorization':'Bearer '+token};}
  function setText(id,v){
    var e=document.getElementById(id);
    if(e)e.textContent=(v===null||v===undefined)?'-':String(v);
  }
  function setMsg(text,cls){
    if(!msgEl)return;
    msgEl.className='msg'+(cls?' '+cls:'');
    msgEl.textContent=text||'';
  }
  function pad2(n){return n<10?('0'+n):(''+n);}
  function fmtTime(ts){
    if(!ts)return '-';
    var d=new Date(ts*1000);
    return d.getFullYear()+'-'+pad2(d.getMonth()+1)+'-'+pad2(d.getDate())+' '+
           pad2(d.getHours())+':'+pad2(d.getMinutes())+':'+pad2(d.getSeconds());
  }
  function fmtDuration(sec){
    var t=Number(sec);
    if(!isFinite(t)||t<0)t=0;
    t=Math.floor(t);
    var d=Math.floor(t/86400),h=Math.floor(t%86400/3600),m=Math.floor(t%3600/60),s=t%60;
    if(d>0)return d+'d'+pad2(h)+'h'+pad2(m)+'m'+pad2(s)+'s';
    if(h>0)return h+'h'+pad2(m)+'m'+pad2(s)+'s';
    if(m>0)return m+'m'+pad2(s)+'s';
    return s+'s';
  }
  function fmtBytes(b){
    var n=Number(b)||0;
    if(n<1024)return n+' B';
    if(n<1048576)return Math.round(n/1024*10)/10+' KB';
    if(n<1073741824)return Math.round(n/1048576*10)/10+' MB';
    return Math.round(n/1073741824*100)/100+' GB';
  }
  function onOff(v){
    if(v===true)return '已启用';
    if(v===false)return '未启用';
    return '-';
  }
  function errText(j){return (j&&j.error&&j.error.message)||'未知错误';}

  function clear(el){ while(el&&el.firstChild){ el.removeChild(el.firstChild); } }

  function cell(tr,text,cls){
    var td=document.createElement('td');
    if(cls)td.className=cls;
    td.textContent=(text===null||text===undefined)?'':String(text);
    tr.appendChild(td);
    return td;
  }

  /* 一行：项目 / 当前值(+风险标签) / 生效方式 / 说明。全部 textContent，不拼 HTML */
  function addRow(tb,name,value,badges,note,effect){
    if(!tb)return;
    var tr=document.createElement('tr');
    cell(tr,name,'nowrap');
    var vd=document.createElement('td');
    vd.className='mono';
    vd.appendChild(document.createTextNode((value===null||value===undefined)?'-':String(value)));
    var i;
    if(badges&&badges.length){
      for(i=0;i<badges.length;i++){
        vd.appendChild(document.createTextNode(' '));
        var b=document.createElement('span');
        b.className='badge '+(badges[i][1]||'info');
        b.textContent=badges[i][0];
        vd.appendChild(b);
      }
    }
    tr.appendChild(vd);

    var ed=document.createElement('td');
    var eb=document.createElement('span');
    var isRun=(effect==='run');
    eb.className='badge '+(isRun?'ok':'warn');
    eb.textContent=isRun?'立即生效':'需重启生效';
    ed.appendChild(eb);
    tr.appendChild(ed);

    cell(tr,note||'','small');
    tb.appendChild(tr);
  }

  function riskBadge(text,cls){
    var b=document.createElement('span');
    b.className='badge '+(cls||'info');
    b.textContent=text;
    return b;
  }

  function renderRisks(d){
    if(!riskBar)return;
    clear(riskBar);
    var n=d.network||{}, s=d.security||{};
    var added=0;
    function push(text,cls){ riskBar.appendChild(riskBadge(text,cls)); added++; }
    if(s.adminPasswordSource==='plain')push('管理密码为明文存储','err');
    if(s.adminPasswordSource==='none')push('管理台未启用','warn');
    if(n.httpsEnabled!==true)push('未启用 HTTPS（凭据在链路上可被嗅探）','warn');
    if(n.httpsEnabled===true&&s.certExists!==true)push('证书文件缺失','err');
    if(n.bind==='0.0.0.0'||n.bind==='::')push('监听所有网卡','warn');
    if(n.allowLegacyTls===true)push('允许 TLS 1.0 降级','warn');
    if(s.securityHeaders!==true)push('未附加安全响应头','warn');
    if(added===0)push('未发现明显风险项','ok');
  }

  function srcLabel(src){
    if(src==='hash')return 'PBKDF2 哈希';
    if(src==='plain')return '明文';
    if(src==='file')return '来自文件';
    if(src==='none')return '未配置';
    return src||'-';
  }
  function srcBadges(src){
    if(src==='plain')return [['明文','err']];
    if(src==='hash')return [['PBKDF2 哈希','ok']];
    if(src==='file')return [['来自文件','info']];
    if(src==='none')return [['未配置','warn']];
    return [];
  }

  function apply(d){
    var n=d.network||{}, s=d.security||{}, st=d.storage||{}, rt=d.runtime||{};

    /* 概览 */
    setText('stBind',(n.bind||'-')+':'+n.port);
    setText('stBindSub','bind='+(n.bind||'-')+'，port='+n.port);
    setText('stHttps',n.httpsEnabled?'已启用':'未启用');
    setText('stHttpsSub',n.httpsEnabled?('端口 '+n.httpsPort):'只有明文 HTTP');
    setText('stUptime',fmtDuration(rt.uptimeSec));
    setText('stUptimeSub','启动于 '+fmtTime(rt.startedAt));
    setText('stTokens',s.adminActiveTokens);

    /* 网络 */
    clear(tbNetwork);
    addRow(tbNetwork,'bind',n.bind,
      (n.bind==='0.0.0.0'||n.bind==='::')?[['监听所有网卡','warn']]:[['仅本机/指定网卡','ok']],
      '监听地址，改后需重启');
    addRow(tbNetwork,'port',n.port,[],'HTTP 监听端口，改后需重启');
    addRow(tbNetwork,'httpsEnabled',onOff(n.httpsEnabled),
      n.httpsEnabled?[['已启用','ok']]:[['未启用','warn']],
      'HTTPS 监听开关，改后需重启');
    addRow(tbNetwork,'httpsPort',n.httpsPort,[],'HTTPS 监听端口（仅 httpsEnabled 时有效）');
    addRow(tbNetwork,'allowLegacyTls',
      n.allowLegacyTls?'允许 TLS 1.0 降级':'仅 TLS 1.2',
      n.allowLegacyTls?[['放宽','warn']]:[['仅 TLS 1.2','ok']],
      'false = fail-closed，握手只接受 TLS 1.2');

    /* 安全 */
    clear(tbSecurity);
    addRow(tbSecurity,'管理台',onOff(s.adminEnabled),
      s.adminEnabled?[['已启用','ok']]:[['未启用','warn']],
      '未配置管理员密码时管理接口一律 401');
    addRow(tbSecurity,'管理员密码存储方式',srcLabel(s.adminPasswordSource),
      srcBadges(s.adminPasswordSource),
      '只输出存储形态，绝不输出密码本身');
    addRow(tbSecurity,'令牌有效期',s.adminTokenMinutes+' 分钟',[],'管理员 Bearer 令牌有效期');
    addRow(tbSecurity,'活跃管理员令牌数',s.adminActiveTokens,[],'只给条数，不展示任何令牌串');
    var proxies=s.trustedProxies||[];
    addRow(tbSecurity,'受信反向代理',proxies.length?proxies.join('、'):'无（不信任任何 X-Forwarded-For）',
      proxies.length?[['采信 XFF','warn']]:[['不采信 XFF','ok']],
      '只有白名单内对端的 X-Forwarded-For 会被采信');
    addRow(tbSecurity,'安全响应头',onOff(s.securityHeaders),
      s.securityHeaders?[['已启用','ok']]:[['未启用','warn']],
      'CSP / nosniff / frame-options 等');
    addRow(tbSecurity,'HTTPS 证书文件',s.certFile?s.certFile:'（未配置）',
      s.certFile?(s.certExists?[['文件存在','ok']]:[['文件缺失','err']]):[['未配置','info']],
      '只给文件名与是否存在，不输出完整路径与证书口令');

    /* 存储 */
    clear(tbStorage);
    addRow(tbStorage,'运行目录',st.baseDir,[],'程序基目录（AppContext.BaseDirectory）');
    addRow(tbStorage,'users.json',st.usersFileExists?'存在':'不存在',
      st.usersFileExists?[['存在','ok']]:[['不存在','warn']],
      '账号库文件，大小 '+fmtBytes(st.usersBytes)+'（不展示内容与存储形态细节）');
    addRow(tbStorage,'皮肤数量',st.skins,[],'已保存的皮肤条数');
    addRow(tbStorage,'版本缓存',st.cacheFiles+' 个文件',[],'占用 '+fmtBytes(st.cacheBytes)+'（含 manifest）');
    addRow(tbStorage,'备份数量',st.backups,[],'backups/ 下的 *.json 个数');

    /* 运行 */
    clear(tbRuntime);
    addRow(tbRuntime,'启动时间',fmtTime(rt.startedAt),[],'进程启动时刻',"run");
    addRow(tbRuntime,'运行时长',fmtDuration(rt.uptimeSec),[],'自启动以来的秒数',"run");
    addRow(tbRuntime,'对外基址 origin',rt.origin,[],'下游重写用的基址（主机名 + HTTP 端口）',"run");
    addRow(tbRuntime,'重写主机 rewriteHost',rt.rewriteHost,[],'绑定通配地址时回落到 127.0.0.1',"run");
    var rr=d.restartRequired||[];
    addRow(tbRuntime,'需重启生效的字段',rr.length?rr.join('、'):'-',[],
      'server.json 的配置在启动时一次性加载（private init）',"run");
  }

  function load(){
    setMsg('正在读取配置…','');
    fetch('/api/v1/admin/config',{cache:'no-store',headers:hdr()}).then(function(r){
      return r.json().then(function(j){ return {status:r.status,body:j}; });
    }).then(function(res){
      var j=res.body;
      if(res.status===401){
        token=null;
        try{localStorage.removeItem(TKEY);}catch(e){}
        setMsg('管理员令牌无效或已过期，正在跳转登录…','err');
        setTimeout(function(){location.href='/admin';},900);
        return;
      }
      if(!j||j.ok!==true||!j.data){
        setMsg('读取失败：'+errText(j),'err');
        return;
      }
      lastData=j.data;
      apply(j.data);
      renderRisks(j.data);
      setMsg('配置已载入，共 '+((j.data.restartRequired||[]).length)+' 类字段需要重启才生效','ok');
      lastAt.textContent='更新于 '+fmtTime(Math.floor(Date.now()/1000));
    }).catch(function(e){
      setMsg('读取失败：'+((e&&e.message)||'网络错误'),'err');
    });
  }

  function copyJson(){
    if(!lastData){ setMsg('还没有数据可复制','err'); return; }
    var text=JSON.stringify(lastData,null,2);
    function done(okFlag){
      setMsg(okFlag?'已复制配置 JSON 到剪贴板':'复制失败，请手动选择文本复制',okFlag?'ok':'err');
    }
    try{
      if(navigator.clipboard&&navigator.clipboard.writeText){
        navigator.clipboard.writeText(text).then(function(){done(true);},function(){done(false);});
        return;
      }
    }catch(e){}
    try{
      var ta=document.createElement('textarea');
      ta.value=text;
      ta.style.position='fixed';
      ta.style.left='-9999px';
      document.body.appendChild(ta);
      ta.select();
      var ok=document.execCommand&&document.execCommand('copy');
      document.body.removeChild(ta);
      done(!!ok);
    }catch(e2){
      done(false);
    }
  }

  if(btnReload)btnReload.onclick=load;
  if(btnCopy)btnCopy.onclick=copyJson;
  load();
})();
""";
}
