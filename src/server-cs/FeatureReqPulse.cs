// FeatureReqPulse.cs —— 面板功能：请求画像（来源 IP + 启动器 UA）
//
// 存在理由：面板/登录被扫或爆破时查不到"谁、多少个来源、从哪来"；玩家反馈兼容问题时
//   也查不到他用的是什么启动器。全仓此前没有任何 User-Agent 采集：
//   report 只按"小时 × 路径"聚合，dashboard 只有进程指标，审计是逐条流水。
//   本模块补上"来源维度"和"启动器维度"两个画像。
//
// 页面：GET /admin/reqpulse
// 接口：GET /api/v1/admin/reqpulse        汇总（需管理员）
//
// 隐私与内存保护（硬约束）：
//   1) IP 与 UA **只存内存、一个字节都不落盘**，进程退出即清空；本模块不写任何文件。
//   2) UA 入库前截断到 200 字符；空 UA 归一为 ""（展示时由前端标注"无 User-Agent"）。
//   3) IP 基数上限 500、UA 基数上限 300、可疑来源上限 50，超限按"最旧（LastAt 最小）"淘汰，
//      因此随机 IP/UA 洪水不会把内存撑爆（上限固定，与流量无关）。
//   4) 接口需管理员令牌；IP 属个人数据，只用于本机运维排查。
//
// 健壮性边界（与 FeatureReport 同一套）：
//   1) OnRequest 观察者在响应写完之后才被调用：只能读 Request/Response 既有值，
//      **绝不能写响应**；入口自带 try/catch，异常只告警一次，绝不抛给框架。
//   2) 锁内只做常数级工作：字典自增 + 每个 IP 固定 10 个分钟桶的累加，
//      淘汰时对固定上限（≤500/≤300/≤50）做一次有界扫描，工作量与流量无关，也不做任何 IO。
//   3) 所有耗时/排序/分配都放在锁外或查询路径（每分钟没人点就没人跑）。
using System.Text;   // 仅用于 UA 归一（去控制字符）

namespace Xyl;

/// <summary>请求画像功能模块：内存观察者 + 汇总接口 + 管理页。</summary>
internal sealed class FeatureReqPulse : IFeature
{
    public string Id => "reqpulse";
    public string Title => "请求画像";

    private const string PagePath = "/admin/reqpulse";
    private const string ApiPath = "/api/v1/admin/reqpulse";

    /// <summary>本页专用微调样式（共享的 panel.css 不能改；panel.css 里也没有 .muted 类）。</summary>
    private const string Head = """
<style>
.muted{color:var(--muted)}
.fam-bar{min-width:140px}
.fam-bar .bar{min-width:140px}
.ua-text{display:inline-block;max-width:520px;overflow:hidden;text-overflow:ellipsis;
white-space:nowrap;vertical-align:bottom}
</style>
""";

