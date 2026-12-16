// FeatureOnline.cs —— 面板功能：最近进服时间（近似活跃，**不是在线人数**）
//
// 为什么只能做"最近进服"而不能做"真实在线"：
//   Yggdrasil 的进服会话（serverId → profile）保存在 Yggdrasil.cs 的**私有字典**里，
//   TTL 只有 30 秒，且 hasJoined 命中时会 Remove 一次性消费掉。也就是说：
//     1) 从外部拿不到会话表的内容（私有字段，且本模块不允许改既有文件）；
//     2) 即便拿到，30 秒后会话就被清理，hasJoined 也只被调用一次，
//        因此"会话表里还有没有人"并不等于"玩家还开着客户端"。
//   所以本模块只记录"最近一次成功进服握手的时间"，用来判断谁最近还活着；
//   页面与接口的文案一律写"最近进服"，绝不写"在线人数"。
//
// 采集口径（OnRequest 观察者，每请求结束后调用，含 404）：
//   GET /api/yggdrasil/sessionserver/session/minecraft/hasJoined 且状态码 200
//     → 从 query 的 username 取玩家名，记 lastSeen[username] = now、hits[username]++。
//   POST .../join 返回 204 时 body 里的 selectedProfile UUID 在观察阶段**拿不到**
//   （正文已被 handler 读走），无法归到具体玩家，故该路径不记录。
//
// 内存与并发：
//   · 最多保留 1000 个用户名，超限按"最早记录"的先后淘汰（FIFO，O(1) 摊销）；
//   · 近 24 小时（实际 168 小时）按小时计数，定长桶数组，用小时号识别过期；
//   · 观察者绝不写响应、绝不抛异常：自身 try/catch 兜住，锁内只做 O(1) 更新。
//   · 全部数据只在内存里，进程重启即清零（不落盘，避免第三份状态）。
using System.Text;

namespace Xyl;

/// <summary>最近进服（近似活跃）功能模块（反射装配，无参构造）。</summary>
internal sealed class FeatureOnline : IFeature
{
    /// <summary>hasJoined 的完整路径（与 Yggdrasil.cs 的分发前缀一致）。</summary>
    private const string HasJoinedPath = "/api/yggdrasil/sessionserver/session/minecraft/hasJoined";

    /// <summary>最多记录的用户名数量，超出按最早记录淘汰。</summary>
    private const int MaxTracked = 1000;

    /// <summary>小时桶数量：168 = 7 天，接口最大可回溯 168 小时。</summary>
    private const int HourBuckets = 168;

    private const int HoursDefault = 24;
    private const int HoursMin = 1;
    private const int HoursMax = 168;

    /// <summary>接口 items 的最大条数。</summary>
    private const int ItemsMax = 200;

    /// <summary>单个用户名长度上限（超长直接忽略，防脏数据撑大内存）。</summary>
    private const int NameMaxLen = 64;

    private const long Sec5Min = 300;
    private const long Sec1Hour = 3600;
    private const long Sec24Hour = 86400;

    /// <summary>单个玩家的记录（引用类型，便于锁内就地更新）。</summary>
    private sealed class Seen
    {
        internal long LastSeenAt;
        internal int HitsToday;
        internal long DayKey;
    }

    private static readonly object Gate = new();

    /// <summary>用户名 → 记录。忽略大小写，避免 Steve/steve 各占一条。</summary>
    private static readonly Dictionary<string, Seen> Tracked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>首次记录顺序（只用于超限淘汰，重复用户名不会重复入队）。</summary>
    private static readonly Queue<string> Arrival = new();

    /// <summary>按小时桶累加的握手次数。</summary>
    private static readonly long[] HourHits = new long[HourBuckets];

    /// <summary>每个桶当前装的是哪个小时号（-1 = 空桶），用于识别并重置过期桶。</summary>
    private static readonly long[] HourStamp = CreateStamps();

    public string Id => "online";

