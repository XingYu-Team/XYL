// FeatureReport.cs —— 面板功能：访问报表（按小时聚合）
//
// 存在理由：审计留痕只有 1000 条内存记录 + 明文 jsonl，且是"逐条流水"，回答不了
//   "昨晚 2 点有没有人暴力试密码"这类按小时看趋势的问题；Metrics 只保留最近 60 秒。
//   本模块把每个请求折算成"小时桶里的一次计数"，保留最近 7 天（168 桶），
//   并定期落盘，因此重启后仍能看到最近一段时间的趋势。
//
// 页面：GET /admin/report
// 接口：GET /api/v1/admin/report?hours=24            统计区间数据（1-168 小时）
//       GET /api/v1/admin/report/export.csv?hours=24 CSV 导出
//
// 健壮性边界（重要）：
//   1) 观察者 OnRequest 在响应已经写完之后才被调用：只能读 Request/Response 的既有值，
//      **绝不能写响应**；本文件所有入口都自带 try/catch，失败只告警一次，不抛给框架。
//   2) 锁内只做 O(1) 计数与字典自增，所有 IO（读写 report.json）一律在锁外。
//   3) 落盘用 "<path>.tmp" + File.Move(overwrite) 原子替换，半截文件不会让下次启动读崩；
//      读文件失败只 Log.Warn 并从空开始，绝不影响服务启动。
//   4) 定时器是 System.Threading.Timer（线程池线程 = 后台线程），由静态字段持有防 GC，
//      进程退出时 Dispose 且吞掉异常。
//   5) 本模块不需要 AppCtx，因此没有照抄 FeatureTasks 的静态 _app 写法。
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>访问报表功能模块：小时桶观察者 + 报表接口 + CSV 导出 + 管理页。</summary>
internal sealed class FeatureReport : IFeature
{
    public string Id => "report";
    public string Title => "访问报表";

    private const string PagePath = "/admin/report";
    private const string ApiPath = "/api/v1/admin/report";
    private const string ExportPath = "/api/v1/admin/report/export.csv";

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        ".chart-svg{width:100%;height:auto;display:block}" +
        ".chart-axis{font-size:10px;fill:#7a8794}" +
        ".legend{display:inline-block;width:10px;height:10px;border-radius:2px;margin-right:5px;vertical-align:middle}" +
        ".legend-bar{background:#3d7fd1}" +
        ".legend-line{background:#d9534f}" +
        "</style>";

