// FeatureStatus.cs —— 面板功能：公开状态页（GET /status + GET /api/v1/status）
//
// 定位：给玩家/服主看的"服务在不在跑"页面，**不需要任何令牌**（公开可访问）。
// 因此这里只输出聚合数字与固定的端点清单，绝不输出：
//   绑定地址/端口、内网 IP、管理员是否启用、任何密码或令牌、文件路径、日志内容。
// 端点一律用相对路径，换域名/端口后文档无需改动；
// 页面响应自带 ALI 头（X-Authlib-Injector-API-Location），由 Resp.Html 统一附加。
using System.Text;

namespace Xyl;

internal sealed class FeatureStatus : IFeature
{
    // 服务身份：与 /api/yggdrasil/ 元数据里公布的实现名/版本保持一致
    private const string ServiceName = "XYL";
    private const string ImplementationName = "xyl-server";
    private const string ImplementationVersion = "0.1.0";

    // Yggdrasil 端点（接口与页面共用同一组常量，避免两处文案漂移）
    private const string EpMetadata = "/api/yggdrasil/";
    private const string EpAuthenticate = "/api/yggdrasil/authserver/authenticate";
    private const string EpSessions = "/api/yggdrasil/sessionserver/session/minecraft/";
    private const string EpProfiles = "/api/yggdrasil/api/profiles/minecraft";
    private const string EpHealth = "/api/v1/health";

    // 接入提示的地址占位：对外地址由前端用 location.origin 就地替换，
    // 服务端不猜测自己的公网地址，也就不会把 bind/端口带出去。
    private const string InjectorHint = "-javaagent:authlib-injector.jar=<本服务地址>";

    private const string NavHtml =
        "<a href=\"/status\" class=\"active\">服务状态</a><a href=\"/auth/login\">登录</a>";

    public string Id => "status";

    public string Title => "公开状态页";

    public void Register(FeatureRouter r)
    {
        // 管理台导航里给个入口（页面本身公开，点进去不需要登录）
        r.Nav("/status", "公开状态页");
        r.Get("/api/v1/status", StatusApi);
        r.Page("/status", StatusPage);
    }

    // ------------------------------ 公开接口 ------------------------------

    /// <summary>GET /api/v1/status —— 公开只读快照（字段名与前端约定一致）。</summary>
    private static Task StatusApi(HttpContext ctx, AppCtx app) =>
        Resp.Json(ctx, 200, Json.Ok(Data(app)));

    /// <summary>公开载荷：只有聚合数字、固定端点与占位提示，无任何配置项。</summary>
    private static object Data(AppCtx app)
    {
        var now = Now();
        var snap = Metrics.Snapshot();
        var (cachedVersions, _) = app.Meta.Stats();
        return new
        {
            name = ServiceName,
            version = ImplementationVersion,
            implementation = ImplementationName,
            uptimeSec = Uptime(now, app.StartedAt),
            startedAt = app.StartedAt,
            now = now,
            users = app.Accounts.UserCount,
            online = OnlineUsers(app),
            versionsCached = cachedVersions,
            requests60 = snap.RequestsLast60s,
            requestsTotal = snap.Total,
            ali = EpMetadata,
            endpoints = new
            {
                metadata = EpMetadata,
                authenticate = EpAuthenticate,
                sessions = EpSessions,
                profiles = EpProfiles,
                health = EpHealth,
            },
            injectorHint = InjectorHint,
        };
    }

    // ------------------------------ 公开页面 ------------------------------