    public string Title => "最近进服";

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/online", "最近进服");
        r.Page("/admin/online", BuildPage);
        r.Get("/api/v1/admin/online", OnlineApi);
        r.OnRequest(Observe);
    }

    private static long[] CreateStamps()
    {
        var arr = new long[HourBuckets];
        Array.Fill(arr, -1L);
        return arr;
    }

    // ------------------------------ 采集（观察者） ------------------------------

    /// <summary>
    /// 请求后置观察者。只处理"hasJoined 成功（200）"这一条路径，其余一律早退。
    /// 这里绝不能写响应、绝不能抛异常：外部已有 try/catch 兜底，自己再包一层。
    /// </summary>
    private static void Observe(HttpContext ctx, AppCtx app, long ms)
    {
        try
        {
            if (ctx.Response.StatusCode != 200) return;
            if (!string.Equals(ctx.Request.Method, "GET", StringComparison.OrdinalIgnoreCase)) return;
            if (!string.Equals(ctx.Request.Path.Value, HasJoinedPath, StringComparison.Ordinal)) return;

            var name = ctx.Request.Query["username"].ToString();
            if (name.Length == 0 || name.Length > NameMaxLen) return;

            Record(name, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        catch (Exception ex)
        {
            // 观察者出错只能自己咽下去，否则会污染已经被写好的响应
            try { Log.Warn("最近进服观察者异常: " + ex.Message); } catch { /* 日志也不可靠时彻底放弃 */ }
        }
    }

    /// <summary>记一次成功进服握手：更新最近时间与今日次数，并累加当前小时桶。</summary>
    private static void Record(string username, long now)
    {
        var hour = now / 3600;
        var idx = (int)(hour % HourBuckets);
        if (idx < 0) idx += HourBuckets;
        var day = LocalDayKey(now);

        lock (Gate)
        {
            if (Tracked.TryGetValue(username, out var seen))
            {
                seen.LastSeenAt = now;
                if (seen.DayKey != day)
                {
                    // 跨天：今日次数从 0 重新算
                    seen.DayKey = day;
                    seen.HitsToday = 0;
                }
                seen.HitsToday++;
            }
            else
            {
                if (Tracked.Count >= MaxTracked) EvictOldestLocked();
                Tracked[username] = new Seen { LastSeenAt = now, HitsToday = 1, DayKey = day };
                Arrival.Enqueue(username);
            }

            if (HourStamp[idx] != hour)
            {
                HourStamp[idx] = hour;
                HourHits[idx] = 0;
            }
            HourHits[idx]++;
        }
    }

    /// <summary>淘汰最早记录的一个用户名（队列里可能残留已被淘汰的名字，跳过即可）。</summary>
    private static void EvictOldestLocked()
    {
        while (Arrival.Count > 0)
        {
            var oldest = Arrival.Dequeue();
            if (Tracked.Remove(oldest)) return;
        }
    }

    /// <summary>本地时区的"天序号"，用于"今日握手次数"的跨天重置。</summary>
    private static long LocalDayKey(long unix)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().Date.Ticks / TimeSpan.TicksPerDay;
        }
        catch (ArgumentOutOfRangeException)
        {
            // 时间戳越界（脏数据/时钟异常）时退回 UTC 天序号，绝不因为一条脏数据抛异常
            return unix / 86400;
        }
    }

    /// <summary>锁内拷出一份玩家快照（用户名、最近进服时间、今日次数）。</summary>
    private static List<(string Name, long LastSeenAt, int HitsToday)> Snapshot(long now)
    {
        var today = LocalDayKey(now);
        lock (Gate)
        {
            var list = new List<(string Name, long LastSeenAt, int HitsToday)>(Tracked.Count);
            foreach (var kv in Tracked)
            {
                var hits = kv.Value.DayKey == today ? kv.Value.HitsToday : 0;
                list.Add((kv.Key, kv.Value.LastSeenAt, hits));
            }
            return list;
        }
    }

    /// <summary>锁内拷出近 hours 小时的每小时握手次数（旧 → 新）。</summary>
    private static List<(long HourStart, int Hits)> HourSeries(long now, int hours)
    {
        var currentHour = now / 3600;
        var list = new List<(long HourStart, int Hits)>(hours);
        lock (Gate)
        {
            for (var i = hours - 1; i >= 0; i--)
            {
                var hour = currentHour - i;
                var idx = (int)(hour % HourBuckets);
                if (idx < 0) idx += HourBuckets;
                var hits = HourStamp[idx] == hour ? (int)HourHits[idx] : 0;
                list.Add((hour * 3600, hits));
            }
        }
        return list;
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/online?hours=24
    /// 字段名一律用 lastSeenAt（最近进服时间），绝不出现 onlineAt 之类会误读成"在线"的名字。
    /// </summary>
    private static async Task OnlineApi(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hours = ClampHours(ctx.Request.Query["hours"].ToString());

        var snapshot = Snapshot(now);

        var last5m = 0;
        var last1h = 0;
        var last24h = 0;
        foreach (var s in snapshot)
        {
            var age = now - s.LastSeenAt;
            if (age < 0) age = 0;               // 时钟回拨时按"刚刚"处理
            if (age <= Sec5Min) last5m++;
            if (age <= Sec1Hour) last1h++;
            if (age <= Sec24Hour) last24h++;
        }

        // 令牌标记：来自账号库的 Online（= 有活跃登录令牌），不是"客户端在线"
        var tokenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var u in app.Accounts.ListUsers())
            {
                if (u.Online) tokenNames.Add(u.Username);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("最近进服：读取账号列表失败（hasToken 一律按 false 输出）: " + ex.Message);
        }

        var items = snapshot
            .OrderByDescending(s => s.LastSeenAt)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .Take(ItemsMax)
            .Select(s =>
            {
                var age = now - s.LastSeenAt;
                if (age < 0) age = 0;
                return new
                {
                    username = s.Name,
                    lastSeenAt = s.LastSeenAt,
                    ageSec = age,
                    hitsToday = s.HitsToday,
                    hasToken = tokenNames.Contains(s.Name),
                };
            })
            .ToArray();

        var series = HourSeries(now, hours)
            .Select(h => new
            {
                hour = HourLabel(h.HourStart),
                hourStart = h.HourStart,
                hits = h.Hits,
            })
            .ToArray();

        var data = new
        {
            now,
            hours,
            counts = new
            {
                last5m,
                last1h,
                last24h,
                tracked = snapshot.Count,
            },
            series,
            items,
        };
        await Resp.Json(ctx, 200, Json.Ok(data));
    }

    /// <summary>hours 解析：非数字回落 24；越界夹到 [1,168]（不报错，响应里回显生效值）。</summary>
    private static int ClampHours(string? raw)
    {
        if (!int.TryParse((raw ?? "").Trim(), out var v)) return HoursDefault;
        if (v < HoursMin) return HoursMin;
        if (v > HoursMax) return HoursMax;
        return v;
    }

    /// <summary>小时起点 unix → 本地时间 "yyyy-MM-ddTHH"（与页面横轴一致）。</summary>
    private static string HourLabel(long hourStart)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(hourStart).ToLocalTime().ToString("yyyy-MM-ddTHH");
        }
        catch (ArgumentOutOfRangeException)
        {
            return "-";
        }
    }

    // ------------------------------ 页面 ------------------------------

    private static string BuildPage(AppCtx app)
    {
        var body = new StringBuilder(4096);
        if (!app.Admin.Enabled)
        {
            body.Append("<div class=\"card\"><div class=\"flex small\">")
                .Append("<span class=\"badge err\">管理台未启用</span>")
                .Append("<span class=\"grow muted\">")
                .Append(Shell.Esc("server.json 未配置 adminPassword，本页的数据接口一律返回 401。"))
                .Append("</span></div></div>");
        }
        body.Append(Body);
        return Shell.Admin("最近进服", "/admin/online", body.ToString(), head: Head, script: Script);
    }

    /// <summary>页面私有样式：只补图表容器与提示文字，绝不改共享的 panel.css。</summary>
    private const string Head = """
        <style>
        .muted{color:#656d76}
        .chart{width:100%}
        .chart svg{display:block;width:100%;height:auto}
        .note{color:#656d76;font-size:12px;line-height:1.7;margin:0 0 12px}
        .note strong{color:#24292f}
        </style>
        """;

    /// <summary>页面主体：静态骨架，所有数字与图形都由脚本填（页面本身不含任何玩家数据）。</summary>
    private const string Body = """
        <div class="toolbar">
          <span class="small muted">统计口径</span>
          <span class="badge info">Yggdrasil hasJoined 握手（成功 200）</span>
          <button id="btnRefresh" type="button">刷新</button>
          <span class="grow"></span>
          <span class="small muted" id="tickInfo">等待首次加载…</span>
        </div>

        <div id="msg" class="msg"></div>

        <p class="note">
          本页统计的是<strong>最近一次进服时间</strong>（Yggdrasil hasJoined 握手）。它不等于在线人数：
          玩家关掉客户端后令牌仍然有效，<span class="mono">/status</span> 页里的“在线”是“有活跃令牌的账号数”，同样会偏高。
        </p>

        <div class="grid">
          <div class="stat">
            <div class="k">近 5 分钟有进服握手</div>
            <div class="v" id="stLast5m">-</div>
            <div class="sub">按玩家名去重</div>
          </div>
          <div class="stat">
            <div class="k">近 1 小时有进服握手</div>
            <div class="v" id="stLast1h">-</div>
            <div class="sub">按玩家名去重</div>
          </div>
          <div class="stat">
            <div class="k">近 24 小时有进服握手</div>
            <div class="v" id="stLast24h">-</div>
            <div class="sub">按玩家名去重</div>
          </div>
          <div class="stat">
            <div class="k">有记录的总人数</div>
            <div class="v" id="stTracked">-</div>
            <div class="sub">进程启动以来，最多 1000 人</div>
          </div>
        </div>

        <div class="card mt">
          <h2>近 24 小时每小时进服握手次数</h2>
          <div class="chart" id="barHost"></div>
          <div class="small muted mt" id="barInfo">-</div>
        </div>

        <div class="card">
          <h2>最近进服明细</h2>
          <div class="table-wrap">
            <table class="zebra">
              <thead>
                <tr>
                  <th class="nowrap">玩家名</th>
                  <th class="nowrap">最近进服时间</th>
                  <th class="nowrap right">距今多久</th>
                  <th class="right">今日握手次数</th>
                  <th>有活跃令牌（不是在线）</th>
                </tr>
              </thead>
              <tbody id="rows"></tbody>
            </table>
          </div>
          <div class="small muted mt">
            按最近进服时间新 → 旧，最多展示 200 条。“有活跃令牌”只表示账号库里还有未过期的登录令牌，
            与客户端是否开着无关，因此不能当作在线人数使用。数据仅在内存中，服务重启即清零。
          </div>
        </div>
        """;

    /// <summary>页面脚本（ES5，无外部依赖，全部 createElement/textContent，无 innerHTML）。</summary>
    private const string Script = """
        (function () {
            'use strict';

            var TOKEN_KEY = 'xyl_admin';
            var NS = 'http://www.w3.org/2000/svg';
            var HOURS = 24;
            var GEO = { W: 720, H: 220, padL: 40, padR: 16, padT: 24, padB: 34 };

            var busy = false;

            function el(id) {
                return document.getElementById(id);
            }

            function pad2(n) {
                return n < 10 ? '0' + n : '' + n;
            }

            function setText(id, value) {
                var node = el(id);
                if (!node) return;
                if (value === null || value === undefined || value === '') {
                    node.textContent = '-';
                } else {
                    node.textContent = String(value);
                }
            }

            function fmtNum(value) {
                if (value === null || value === undefined) return '-';
                var n = Number(value);
                if (isNaN(n)) return '-';
                return String(Math.round(n));
            }

            function fmtFull(unix) {
                if (!unix) return '-';
                var d = new Date(unix * 1000);
                return d.getFullYear() + '-' + pad2(d.getMonth() + 1) + '-' + pad2(d.getDate()) +
                    ' ' + pad2(d.getHours()) + ':' + pad2(d.getMinutes()) + ':' + pad2(d.getSeconds());
            }

            function fmtClock(unix) {
                if (!unix) return '-';
                var d = new Date(unix * 1000);
                return pad2(d.getHours()) + ':' + pad2(d.getMinutes()) + ':' + pad2(d.getSeconds());
            }

            /* 与 Shell.Duration 同一格式：1d02h03m04s / 2h03m04s / 3m04s / 4s */
            function fmtDuration(sec) {
                var t = Number(sec);
                if (!isFinite(t) || t < 0) t = 0;
                t = Math.floor(t);
                var d = Math.floor(t / 86400);
                var h = Math.floor(t % 86400 / 3600);
                var m = Math.floor(t % 3600 / 60);
                var s = t % 60;
                if (d > 0) return d + 'd' + pad2(h) + 'h' + pad2(m) + 'm' + pad2(s) + 's';
                if (h > 0) return h + 'h' + pad2(m) + 'm' + pad2(s) + 's';
                if (m > 0) return m + 'm' + pad2(s) + 's';
                return s + 's';
            }

            function showMsg(cls, text) {
                var box = el('msg');
                if (!box) return;
                box.className = cls ? 'msg ' + cls : 'msg';
                box.textContent = text || '';
            }

            function clearMsg() {
                showMsg('', '');
            }

            function errText(j) {
                if (j && j.error && j.error.message) return String(j.error.message);
                return '未知错误';
            }

            function readToken() {
                try {
                    return localStorage.getItem(TOKEN_KEY);
                } catch (e) {
                    return null;
                }
            }

            function headers() {
                var t = readToken();
                return t ? { 'Authorization': 'Bearer ' + t } : {};
            }

            function handle401() {
                try {
                    localStorage.removeItem(TOKEN_KEY);
                } catch (e) {
                    /* 忽略：localStorage 不可用时只影响自动重登 */
                }
                showMsg('err', '管理员令牌无效或已过期：请到 /admin 页重新登录后再刷新本页。');
            }

            /* ------------------------------ SVG 基础 ------------------------------ */

            function svgNode(name, attrs) {
                var node = document.createElementNS(NS, name);
                if (attrs) {
                    for (var k in attrs) {
                        if (Object.prototype.hasOwnProperty.call(attrs, k)) {
                            node.setAttribute(k, String(attrs[k]));
                        }
                    }
                }
                return node;
            }

            function svgText(x, y, anchor, size, fill, text) {
                var t = svgNode('text', {
                    x: x,
                    y: y,
                    'text-anchor': anchor,
                    'font-size': size,
                    fill: fill
                });
                t.textContent = text;
                return t;
            }

            function niceStep(raw) {
                if (!(raw > 0)) return 1;
                var mag = Math.pow(10, Math.floor(Math.log(raw) / Math.LN10));
                var cand = [1, 2, 3, 4, 5, 6, 8, 10];
                for (var i = 0; i < cand.length; i++) {
                    if (cand[i] * mag >= raw - 1e-9) return cand[i] * mag;
                }
                return 10 * mag;
            }

            function niceMax(v) {
                if (!(v > 0)) return 4;
                var step = niceStep(v / 4);
                if (step < 1) step = 1;
                return step * 4;
            }

            function showEmpty(host, text) {
                host.textContent = '';
                var box = document.createElement('div');
                box.className = 'empty';
                box.textContent = text;
                host.appendChild(box);
            }

            /* ------------------------------ 柱状图：每小时握手次数 ------------------------------ */

            function drawBars(host, list) {
                host.textContent = '';
                var svg = svgNode('svg', { viewBox: '0 0 ' + GEO.W + ' ' + GEO.H });
                host.appendChild(svg);

                var box = {
                    x: GEO.padL,
                    y: GEO.padT,
                    w: GEO.W - GEO.padL - GEO.padR,
                    h: GEO.H - GEO.padT - GEO.padB
                };
                var n = list.length;
                var i, v, max = 0;

                for (i = 0; i < n; i++) {
                    v = Number(list[i].hits) || 0;
                    if (v > max) max = v;
                }
                var axisMax = niceMax(max);

                for (i = 0; i <= 4; i++) {
                    var y = box.y + box.h - box.h * i / 4;
                    svg.appendChild(svgNode('line', {
                        x1: box.x,
                        y1: y,
                        x2: box.x + box.w,
                        y2: y,
                        stroke: i === 0 ? '#d0d7de' : '#eaeef2',
                        'stroke-width': 1
                    }));
                    svg.appendChild(svgText(box.x - 8, y + 3, 'end', 10, '#656d76',
                        String(Math.round(axisMax * i / 4))));
                }

                var slot = box.w / n;
                var barW = slot * 0.66;
                if (barW < 1) barW = 1;

                /* 横轴：只标每 3 小时的刻度，避免 24 个标签互相压住 */
                var step = 1;
                if (n > 12) step = 3;
                for (i = 0; i < n; i += step) {
                    var label = String(list[i].hour || '');
                    if (label.length >= 13) label = label.slice(11);
                    svg.appendChild(svgText(box.x + slot * (i + 0.5), box.y + box.h + 16, 'middle', 10,
                        '#656d76', label));
                }

                for (i = 0; i < n; i++) {
                    v = Number(list[i].hits) || 0;
                    if (v <= 0) continue;
                    var h = v / axisMax * box.h;
                    svg.appendChild(svgNode('rect', {
                        x: box.x + slot * i + (slot - barW) / 2,
                        y: box.y + box.h - h,
                        width: barW,
                        height: h,
                        rx: 2,
                        fill: '#1f6feb',
                        'fill-opacity': 0.85
                    }));
                }

                svg.appendChild(svgText(box.x + box.w, box.y + 10, 'end', 10, '#656d76',
                    '纵轴：该小时内成功握手次数 / 峰值 ' + max));
            }

            /* ------------------------------ 明细表 ------------------------------ */

            function appendCell(row, text, cls) {
                var td = document.createElement('td');
                if (cls) td.className = cls;
                if (text === null || text === undefined || text === '') {
                    td.textContent = '-';
                } else {
                    td.textContent = String(text);
                }
                row.appendChild(td);
            }

            function appendTokenBadge(row, hasToken) {
                var td = document.createElement('td');
                var span = document.createElement('span');
                if (hasToken === true) {
                    span.className = 'badge info';
                    span.textContent = '有令牌';
                } else {
                    span.className = 'badge';
                    span.textContent = '无令牌';
                }
                td.appendChild(span);
                row.appendChild(td);
            }

            function renderTable(list) {
                var body = el('rows');
                if (!body) return;
                body.textContent = '';

                if (!list || list.length === 0) {
                    var tr0 = document.createElement('tr');
                    var td0 = document.createElement('td');
                    td0.className = 'empty';
                    td0.colSpan = 5;
                    td0.textContent = '暂无进服记录：本进程启动以来还没有成功的 hasJoined 握手。';
                    tr0.appendChild(td0);
                    body.appendChild(tr0);
                    return;
                }

                for (var i = 0; i < list.length; i++) {
                    var item = list[i] || {};
                    var row = document.createElement('tr');
                    appendCell(row, item.username, 'mono');
                    appendCell(row, fmtFull(item.lastSeenAt), 'mono nowrap');
                    appendCell(row, fmtDuration(item.ageSec), 'mono nowrap right');
                    appendCell(row, fmtNum(item.hitsToday), 'mono right');
                    appendTokenBadge(row, item.hasToken);
                    body.appendChild(row);
                }
            }

            /* ------------------------------ 渲染 ------------------------------ */

            function render(d) {
                var counts = d.counts || {};
                setText('stLast5m', fmtNum(counts.last5m));
                setText('stLast1h', fmtNum(counts.last1h));
                setText('stLast24h', fmtNum(counts.last24h));
                setText('stTracked', fmtNum(counts.tracked));

                var series = d.series || [];
                var items = d.items || [];
                var host = el('barHost');

                if (Number(counts.tracked) > 0) {
                    drawBars(host, series);
                } else if (host) {
                    showEmpty(host, '暂无进服握手数据');
                }

                var total = 0, peak = 0, i, v;
                for (i = 0; i < series.length; i++) {
                    v = Number(series[i].hits) || 0;
                    total += v;
                    if (v > peak) peak = v;
                }
                setText('barInfo', '统计区间近 ' + d.hours + ' 小时 · 合计 ' + total +
                    ' 次握手 · 单小时峰值 ' + peak + ' 次');

                renderTable(items);
            }

            /* ------------------------------ 取数 ------------------------------ */

            function load() {
                if (busy) return;
                if (!readToken()) {
                    showMsg('err', '尚未登录管理台：请先打开 /admin 完成管理员登录，再回到本页刷新。');
                    setText('tickInfo', '未登录');
                    return;
                }

                busy = true;
                fetch('/api/v1/admin/online?hours=' + HOURS, { headers: headers(), cache: 'no-store' })
                    .then(function (r) {
                        if (r.status === 401) {
                            handle401();
                            return null;
                        }
                        return r.json();
                    })
                    .then(function (j) {
                        if (!j) return;
                        if (!j.ok || !j.data) {
                            showMsg('err', '加载失败：' + errText(j));
                            setText('tickInfo', '加载失败');
                            return;
                        }
                        clearMsg();
                        render(j.data);
                        setText('tickInfo', '已更新 ' + fmtClock(j.data.now));
                    })
                    .catch(function (err) {
                        showMsg('err', '请求失败（网络中断或服务端异常）：' + err);
                        setText('tickInfo', '请求失败');
                    })
                    .then(function () {
                        busy = false;
                    });
            }

            function boot() {
                var refresh = el('btnRefresh');
                if (refresh) {
                    refresh.onclick = function () {
                        load();
                    };
                }
                load();
            }

            boot();
        })();
        """;
}
