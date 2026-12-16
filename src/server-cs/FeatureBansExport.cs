// FeatureBansExport.cs —— 面板功能：封禁表检索与导出（**纯只读**）
//
// 为什么需要这个功能：
//   /admin/bans 只有一张按时间倒序的全表，没有搜索、没有状态过滤、没有导出。
//   申诉时要在一屏一屏的表里肉眼找名字；处理完也没有任何留档，事后说不清当时为什么封。
//   而 audit / report / users 三个页面都已经有 CSV 导出，封禁表是缺口。
//
// 交付边界（只新增这一个文件，不改任何既有文件，**绝不触碰 FeatureBans.cs**）：
//   页面：GET  /admin/bansx                     封禁检索页（搜索 / 状态筛选 / 导出）
//   接口：GET  /api/v1/admin/bansx              统计 + 列表（需管理员）
//         GET  /api/v1/admin/bansx/export.csv  按当前筛选条件导出 CSV（需管理员）
//
// 只读纪律（本文件最容易犯的错）：
//   1) 数据只来自 BanStore.Snapshot(out ...) 的内存快照，**不读也不写** bans.json 文件本身，
//      绕开文件格式就等于绕开 BanStore 的容错（坏行丢弃、去重、长度截断），得不偿失。
//   2) 绝不调用 BanStore.TryAdd / TryLift / TryExtend 等任何写方法；
//      唯一会被调用的"有副作用"的动作是 Snapshot 内部的惰性清理（那是内核自己的维护逻辑，
//      任何一次读取都会做，且删的是已经过期的条目 —— 本页不主动在装配期触发它）。
//   3) 只读 app.Accounts.ListUsers()，只用用户名做存在性判断，不碰密码、令牌、UUID 输出。
//
// 关于"已过期"这一档的真相（必须先知道，否则会以为功能坏了）：
//   BanStore 的过期清理是**惰性**的 —— 每次 Snapshot 前会顺手把过期条目从内存里删掉并尽量落盘。
//   所以正常情况下 Snapshot 返回的列表里**没有**过期条目，expired 恒为 0。
//   只有"清理时写盘失败"（例如文件被占用）才会残留过期条目，此时本页如实把它们算进
//   "已过期"并标注状态，而不是像旧页面那样直接 continue 跳过（跳过会让统计与列表对不上）。
//   因此状态筛选里的"已过期"平时是空列表，这是内核行为，不是筛选条件写错了。
using System.Text;

namespace Xyl;

/// <summary>封禁表检索与导出功能模块（反射装配，必须有无参构造）。</summary>
internal sealed class FeatureBansExport : IFeature
{
    public string Id => "bansx";

    public string Title => "封禁检索";

    private const string PagePath = "/admin/bansx";

