// FeatureAudit.cs —— 面板功能：审计留痕
//
// 目标：回答"谁在什么时候对哪个接口做了什么、结果如何"。
// 设计要点：
//   1) 只记"有副作用或涉及认证"的请求（POST + 认证类路径），GET 页面/静态资源/健康检查不记，避免刷屏；
//   2) 进程内环形缓冲 1000 条（超出丢最旧），单个 lock 保护；入队是 O(1)，锁内绝不做 IO/序列化；
//   3) 另做尽力而为的落盘：<exe目录>/audit.jsonl 每行一条 JSON，超过 2MB 整体轮转为 audit.jsonl.1
//      （覆盖旧的）。落盘失败只告警一次，且绝不影响请求处理；
//   4) 本模块自己的 /api/v1/admin/audit* 一律不记，否则"读审计"会持续产生新审计，形成自我回环。
using System.Text;

namespace Xyl;

/// <summary>
/// 一条审计记录（不可变）。
/// Result 取值：ok（状态码 &lt;400）、denied（401/403）、error（其余 &gt;=400）。
/// </summary>
internal sealed record AuditEntry(
    long At, string Method, string Path, int Status, long Ms, string Ip, string Action, string Result);

/// <summary>缓冲区内统计（供页面顶部小卡片使用）。</summary>
internal sealed record AuditStats(int Records, int Denied, int AuthFailed, long OldestAt);

/// <summary>审计留痕功能模块：请求观察者 + 明细查询接口 + CSV 导出 + 管理页。</summary>
internal sealed class FeatureAudit : IFeature
{
    public string Id => "audit";
    public string Title => "审计留痕";

    private const string PagePath = "/admin/audit";
    private const string ApiPath = "/api/v1/admin/audit";
    private const string ExportPath = "/api/v1/admin/audit/export.csv";

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        ".pathcell{max-width:260px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}" +
        ".stat .v.small{font-size:14px}" +
        "</style>";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("审计留痕", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiList);
        r.Get(ExportPath, ApiExport);
        // 后置观察者：此刻响应已写完，只允许读、不允许写响应；内部异常自己吞掉。
        r.OnRequest((ctx, app, ms) => AuditLog.Capture(ctx, ms));
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/audit?limit=&amp;action=&amp;ip=&amp;result=&amp;q= —— 明细列表（新 → 旧）。</summary>
    private static async Task ApiList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var query = ctx.Request.Query;
        var limit = ClampInt(query["limit"].ToString(), 100, 1, 500);
        var action = query["action"].ToString().Trim();
        var ip = query["ip"].ToString().Trim();
        var result = NormResult(query["result"].ToString());
        var keyword = query["q"].ToString().Trim();

        var items = AuditLog.Query(action, ip, result, keyword, limit, out var total);
        var st = AuditLog.Snapshot();