    private static string StatusPage(AppCtx app)
    {
        var now = Now();
        var uptime = Uptime(now, app.StartedAt);
        var snap = Metrics.Snapshot();
        var (cachedVersions, _) = app.Meta.Stats();
        var userCount = app.Accounts.UserCount;
        var onlineCount = OnlineUsers(app);

        var sb = new StringBuilder(8192);

        // ---- 顶部：运行状态（圆点是 .dot.on = 绿色）----
        sb.Append("<div class=\"card\">\n");
        sb.Append("<h1>服务状态</h1>\n");
        sb.Append("  <div class=\"flex\"><span class=\"dot on\" id=\"dot\"></span>");
        sb.Append("<strong id=\"statusText\">服务运行中</strong>");
        sb.Append("<span class=\"muted small\">已持续运行 <span class=\"mono\" id=\"statusUptime\">")
          .Append(Shell.Esc(Shell.Duration(uptime))).Append("</span></span></div>\n");
        sb.Append("  <p class=\"muted small mt\">本页公开访问、无需登录，每 10 秒自动刷新，只展示服务运行概况。</p>\n");
        sb.Append("</div>\n");

        // ---- 关键数字 ----
        sb.Append("<div class=\"grid\">\n");
        Stat(sb, "运行时长", "uptime", Shell.Duration(uptime), null, null);
        Stat(sb, "注册账号数", "users", userCount.ToString(), null, null);
        Stat(sb, "在线人数", "online", onlineCount.ToString(), null, "有活跃登录令牌的账号（去重）");
        Stat(sb, "缓存版本数", "versions", cachedVersions.ToString(), null, "已代理并落盘的版本元数据");
        Stat(sb, "最近 60 秒请求数", "requests60", snap.RequestsLast60s.ToString(),
            "requestsTotalSub", "累计 " + snap.Total + " 次");
        sb.Append("</div>\n");

        // ---- 服务信息 ----
        sb.Append("<div class=\"card\">\n");
        sb.Append("<h2>服务信息</h2>\n");
        sb.Append("<div class=\"kv\">\n");
        sb.Append("  <span class=\"k\">服务名</span><span>")
          .Append(Shell.Esc(ServiceName)).Append("</span>\n");
        sb.Append("  <span class=\"k\">实现版本</span><span class=\"mono\">")
          .Append(Shell.Esc(ImplementationName + " " + ImplementationVersion)).Append("</span>\n");
        sb.Append("  <span class=\"k\">当前时间</span><span class=\"mono\" id=\"nowTime\">")
          .Append(Shell.Esc(Shell.Time(now))).Append("</span>\n");
        sb.Append("  <span class=\"k\">时区</span><span class=\"mono\">")
          .Append(Shell.Esc(LocalTimeZone())).Append("</span>\n");
        sb.Append("  <span class=\"k\">启动时间</span><span class=\"mono\" id=\"startedAt\">")
          .Append(Shell.Esc(Shell.Time(app.StartedAt))).Append("</span>\n");
        sb.Append("</div>\n</div>\n");

        // ---- API 端点（全部相对路径）----
        sb.Append("<div class=\"card\">\n");
        sb.Append("<h2>API 端点</h2>\n");
        sb.Append("<p class=\"muted small\">全部为相对路径，换域名或端口后无需修改。"
                + "HTML 页面响应会附带 <span class=\"mono\">X-Authlib-Injector-API-Location: ")
          .Append(Shell.Esc(EpMetadata))
          .Append("</span>，启动器据此自动发现 Yggdrasil 前缀。</p>\n");
        sb.Append("<div class=\"kv\">\n");
        Endpoint(sb, "Yggdrasil 元数据", EpMetadata);
        Endpoint(sb, "认证（登录/刷新令牌）", EpAuthenticate);
        Endpoint(sb, "会话（join / hasJoined / profile）", EpSessions);
        Endpoint(sb, "角色批量查询", EpProfiles);
        Endpoint(sb, "健康检查", EpHealth);
        sb.Append("</div>\n</div>\n");

        // ---- 外置登录接入说明（地址由前端用 location.origin 拼接）----
        sb.Append("<div class=\"card\">\n");
        sb.Append("<h2>外置登录接入说明</h2>\n");
        sb.Append("<p>在启动器或客户端的 JVM 参数里加下面这一行，地址填你访问本服务的基址：</p>\n");
        sb.Append("<div class=\"code\" id=\"injectCmd\">")
          .Append(Shell.Esc(InjectorHint)).Append("</div>\n");
        sb.Append("<p class=\"muted small mt\">把本页地址去掉 <span class=\"mono\">/status</span> 后填进去即可；"
                + "启动器会自动通过 ALI 头发现 <span class=\"mono\">")
          .Append(Shell.Esc(EpMetadata))
          .Append("</span> 前缀，无需手写完整 API 路径。</p>\n");
        sb.Append("<p class=\"muted small\">当前访问地址：<span class=\"mono\" id=\"originText\">（需要启用 JavaScript）</span></p>\n");
        sb.Append("</div>\n");

        // ---- 客户端连接信息（本服务端不含游戏服）----
        sb.Append("<div class=\"card\">\n");
        sb.Append("<h2>客户端连接信息</h2>\n");
        sb.Append("<div class=\"kv\">\n");
        sb.Append("  <span class=\"k\">服务器地址</span><span class=\"mono\">（占位）请填写你自己的游戏服地址</span>\n");
        sb.Append("  <span class=\"k\">说明</span><span>本服务端只提供登录认证与版本元数据，不包含游戏服</span>\n");
        sb.Append("  <span class=\"k\">登录方式</span><span>外置登录（authlib-injector）</span>\n");
        sb.Append("  <span class=\"k\">服务能力</span><span>账号认证、角色查询、会话校验、版本元数据代理</span>\n");
        sb.Append("</div>\n</div>\n");

        return Shell.Custom("服务状态", ServiceName, NavHtml, sb.ToString(), script: ClientScript);
    }

    /// <summary>一张 .stat 卡片：数值与副标题都带 id，前端原地改 textContent 即可刷新。</summary>
    private static void Stat(StringBuilder sb, string label, string valueId, string value,
        string? subId, string? subText)
    {
        sb.Append("  <div class=\"stat\">\n");
        sb.Append("    <div class=\"k\">").Append(Shell.Esc(label)).Append("</div>\n");
        sb.Append("    <div class=\"v\" id=\"").Append(Shell.Esc(valueId)).Append("\">")
          .Append(Shell.Esc(value)).Append("</div>\n");
        if (!string.IsNullOrEmpty(subText))
        {
            sb.Append("    <div class=\"sub\"");
            if (!string.IsNullOrEmpty(subId))
                sb.Append(" id=\"").Append(Shell.Esc(subId)).Append('"');
            sb.Append('>').Append(Shell.Esc(subText)).Append("</div>\n");
        }
        sb.Append("  </div>\n");
    }