    public void Register(FeatureRouter r)
    {
        // 装配阶段（请求还没开始）建好家族计数器，避免第一次请求时再初始化
        ReqPulseStore.Initialize();

        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("请求画像", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiData);

        // 后置观察者：此刻响应已写完，只允许读、不允许写；异常自己吞掉。
        r.OnRequest((ctx, _app, _ms) => ReqPulseStore.Capture(ctx));
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/reqpulse —— 来源 IP / UA / 启动器家族 / 可疑来源 的汇总快照。</summary>
    private static async Task ApiData(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var snap = ReqPulseStore.Snapshot();

        var body = Json.Ok(new
        {
            now = snap.Now,
            ips = snap.Ips.Select(x => new
            {
                ip = x.Ip,
                count = x.Count,
                failed = x.Failed,
                firstAt = x.FirstAt,
                lastAt = x.LastAt,
            }),
            uas = snap.Uas.Select(x => new
            {
                ua = x.Ua,
                count = x.Count,
                lastAt = x.LastAt,
            }),
            families = snap.Families.Select(x => new
            {
                family = x.Family,
                count = x.Count,
            }),
            suspicious = snap.Suspicious.Select(x => new
            {
                ip = x.Ip,
                failed = x.Failed,
                lastAt = x.LastAt,
            }),
            counts = new
            {
                ips = snap.CountIps,
                uas = snap.CountUas,
                suspicious = snap.CountSuspicious,
                failed10m = snap.Failed10m,
            },
        });
        await Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 页面骨架 ------------------------------
    // 这里全是静态标记，没有任何服务端数据；所有数字与列表都由脚本取回后用
    // createElement + textContent 写入，全程不碰 innerHTML。

    private const string Body = """
<div class="card">
  <h1>请求画像</h1>
  <div class="muted small">本页数据<b>只存在于服务端进程内存</b>：不写任何文件、不落盘、进程重启即清空。来源 IP 属于个人数据，仅用于本机运维排查（识别扫描/爆破来源、核对启动器兼容性），请勿外传或长期留存。</div>
  <div class="grid mt">
    <div class="stat"><div class="k">独立来源 IP</div><div class="v" id="s-ips">-</div><div class="sub">上限 500，超出按最旧淘汰</div></div>
    <div class="stat"><div class="k">UA 种类</div><div class="v" id="s-uas">-</div><div class="sub">上限 300，每条截断到 200 字符</div></div>
    <div class="stat"><div class="k">可疑来源</div><div class="v" id="s-susp">-</div><div class="sub">同一 IP 10 分钟内失败 ≥ 10 次</div></div>
    <div class="stat"><div class="k">近 10 分钟失败数</div><div class="v" id="s-failed">-</div><div class="sub">4xx / 5xx 合计（含登录失败）</div></div>
  </div>
  <div class="toolbar mt">
    <button class="primary" id="btn-refresh" type="button">刷新</button>
    <span class="small muted" id="updated">-</span>
    <span class="grow"></span>
    <span class="small muted">只读页面：没有任何写操作</span>
  </div>
  <div id="msg" class="msg"></div>
</div>

<div class="card">
  <h2>来源 IP</h2>
  <div class="muted small">按请求数降序，最多展示 100 条。/assets/ 静态资源与 /api/v1/health 健康检查不计入，减少噪音。</div>
  <div class="table-wrap mt" id="wrap-ips">
    <table class="zebra">
      <thead><tr>
        <th>IP</th><th class="right">请求数</th><th class="right">失败数</th>
        <th class="nowrap">首次</th><th class="nowrap">最近</th><th>操作</th>
      </tr></thead>
      <tbody id="rows-ips"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty-ips">还没有采集到任何来源 IP</div>
</div>

<div class="card">
  <h2>启动器家族</h2>
  <div class="muted small">把 User-Agent 归类成粗粒度家族，用来判断玩家用的什么启动器（兼容问题排查）。按请求次数计数。</div>
  <div class="table-wrap mt" id="wrap-fam">
    <table class="zebra">
      <thead><tr>
        <th>家族</th><th class="right">计数</th><th class="right">占比</th><th>占比条</th>
      </tr></thead>
      <tbody id="rows-fam"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty-fam">还没有采集到任何请求</div>
</div>

<div class="card">
  <h2>可疑来源</h2>
  <div class="muted small">同一 IP 在最近 10 分钟内失败（状态码 ≥ 400）达到 10 次即列为可疑，最多保留 50 条；本页不做任何封禁动作。</div>
  <div class="table-wrap mt" id="wrap-susp">
    <table class="zebra">
      <thead><tr>
        <th>IP</th><th class="right">失败次数</th><th class="nowrap">最近时间</th>
      </tr></thead>
      <tbody id="rows-susp"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty-susp">当前没有可疑来源</div>
</div>

<div class="card">
  <h2>UA 列表</h2>
  <div class="muted small">按出现次数降序，最多展示 100 条；每条已截断到 200 字符，悬停可看完整内容。</div>
  <div class="table-wrap mt" id="wrap-uas">
    <table class="zebra">
      <thead><tr>
        <th>User-Agent</th><th class="right">次数</th><th class="nowrap">最近时间</th>
      </tr></thead>
      <tbody id="rows-uas"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty-uas">还没有采集到任何 User-Agent</div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';                 // 管理台令牌存储键（与 /admin 页面一致）
  var API = '/api/v1/admin/reqpulse';

  var msg = document.getElementById('msg');
  var updated = document.getElementById('updated');
  var rowsIps = document.getElementById('rows-ips');
  var rowsFam = document.getElementById('rows-fam');
  var rowsSusp = document.getElementById('rows-susp');
  var rowsUas = document.getElementById('rows-uas');
  var wrapIps = document.getElementById('wrap-ips');
  var wrapFam = document.getElementById('wrap-fam');
  var wrapSusp = document.getElementById('wrap-susp');
  var wrapUas = document.getElementById('wrap-uas');
  var emptyIps = document.getElementById('empty-ips');
  var emptyFam = document.getElementById('empty-fam');
  var emptySusp = document.getElementById('empty-susp');
  var emptyUas = document.getElementById('empty-uas');

  function token(){
    var t = null;
    try { t = localStorage.getItem(TKEY); } catch (e) { t = null; }
    return t || null;
  }

  function authHdr(){
    var t = token();
    return t ? {'Authorization': 'Bearer ' + t} : {};
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  function fmtClock(ts){
    var v = Number(ts);
    if (!isFinite(v) || v <= 0) return '-';
    var d = new Date(v * 1000);
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) +
      ' ' + pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

  function setStat(id, v){
    var el = document.getElementById(id);
    if (!el) return;
    el.textContent = (v === null || v === undefined) ? '-' : String(v);
  }

  function setMsg(text, cls){
    if (!msg) return;
    msg.className = cls ? 'msg ' + cls : 'msg';
    msg.textContent = text || '';
  }

  function show(el, visible){
    if (!el) return;
    if (visible) { el.classList.remove('hidden'); } else { el.classList.add('hidden'); }
  }

  function clear(node){ if (node) node.textContent = ''; }

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = (text === null || text === undefined) ? '' : String(text);
    tr.appendChild(td);
    return td;
  }

  function emptyTable(rows, wrap, empty, hasData){
    show(wrap, hasData);
    show(empty, !hasData);
    if (rows) clear(rows);
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function fail401(){
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg('管理员令牌无效或已过期，正在跳转登录…', 'err');
    setTimeout(function(){ location.href = '/admin'; }, 900);
  }

  /* ---------------- 渲染 ---------------- */

  function renderIps(list){
    var has = !!(list && list.length);
    emptyTable(rowsIps, wrapIps, emptyIps, has);
    if (!has) return;
    for (var i = 0; i < list.length; i++) {
      var it = list[i] || {};
      var tr = document.createElement('tr');
      cell(tr, it.ip, 'mono nowrap');
      cell(tr, it.count, 'right mono');
      cell(tr, it.failed, 'right mono');
      cell(tr, fmtClock(it.firstAt), 'nowrap small');
      cell(tr, fmtClock(it.lastAt), 'nowrap small');
      var tdOp = document.createElement('td');
      var badge = document.createElement('span');
      badge.className = 'badge info';
      badge.textContent = '只读';
      badge.title = '本页只做观察，没有任何写操作（不封禁、不踢人）';
      tdOp.appendChild(badge);
      tr.appendChild(tdOp);
      rowsIps.appendChild(tr);
    }
  }

  function renderFamilies(list){
    var has = !!(list && list.length);
    emptyTable(rowsFam, wrapFam, emptyFam, has);
    if (!has) return;

    var total = 0, i;
    for (i = 0; i < list.length; i++) total += Number(list[i].count) || 0;

    for (i = 0; i < list.length; i++) {
      var it = list[i] || {};
      var count = Number(it.count) || 0;
      var pct = total > 0 ? (Math.round(count * 1000 / total) / 10) : 0;

      var tr = document.createElement('tr');
      cell(tr, it.family, 'nowrap');
      cell(tr, count, 'right mono');
      cell(tr, pct + '%', 'right mono');

      var td = document.createElement('td');
      td.className = 'fam-bar';
      var bar = document.createElement('div');
      bar.className = 'bar';
      var fill = document.createElement('i');
      fill.style.width = (total > 0 ? (count * 100 / total) : 0) + '%';
      bar.appendChild(fill);
      td.appendChild(bar);
      tr.appendChild(td);

      rowsFam.appendChild(tr);
    }
  }

  function renderSuspicious(list){
    var has = !!(list && list.length);
    emptyTable(rowsSusp, wrapSusp, emptySusp, has);
    if (!has) return;
    for (var i = 0; i < list.length; i++) {
      var it = list[i] || {};
      var tr = document.createElement('tr');
      cell(tr, it.ip, 'mono nowrap');

      var n = Number(it.failed) || 0;
      var tdF = document.createElement('td');
      tdF.className = 'right mono';
      var badge = document.createElement('span');
      badge.className = n >= 30 ? 'badge err' : 'badge warn';
      badge.textContent = String(n);
      tdF.appendChild(badge);
      tr.appendChild(tdF);

      cell(tr, fmtClock(it.lastAt), 'nowrap small');
      rowsSusp.appendChild(tr);
    }
  }

  function renderUas(list){
    var has = !!(list && list.length);
    emptyTable(rowsUas, wrapUas, emptyUas, has);
    if (!has) return;
    for (var i = 0; i < list.length; i++) {
      var it = list[i] || {};
      var raw = (it.ua === null || it.ua === undefined) ? '' : String(it.ua);
      var tr = document.createElement('tr');

      var td = document.createElement('td');
      var span = document.createElement('span');
      span.className = 'ua-text mono small';
      span.textContent = raw === '' ? '（无 User-Agent）' : raw;
      span.title = raw === '' ? '该请求没有携带 User-Agent 头' : raw;
      td.appendChild(span);
      tr.appendChild(td);

      cell(tr, it.count, 'right mono');
      cell(tr, fmtClock(it.lastAt), 'nowrap small');
      rowsUas.appendChild(tr);
    }
  }

  function render(d){
    d = d || {};
    var c = d.counts || {};
    setStat('s-ips', c.ips);
    setStat('s-uas', c.uas);
    setStat('s-susp', c.suspicious);
    setStat('s-failed', c.failed10m);

    renderIps(d.ips || []);
    renderFamilies(d.families || []);
    renderSuspicious(d.suspicious || []);
    renderUas(d.uas || []);

    if (updated) updated.textContent = '数据时间 ' + fmtClock(d.now);
  }

  /* ---------------- 加载（无自动轮询、无自动重试） ---------------- */

  function load(){
    if (!token()) {
      setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
      return;
    }
    setMsg('加载中…');
    fetch(API, {headers: authHdr(), cache: 'no-store', credentials: 'same-origin'}).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json();
    }).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }
      render(j.data);
      setMsg('');
    }).catch(function(e){
      setMsg('网络错误：' + (e && e.message ? e.message : '无法连接服务端'), 'err');
    });
  }

  document.getElementById('btn-refresh').addEventListener('click', load);
  load();
})();
""";
}

// ============================== 内存存储 ==============================

/// <summary>一个来源 IP 的累计画像（只存内存）。</summary>
internal sealed class PulseIpEntry
{
    /// <summary>失败判定的滑动窗口长度（分钟）。</summary>
    internal const int WindowMinutes = 10;

    internal long Count;
    internal long Failed;
    internal long FirstAt;
    internal long LastAt;

    /// <summary>每个 IP 固定 10 个分钟桶：下标 = 分钟号 % 10，值 = 该分钟号。</summary>
    private readonly long[] _minute = new long[WindowMinutes];

    /// <summary>与 _minute 对应的该分钟失败数。</summary>
    private readonly long[] _minuteCount = new long[WindowMinutes];

    internal PulseIpEntry(long now)
    {
        FirstAt = now;
        LastAt = now;
        for (var i = 0; i < WindowMinutes; i++) _minute[i] = -1;
    }

    /// <summary>记一次失败，返回该 IP 最近 10 分钟内的失败总数（常数级：固定 10 次比较）。</summary>
    internal long AddFailure(long minute)
    {
        var idx = (int)(((minute % WindowMinutes) + WindowMinutes) % WindowMinutes);
        if (_minute[idx] != minute)
        {
            _minute[idx] = minute;
            _minuteCount[idx] = 0;
        }
        _minuteCount[idx]++;
        return WindowFailed(minute);
    }

    /// <summary>最近 10 分钟（含当前分钟）的失败数。过期桶不清理，靠分钟号比较自然失效。</summary>
    internal long WindowFailed(long minute)
    {
        long sum = 0;
        for (var i = 0; i < WindowMinutes; i++)
        {
            var m = _minute[i];
            if (m < 0) continue;
            var diff = minute - m;
            if (diff < 0 || diff >= WindowMinutes) continue;
            sum += _minuteCount[i];
        }
        return sum;
    }
}

/// <summary>一个 User-Agent 的累计画像（只存内存，已截断到 200 字符）。</summary>
internal sealed class PulseUaEntry
{
    internal long Count;
    internal long LastAt;

    internal PulseUaEntry(long now)
    {
        LastAt = now;
    }
}

/// <summary>一条可疑来源（同一 IP 10 分钟内失败 ≥ 10 次）。</summary>
internal sealed class PulseSuspiciousEntry
{
    internal long Failed;
    internal long LastAt;

    internal PulseSuspiciousEntry(long failed, long now)
    {
        Failed = failed;
        LastAt = now;
    }
}

/// <summary>接口输出：一条来源 IP。</summary>
internal sealed class PulseIpRow
{
    internal string Ip = "";
    internal long Count;
    internal long Failed;
    internal long FirstAt;
    internal long LastAt;
}

/// <summary>接口输出：一条 UA。</summary>
internal sealed class PulseUaRow
{
    internal string Ua = "";
    internal long Count;
    internal long LastAt;
}

/// <summary>接口输出：一个启动器家族。</summary>
internal sealed class PulseFamilyRow
{
    internal string Family = "";
    internal long Count;
}

/// <summary>接口输出：一条可疑来源。</summary>
internal sealed class PulseSuspiciousRow
{
    internal string Ip = "";
    internal long Failed;
    internal long LastAt;
}

/// <summary>一次查询的完整快照（锁内构建，锁外序列化）。</summary>
internal sealed class PulseSnapshot
{
    internal long Now;
    internal List<PulseIpRow> Ips = new();
    internal List<PulseUaRow> Uas = new();
    internal List<PulseFamilyRow> Families = new();
    internal List<PulseSuspiciousRow> Suspicious = new();
    internal int CountIps;
    internal int CountUas;
    internal int CountSuspicious;
    internal long Failed10m;
}

/// <summary>
/// 请求画像的内存存储：来源 IP、UA、启动器家族、可疑来源。
/// 线程安全：Gate 保护全部内存结构；锁内只做常数级工作（字典自增 + 固定 10 个分钟桶），
/// 淘汰时对固定上限做一次有界扫描（上限 500/300/50，工作量与流量无关），不做任何 IO。
/// </summary>
internal static class ReqPulseStore
{
    /// <summary>IP 基数上限：超过后按最旧（LastAt 最小）淘汰。</summary>
    private const int IpMax = 500;

    /// <summary>UA 基数上限：超过后按最旧淘汰。</summary>
    private const int UaMax = 300;

    /// <summary>可疑来源上限。</summary>
    private const int SuspiciousMax = 50;

    /// <summary>UA 入库截断长度。</summary>
    private const int UaLenMax = 200;

    /// <summary>判为可疑来源的失败次数门槛（10 分钟内）。</summary>
    private const long SuspiciousThreshold = 10;

    /// <summary>可疑来源在列表里的存活时间（秒）：超过 10 分钟没有新的失败就不再展示。</summary>
    private const long SuspiciousTtlSec = 600;

    /// <summary>接口里 ips / uas 的最大条数。</summary>
    private const int ListMax = 100;

    /// <summary>噪音路径：静态资源整段跳过。</summary>
    private const string AssetPrefix = "/assets/";

    /// <summary>噪音路径：健康检查（被各种探活/监控高频打）。</summary>
    private const string HealthPath = "/api/v1/health";

    /// <summary>启动器家族（固定表，接口里全量输出，含 0 计数）。</summary>
    private const string FamilyAuthlib = "authlib-injector";
    private const string FamilyHmcl = "HMCL";
    private const string FamilyPcl = "PCL";
    private const string FamilyBakaxl = "BakaXL";
    private const string FamilyMinecraft = "Minecraft";
    private const string FamilyBrowser = "浏览器";
    private const string FamilyOther = "其他";

    private static readonly string[] FamilyOrder =
    {
        FamilyAuthlib, FamilyHmcl, FamilyPcl, FamilyBakaxl, FamilyMinecraft, FamilyBrowser, FamilyOther,
    };

    private static readonly object Gate = new();

    private static readonly Dictionary<string, PulseIpEntry> Ips = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, PulseUaEntry> Uas = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, PulseSuspiciousEntry> Suspicious = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> Families = new(StringComparer.Ordinal);

    private static volatile bool _initialized;
    private static int _warned;

    private static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static long NowMinute() => NowUnix() / 60;

    // ------------------------------ 生命周期 ------------------------------

    /// <summary>建家族计数器。重复调用无副作用；异常不外抛。</summary>
    internal static void Initialize()
    {
        if (_initialized) return;
        try
        {
            lock (Gate)
            {
                if (_initialized) return;
                foreach (var f in FamilyOrder)
                {
                    if (!Families.ContainsKey(f)) Families[f] = 0;
                }
                _initialized = true;
            }
        }
        catch (Exception ex)
        {
            WarnOnce("请求画像初始化失败（本功能将不统计）: " + ex.Message);
        }
    }

    /// <summary>惰性兜底：万一 Initialize 没跑到（异常路径），第一次请求时补建。</summary>
    private static void EnsureReady()
    {
        if (_initialized) return;
        Initialize();
    }

    // ------------------------------ 采集 ------------------------------

    /// <summary>
    /// 请求后置观察者入口：记 source IP、User-Agent、家族与可疑来源。
    /// 此刻响应已写完 —— 只读 Request/Response 既有值，绝不写响应；任何异常自己吞掉。
    /// </summary>
    internal static void Capture(HttpContext ctx)
    {
        try
        {
            var method = ctx.Request.Method ?? "GET";
            if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase)) return;   // 预检不算

            var path = ctx.Request.Path.Value ?? "/";
            if (path.StartsWith(AssetPrefix, StringComparison.Ordinal)) return;                 // 静态资源噪音
            if (string.Equals(path, HealthPath, StringComparison.Ordinal)) return;             // 探活噪音

            // 受信代理判定已经在 Features.ClientIp 里做完，这里直接用，不自己解析 XFF。
            var ip = Features.ClientIp(ctx);
            if (string.IsNullOrWhiteSpace(ip)) ip = "-";

            var ua = NormalizeUa(ctx.Request.Headers["User-Agent"].ToString());
            var failed = ctx.Response.StatusCode >= 400;

            EnsureReady();
            Record(ip, ua, failed, NowUnix(), NowMinute());
        }
        catch (Exception ex)
        {
            // 采集自身故障绝不能影响已写完的响应
            WarnOnce("请求画像采集失败: " + ex.Message);
        }
    }

