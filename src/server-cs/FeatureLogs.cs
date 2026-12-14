// FeatureLogs.cs —— 面板功能：实时日志
//
// 目标：在管理台里直接看服务端日志流，不依赖控制台窗口。
// 设计要点：
//   1) 通过 r.LogTee 订阅 Log.Raw 已格式化好的整行（形如 "[2026-12-10 21:37:23] INFO  正文"），
//      解析出时间戳 / 级别 / 正文，存入进程内环形缓冲（上限 2000 行，超出丢最旧）；
//   2) 单个 lock 保护缓冲，锁内只做 O(1) 入队与线性过滤，绝不持有锁做 IO 或序列化；
//   3) tee 回调内**绝不调用 Log.***：Log.Notify 虽用 [ThreadStatic] 标记防递归，
//      但订阅者再写日志会污染日志流本身，这里出异常也只静默吞掉；
//   4) 页面每 1 秒按 after=<本地最大 seq> 增量拉取；改过滤条件时 after 归零重拉最近 200 行；
//   5) 前端一律 createElement + textContent 渲染日志正文，杜绝日志内容造成 XSS。
using System.Globalization;
using System.Text;

namespace Xyl;

/// <summary>一条缓冲日志行（不可变）。Ts 为空表示未解析成功，此时 Level = "RAW"、Text = 原始整行。</summary>
internal sealed record LogLine(long Seq, string Ts, string Level, string Text);

/// <summary>一次查询结果：MaxSeq 是缓冲当前最大 seq（用于 after 游标），Total/Dropped 是累计统计。</summary>
internal sealed record LogPage(long MaxSeq, long Total, long Dropped, IReadOnlyList<LogLine> Lines);

/// <summary>实时日志功能模块：日志行订阅 + 增量查询接口 + 纯文本下载 + 管理页。</summary>
internal sealed class FeatureLogs : IFeature
{
    public string Id => "logs";
    public string Title => "实时日志";

    private const string PagePath = "/admin/logs";
    private const string ApiPath = "/api/v1/admin/logs";
    private const string DownloadPath = "/api/v1/admin/logs/download";