    // 原因在表格里截断到 60 字（JS 里硬编码，见 Script 中的 substring(0,60)）；
    // CSV 里永远是全文，只有换行会被压成空格。

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, BuildPage);
        r.Get("/api/v1/admin/bansx", ApiList);
        r.Get("/api/v1/admin/bansx/export.csv", ApiExport);
    }

    // ------------------------------ 数据装配 ------------------------------

    /// <summary>
    /// 一条用于展示/导出的封禁行。字段全部来自 BanStore 快照 + 账号列表的只读判断。
    /// State 取值固定为 active / expired / permanent（与接口契约一致）。
    /// </summary>
    private sealed record Row(
        string Username,
        string Reason,
        long BannedAt,
        long ExpiresAt,
        long RemainingSec,
        string State,
        bool UserExists,
        bool UserCaseMismatch);

    /// <summary>
    /// 统计 + 过滤后的结果集。Total/Active/Expired/Permanent 是**全表**口径（统计卡片不该随筛选跳动），
    /// Matched 才是当前 q / state 过滤后剩下的条数。
    /// </summary>
    private sealed record Table(
        List<Row> Items,
        int Total,
        int Active,
        int Expired,
        int Permanent,
        int Matched);

    /// <summary>账号名索引：精确集合用于判定存在，忽略大小写集合用于识别"大小写不一致"的封禁。</summary>
    private sealed record AccountIndex(HashSet<string> Exact, HashSet<string> Loose, bool Loaded);

    /// <summary>
    /// 读账号名索引。读失败时返回 Loaded=false，调用方据此把"是否存在"一律当作存在 ——
    /// 宁可少报孤儿封禁，也不能因为一次读失败就把整张表标成"账号已不存在"。
    /// </summary>
    private static AccountIndex ReadAccounts(AppCtx app)
    {
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var loose = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var user in app.Accounts.ListUsers())
            {
                if (string.IsNullOrEmpty(user.Username)) continue;
                exact.Add(user.Username);
                loose.Add(user.Username);
            }
            return new AccountIndex(exact, loose, true);
        }
        catch (Exception ex)
        {
            Log.Warn("封禁检索：读取账号列表失败（账号存在性一栏一律按存在处理）: " + ex.Message);
            return new AccountIndex(exact, loose, false);
        }
    }

    /// <summary>状态归类：ExpiresAt = 0 是永久，否则按是否已到期二分。</summary>
    private static string Classify(long expiresAt, long now)
    {
        if (expiresAt <= 0) return "permanent";
        return expiresAt <= now ? "expired" : "active";
    }

    /// <summary>状态过滤值归一化；未知值按 all 处理，避免拼错一个参数就把表过滤成空。</summary>
    private static string NormState(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "active" or "expired" or "permanent" ? v : "all";
    }

    /// <summary>
    /// 组装整张表并按 q / state 过滤。
    /// q 对用户名与原因做 OrdinalIgnoreCase 子串匹配（与账号库的 Contains 检索风格一致）。
    /// </summary>
    private static Table BuildTable(AppCtx app, string? q, string? state)
    {
        var keyword = (q ?? "").Trim();
        var filter = NormState(state);
        var now = BanStore.NowSec();

        // 唯一的数据来源：内存快照（已按封禁时间新 → 旧）。out 参数是"清理未落盘"的过期残留数。
        var entries = BanStore.Snapshot(out _);

        var accounts = ReadAccounts(app);

        var all = new List<Row>(entries.Count);
        var active = 0;
        var expired = 0;
        var permanent = 0;

        foreach (var ban in entries)
        {
            var st = Classify(ban.ExpiresAt, now);
            if (st == "permanent") permanent++;
            else if (st == "expired") expired++;
            else active++;

            var userExists = true;
            var caseMismatch = false;
            if (accounts.Loaded)
            {
                if (accounts.Exact.Contains(ban.Username))
                {
                    userExists = true;
                }
                else if (accounts.Loose.Contains(ban.Username))
                {
                    // 账号库是 Ordinal 匹配：大小写不一致的封禁永远拦不到登录，属于"半失效"，
                    // 但账号确实还在，所以仍报存在，另用标志位提示。
                    userExists = true;
                    caseMismatch = true;
                }
                else
                {
                    userExists = false;
                }
            }

            all.Add(new Row(
                ban.Username,
                ban.Reason,
                ban.BannedAt,
                ban.ExpiresAt,
                BanStore.RemainingSec(ban, now),
                st,
                userExists,
                caseMismatch));
        }

        var items = new List<Row>(all.Count);
        foreach (var row in all)
        {
            if (filter != "all" && !string.Equals(row.State, filter, StringComparison.Ordinal)) continue;
            if (keyword.Length > 0 &&
                row.Username.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                row.Reason.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }
            items.Add(row);
        }

        return new Table(items, all.Count, active, expired, permanent, items.Count);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/bansx?q=&amp;state= —— 统计 + 过滤后的列表。
    /// total / active / expired / permanent 是全表口径，matched 是本次过滤后的条数。
    /// </summary>
    private static async Task ApiList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var query = ctx.Request.Query;
        var table = BuildTable(app, query["q"].ToString(), query["state"].ToString());

        var items = new List<object>(table.Items.Count);
        foreach (var row in table.Items)
        {
            items.Add(new
            {
                username = row.Username,
                reason = row.Reason,
                bannedAt = row.BannedAt,
                expiresAt = row.ExpiresAt,
                remainingSec = row.RemainingSec,
                state = row.State,
                userExists = row.UserExists,
                userCaseMismatch = row.UserCaseMismatch,
            });
        }

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            total = table.Total,
            active = table.Active,
            expired = table.Expired,
            permanent = table.Permanent,
            matched = table.Matched,
            items,
        }));
    }

    /// <summary>
    /// GET /api/v1/admin/bansx/export.csv?q=&amp;state= —— 导出**当前筛选条件**下的全部行。
    /// 报表字段全部来自封禁表本身（用户名 / 原因 / 时间 / 状态 / 剩余时长 / 账号存在性），
    /// 不含也不能含密码、令牌、IP 之外的任何账号机密。
    /// </summary>
    private static async Task ApiExport(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var query = ctx.Request.Query;
        var table = BuildTable(app, query["q"].ToString(), query["state"].ToString());

        var sb = new StringBuilder(16 * 1024);
        sb.Append("用户名,原因,封禁时间,到期时间,状态,剩余时长,账号是否还存在\r\n");
        foreach (var row in table.Items)
        {
            sb.Append(Csv(row.Username)).Append(',')
              .Append(Csv(row.Reason)).Append(',')
              .Append(Csv(Shell.Time(row.BannedAt))).Append(',')
              .Append(Csv(row.ExpiresAt <= 0 ? "永久" : Shell.Time(row.ExpiresAt))).Append(',')
              .Append(Csv(StateText(row.State))).Append(',')
              .Append(Csv(RemainingText(row))).Append(',')
              .Append(Csv(ExistsText(row))).Append("\r\n");
        }

        var name = "xyl-bans-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv";
        // 必须在 Resp.Text 开始写正文之前设置响应头（正文一旦开写，头就发不出去了）
        ctx.Response.Headers["Content-Disposition"] = "attachment; filename=\"" + name + "\"";
        await Resp.Text(ctx, 200, "text/csv; charset=utf-8", sb.ToString());
    }

    // ------------------------------ 小工具 ------------------------------

    /// <summary>状态的中文名（接口用英文状态码，人看的表格与 CSV 用中文）。</summary>
    private static string StateText(string state) => state switch
    {
        "permanent" => "永久",
        "expired" => "已过期",
        _ => "生效中",
    };

    /// <summary>剩余时长文案：永久写"永久"，已过期写"已过期"，其余按 Shell.Duration 风格。</summary>
    private static string RemainingText(Row row)
    {
        if (row.ExpiresAt <= 0) return "永久";
        return row.RemainingSec <= 0 ? "已过期" : Shell.Duration(row.RemainingSec);
    }

    /// <summary>账号存在性文案（孤儿封禁在申诉与清理时是最需要被看见的一栏）。</summary>
    private static string ExistsText(Row row)
    {
        if (!row.UserExists) return "账号已不存在";
        return row.UserCaseMismatch ? "存在（大小写不一致）" : "存在";
    }

    /// <summary>
    /// CSV 单元格转义：先把换行压成空格（RFC 4180 允许引号内换行，但 Excel 里一条记录撑成多行
    /// 极易看错，报表宁可扁平），再按规则处理逗号/引号，最后给可能被当公式的前缀加一个单引号。
    /// </summary>
    private static string Csv(string? value)
    {
        var v = OneLine(value ?? "");

        var needQuote = false;
        for (var i = 0; i < v.Length; i++)
        {
            var c = v[i];
            if (c == ',' || c == '"')
            {
                needQuote = true;
                break;
            }
        }

        var sb = new StringBuilder(v.Length + 4);
        // Excel 会把 =+ -@ 开头的单元格当公式执行：封禁原因由管理员自由填写，加单引号强制成文本
        if (v.Length > 0 && (v[0] == '=' || v[0] == '+' || v[0] == '-' || v[0] == '@'))
        {
            sb.Append('\'');
        }
        if (needQuote)
        {
            sb.Append('"').Append(v.Replace("\"", "\"\"")).Append('"');
        }
        else
        {
            sb.Append(v);
        }
        return sb.ToString();
    }

    /// <summary>把 CR / LF / TAB 一律换成空格，并压缩连续空白、去掉首尾空白。</summary>
    private static string OneLine(string value)
    {
        if (value.Length == 0) return "";
        var sb = new StringBuilder(value.Length);
        var lastWasSpace = false;
        foreach (var ch in value)
        {
            var c = ch == '\r' || ch == '\n' || ch == '\t' ? ' ' : ch;
            if (c == ' ')
            {
                if (lastWasSpace) continue;
                lastWasSpace = true;
            }
            else
            {
                lastWasSpace = false;
            }
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    // ------------------------------ 页面 ------------------------------

    private static string BuildPage(AppCtx app) => Shell.Admin("封禁检索", PagePath, Body, null, Script);

    private const string Body = """
<div class="card">
  <h1>封禁检索</h1>
  <div class="grid">
    <div class="stat"><div class="k">总数</div><div class="v" id="s-total">-</div><div class="sub">封禁表全部条目</div></div>
    <div class="stat"><div class="k">生效中</div><div class="v" id="s-active">-</div><div class="sub">未到期的限时封禁</div></div>
    <div class="stat"><div class="k">已过期</div><div class="v" id="s-expired">-</div><div class="sub">正常情况下会被自动清理</div></div>
    <div class="stat"><div class="k">永久</div><div class="v" id="s-permanent">-</div><div class="sub">没有到期时间</div></div>
  </div>
</div>

<div class="card">
  <h2>封禁明细</h2>
  <div class="toolbar">
    <input id="f-q" placeholder="搜索用户名或原因…" autocomplete="off">
    <select id="f-state">
      <option value="all" selected>全部状态</option>
      <option value="active">生效中</option>
      <option value="expired">已过期</option>
      <option value="permanent">永久</option>
    </select>
    <button class="primary" id="btn-refresh">刷新</button>
    <button id="btn-export">导出 CSV</button>
  </div>
  <div id="msg" class="msg"></div>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr><th>用户名</th><th>原因</th><th>封禁时间</th><th>到期时间</th><th>状态</th><th>账号</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">没有匹配的封禁记录</div>
  <div class="small" style="margin-top:10px;color:var(--muted)">本页只读：不会新增、解封或延长任何封禁。搜索与筛选在前端即时生效；导出 CSV 时按当前筛选条件生成。</div>
</div>
""";

    private const string Script = """
(function(){
  var TKEY='xyl_admin';
  var token=localStorage.getItem(TKEY);
  if(!token){location.href='/admin';return;}

  var msg=document.getElementById('msg');
  var rowsEl=document.getElementById('rows');
  var wrap=document.getElementById('wrap');
  var empty=document.getElementById('empty');
  var elQ=document.getElementById('f-q');
  var elState=document.getElementById('f-state');
  var allItems=[];

  function h(){return {'Authorization':'Bearer '+token};}
  function pad(n){return n<10?('0'+n):(''+n);}
  function fmtTime(ts){
    if(!ts)return '-';
    var d=new Date(ts*1000);
    return d.getFullYear()+'-'+pad(d.getMonth()+1)+'-'+pad(d.getDate())+' '+
           pad(d.getHours())+':'+pad(d.getMinutes())+':'+pad(d.getSeconds());
  }
  function fmtRemain(it){
    if(!it.expiresAt)return '永久';
    var s=it.remainingSec||0;
    if(s<=0)return '已过期';
    var d=Math.floor(s/86400),hh=Math.floor(s%86400/3600),m=Math.floor(s%3600/60),ss=s%60;
    if(d>0)return d+'d'+pad(hh)+'h'+pad(m)+'m';
    if(hh>0)return hh+'h'+pad(m)+'m';
    if(m>0)return m+'m'+pad(ss)+'s';
    return ss+'s';
  }
  function stateText(s){
    if(s==='permanent')return '永久';
    if(s==='expired')return '已过期';
    return '生效中';
  }
  function setStat(id,v){
    var e=document.getElementById(id);
    if(e)e.textContent=(v===null||v===undefined)?'-':String(v);
  }
  function fail401(){
    token=null;
    localStorage.removeItem(TKEY);
    msg.className='msg err';
    msg.textContent='管理员令牌无效或已过期，正在跳转登录…';
    setTimeout(function(){location.href='/admin';},900);
  }
  function cell(tr,text,cls){
    var td=document.createElement('td');
    if(cls)td.className=cls;
    td.textContent=(text===null||text===undefined)?'':String(text);
    tr.appendChild(td);
    return td;
  }
  function badgeCell(tr,text,cls){
    var td=document.createElement('td');
    var b=document.createElement('span');
    b.className='badge '+cls;
    b.textContent=text;
    td.appendChild(b);
    tr.appendChild(td);
    return td;
  }
  function matches(it,q,state){
    if(state&&state!=='all'&&it.state!==state)return false;
    if(!q)return true;
    var ql=q.toLowerCase();
    var u=(it.username||'').toLowerCase();
    var r=(it.reason||'').toLowerCase();
    return u.indexOf(ql)>=0||r.indexOf(ql)>=0;
  }
  function render(){
    var q=elQ.value.trim();
    var state=elState.value;
    rowsEl.textContent='';
    var shown=0;
    for(var i=0;i<allItems.length;i++){
      var it=allItems[i];
      if(!matches(it,q,state))continue;
      var tr=document.createElement('tr');
      cell(tr,it.username,'mono');
      var rs=it.reason||'';
      var short=rs.length>60?(rs.substring(0,60)+'…'):rs;
      var rcell=cell(tr,short||'（未填写原因）','small');
      rcell.title=rs;
      cell(tr,fmtTime(it.bannedAt),'mono nowrap small');
      cell(tr,it.expiresAt?fmtTime(it.expiresAt):'永久','mono nowrap small');
      var sc=it.state==='active'?'ok':(it.state==='permanent'?'info':'warn');
      badgeCell(tr,stateText(it.state),sc);
      if(!it.userExists){
        badgeCell(tr,'账号已不存在','err');
      }else if(it.userCaseMismatch){
        badgeCell(tr,'大小写不一致','warn');
      }else{
        badgeCell(tr,'存在','ok');
      }
      rowsEl.appendChild(tr);
      shown++;
    }
    if(shown>0){
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    }else{
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
    }
    msg.className='msg';
    msg.textContent='匹配 '+shown+' 条 / 表内共 '+allItems.length+' 条（永久封禁亦计入生效）。';
  }
  function load(){
    msg.className='msg';
    msg.textContent='加载中…';
    fetch('/api/v1/admin/bansx',{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){msg.className='msg err';msg.textContent='加载失败：'+((j.error&&j.error.message)||'未知错误');return;}
      var d=j.data||{};
      setStat('s-total',d.total);
      setStat('s-active',d.active);
      setStat('s-expired',d.expired);
      setStat('s-permanent',d.permanent);
      allItems=(d.items)||[];
      render();
    }).catch(function(err){msg.className='msg err';msg.textContent='网络错误：'+err;});
  }
  function doExport(){
    var p=[];
    function add(k,v){if(v)p.push(encodeURIComponent(k)+'='+encodeURIComponent(v));}
    add('q',elQ.value.trim());
    add('state',elState.value);
    msg.className='msg';
    msg.textContent='正在生成 CSV…';
    var cd='';
    fetch('/api/v1/admin/bansx/export.csv?'+p.join('&'),{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      if(!r.ok){throw new Error('HTTP '+r.status);}
      cd=r.headers.get('Content-Disposition')||'';
      return r.blob();
    }).then(function(b){
      if(!b)return;
      var name='xyl-bans.csv';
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

  elQ.addEventListener('input',render);
  elState.addEventListener('change',render);
  document.getElementById('btn-refresh').addEventListener('click',load);
  document.getElementById('btn-export').addEventListener('click',doExport);
  load();
})();
""";
}