    /// <summary>
    /// UA 归一：去掉控制字符（含换行，避免日志/JSON 里出现怪字符）、压掉首尾空白、截断到 200 字符。
    /// 结果仍可能为空字符串 —— 空 UA 本身是有价值的信息（非标准客户端），保留为独立键。
    /// </summary>
    private static string NormalizeUa(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var s = raw.Trim();

        // 控制字符（<0x20 与 0x7f）替换成空格；UA 里出现它们只会是异常客户端，
        // 留着换行之类的字符还会污染日志与 JSON。先做这步再截断，避免截断后残留半个字符。
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            sb.Append(c < 0x20 || c == (char)0x7f ? ' ' : c);
        }
        s = sb.ToString();

        if (s.Length > UaLenMax)
        {
            s = s[..UaLenMax];
            // 截断点可能落在一对代理项中间（UA 里真有 emoji 就会这样），
            // 留下孤立的高位代理项会让 JSON 序列化产出非法 UTF-16，这里直接丢掉半个字符。
            if (s.Length > 0 && char.IsHighSurrogate(s[^1])) s = s[..^1];
        }
        return s;
    }

    /// <summary>
    /// 记一次请求。锁内只做：IP 自增、UA 自增、家族自增、失败窗口累加，
    /// 以及必要时对固定上限做一次有界淘汰（≤500/≤300/≤50）。
    /// </summary>
    private static void Record(string ip, string ua, bool failed, long now, long minute)
    {
        lock (Gate)
        {
            // ---- 来源 IP ----
            if (!Ips.TryGetValue(ip, out var ipEntry))
            {
                if (Ips.Count >= IpMax) EvictOldestIpLocked();
                ipEntry = new PulseIpEntry(now);
                Ips[ip] = ipEntry;
            }
            ipEntry.Count++;
            ipEntry.LastAt = now;
            if (ipEntry.FirstAt <= 0) ipEntry.FirstAt = now;

            if (failed)
            {
                ipEntry.Failed++;
                var windowFailed = ipEntry.AddFailure(minute);
                if (windowFailed >= SuspiciousThreshold) UpsertSuspiciousLocked(ip, windowFailed, now);
            }

            // ---- User-Agent ----
            if (!Uas.TryGetValue(ua, out var uaEntry))
            {
                if (Uas.Count >= UaMax) EvictOldestUaLocked();
                uaEntry = new PulseUaEntry(now);
                Uas[ua] = uaEntry;
            }
            uaEntry.Count++;
            uaEntry.LastAt = now;

            // ---- 启动器家族（每次请求都计一次） ----
            var family = Classify(ua);
            Families.TryGetValue(family, out var famCount);
            Families[family] = famCount + 1;
        }
    }

    /// <summary>上限已满：淘汰 LastAt 最小的 IP。有界扫描（≤500 次比较），与流量无关。</summary>
    private static void EvictOldestIpLocked()
    {
        string? oldestKey = null;
        var oldestAt = long.MaxValue;
        foreach (var kv in Ips)
        {
            if (kv.Value.LastAt < oldestAt)
            {
                oldestAt = kv.Value.LastAt;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not null) Ips.Remove(oldestKey);
    }

    /// <summary>上限已满：淘汰 LastAt 最小的 UA。有界扫描（≤300 次比较）。</summary>
    private static void EvictOldestUaLocked()
    {
        string? oldestKey = null;
        var oldestAt = long.MaxValue;
        foreach (var kv in Uas)
        {
            if (kv.Value.LastAt < oldestAt)
            {
                oldestAt = kv.Value.LastAt;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not null) Uas.Remove(oldestKey);
    }

    /// <summary>写入/刷新可疑来源；满了就淘汰最旧的一条。有界扫描（≤50 次比较）。</summary>
    private static void UpsertSuspiciousLocked(string ip, long failed, long now)
    {
        if (Suspicious.TryGetValue(ip, out var entry))
        {
            entry.Failed = failed;
            entry.LastAt = now;
            return;
        }
        if (Suspicious.Count >= SuspiciousMax) EvictOldestSuspiciousLocked();
        Suspicious[ip] = new PulseSuspiciousEntry(failed, now);
    }

    /// <summary>淘汰最旧的一条可疑来源。</summary>
    private static void EvictOldestSuspiciousLocked()
    {
        string? oldestKey = null;
        var oldestAt = long.MaxValue;
        foreach (var kv in Suspicious)
        {
            if (kv.Value.LastAt < oldestAt)
            {
                oldestAt = kv.Value.LastAt;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not null) Suspicious.Remove(oldestKey);
    }

    /// <summary>
    /// UA → 启动器家族。规则按优先级从"最具体"到"最泛化"：
    ///   1) authlib-injector：UA 里带 authlib-injector（第三方 Yggdrasil 注入器，兼容问题首要嫌疑）
    ///   2) HMCL / 3) PCL / 4) BakaXL：三大中文启动器的自报 UA
    ///   5) Minecraft：带 Minecraft / Java/ / LWJGL（原版启动器或客户端库）
    ///   6) 浏览器：带 Mozilla / AppleWebKit / Chrome / Safari / Firefox / Edg/ / Trident/
    ///   7) 其他：其余一切（含空 UA）
    /// 全部忽略大小写。注意 PCL 判定必须在浏览器判定之前，且必须在 HMCL 之后（两者不会同时出现）。
    /// </summary>
    private static string Classify(string ua)
    {
        if (string.IsNullOrEmpty(ua)) return FamilyOther;

        if (Has(ua, "authlib-injector")) return FamilyAuthlib;
        if (Has(ua, "HMCL")) return FamilyHmcl;
        if (Has(ua, "PCL")) return FamilyPcl;
        if (Has(ua, "BakaXL")) return FamilyBakaxl;
        if (Has(ua, "Minecraft") || Has(ua, "Java/") || Has(ua, "LWJGL")) return FamilyMinecraft;
        if (Has(ua, "Mozilla") || Has(ua, "AppleWebKit") || Has(ua, "Chrome") ||
            Has(ua, "Safari") || Has(ua, "Firefox") || Has(ua, "Edg/") || Has(ua, "Trident/"))
            return FamilyBrowser;
        return FamilyOther;
    }

    private static bool Has(string s, string token) =>
        s.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;

    // ------------------------------ 查询 ------------------------------

    /// <summary>构建一份快照：ips / uas 按 count 降序各取前 100，families 全量，suspicious 只留未过期的。</summary>
    internal static PulseSnapshot Snapshot()
    {
        EnsureReady();

        var snap = new PulseSnapshot { Now = NowUnix() };
        var minute = NowMinute();

        lock (Gate)
        {
            snap.CountIps = Ips.Count;
            snap.CountUas = Uas.Count;

            long failed10m = 0;
            foreach (var kv in Ips) failed10m += kv.Value.WindowFailed(minute);
            snap.Failed10m = failed10m;

            snap.Ips = Ips
                .Select(kv => new PulseIpRow
                {
                    Ip = kv.Key,
                    Count = kv.Value.Count,
                    Failed = kv.Value.Failed,
                    FirstAt = kv.Value.FirstAt,
                    LastAt = kv.Value.LastAt,
                })
                .OrderByDescending(x => x.Count)
                .ThenByDescending(x => x.LastAt)
                .ThenBy(x => x.Ip, StringComparer.Ordinal)
                .Take(ListMax)
                .ToList();

            snap.Uas = Uas
                .Select(kv => new PulseUaRow
                {
                    Ua = kv.Key,
                    Count = kv.Value.Count,
                    LastAt = kv.Value.LastAt,
                })
                .OrderByDescending(x => x.Count)
                .ThenByDescending(x => x.LastAt)
                .ThenBy(x => x.Ua, StringComparer.Ordinal)
                .Take(ListMax)
                .ToList();

            var famList = new List<PulseFamilyRow>(FamilyOrder.Length);
            foreach (var f in FamilyOrder)
            {
                Families.TryGetValue(f, out var c);
                famList.Add(new PulseFamilyRow { Family = f, Count = c });
            }
            snap.Families = famList;

            var nowSec = snap.Now;
            snap.Suspicious = Suspicious
                .Where(kv => nowSec - kv.Value.LastAt <= SuspiciousTtlSec)
                .Select(kv => new PulseSuspiciousRow
                {
                    Ip = kv.Key,
                    Failed = kv.Value.Failed,
                    LastAt = kv.Value.LastAt,
                })
                .OrderByDescending(x => x.Failed)
                .ThenByDescending(x => x.LastAt)
                .ThenBy(x => x.Ip, StringComparer.Ordinal)
                .Take(SuspiciousMax)
                .ToList();
            snap.CountSuspicious = snap.Suspicious.Count;
        }

        return snap;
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