    /// <summary>.kv 里的一行"标签 + 等宽路径"。</summary>
    private static void Endpoint(StringBuilder sb, string label, string path)
    {
        sb.Append("  <span class=\"k\">").Append(Shell.Esc(label)).Append("</span>")
          .Append("<span class=\"mono\">").Append(Shell.Esc(path)).Append("</span>\n");
    }

    // ------------------------------ 小工具 ------------------------------

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>运行秒数；系统时间被回拨时钳到 0，避免出现负数时长。</summary>
    private static long Uptime(long now, long startedAt)
    {
        var up = now - startedAt;
        return up < 0 ? 0 : up;
    }

    /// <summary>在线人数：有活跃令牌的**去重用户名**数（不是令牌条数）。</summary>
    private static int OnlineUsers(AppCtx app)
    {
        var users = app.Accounts.ListUsers();
        return users.Count(u => u.Online);
    }

    /// <summary>本机时区标识（只暴露时区名，不含任何路径/IP）；取不到时返回 "-"。</summary>
    private static string LocalTimeZone()
    {
        try
        {
            return TimeZoneInfo.Local.Id;
        }
        catch
        {
            return "-";
        }
    }

    // ------------------------------ 前端脚本（ES5）------------------------------
    // 只用 createElement/textContent 语义的 textContent 赋值，不拼 HTML，天然避免注入。
    private const string ClientScript = """
(function(){
  var dot=document.getElementById('dot');
  var statusText=document.getElementById('statusText');
  var statusUptime=document.getElementById('statusUptime');
  var uptimeEl=document.getElementById('uptime');
  var usersEl=document.getElementById('users');
  var onlineEl=document.getElementById('online');
  var versionsEl=document.getElementById('versions');
  var req60El=document.getElementById('requests60');
  var reqTotalEl=document.getElementById('requestsTotalSub');
  var nowEl=document.getElementById('nowTime');
  var startedEl=document.getElementById('startedAt');
  var cmdEl=document.getElementById('injectCmd');
  var originEl=document.getElementById('originText');

  function setText(el,text){ if(el){ el.textContent=text; } }

  function pad2(n){ return n<10 ? '0'+n : ''+n; }

  function fmtTime(sec){
    if(!sec){ return '-'; }
    var d=new Date(sec*1000);
    return d.getFullYear()+'-'+pad2(d.getMonth()+1)+'-'+pad2(d.getDate())+' '+
      pad2(d.getHours())+':'+pad2(d.getMinutes())+':'+pad2(d.getSeconds());
  }

  /* 与 Shell.Duration 同一格式：1d02h03m04s / 2h03m04s / 3m04s / 4s */
  function fmtDuration(sec){
    var t=Number(sec);
    if(!isFinite(t)||t<0){ t=0; }
    t=Math.floor(t);
    var d=Math.floor(t/86400);
    var h=Math.floor(t%86400/3600);
    var m=Math.floor(t%3600/60);
    var s=t%60;
    if(d>0){ return d+'d'+pad2(h)+'h'+pad2(m)+'m'+pad2(s)+'s'; }
    if(h>0){ return h+'h'+pad2(m)+'m'+pad2(s)+'s'; }
    if(m>0){ return m+'m'+pad2(s)+'s'; }
    return s+'s';
  }

  function apply(d){
    dot.className='dot on';
    setText(statusText,'服务运行中');
    setText(statusUptime,fmtDuration(d.uptimeSec));
    setText(uptimeEl,fmtDuration(d.uptimeSec));
    setText(usersEl,String(d.users));
    setText(onlineEl,String(d.online));
    setText(versionsEl,String(d.versionsCached));
    setText(req60El,String(d.requests60));
    setText(reqTotalEl,'累计 '+d.requestsTotal+' 次');
    setText(nowEl,fmtTime(d.now));
    setText(startedEl,fmtTime(d.startedAt));
  }

  /* 刷新失败只把圆点变灰并提示，不动其他已显示的数字，页面绝不整页重载 */
  function fail(){
    dot.className='dot';
    setText(statusText,'暂时无法获取状态');
  }

  function refresh(){
    if(typeof fetch!=='function'){ return; }
    fetch('/api/v1/status',{cache:'no-store'}).then(function(r){
      return r.json();
    }).then(function(j){
      if(!j||j.ok!==true||!j.data||typeof j.data.uptimeSec!=='number'){ fail(); return; }
      apply(j.data);
    }).catch(function(){ fail(); });
  }

  /* 用当前访问地址拼接入参数：location.origin 天然不含 /status 路径 */
  if(cmdEl){ setText(cmdEl,'-javaagent:authlib-injector.jar='+location.origin); }
  if(originEl){ setText(originEl,location.origin); }

  refresh();
  setInterval(refresh,10000);
})();
""";
}