    public void Register(FeatureRouter r)
    {
        // 启动即建桶 + 读回上次的快照 + 起定时器（只做一次）
        ReportStore.Initialize();

        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("访问报表", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiData);
        r.Get(ExportPath, ApiExport);

        // 后置观察者：此刻响应已写完，只允许读、不允许写；异常自己吞掉。
        r.OnRequest((ctx, _app, ms) => ReportStore.Capture(ctx, ms));
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/report?hours=24 —— 所选区间的小时序列 + 汇总 + 最热路径。</summary>
    private static async Task ApiData(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var hours = ClampInt(ctx.Request.Query["hours"].ToString(), 24, 1, ReportStore.Capacity);
        var data = ReportStore.Query(hours);
        var s = data.Summary;

        var body = Json.Ok(new
        {
            hours,
            now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            summary = new
            {
                requests = s.Requests,
                c2xx = s.C2,
                c3xx = s.C3,
                c4xx = s.C4,
                c5xx = s.C5,
                loginAttempts = s.LoginAttempts,
                loginFailures = s.LoginFailures,
                notFound = s.NotFound,
                yggAuth = s.YggAuth,
                admin = s.AdminHits,
                avgMs = s.AvgMs,
                maxMs = s.MsMax,
            },
            series = data.Series.Select(b => new
            {
                hour = b.Hour,
                hourStart = b.HourStart,
                requests = b.Requests,
                c2xx = b.C2,
                c3xx = b.C3,
                c4xx = b.C4,
                c5xx = b.C5,
                loginAttempts = b.LoginAttempts,
                loginFailures = b.LoginFailures,
                notFound = b.NotFound,
                avgMs = b.AvgMs,
                maxMs = b.MsMax,
            }),
            topPaths = data.TopPaths.Select(p => new { path = p.Path, hits = p.Hits }),
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>GET /api/v1/admin/report/export.csv?hours=24 —— 导出所选区间的小时明细（新 → 旧）。</summary>
    private static async Task ApiExport(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var hours = ClampInt(ctx.Request.Query["hours"].ToString(), 24, 1, ReportStore.Capacity);
        var data = ReportStore.Query(hours);

        var sb = new StringBuilder(4096);
        sb.Append("小时,总请求,2xx,3xx,4xx,5xx,404,登录尝试,登录失败,平均耗时ms,最大耗时ms,Yggdrasil认证,管理接口\r\n");
        // Query 返回的是旧 → 新，导出按报表习惯倒序（新在前）
        for (var i = data.Series.Length - 1; i >= 0; i--)
        {
            var b = data.Series[i];
            sb.Append(Csv(b.Hour)).Append(',')
              .Append(b.Requests).Append(',')
              .Append(b.C2).Append(',')
              .Append(b.C3).Append(',')
              .Append(b.C4).Append(',')
              .Append(b.C5).Append(',')
              .Append(b.NotFound).Append(',')
              .Append(b.LoginAttempts).Append(',')
              .Append(b.LoginFailures).Append(',')
              .Append(b.AvgMs.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(b.MsMax).Append(',')
              .Append(b.YggAuth).Append(',')
              .Append(b.AdminHits).Append("\r\n");
        }

        var name = "xyl-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv";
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

    // ------------------------------ 页面 ------------------------------

    private const string Body = """
<div class="card">
  <h1>访问报表</h1>
  <div class="small muted" id="range-sub">按小时聚合，保留最近 168 小时（7 天）的计数，重启后不丢。</div>
  <div class="grid">
    <div class="stat"><div class="k">总请求</div><div class="v" id="s-req">-</div><div class="sub">所选区间合计</div></div>
    <div class="stat"><div class="k">登录失败</div><div class="v" id="s-loginfail">-</div><div class="sub">POST /api/v1/auth/login 且 4xx</div></div>
    <div class="stat"><div class="k">5xx 错误</div><div class="v" id="s-5xx">-</div><div class="sub">服务端错误次数</div></div>
    <div class="stat"><div class="k">404 未命中</div><div class="v" id="s-404">-</div><div class="sub">扫描或写错路径</div></div>
    <div class="stat"><div class="k">平均耗时</div><div class="v" id="s-avg">-</div><div class="sub">毫秒 / 请求</div></div>
  </div>
</div>

<div class="card">
  <h2>按小时趋势</h2>
  <div class="toolbar">
    <select id="f-hours">
      <option value="24" selected>最近 24 小时</option>
      <option value="72">最近 72 小时</option>
      <option value="168">最近 168 小时（7 天）</option>
    </select>
    <button class="primary" id="btn-refresh">刷新</button>
    <button id="btn-export">导出 CSV</button>
    <span class="grow"></span>
    <span class="small muted"><span class="legend legend-bar"></span>总请求 <span class="legend legend-line"></span>登录失败</span>
  </div>
  <div id="msg" class="msg"></div>
  <div id="chart"></div>
  <div class="empty hidden" id="empty-chart">所选区间内没有任何请求记录</div>
</div>

<div class="card">
  <h2>小时明细</h2>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr>
        <th>小时</th><th class="right">总请求</th><th class="right">2xx</th><th class="right">4xx</th>
        <th class="right">5xx</th><th class="right">登录尝试</th><th class="right">登录失败</th><th class="right">平均耗时</th>
      </tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty-table">暂无数据</div>
  <div class="small" style="margin-top:10px;color:var(--muted)">倒序展示（新 → 旧）；当前小时是未走完的桶，数字会继续增长。</div>
</div>

<div class="card">
  <h2>最热路径（近 24 小时）</h2>
  <div class="table-wrap" id="topwrap">
    <table class="zebra">
      <thead><tr><th>路径</th><th class="right">命中次数</th></tr></thead>
      <tbody id="toprows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty-top">暂无路径统计</div>
</div>
""";

    private const string Script = """
(function(){
  var TKEY='xyl_admin';
  var token=localStorage.getItem(TKEY);
  if(!token){location.href='/admin';return;}

  var NS='http://www.w3.org/2000/svg';
  var msg=document.getElementById('msg');
  var chart=document.getElementById('chart');
  var rows=document.getElementById('rows');
  var wrap=document.getElementById('wrap');
  var toprows=document.getElementById('toprows');
  var topwrap=document.getElementById('topwrap');
  var emptyChart=document.getElementById('empty-chart');
  var emptyTable=document.getElementById('empty-table');
  var emptyTop=document.getElementById('empty-top');
  var elHours=document.getElementById('f-hours');
  var rangeSub=document.getElementById('range-sub');
  var hours=24;

  function h(){return {'Authorization':'Bearer '+token};}
  function pad(n){return n<10?('0'+n):(''+n);}
  function fmtMs(ms){
    if(!ms||ms<1000)return (Math.round((ms||0)*10)/10)+'ms';
    return (Math.round(ms/100)/10)+'s';
  }
  function hourLabel(ts){
    var d=new Date(ts*1000);
    return d.getFullYear()+'-'+pad(d.getMonth()+1)+'-'+pad(d.getDate())+' '+pad(d.getHours())+':00';
  }
  function errText(j){return (j&&j.error&&j.error.message)||'未知错误';}
  function setStat(id,v){var e=document.getElementById(id);if(e)e.textContent=(v===null||v===undefined)?'-':String(v);}
  function show(el,visible){
    if(!el)return;
    if(visible){el.classList.remove('hidden');}else{el.classList.add('hidden');}
  }
  function cell(tr,text,cls){
    var td=document.createElement('td');
    if(cls)td.className=cls;
    td.textContent=(text===null||text===undefined)?'':String(text);
    tr.appendChild(td);
    return td;
  }
  function fail401(){
    token=null;
    localStorage.removeItem(TKEY);
    msg.className='msg err';
    msg.textContent='管理员令牌无效或已过期，正在跳转登录…';
    setTimeout(function(){location.href='/admin';},900);
  }

  // ---------- 手写内联 SVG 柱状图（蓝柱 = 总请求，红折线 = 登录失败） ----------
  function svgEl(name){
    return document.createElementNS(NS,name);
  }
  function num(v){return (Math.round(v*10)/10)+'';}
  function svgText(x,y,str,anchor){
    var t=svgEl('text');
    t.setAttribute('x',num(x));
    t.setAttribute('y',num(y));
    t.setAttribute('class','chart-axis');
    if(anchor)t.setAttribute('text-anchor',anchor);
    t.textContent=str;
    return t;
  }

  function drawChart(series){
    chart.textContent='';
    if(!series||!series.length)return;

    var W=760,H=240,PL=52,PR=16,PT=16,PB=36;
    var iw=W-PL-PR, ih=H-PT-PB;
    var n=series.length;
    var maxReq=1,maxFail=1,i,s;
    for(i=0;i<n;i++){
      s=series[i];
      if(s.requests>maxReq)maxReq=s.requests;
      if(s.loginFailures>maxFail)maxFail=s.loginFailures;
    }

    var svg=svgEl('svg');
    svg.setAttribute('viewBox','0 0 '+W+' '+H);
    svg.setAttribute('class','chart-svg');
    svg.setAttribute('role','img');
    svg.setAttribute('aria-label','按小时请求数与登录失败数');

    // Y 轴网格 + 刻度（对应左轴的总请求数）
    for(i=0;i<=4;i++){
      var gy=PT+ih-(ih*i/4);
      var ln=svgEl('line');
      ln.setAttribute('x1',PL);ln.setAttribute('x2',PL+iw);
      ln.setAttribute('y1',num(gy));ln.setAttribute('y2',num(gy));
      ln.setAttribute('stroke',i===0?'#c6ced6':'#e6eaee');
      ln.setAttribute('stroke-width','1');
      svg.appendChild(ln);
      svg.appendChild(svgText(PL-8,gy+4,String(Math.round(maxReq*i/4)),'end'));
    }

    // 柱：每个小时一根
    var slot=iw/n;
    var bw=Math.max(1,Math.min(slot*0.68,26));
    for(i=0;i<n;i++){
      s=series[i];
      if(!(s.requests>0))continue;
      var bh=ih*(s.requests/maxReq);
      var bx=PL+slot*i+((slot-bw)/2);
      var rect=svgEl('rect');
      rect.setAttribute('x',num(bx));
      rect.setAttribute('y',num(PT+ih-bh));
      rect.setAttribute('width',num(bw));
      rect.setAttribute('height',num(Math.max(1,bh)));
      rect.setAttribute('rx','2');
      rect.setAttribute('fill','#3d7fd1');
      var tip=svgEl('title');
      tip.textContent=hourLabel(s.hourStart)+' 总请求 '+s.requests+'，登录失败 '+s.loginFailures;
      rect.appendChild(tip);
      svg.appendChild(rect);
    }

    // 折线：登录失败数（独立右轴，按自身最大值缩放，避免小值被压平）
    var pts=[];
    for(i=0;i<n;i++){
      var cx=PL+slot*i+(slot/2);
      var cy=PT+ih-(ih*(series[i].loginFailures/maxFail));
      pts.push(num(cx)+','+num(cy));
    }
    if(n>1){
      var poly=svgEl('polyline');
      poly.setAttribute('points',pts.join(' '));
      poly.setAttribute('fill','none');
      poly.setAttribute('stroke','#d9534f');
      poly.setAttribute('stroke-width','2');
      poly.setAttribute('stroke-linejoin','round');
      svg.appendChild(poly);
    }
    for(i=0;i<n;i++){
      if(!(series[i].loginFailures>0))continue;
      var dot=svgEl('circle');
      dot.setAttribute('cx',num(PL+slot*i+(slot/2)));
      dot.setAttribute('cy',num(PT+ih-(ih*(series[i].loginFailures/maxFail))));
      dot.setAttribute('r','2.5');
      dot.setAttribute('fill','#d9534f');
      svg.appendChild(dot);
    }

    // X 轴时间标签：最多 8 个，避免挤成一团
    var step=Math.ceil(n/8);
    for(i=0;i<n;i+=step){
      var d=new Date(series[i].hourStart*1000);
      var lbl=(n>24)
        ? ((d.getMonth()+1)+'/'+d.getDate()+' '+pad(d.getHours()))
        : (pad(d.getHours())+':00');
      svg.appendChild(svgText(PL+slot*i+(slot/2),PT+ih+18,lbl,'middle'));
    }

    chart.appendChild(svg);
    // 说明右轴线含义
    var note=document.createElement('div');
    note.className='small muted';
    note.textContent='折线按登录失败数自身的最大值缩放（峰值 ' + maxFail + ' 次/小时）；左轴刻度对应总请求数。';
    chart.appendChild(note);
  }

  // ---------- 表格 ----------
  function renderTable(series){
    rows.textContent='';
    var count=0;
    for(var i=series.length-1;i>=0;i--){
      var s=series[i];
      var tr=document.createElement('tr');
      cell(tr,hourLabel(s.hourStart),'mono nowrap');
      cell(tr,s.requests,'right mono');
      cell(tr,s.c2xx,'right mono');
      cell(tr,s.c4xx,'right mono');
      cell(tr,s.c5xx,'right mono');
      cell(tr,s.loginAttempts,'right mono');
      cell(tr,s.loginFailures,'right mono');
      cell(tr,fmtMs(s.avgMs),'right mono');
      rows.appendChild(tr);
      count++;
    }
    show(wrap,count>0);
    show(emptyTable,count===0);
  }

  function renderTop(list){
    toprows.textContent='';
    for(var i=0;i<list.length;i++){
      var tr=document.createElement('tr');
      var pc=cell(tr,list[i].path,'mono small');
      pc.title=list[i].path;
      cell(tr,list[i].hits,'right mono');
      toprows.appendChild(tr);
    }
    show(topwrap,list.length>0);
    show(emptyTop,list.length===0);
  }

  function render(d){
    var s=(d&&d.summary)||{};
    setStat('s-req',s.requests);
    setStat('s-loginfail',s.loginFailures);
    setStat('s-5xx',s.c5xx);
    setStat('s-404',s.notFound);
    setStat('s-avg',fmtMs(s.avgMs));
    if(rangeSub){
      rangeSub.textContent='按小时聚合，统计区间：最近 '+(d&&d.hours?d.hours:hours)+
        ' 小时；保留最近 168 小时（7 天）的计数，重启后不丢。';
    }
    var series=(d&&d.series)||[];
    drawChart(series);
    show(emptyChart,!((s.requests||0)>0));
    renderTable(series);
    renderTop((d&&d.topPaths)||[]);
  }

  function load(){
    msg.className='msg';
    msg.textContent='加载中…';
    hours=parseInt(elHours.value,10)||24;
    fetch('/api/v1/admin/report?hours='+hours,{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){msg.className='msg err';msg.textContent='加载失败：'+errText(j);return;}
      render(j.data);
      msg.className='msg';
      msg.textContent='共 '+((j.data&&j.data.hours)||hours)+' 个小时桶';
    }).catch(function(err){msg.className='msg err';msg.textContent='网络错误：'+err;});
  }

  function doExport(){
    msg.className='msg';
    msg.textContent='正在生成 CSV…';
    var cd='';
    var hh=parseInt(elHours.value,10)||24;
    fetch('/api/v1/admin/report/export.csv?hours='+hh,{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      if(!r.ok){throw new Error('HTTP '+r.status);}
      cd=r.headers.get('Content-Disposition')||'';
      return r.blob();
    }).then(function(b){
      if(!b)return;
      var name='xyl-report.csv';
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
  document.getElementById('btn-export').addEventListener('click',doExport);
  elHours.addEventListener('change',load);

  load();
})();
""";
}

/// <summary>
/// 一个小时桶：一个桶对应一个 unix 小时号。Hour == 0 表示该槽位还没有数据
/// （unix 小时号恒为正数，可安全当空标记）。
/// </summary>
internal sealed class ReportBucket
{
    internal long Hour;
    internal long Requests;
    internal long C2;
    internal long C3;
    internal long C4;
    internal long C5;
    internal long LoginAttempts;
    internal long LoginFailures;
    internal long YggAuth;
    internal long AdminHits;
    internal long NotFound;
    internal long MsSum;
    internal long MsMax;

    /// <summary>把一个槽位重置成新的小时（被新的小时号覆盖时调用）。</summary>
    internal void Reset(long hour)
    {
        Hour = hour;
        Requests = 0;
        C2 = 0;
        C3 = 0;
        C4 = 0;
        C5 = 0;
        LoginAttempts = 0;
        LoginFailures = 0;
        YggAuth = 0;
        AdminHits = 0;
        NotFound = 0;
        MsSum = 0;
        MsMax = 0;
    }

    /// <summary>从落盘记录恢复。</summary>
    internal void Restore(ReportSaveBucket d)
    {
        Hour = d.Hour;
        Requests = d.Requests;
        C2 = d.C2;
        C3 = d.C3;
        C4 = d.C4;
        C5 = d.C5;
        LoginAttempts = d.LoginAttempts;
        LoginFailures = d.LoginFailures;
        YggAuth = d.YggAuth;
        AdminHits = d.AdminHits;
        NotFound = d.NotFound;
        MsSum = d.MsSum;
        MsMax = d.MsMax;
    }

    internal ReportSaveBucket ToSave() => new()
    {
        Hour = Hour,
        Requests = Requests,
        C2 = C2,
        C3 = C3,
        C4 = C4,
        C5 = C5,
        LoginAttempts = LoginAttempts,
        LoginFailures = LoginFailures,
        YggAuth = YggAuth,
        AdminHits = AdminHits,
        NotFound = NotFound,
        MsSum = MsSum,
        MsMax = MsMax,
    };
}

/// <summary>落盘文件的顶层结构（字段名即 JSON 键名，都是本模块私有格式）。</summary>
internal sealed class ReportSaveFile
{
    public int Version { get; set; } = 1;
    public long SavedAt { get; set; }
    public List<ReportSaveBucket> Buckets { get; set; } = new();
}

/// <summary>落盘时的一个小时桶。</summary>
internal sealed class ReportSaveBucket
{
    public long Hour { get; set; }
    public long Requests { get; set; }
    public long C2 { get; set; }
    public long C3 { get; set; }
    public long C4 { get; set; }
    public long C5 { get; set; }
    public long LoginAttempts { get; set; }
    public long LoginFailures { get; set; }
    public long YggAuth { get; set; }
    public long AdminHits { get; set; }
    public long NotFound { get; set; }
    public long MsSum { get; set; }
    public long MsMax { get; set; }
}

/// <summary>报表区间汇总。</summary>
internal sealed record ReportSummary(
    long Requests, long C2, long C3, long C4, long C5,
    long LoginAttempts, long LoginFailures, long YggAuth, long AdminHits, long NotFound,
    long MsSum, long MsMax)
{
    internal double AvgMs => Requests == 0 ? 0 : Math.Round((double)MsSum / Requests, 1);
}

/// <summary>报表区间里的一行（一个小时）。Hour 为本地时间串，HourStart 为该小时起点 unix 秒。</summary>
internal sealed record ReportRow(
    string Hour, long HourStart, long Requests, long C2, long C3, long C4, long C5,
    long LoginAttempts, long LoginFailures, long YggAuth, long AdminHits, long NotFound,
    long MsSum, long MsMax)
{
    internal double AvgMs => Requests == 0 ? 0 : Math.Round((double)MsSum / Requests, 1);
}

/// <summary>一次查询的完整结果。</summary>
internal sealed record ReportData(ReportSummary Summary, ReportRow[] Series, PathHits[] TopPaths);

/// <summary>24 小时窗口内按路径的计数（LastHour 用于定期清理不再出现的路径）。</summary>
internal sealed class ReportPathEntry
{
    internal long Hits;
    internal long LastHour;
}

/// <summary>
/// 小时桶存储：168 个定长槽位（7 天）+ 24 小时路径热度 + 定期落盘。
/// 线程安全：Gate 只保护内存计数（锁内绝不做 IO），FileGate 只保护文件读写。
/// </summary>
internal static class ReportStore
{
    /// <summary>保留的小时桶数：7 天 × 24 小时。</summary>
    internal const int Capacity = 168;

    /// <summary>路径热度窗口（小时）。</summary>
    private const int PathWindowHours = 24;

    /// <summary>路径字典条目上限：防止随机路径洪水把内存撑爆（达到上限后只统计已有路径）。</summary>
    private const int PathEntryMax = 2048;

    /// <summary>落盘周期（毫秒）：5 分钟。</summary>
    private const int SaveIntervalMs = 5 * 60 * 1000;

    private const string LoginPath = "/api/v1/auth/login";
    private const string YggAuthPath = "/api/yggdrasil/authserver/authenticate";
    private const string AdminPrefix = "/api/v1/admin/";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>保护小时桶、路径字典与 _lastHour。持锁期间不做任何 IO。</summary>
    private static readonly object Gate = new();

    /// <summary>保护 report.json 的读写，避免定时器与小时切换的落盘相互撕裂。</summary>
    private static readonly object FileGate = new();

    private static readonly ReportBucket[] Buckets = new ReportBucket[Capacity];
    private static readonly Dictionary<string, ReportPathEntry> Paths = new(StringComparer.Ordinal);

    private static readonly string FilePath = System.IO.Path.Combine(AppContext.BaseDirectory, "report.json");

    private static long _lastHour;
    private static volatile bool _initialized;
    private static System.Threading.Timer? _timer;
    private static int _saveBusy;
    private static int _warned;

    private static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static long NowHour() => NowUnix() / 3600;

    // ------------------------------ 生命周期 ------------------------------

    /// <summary>
    /// 建桶 → 读回落盘 → 起定时器。由 Register 调用（装配阶段，请求还没开始）。
    /// 重复调用无副作用；内部任何异常都不外抛。
    /// </summary>
    internal static void Initialize()
    {
        if (_initialized) return;
        try
        {
            lock (Gate)
            {
                if (_initialized) return;
                _initialized = true;
                for (var i = 0; i < Capacity; i++) Buckets[i] = new ReportBucket();
            }
            Load();
            StartTimer();
        }
        catch (Exception ex)
        {
            WarnOnce("访问报表初始化失败（本功能将只统计不落盘）: " + ex.Message);
        }
    }

    /// <summary>惰性兜底：万一 Initialize 没跑到（异常路径），第一次请求时补建。</summary>
    private static void EnsureReady()
    {
        if (_initialized) return;
        Initialize();
    }

    /// <summary>
    /// 启动后台定时器：每 5 分钟落一次盘。线程池线程即后台线程，不会阻止进程退出；
    /// Timer 由静态字段持有防止被 GC 回收。
    /// </summary>
    private static void StartTimer()
    {
        lock (FileGate)
        {
            if (_timer is not null) return;
            try
            {
                _timer = new System.Threading.Timer(_ => FlushSafely(), null, SaveIntervalMs, SaveIntervalMs);

                // 进程退出时停掉定时器，避免收尾阶段还在写文件
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    try { _timer?.Dispose(); } catch { /* 退出阶段不再关心 */ }
                    try { Save(); } catch { /* 尽力而为 */ }
                };
            }
            catch (Exception ex)
            {
                Log.Warn($"访问报表定时落盘未能启动（仍会在小时切换时落盘）: {ex.Message}");
            }
        }
    }

    /// <summary>定时器回调入口：任何异常都吞掉，绝不冒到线程池。</summary>
    private static void FlushSafely()
    {
        try
        {
            Save();
        }
        catch (Exception ex)
        {
            WarnOnce("访问报表定时落盘失败: " + ex.Message);
        }
    }

    // ------------------------------ 计数 ------------------------------

    /// <summary>请求后置观察者入口：把一个请求折算进当前小时桶（任何异常都必须自己吞掉）。</summary>
    internal static void Capture(HttpContext ctx, long ms)
    {
        try
        {
            var method = (ctx.Request.Method ?? "GET").ToUpperInvariant();
            if (method == "OPTIONS") return;   // 预检请求不计入

            var path = ctx.Request.Path.Value ?? "/";
            var status = ctx.Response.StatusCode;
            var isLogin = method == "POST" && string.Equals(path, LoginPath, StringComparison.Ordinal);
            var isYgg = method == "POST" && string.Equals(path, YggAuthPath, StringComparison.Ordinal);
            var isAdmin = path.StartsWith(AdminPrefix, StringComparison.Ordinal);

            EnsureReady();
            Record(NowHour(), status / 100, isLogin, isLogin && status / 100 == 4,
                isYgg, isAdmin, status == 404, path, ms < 0 ? 0 : ms);
        }
        catch (Exception ex)
        {
            // 统计自身故障绝不能影响已写完的响应
            WarnOnce("访问报表统计失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 记一次请求。锁内只有 O(1) 计数（小时切换时额外做一次路径字典清理），
    /// 落盘在锁外进行。
    /// </summary>
    private static void Record(long hour, int statusClass, bool login, bool loginFail,
        bool ygg, bool admin, bool notFound, string path, long ms)
    {
        var rolled = false;
        lock (Gate)
        {
            var idx = (int)(hour % Capacity);
            var b = Buckets[idx];
            if (b.Hour != hour)
            {
                // 槽位被新的小时号覆盖 = 跨小时（或从落盘恢复后进入新的一小时）
                if (b.Hour != 0 || (_lastHour != 0 && _lastHour != hour)) rolled = true;
                b.Reset(hour);
            }
            else if (_lastHour != 0 && _lastHour != hour)
            {
                rolled = true;
            }

            if (rolled) PrunePathsLocked(hour);
            _lastHour = hour;

            b.Requests++;
            switch (statusClass)
            {
                case 2: b.C2++; break;
                case 3: b.C3++; break;
                case 4: b.C4++; break;
                case 5: b.C5++; break;
            }
            if (login)
            {
                b.LoginAttempts++;
                if (loginFail) b.LoginFailures++;
            }
            if (ygg) b.YggAuth++;
            if (admin) b.AdminHits++;
            if (notFound) b.NotFound++;
            b.MsSum += ms;
            if (ms > b.MsMax) b.MsMax = ms;

            // 路径热度只保留近 24 小时出现的键；条目数有上限，防随机路径洪水
            if (Paths.TryGetValue(path, out var entry))
            {
                entry.Hits++;
                entry.LastHour = hour;
            }
            else if (Paths.Count < PathEntryMax)
            {
                Paths[path] = new ReportPathEntry { Hits = 1, LastHour = hour };
            }
        }

        // 跨小时了就把上一小时的成果立刻落盘（文件很小，且每小时最多一次）
        if (rolled)
        {
            try
            {
                Save();
            }
            catch (Exception ex)
            {
                WarnOnce("访问报表落盘失败: " + ex.Message);
            }
        }
    }

    /// <summary>清掉 24 小时窗口外的路径条目。调用方须已持有 Gate；每小时最多跑一次。</summary>
    private static void PrunePathsLocked(long hour)
    {
        if (Paths.Count == 0) return;
        List<string>? dead = null;
        var limit = hour - PathWindowHours;
        foreach (var kv in Paths)
        {
            if (kv.Value.LastHour < limit) (dead ??= new List<string>()).Add(kv.Key);
        }
        if (dead is null) return;
        for (var i = 0; i < dead.Count; i++) Paths.Remove(dead[i]);
    }

    // ------------------------------ 查询 ------------------------------

    /// <summary>取最近 hours 小时（含当前这个未走完的小时）的序列、汇总与最热路径。</summary>
    internal static ReportData Query(int hours)
    {
        if (hours < 1) hours = 1;
        if (hours > Capacity) hours = Capacity;

        EnsureReady();

        var nowHour = NowHour();
        var from = nowHour - hours + 1;
        var series = new ReportRow[hours];
        var top = Array.Empty<PathHits>();

        long req = 0, c2 = 0, c3 = 0, c4 = 0, c5 = 0;
        long login = 0, loginFail = 0, ygg = 0, admin = 0, nf = 0;
        long msSum = 0, msMax = 0;

        lock (Gate)
        {
            for (var i = 0; i < hours; i++)
            {
                var h = from + i;
                var idx = (int)(h % Capacity);
                var b = Buckets[idx];
                if (b.Hour != h)
                {
                    // 该小时没有数据（服务没跑、或已过期）→ 补零，保证曲线连续
                    series[i] = new ReportRow(LocalHourString(h), h * 3600, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
                    continue;
                }
                series[i] = new ReportRow(LocalHourString(h), h * 3600,
                    b.Requests, b.C2, b.C3, b.C4, b.C5,
                    b.LoginAttempts, b.LoginFailures, b.YggAuth, b.AdminHits, b.NotFound,
                    b.MsSum, b.MsMax);

                req += b.Requests;
                c2 += b.C2;
                c3 += b.C3;
                c4 += b.C4;
                c5 += b.C5;
                login += b.LoginAttempts;
                loginFail += b.LoginFailures;
                ygg += b.YggAuth;
                admin += b.AdminHits;
                nf += b.NotFound;
                msSum += b.MsSum;
                if (b.MsMax > msMax) msMax = b.MsMax;
            }

            if (Paths.Count > 0)
            {
                top = Paths
                    .Select(kv => new PathHits(kv.Key, (int)kv.Value.Hits))
                    .OrderByDescending(p => p.Hits)
                    .ThenBy(p => p.Path, StringComparer.Ordinal)
                    .Take(10)
                    .ToArray();
            }
        }

        var summary = new ReportSummary(req, c2, c3, c4, c5, login, loginFail, ygg, admin, nf, msSum, msMax);
        return new ReportData(summary, series, top);
    }

    private static string LocalHourString(long hour) =>
        DateTimeOffset.FromUnixTimeSeconds(hour * 3600).ToLocalTime().ToString("yyyy-MM-dd'T'HH");

    // ------------------------------ 落盘 ------------------------------

    /// <summary>
    /// 把当前 168 个桶快照写到 report.json（原子替换）。
    /// 锁内只做快照拷贝，序列化与写文件都在锁外。
    /// </summary>
    internal static void Save()
    {
        // 已经有一次落盘在跑就跳过：最多晚 5 分钟，不影响正确性
        if (Interlocked.CompareExchange(ref _saveBusy, 1, 0) != 0) return;
        try
        {
            var file = new ReportSaveFile { Version = 1, SavedAt = NowUnix() };
            lock (Gate)
            {
                for (var i = 0; i < Capacity; i++)
                {
                    var b = Buckets[i];
                    if (b.Hour == 0) continue;
                    file.Buckets.Add(b.ToSave());
                }
            }

            var json = Json.Serialize(file);
            lock (FileGate)
            {
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json, Utf8NoBom);
                File.Move(tmp, FilePath, true);
            }
        }
        catch (Exception ex)
        {
            WarnOnce("访问报表落盘失败（内存计数不受影响，稍后重试）: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _saveBusy, 0);
        }
    }

    /// <summary>启动时读回 report.json。文件不存在/损坏只告警并从空开始，绝不抛。</summary>
    private static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                Log.Warn("未找到 report.json，访问报表从空开始统计（首次运行时正常）");
                return;
            }
            var text = File.ReadAllText(FilePath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(text))
            {
                Log.Warn("report.json 内容为空，访问报表从空开始统计");
                return;
            }

            ReportSaveFile? file = null;
            try
            {
                file = JsonSerializer.Deserialize<ReportSaveFile>(text, Json.Options);
            }
            catch (Exception ex)
            {
                Log.Warn($"report.json 解析失败（从空开始统计）: {ex.Message}");
                return;
            }
            if (file?.Buckets is not { Count: > 0 } buckets)
            {
                Log.Warn("report.json 中没有可用的桶，从空开始统计");
                return;
            }

            var oldest = NowHour() - Capacity;
            var restored = 0;
            lock (Gate)
            {
                foreach (var d in buckets)
                {
                    if (d.Hour <= 0 || d.Hour <= oldest) continue;   // 已滑出 7 天窗口
                    if (d.Requests < 0 || d.MsSum < 0 || d.MsMax < 0) continue; // 明显的坏数据
                    var idx = (int)(d.Hour % Capacity);
                    var b = Buckets[idx];
                    // 同一槽位理论上只会有一条；真有多条时保留小时号更大的
                    if (b.Hour != 0 && b.Hour >= d.Hour) continue;
                    b.Restore(d);
                    restored++;
                }
            }
            Log.Info($"访问报表已从 report.json 恢复 {restored} 个小时桶");
        }
        catch (Exception ex)
        {
            Log.Warn($"读取 report.json 失败（访问报表从空开始统计）: {ex.Message}");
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