        var body = Json.Ok(new
        {
            total,
            items = items.Select(e => new
            {
                at = e.At,
                method = e.Method,
                path = e.Path,
                status = e.Status,
                ms = e.Ms,
                ip = e.Ip,
                action = e.Action,
                result = e.Result,
            }),
            stats = new
            {
                records = st.Records,
                denied = st.Denied,
                authFailed = st.AuthFailed,
                oldestAt = st.OldestAt,
            },
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>GET /api/v1/admin/audit/export.csv —— 导出当前过滤条件下的全部记录（新 → 旧）。</summary>
    private static async Task ApiExport(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var query = ctx.Request.Query;
        var action = query["action"].ToString().Trim();
        var ip = query["ip"].ToString().Trim();
        var result = NormResult(query["result"].ToString());
        var keyword = query["q"].ToString().Trim();

        // 缓冲上限就是 1000，取满即等于"全部匹配记录"
        var items = AuditLog.Query(action, ip, result, keyword, AuditLog.Capacity, out _);

        var sb = new StringBuilder(64 * 1024);
        sb.Append("时间,动作,方法,路径,结果,状态码,耗时ms,IP\r\n");
        foreach (var e in items)
        {
            sb.Append(Csv(Shell.Time(e.At))).Append(',')
              .Append(Csv(e.Action)).Append(',')
              .Append(Csv(e.Method)).Append(',')
              .Append(Csv(e.Path)).Append(',')
              .Append(Csv(e.Result)).Append(',')
              .Append(e.Status).Append(',')
              .Append(e.Ms).Append(',')
              .Append(Csv(e.Ip)).Append("\r\n");
        }

        var name = "xyl-audit-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv";
        // 必须在 Resp.Text 开始写正文之前设置响应头
        ctx.Response.Headers["Content-Disposition"] = "attachment; filename=\"" + name + "\"";
        await Resp.Text(ctx, 200, "text/csv; charset=utf-8", sb.ToString());
    }

    // ------------------------------ 小工具 ------------------------------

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

    private static int ClampInt(string? raw, int def, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return def;
        if (!int.TryParse(raw.Trim(), out var v)) return def;
        if (v < min) return min;
        if (v > max) return max;
        return v;
    }

    /// <summary>结果过滤值归一化；未知值视为"不过滤"，避免拼写错误把页面过滤成全空。</summary>
    private static string NormResult(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "ok" or "denied" or "error" or "fail" ? v : "";
    }

    // ------------------------------ 页面 ------------------------------

    private const string Body = """
<div class="card">
  <h1>审计留痕</h1>
  <div class="grid">
    <div class="stat"><div class="k">缓冲内记录数</div><div class="v" id="s-records">-</div><div class="sub">上限 1000 条（超出丢最旧）</div></div>
    <div class="stat"><div class="k">被拒次数</div><div class="v" id="s-denied">-</div><div class="sub">状态码 401 / 403</div></div>
    <div class="stat"><div class="k">鉴权失败次数</div><div class="v" id="s-authfail">-</div><div class="sub">状态码 401</div></div>
    <div class="stat"><div class="k">最早一条</div><div class="v small" id="s-oldest">-</div><div class="sub">缓冲区中最旧的记录</div></div>
  </div>
</div>

<div class="card">
  <h2>记录明细</h2>
  <div class="toolbar">
    <input id="f-action" placeholder="动作包含…" autocomplete="off">
    <input id="f-ip" placeholder="来源 IP" autocomplete="off">
    <select id="f-result">
      <option value="">全部结果</option>
      <option value="fail">仅失败</option>
      <option value="ok">ok</option>
      <option value="denied">denied</option>
      <option value="error">error</option>
    </select>
    <select id="f-limit">
      <option value="50">50 条</option>
      <option value="100" selected>100 条</option>
      <option value="200">200 条</option>
      <option value="500">500 条</option>
    </select>
    <button class="primary" id="btn-refresh">刷新</button>
    <button id="btn-fail">仅看失败</button>
    <button id="btn-export">导出 CSV</button>
  </div>
  <div id="msg" class="msg"></div>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr><th>时间</th><th>动作</th><th>方法</th><th>路径</th><th>结果</th><th>状态码</th><th>耗时</th><th>IP</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">暂无匹配记录</div>
  <div class="small" style="margin-top:10px;color:var(--muted)">只记录有副作用或涉及认证的请求；页面、静态资源与健康检查不计入。内存最多保留 1000 条，并尽力追加落盘到 audit.jsonl。</div>
</div>
""";

    private const string Script = """
(function(){
  var TKEY='xyl_admin';
  var token=localStorage.getItem(TKEY);
  var msg=document.getElementById('msg');
  var rows=document.getElementById('rows');
  var wrap=document.getElementById('wrap');
  var empty=document.getElementById('empty');
  var elAction=document.getElementById('f-action');
  var elIp=document.getElementById('f-ip');
  var elResult=document.getElementById('f-result');
  var elLimit=document.getElementById('f-limit');

  if(!token){location.href='/admin';return;}

  function h(){return {'Authorization':'Bearer '+token};}
  function pad(n){return n<10?('0'+n):(''+n);}
  function fmtTime(ts){
    if(!ts)return '-';
    var d=new Date(ts*1000);
    return d.getFullYear()+'-'+pad(d.getMonth()+1)+'-'+pad(d.getDate())+' '+
           pad(d.getHours())+':'+pad(d.getMinutes())+':'+pad(d.getSeconds());
  }
  function fmtMs(ms){
    if(!ms||ms<1000)return (ms||0)+'ms';
    return (Math.round(ms/100)/10)+'s';
  }
  function errText(j){return (j&&j.error&&j.error.message)||'未知错误';}
  function setStat(id,v){var e=document.getElementById(id);if(e)e.textContent=(v===null||v===undefined)?'-':String(v);}

  function fail401(){
    token=null;
    localStorage.removeItem(TKEY);
    msg.className='msg err';
    msg.textContent='管理员令牌无效或已过期，正在跳转登录…';
    setTimeout(function(){location.href='/admin';},900);
  }

  function qs(withLimit){
    var p=[];
    function add(k,v){if(v)p.push(encodeURIComponent(k)+'='+encodeURIComponent(v));}
    add('action',elAction.value);
    add('ip',elIp.value);
    add('result',elResult.value);
    if(withLimit)add('limit',elLimit.value);
    return p.join('&');
  }

  function cell(tr,text,cls){
    var td=document.createElement('td');
    if(cls)td.className=cls;
    td.textContent=(text===null||text===undefined)?'':String(text);
    tr.appendChild(td);
    return td;
  }

  function render(d){
    var st=(d&&d.stats)||{};
    setStat('s-records',(st.records!==undefined)?st.records:((d&&d.total)||0));
    setStat('s-denied',st.denied);
    setStat('s-authfail',st.authFailed);
    setStat('s-oldest',fmtTime(st.oldestAt));

    var items=(d&&d.items)||[];
    rows.textContent='';
    for(var i=0;i<items.length;i++){
      var e=items[i];
      var tr=document.createElement('tr');
      cell(tr,fmtTime(e.at),'mono nowrap');
      cell(tr,e.action,'');
      cell(tr,e.method,'mono');
      var pc=cell(tr,e.path,'mono small pathcell');
      pc.title=(e.path||'');
      var rc=document.createElement('td');
      var b=document.createElement('span');
      b.className='badge '+(e.result==='ok'?'ok':(e.result==='denied'?'warn':'err'));
      b.textContent=(e.result||'-');
      rc.appendChild(b);
      tr.appendChild(rc);
      cell(tr,e.status,'mono');
      cell(tr,fmtMs(e.ms),'mono');
      cell(tr,e.ip,'mono small');
      rows.appendChild(tr);
    }
    if(items.length){
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    }else{
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
    }
  }

  function load(){
    msg.className='msg';
    msg.textContent='加载中…';
    fetch('/api/v1/admin/audit?'+qs(true),{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){msg.className='msg err';msg.textContent='加载失败：'+errText(j);return;}
      render(j.data);
      msg.className='msg';
      msg.textContent='共 '+((j.data&&j.data.total)||0)+' 条匹配（新 → 旧）';
    }).catch(function(err){msg.className='msg err';msg.textContent='网络错误：'+err;});
  }

  function doExport(){
    msg.className='msg';
    msg.textContent='正在生成 CSV…';
    var cd='';
    fetch('/api/v1/admin/audit/export.csv?'+qs(false),{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      if(!r.ok){throw new Error('HTTP '+r.status);}
      cd=r.headers.get('Content-Disposition')||'';
      return r.blob();
    }).then(function(b){
      if(!b)return;
      var name='xyl-audit.csv';
      var m=/filename="([^"]+)"/.exec(cd);
      if(m&&m[1])name=m[1];
      var url=URL.createObjectURL(b);
      var a=document.createElement('a');
      a.href=url;
      a.download=name;
      document.body.appendChild(a);
      a.click();
      setTimeout(function(){
        if(a.parentNode)a.parentNode.removeChild(a);
        URL.revokeObjectURL(url);
      },2000);
      msg.className='msg';
      msg.textContent='已导出 '+name;
    }).catch(function(err){msg.className='msg err';msg.textContent='导出失败：'+err;});
  }

  document.getElementById('btn-refresh').addEventListener('click',load);
  document.getElementById('btn-fail').addEventListener('click',function(){
    elResult.value='fail';
    load();
  });
  document.getElementById('btn-export').addEventListener('click',doExport);
  elResult.addEventListener('change',load);
  elLimit.addEventListener('change',load);
  elAction.addEventListener('keydown',function(ev){
    if(ev.key==='Enter'||ev.keyCode===13){load();}
  });
  elIp.addEventListener('keydown',function(ev){
    if(ev.key==='Enter'||ev.keyCode===13){load();}
  });

  load();
})();
""";
}

/// <summary>
/// 审计存储：进程内环形缓冲 + 尽力而为的 JSONL 落盘。
/// 线程安全：两个独立锁 —— Gate 只保护缓冲（绝不做 IO），FileGate 只保护落盘。
/// </summary>
internal static class AuditLog
{
    internal const int Capacity = 1000;

    /// <summary>单个落盘文件的大小上限：超过就整体轮转为 .1（覆盖旧的）。</summary>
    private const long MaxFileBytes = 2L * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly LinkedList<AuditEntry> Ring = new();

    private static readonly object FileGate = new();
    private static readonly string FilePath = System.IO.Path.Combine(AppContext.BaseDirectory, "audit.jsonl");
    private static readonly string RotatedPath = System.IO.Path.Combine(AppContext.BaseDirectory, "audit.jsonl.1");

    /// <summary>当前落盘文件已写字节数；-1 表示尚未探测（首次写入时惰性取文件长度）。</summary>
    private static long _fileBytes = -1;

    /// <summary>0 = 尚未告警，1 = 已告警（落盘异常只刷一次日志，避免每请求一条）。</summary>
    private static int _warned;

    /// <summary>认证类路径：无论什么方法都留痕（登录成功与失败都要能回查）。</summary>
    private static readonly HashSet<string> AuthPaths = new(StringComparer.Ordinal)
    {
        "/api/v1/auth/login",
        "/api/v1/admin/login",
        "/api/yggdrasil/authserver/authenticate",
        "/api/v1/user/password",
        "/api/v1/admin/password",
    };

    /// <summary>精确路径 → 中文动作名；未命中时回落到 "METHOD path"。</summary>
    private static readonly Dictionary<string, string> Actions = new(StringComparer.Ordinal)
    {
        ["/api/v1/admin/login"] = "管理员登录",
        ["/api/v1/admin/reset"] = "重置用户密码",
        ["/api/v1/admin/kick"] = "踢用户下线",
        ["/api/v1/admin/password"] = "管理员改密",
        ["/api/v1/admin/users/create"] = "创建用户",
        ["/api/v1/admin/users/delete"] = "删除用户",
        ["/api/v1/admin/users/batch"] = "批量用户操作",
        ["/api/v1/admin/sessions/revoke"] = "吊销会话",
        ["/api/v1/admin/sessions/revoke-all"] = "吊销全部会话",
        ["/api/v1/admin/cache/warm"] = "预热版本缓存",
        ["/api/v1/admin/cache/delete"] = "删除版本缓存",
        ["/api/v1/admin/security/limit"] = "调整限流",
        ["/api/v1/auth/login"] = "用户登录",
        ["/api/v1/auth/logout"] = "用户登出",
        ["/api/v1/user/password"] = "用户改密",
        ["/api/yggdrasil/authserver/authenticate"] = "Yggdrasil 登录",
        ["/api/yggdrasil/refresh"] = "Yggdrasil 刷新",
        ["/api/yggdrasil/authserver/refresh"] = "Yggdrasil 刷新",
        ["/api/yggdrasil/authserver/signout"] = "Yggdrasil 登出",
        ["/api/yggdrasil/authserver/invalidate"] = "Yggdrasil 令牌失效",
    };

    // ------------------------------ 记录策略 ------------------------------

    /// <summary>
    /// 是否需要留痕：POST（及任何非 GET）记一条；认证类路径无论方法都记；
    /// OPTIONS、静态资源、健康/状态、本模块自身接口一律忽略（避免刷屏与自我回环）。
    /// </summary>
    internal static bool ShouldRecord(string method, string path)
    {
        if (method == "OPTIONS") return false;
        if (path.StartsWith("/assets/", StringComparison.Ordinal)) return false;
        if (path == "/api/v1/health" || path == "/api/v1/status") return false;
        // 本模块自己的读写接口不记：否则"读审计"本身持续产生新审计，缓冲被自己刷满
        if (path.StartsWith("/api/v1/admin/audit", StringComparison.Ordinal)) return false;
        if (AuthPaths.Contains(path)) return true;
        return method != "GET";
    }

    internal static string ActionResultOf(string method, string path) =>
        Actions.TryGetValue(path, out var name) ? name : method + " " + path;

    internal static string ResultOf(int status) =>
        status < 400 ? "ok" : status is 401 or 403 ? "denied" : "error";

    /// <summary>请求后置观察者入口：记录一条审计（任何异常都必须自己吞掉）。</summary>
    internal static void Capture(HttpContext ctx, long ms)
    {
        try
        {
            var path = ctx.Request.Path.Value ?? "/";
            var method = (ctx.Request.Method ?? "GET").ToUpperInvariant();
            if (!ShouldRecord(method, path)) return;

            var status = ctx.Response.StatusCode;
            var entry = new AuditEntry(
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                method,
                path,
                status,
                ms < 0 ? 0 : ms,
                Features.ClientIp(ctx),
                ActionResultOf(method, path),
                ResultOf(status));

            // 序列化放在锁外：缓冲锁内只做 O(1) 入队，不持有主缓冲锁做任何 IO 或格式化
            var line = Json.Serialize(new
            {
                at = entry.At,
                method = entry.Method,
                path = entry.Path,
                status = entry.Status,
                ms = entry.Ms,
                ip = entry.Ip,
                action = entry.Action,
                result = entry.Result,
            });

            lock (Gate)
            {
                Ring.AddLast(entry);
                while (Ring.Count > Capacity) Ring.RemoveFirst();
            }

            Persist(line);
        }
        catch (Exception ex)
        {
            // 审计自身故障绝不能影响已写完的响应
            WarnOnce("审计记录失败: " + ex.Message);
        }
    }

    // ------------------------------ 查询 ------------------------------

    /// <summary>
    /// 按过滤条件取记录（新 → 旧）。action/ip 为子串匹配，result 为精确匹配
    /// （"fail" 表示"非 ok"，供"仅看失败"使用），q 匹配动作或路径子串。
    /// total 返回**过滤后**的总条数（items 只取前 limit 条）。
    /// </summary>
    internal static AuditEntry[] Query(string? action, string? ip, string? result, string? q, int limit, out int total)
    {
        if (limit < 1) limit = 1;
        var list = new List<AuditEntry>(Math.Min(limit, 256));
        var matched = 0;
        lock (Gate)
        {
            // AddLast 追加新记录，故从尾部向前遍历即为"新 → 旧"
            for (var node = Ring.Last; node is not null; node = node.Previous)
            {
                var e = node.Value;
                if (!Matches(e, action, ip, result, q)) continue;
                matched++;
                if (list.Count < limit) list.Add(e);
            }
        }
        total = matched;
        return list.ToArray();
    }

    private static bool Matches(AuditEntry e, string? action, string? ip, string? result, string? q)
    {
        if (!string.IsNullOrEmpty(action) &&
            e.Action.IndexOf(action, StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (!string.IsNullOrEmpty(ip) &&
            e.Ip.IndexOf(ip, StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (!string.IsNullOrEmpty(result))
        {
            if (result == "fail")
            {
                if (e.Result == "ok") return false;
            }
            else if (!string.Equals(e.Result, result, StringComparison.Ordinal))
            {
                return false;
            }
        }
        if (!string.IsNullOrEmpty(q) &&
            e.Action.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
            e.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    /// <summary>缓冲区内统计：总条数、被拒（401/403）、鉴权失败（401）、最旧一条时间。</summary>
    internal static AuditStats Snapshot()
    {
        lock (Gate)
        {
            var records = Ring.Count;
            var denied = 0;
            var authFailed = 0;
            var oldest = 0L;
            foreach (var e in Ring) // 链表按插入顺序，首个即最旧
            {
                if (e.Status == 401 || e.Status == 403) denied++;
                if (e.Status == 401) authFailed++;
                if (e.At < oldest || oldest == 0) oldest = e.At;
            }
            return new AuditStats(records, denied, authFailed, oldest);
        }
    }

    // ------------------------------ 落盘 ------------------------------

    /// <summary>追加一行 JSON 到 audit.jsonl（尽力而为：失败只告警一次，绝不影响请求）。</summary>
    private static void Persist(string line)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            lock (FileGate)
            {
                if (_fileBytes < 0) _fileBytes = SafeLength();
                if (_fileBytes > 0 && _fileBytes + bytes.Length > MaxFileBytes) Rotate();
                using (var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    fs.Write(bytes, 0, bytes.Length);
                }
                _fileBytes += bytes.Length;
            }
        }
        catch (Exception ex)
        {
            WarnOnce("审计落盘失败（可忽略，内存缓冲不受影响）: " + ex.Message);
        }
    }

    private static long SafeLength()
    {
        try
        {
            var fi = new FileInfo(FilePath);
            return fi.Exists ? fi.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>整体轮转：audit.jsonl → audit.jsonl.1（覆盖旧的）。调用方须已持有 FileGate。</summary>
    private static void Rotate()
    {
        try
        {
            if (File.Exists(FilePath)) File.Move(FilePath, RotatedPath, true);
            _fileBytes = 0;
        }
        catch (Exception ex)
        {
            // 轮转失败就继续追加（宁可文件超限，也不丢记录）
            WarnOnce("审计日志轮转失败（继续追加当前文件）: " + ex.Message);
        }
    }

    /// <summary>同类问题只告警一次，避免每请求刷一条日志。</summary>
    private static void WarnOnce(string message)
    {
        if (Interlocked.CompareExchange(ref _warned, 1, 0) != 0) return;
        try
        {
            Log.Warn(message + "（后续同类问题不再重复告警）");
        }
        catch
        {
            // 日志系统自身异常也不允许冒泡
        }
    }
}