    /// <summary>本页专用样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "#logbox{height:520px;min-height:260px;max-height:520px;overflow:auto;padding:10px 12px;" +
        "white-space:pre-wrap;word-break:break-all;line-height:1.55}" +
        "#logbox .ln{white-space:pre-wrap;word-break:break-all}" +
        "#logbox .ts{color:#8b949e}" +
        "#logbox .lv{display:inline-block;min-width:52px;font-weight:600}" +
        "#logbox .lv-INFO{color:#79c0ff}" +
        "#logbox .lv-WARN{color:#d29922}" +
        "#logbox .lv-ERROR{color:#ff7b72}" +
        "#logbox .lv-ACCESS{color:#56d364}" +
        "#logbox .lv-RAW{color:#8b949e}" +
        "#logbox .tx{color:#c9d1d9}" +
        "</style>";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("实时日志", PagePath, Body, Head, Script));
        // 订阅日志行（注册即生效；本模块是唯一订阅者，避免重复入队）
        r.LogTee(LogRing.Capture);
        r.Get(ApiPath, ApiList);
        r.Get(DownloadPath, ApiDownload);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/logs?after=&amp;level=&amp;q=&amp;limit=
    /// after 只取 seq 更大的行；level 缺省 ALL（大小写不敏感）；q 为正文子串（大小写不敏感）；
    /// limit 1-500 缺省 200。返回按 seq 升序（旧 → 新），便于前端直接追加。
    /// </summary>
    private static async Task ApiList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var query = ctx.Request.Query;
        var after = ParseSeq(query["after"].ToString());
        var level = query["level"].ToString();
        var keyword = query["q"].ToString().Trim();
        var limit = ClampInt(query["limit"].ToString(), 200, 1, 500);

        var page = LogRing.Query(after, level, keyword, limit);

        var body = Json.Ok(new
        {
            seq = page.MaxSeq,
            total = page.Total,
            dropped = page.Dropped,
            lines = page.Lines.Select(l => new
            {
                seq = l.Seq,
                ts = l.Ts,
                level = l.Level,
                text = l.Text,
            }),
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>GET /api/v1/admin/logs/download?level=&amp;q= —— 导出过滤后的全部缓冲行（纯文本）。</summary>
    private static async Task ApiDownload(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var query = ctx.Request.Query;
        var level = query["level"].ToString();
        var keyword = query["q"].ToString().Trim();

        // 缓冲上限就是 2000，取满即等于"全部匹配行"
        var page = LogRing.Query(0, level, keyword, LogRing.Capacity);

        var sb = new StringBuilder(64 * 1024);
        foreach (var line in page.Lines)
        {
            sb.Append(FormatLine(line)).Append("\r\n");
        }

        var name = "xyl-logs-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt";
        // 必须在 Resp.Text 开始写正文之前设置响应头
        ctx.Response.Headers["Content-Disposition"] = "attachment; filename=\"" + name + "\"";
        await Resp.Text(ctx, 200, "text/plain; charset=utf-8", sb.ToString());
    }

    /// <summary>把一条记录还原成原始日志行形态："[ts] LEVEL 正文"（未解析的成功行即原文）。</summary>
    private static string FormatLine(LogLine line)
    {
        if (line.Ts.Length == 0) return line.Text;
        return "[" + line.Ts + "] " + line.Level.PadRight(5) + " " + line.Text;
    }

    // ------------------------------ 小工具 ------------------------------

    private static long ParseSeq(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        return long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0
            ? v
            : 0;
    }

    private static int ClampInt(string? raw, int def, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return def;
        if (!int.TryParse(raw.Trim(), out var v)) return def;
        if (v < min) return min;
        if (v > max) return max;
        return v;
    }

    // ------------------------------ 页面 ------------------------------

    private const string Body = """
<div class="card">
  <h1>实时日志</h1>
  <div class="toolbar">
    <select id="f-level">
      <option value="">全部级别</option>
      <option value="INFO">INFO</option>
      <option value="WARN">WARN</option>
      <option value="ERROR">ERROR</option>
      <option value="ACCESS">ACCESS</option>
    </select>
    <input id="f-q" placeholder="关键字（正文包含…）" autocomplete="off">
    <button class="pill on" id="btn-follow">自动跟随</button>
    <button id="btn-pause">暂停</button>
    <button id="btn-clear">清屏</button>
    <button class="primary" id="btn-down">下载日志</button>
    <span class="small grow right" id="count">已显示 0 行</span>
  </div>
  <div id="msg" class="msg"></div>
  <div class="code" id="logbox"></div>
  <div class="small mt" style="color:var(--muted)">
    每 1 秒增量拉取；服务端环形缓冲上限 2000 行（超出丢最旧）。清屏只清浏览器端显示，不影响服务端缓冲。
  </div>
</div>
""";

    private const string Script = """
(function(){
  var TKEY='xyl_admin';
  var token=localStorage.getItem(TKEY);
  if(!token){location.href='/admin';return;}

  var box=document.getElementById('logbox');
  var elLevel=document.getElementById('f-level');
  var elQ=document.getElementById('f-q');
  var elFollow=document.getElementById('btn-follow');
  var elPause=document.getElementById('btn-pause');
  var elClear=document.getElementById('btn-clear');
  var elDown=document.getElementById('btn-down');
  var elCount=document.getElementById('count');
  var msg=document.getElementById('msg');

  var PAGE=200;       // 稳态轮询每次条数
  var FETCH_MAX=500;  // 首屏/重拉时单次上限（接口上限 500）
  var MAXNODES=3000;  // DOM 节点上限，超出删最旧，防止长时间挂页吃内存

  var lastSeq=0;
  var shown=0;
  var paused=false;
  var follow=true;
  var timer=null;
  var debounce=null;
  var gen=0;          // 代际号：改过滤条件后，旧请求的响应直接丢弃
  var meta={total:0,dropped:0,seq:0};

  function h(){return {'Authorization':'Bearer '+token};}
  function errText(j){return (j&&j.error&&j.error.message)||'未知错误';}

  function fail401(){
    token=null;
    localStorage.removeItem(TKEY);
    if(timer){clearTimeout(timer);timer=null;}
    msg.className='msg err';
    msg.textContent='管理员令牌无效或已过期，正在跳转登录…';
    setTimeout(function(){location.href='/admin';},900);
  }

  function lvClass(level){
    if(level==='INFO')return 'lv lv-INFO';
    if(level==='WARN')return 'lv lv-WARN';
    if(level==='ERROR')return 'lv lv-ERROR';
    if(level==='ACCESS')return 'lv lv-ACCESS';
    return 'lv lv-RAW';
  }

  function updateCount(){
    elCount.textContent='已显示 '+shown+' 行 · 累计 '+meta.total+' 行 · 丢弃 '+meta.dropped+
                        ' 行 · 缓冲最大 seq '+meta.seq;
  }

  // 全部用 createElement + textContent：日志正文（可能含 <script> 之类的文本）绝不进 innerHTML
  function appendLine(e){
    var row=document.createElement('div');
    row.className='ln';
    var ts=document.createElement('span');
    ts.className='ts';
    ts.textContent=e.ts?('['+e.ts+'] '):'';
    var lv=document.createElement('span');
    lv.className=lvClass(e.level);
    lv.textContent=e.level||'RAW';
    var tx=document.createElement('span');
    tx.className='tx';
    tx.textContent=(e.text===null||e.text===undefined)?'':String(e.text);
    row.appendChild(ts);
    row.appendChild(lv);
    row.appendChild(tx);
    box.appendChild(row);
    shown++;
    if(follow)box.scrollTop=box.scrollHeight;
  }

  function trim(n){
    while(box.childNodes.length>n && box.firstChild){
      box.removeChild(box.firstChild);
      shown--;
    }
    if(shown<0)shown=0;
  }

  function buildUrl(limit){
    var p=['after='+lastSeq,'limit='+limit];
    var lv=elLevel.value;
    if(lv)p.push('level='+encodeURIComponent(lv));
    var q=elQ.value;
    if(q)p.push('q='+encodeURIComponent(q));
    return '/api/v1/admin/logs?'+p.join('&');
  }

  // 追加一批结果，返回 true 表示已追平缓冲末尾（可以停手）
  function onData(d,limit){
    if(!d)return true;
    meta.total=d.total||0;
    meta.dropped=d.dropped||0;
    meta.seq=(d.seq===undefined||d.seq===null)?0:d.seq;
    var lines=d.lines||[];
    for(var i=0;i<lines.length;i++)appendLine(lines[i]);
    if(lines.length>0){
      lastSeq=lines[lines.length-1].seq;
      // 本批没被 limit 截断，说明 after..seq 之间已经没有更多匹配行，游标可直接推到底
      if(lines.length<limit)lastSeq=meta.seq;
    }else{
      lastSeq=meta.seq;
    }
    updateCount();
    return lines.length<limit;
  }

  function schedule(delay){
    if(paused)return;
    if(timer)clearTimeout(timer);
    timer=setTimeout(tick,delay===undefined?1000:delay);
  }

  function tick(){
    timer=null;
    if(paused)return;
    sync(PAGE,6,false);
  }

  // 拉取一批；未追平时继续拉（最多 left 轮）；resync 完成后把 DOM 裁到最近 PAGE 行
  function sync(limit,left,resync){
    if(paused)return;
    var g=gen;
    if(timer){clearTimeout(timer);timer=null;}
    fetch(buildUrl(limit),{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      if(!r.ok)throw new Error('HTTP '+r.status);
      return r.json();
    }).then(function(j){
      if(g!==gen)return;            // 已被新的过滤条件取代
      if(!j)return;
      if(!j.ok){
        msg.className='msg err';
        msg.textContent='加载失败：'+errText(j);
        schedule(2000);
        return;
      }
      msg.className='msg';
      msg.textContent='';
      var caught=onData(j.data,limit);
      if(!caught && left>1){sync(limit,left-1,resync);return;}
      if(resync)trim(PAGE);
      schedule(1000);
    }).catch(function(err){
      if(g!==gen)return;
      msg.className='msg err';
      msg.textContent='网络错误：'+err;
      schedule(2000);
    });
  }

  // 改过滤条件：游标归零、清空显示，重新拉最近 200 行
  function resync(){
    gen++;
    lastSeq=0;
    box.textContent='';
    shown=0;
    updateCount();
    msg.className='msg';
    msg.textContent='加载中…';
    if(timer){clearTimeout(timer);timer=null;}
    sync(FETCH_MAX,12,true);
  }

  function doDownload(){
    var p=[];
    if(elLevel.value)p.push('level='+encodeURIComponent(elLevel.value));
    if(elQ.value)p.push('q='+encodeURIComponent(elQ.value));
    var url='/api/v1/admin/logs/download'+(p.length?('?'+p.join('&')):'');
    var cd='';
    msg.className='msg';
    msg.textContent='正在生成日志文件…';
    fetch(url,{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      if(!r.ok)throw new Error('HTTP '+r.status);
      cd=r.headers.get('Content-Disposition')||'';
      return r.blob();
    }).then(function(b){
      if(!b)return;
      var name='xyl-logs.txt';
      var m=/filename="([^"]+)"/.exec(cd);
      if(m&&m[1])name=m[1];
      var url2=URL.createObjectURL(b);
      var a=document.createElement('a');
      a.href=url2;
      a.download=name;
      document.body.appendChild(a);
      a.click();
      setTimeout(function(){
        if(a.parentNode)a.parentNode.removeChild(a);
        URL.revokeObjectURL(url2);
      },2000);
      msg.className='msg ok';
      msg.textContent='已下载 '+name;
    }).catch(function(err){
      msg.className='msg err';
      msg.textContent='下载失败：'+err;
    });
  }

  elLevel.addEventListener('change',resync);

  // 关键字搜索：300ms 防抖，避免每个按键都打一次接口
  elQ.addEventListener('input',function(){
    if(debounce)clearTimeout(debounce);
    debounce=setTimeout(function(){
      debounce=null;
      resync();
    },300);
  });
  elQ.addEventListener('keydown',function(ev){
    if(ev.key==='Enter'||ev.keyCode===13){
      if(debounce){clearTimeout(debounce);debounce=null;}
      resync();
    }
  });

  elFollow.addEventListener('click',function(){
    follow=!follow;
    elFollow.className=follow?'pill on':'pill';
    if(follow)box.scrollTop=box.scrollHeight;
  });

  elPause.addEventListener('click',function(){
    paused=!paused;
    if(paused){
      if(timer){clearTimeout(timer);timer=null;}
      elPause.textContent='继续';
      msg.className='msg';
      msg.textContent='已暂停刷新（服务端缓冲仍在累积）';
    }else{
      elPause.textContent='暂停';
      msg.className='msg';
      msg.textContent='';
      sync(PAGE,6,false);
    }
  });

  // 清屏只清前端：lastSeq 保持不动，之后只显示新到行
  elClear.addEventListener('click',function(){
    box.textContent='';
    shown=0;
    updateCount();
  });

  elDown.addEventListener('click',doDownload);

  updateCount();
  resync();
})();
""";
}

/// <summary>
/// 日志环形缓冲：订阅 Log 的整行回调，按 "[yyyy-MM-dd HH:mm:ss] LEVEL 正文" 解析后入队。
/// 线程安全：单个 Gate 保护全部状态；锁内不做 IO、不做字符串序列化以外的工作。
/// </summary>
internal static class LogRing
{
    internal const int Capacity = 2000;

    private static readonly object Gate = new();
    private static readonly LinkedList<LogLine> Ring = new();

    /// <summary>已分配的最大序号（也是缓冲内最大 seq；空缓冲时为 0）。</summary>
    private static long _seq;

    /// <summary>累计收到的行数（含已被丢弃的）。</summary>
    private static long _total;

    /// <summary>因容量上限被丢弃的行数。</summary>
    private static long _dropped;

    /// <summary>
    /// tee 回调入口：必须足够快、绝不抛异常、绝不调用 Log.*（否则污染日志流）。
    /// 任何解析/入队异常都静默吞掉，不能让订阅者影响日志主流程。
    /// </summary>
    internal static void Capture(string line)
    {
        if (line is null) return;
        string ts;
        string level;
        string text;
        try
        {
            Parse(line, out ts, out level, out text);
        }
        catch
        {
            ts = "";
            level = "RAW";
            text = line;
        }

        try
        {
            lock (Gate)
            {
                _seq++;
                _total++;
                Ring.AddLast(new LogLine(_seq, ts, level, text));
                while (Ring.Count > Capacity)
                {
                    Ring.RemoveFirst();
                    _dropped++;
                }
            }
        }
        catch
        {
            // 入队失败（理论上只有 OOM）也不能冒泡到 Log.Notify
        }
    }

    /// <summary>
    /// 按 after / level / q 过滤，按 seq 升序返回最多 limit 行。
    /// level 为空或 "ALL" 表示不过滤；q 为正文子串（大小写不敏感）。
    /// </summary>
    internal static LogPage Query(long after, string? level, string? keyword, int limit)
    {
        if (limit < 1) limit = 1;
        if (limit > Capacity) limit = Capacity;

        var lv = (level ?? "").Trim().ToUpperInvariant();
        if (lv is "ALL" or "全部") lv = "";
        var kw = keyword ?? "";

        var list = new List<LogLine>(Math.Min(limit, 256));
        long maxSeq;
        long total;
        long dropped;
        lock (Gate)
        {
            maxSeq = _seq;
            total = _total;
            dropped = _dropped;
            for (var node = Ring.First; node is not null; node = node.Next)
            {
                var line = node.Value;
                if (line.Seq <= after) continue;
                if (lv.Length > 0 && !string.Equals(line.Level, lv, StringComparison.OrdinalIgnoreCase)) continue;
                if (kw.Length > 0 && line.Text.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                list.Add(line);
                if (list.Count >= limit) break;
            }
        }
        return new LogPage(maxSeq, total, dropped, list);
    }

    /// <summary>
    /// 解析一行日志。成功时 ts/level/text 分别为时间戳、级别、正文；
    /// 失败时 ts 为空、level 为 "RAW"、text 为整行原文（保证任何内容都能被看到）。
    /// 行格式：[yyyy-MM-dd HH:mm:ss] LEVEL 正文，级别与正文之间可能有多余空格。
    /// </summary>
    private static void Parse(string raw, out string ts, out string level, out string text)
    {
        ts = "";
        level = "RAW";
        text = raw;

        // 最短形态："[ts]" + " " + 至少一个级别字符
        if (raw.Length < 23 || raw[0] != '[' || raw[20] != ']' || raw[21] != ' ') return;

        var stamp = raw.Substring(1, 19);
        if (!DateTime.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)) return;

        var rest = raw.Substring(22);
        var i = 0;
        while (i < rest.Length && rest[i] != ' ') i++;
        if (i == 0) return;

        var lv = rest.Substring(0, i).ToUpperInvariant();
        var j = i;
        while (j < rest.Length && rest[j] == ' ') j++;

        ts = stamp;
        level = lv;
        text = j < rest.Length ? rest.Substring(j) : "";
    }
}
