// FeatureGrowth.cs —— 面板功能：用户增长曲线（按天聚合的账号增长统计）
// 路由：
//   GET /admin/growth          页面（Shell.Admin 外壳 + 管理台导航项）
//   GET /api/v1/admin/growth   按天聚合的增长数据（需管理员 Bearer）
//
// 设计：
//   · 数据源只有 Accounts.ListUsers()：不新增任何计数器、不落盘，每次请求现算，
//     因此不会出现"统计表与真实账号库不一致"的第三份状态；
//   · 按服务器本地时区切天（与 Shell.Time 的展示口径一致），series 覆盖完整区间，无新增补 0；
//   · 图表是手写内联 SVG（服务端只给数据，浏览器用 createElementNS 拼节点），
//     不引用任何外部库/字体/图片，离线可用；
//   · 页面 HTML 在未登录时也能取到，所以骨架里不放任何真实数据，
//     一律由脚本带管理员 Bearer 调接口后再填（与用户管理页同一套做法）。
using System.Text;

namespace Xyl;

internal sealed class FeatureGrowth : IFeature
{
    /// <summary>days 缺省值（与页面默认区间一致）。</summary>
    private const int DaysDefault = 30;

    /// <summary>days 允许的最小/最大值（契约：7-365）。</summary>
    private const int DaysMin = 7;
    private const int DaysMax = 365;

    public string Id => "growth";

    public string Title => "用户增长";

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/growth", "用户增长");
        r.Page("/admin/growth", BuildPage);
        r.Get("/api/v1/admin/growth", Growth);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// 按天聚合的账号增长。days 越界时夹到 [7,365]（不报错），响应里的 days 回显生效值。
    /// </summary>
    private static async Task Growth(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var days = ClampDays(ctx.Request.Query["days"].ToString());
        var users = app.Accounts.ListUsers();

        // 以"今天（本地时区零点）"为右端点向左取 days 天，series 顺序为旧 → 新
        var today = DateTime.Today;
        var start = today.AddDays(-(days - 1));
        var sevenAgo = today.AddDays(-6);
        var thirtyAgo = today.AddDays(-29);

        var added = new int[days];
        var carry = 0;              // 区间之前就已存在、但窗口内不显示为"新增"的账号数
        var todayAdded = 0;
        var last7 = 0;
        var last30 = 0;
        var firstCreated = 0L;      // 最早的可解析创建时间；0 表示没有可用时间戳

        foreach (var u in users)
        {
            // CreatedAt == 0（以及时间戳越界到 DateTime 表示范围外）说明账号是历史遗留或数据脏了：
            // 无法定位到具体哪一天，统一计入窗口最早一天，保证 cumulative 总和仍等于账号总数。
            var day = LocalDay(u.CreatedAt);
            if (day is null)
            {
                added[0]++;
                continue;
            }
            if (firstCreated == 0 || u.CreatedAt < firstCreated) firstCreated = u.CreatedAt;

            var d = day.Value;
            // 未来时间（时钟回拨/脏数据）先夹到今天，保证各处口径一致
            if (d > today) d = today;

            // 近 7 / 近 30 天与今日新增是固定口径，与 days 区间无关：
            // 必须放在"早于区间"的判断之前，否则 days=7 时 last30 会被窗口截断成 7 天。
            if (d >= sevenAgo) last7++;
            if (d >= thirtyAgo) last30++;
            if (d == today) todayAdded++;

            if (d < start)
            {
                // 早于统计区间：不进 added，只进累计基数
                carry++;
                continue;
            }

            var idx = (d - start).Days;
            if (idx < 0) idx = 0;
            if (idx >= days) idx = days - 1;
            added[idx]++;
        }

        var series = new List<object>(days);
        var cumulative = carry;
        for (var i = 0; i < days; i++)
        {
            cumulative += added[i];
            series.Add(new
            {
                date = start.AddDays(i).ToString("yyyy-MM-dd"),
                added = added[i],
                cumulative
            });
        }

        var online = 0;
        foreach (var u in users) if (u.Online) online++;

        var data = new
        {
            days,
            total = users.Count,
            todayAdded,
            last7,
            last30,
            online,
            series = series.ToArray(),
            firstCreatedAt = firstCreated == 0 ? (long?)null : firstCreated
        };
        await Resp.Json(ctx, 200, Json.Ok(data));
    }

    /// <summary>
    /// days 解析：非数字回落缺省 30；小于 7 抬到 7；大于 365 压到 365。
    /// 选择"夹取"而不是 400，是为了 days 切换/手改 URL 时页面永远能出图，同时回显生效值。
    /// </summary>
    private static int ClampDays(string? raw)
    {
        if (!int.TryParse((raw ?? "").Trim(), out var v)) return DaysDefault;
        if (v < DaysMin) return DaysMin;
        if (v > DaysMax) return DaysMax;
        return v;
    }

    /// <summary>
    /// unix 秒 → 本地日期（零点）。unix &lt;= 0 或超出自 0001-9999 可表示范围时返回 null，
    /// 由调用方按"无创建时间"处理，绝不因为一条脏数据让整个接口 500。
    /// </summary>
    private static DateTime? LocalDay(long unix)
    {
        if (unix <= 0) return null;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().Date;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 页面外壳。管理台未启用时给出明确提示（数据接口会一律 401）。
    /// 这里只有静态骨架，不含任何账号数据。
    /// </summary>
    private static string BuildPage(AppCtx app)
    {
        var enabled = app.Admin.Enabled;

        var body = new StringBuilder(8192);
        if (!enabled)
        {
            body.Append("<div class=\"card\"><div class=\"flex small\">")
                .Append("<span class=\"badge err\">管理台未启用</span>")
                .Append("<span class=\"grow\" style=\"color:#656d76\">")
                .Append(Shell.Esc("server.json 未配置 adminPassword，本页的数据接口一律返回 401。"))
                .Append("</span></div></div>");
        }
        body.Append(Body);
        return Shell.Admin("用户增长", "/admin/growth", body.ToString(), head: Head, script: Script);
    }

    /// <summary>页面私有样式：只补图表容器与 .muted，绝不改共享的 panel.css。</summary>
    private const string Head = """
        <style>
        .chart{width:100%}
        .chart svg{display:block;width:100%;height:auto}
        .muted{color:#656d76}
        #ranges{display:inline-flex;gap:6px;flex-wrap:wrap}
        #ranges .pill{font:inherit;font-size:12px}
        </style>
        """;

    /// <summary>页面主体（静态骨架：所有数字/图形都由下面的脚本填充）。</summary>
    private const string Body = """
        <div class="toolbar">
          <span class="small muted">统计区间</span>
          <span id="ranges"></span>
          <button id="btnRefresh" type="button">刷新</button>
          <span class="grow"></span>
          <span class="small muted" id="tickInfo">等待首次加载…</span>
        </div>

        <div id="msg" class="msg"></div>

        <p class="small muted" style="margin:0 0 12px">
          在线 = 有活跃令牌的账号数；玩家关客户端不会吊销令牌，因此可能偏高。
        </p>

        <div class="grid">
          <div class="stat">
            <div class="k">总账号数</div>
            <div class="v" id="stTotal">-</div>
            <div class="sub" id="stFirst">最早账号：-</div>
          </div>
          <div class="stat">
            <div class="k">今日新增</div>
            <div class="v" id="stToday">-</div>
            <div class="sub">按本地时区切天</div>
          </div>
          <div class="stat">
            <div class="k">近 7 天新增</div>
            <div class="v" id="stLast7">-</div>
            <div class="sub">含今天，共 7 个自然日</div>
          </div>
          <div class="stat">
            <div class="k">近 30 天新增</div>
            <div class="v" id="stLast30">-</div>
            <div class="sub">含今天，共 30 个自然日</div>
          </div>
          <div class="stat">
            <div class="k">在线（有活跃令牌）</div>
            <div class="v" id="stOnline">-</div>
            <div class="sub">账号数，不是令牌数</div>
          </div>
        </div>

        <div class="card mt">
          <h2>每日新增（柱状图）</h2>
          <div class="chart" id="barHost"></div>
          <div class="small muted mt" id="barInfo">-</div>
          <div class="small muted">无创建时间（CreatedAt=0）的历史账号无法归日，统一计入区间第一天，因此首日柱子可能偏高。</div>
        </div>

        <div class="card">
          <h2>累计账号数（曲线）</h2>
          <div class="chart" id="lineHost"></div>
          <div class="small muted mt" id="lineInfo">-</div>
        </div>

        <div class="card">
          <h2>每日明细</h2>
          <div class="table-wrap">
            <table class="zebra">
              <thead>
                <tr>
                  <th class="nowrap">日期</th>
                  <th class="right">当日新增</th>
                  <th class="right">累计账号数</th>
                </tr>
              </thead>
              <tbody id="rows"></tbody>
            </table>
          </div>
          <div class="small muted mt">按日期倒序排列；累计账号数 = 该日结束时的账号总数。</div>
        </div>
        """;

    /// <summary>页面脚本（ES5 语法，无外部依赖，无 innerHTML）。</summary>
    private const string Script = """
        (function () {
            'use strict';

            var TOKEN_KEY = 'xyl_admin';
            var NS = 'http://www.w3.org/2000/svg';
            var RANGES = [7, 14, 30, 90];
            var GEO = { W: 720, H: 240, padL: 46, padR: 18, padT: 28, padB: 36 };

            var days = 30;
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

            function fmtNum(value, digits) {
                if (value === null || value === undefined) return '-';
                var n = Number(value);
                if (isNaN(n)) return '-';
                var p = Math.pow(10, digits || 0);
                return String(Math.round(n * p) / p);
            }

            function fmtFull(unix) {
                if (!unix) return '-';
                var d = new Date(unix * 1000);
                return d.getFullYear() + '-' + pad2(d.getMonth() + 1) + '-' + pad2(d.getDate()) +
                    ' ' + pad2(d.getHours()) + ':' + pad2(d.getMinutes());
            }

            function fmtClock(unix) {
                if (!unix) return '-';
                var d = new Date(unix * 1000);
                return pad2(d.getHours()) + ':' + pad2(d.getMinutes()) + ':' + pad2(d.getSeconds());
            }

            /* ------------------------------ 消息 ------------------------------ */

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

            /* 刻度步长取整档（1/2/3/4/5/6/8×10^n），宁可略高于峰值，也绝不截断柱子 */
            function niceStep(raw) {
                if (!(raw > 0)) return 1;
                var mag = Math.pow(10, Math.floor(Math.log(raw) / Math.LN10));
                var cand = [1, 2, 3, 4, 5, 6, 8, 10];
                for (var i = 0; i < cand.length; i++) {
                    if (cand[i] * mag >= raw - 1e-9) return cand[i] * mag;
                }
                return 10 * mag;
            }

            /* 4 段刻度：账号数是整数，步长也夹到 >=1，保证刻度标签都是整数 */
            function niceMax(v) {
                if (!(v > 0)) return 4;
                var step = niceStep(v / 4);
                if (step < 1) step = 1;
                return step * 4;
            }

            function newChart(host) {
                host.textContent = '';
                var svg = svgNode('svg', { viewBox: '0 0 ' + GEO.W + ' ' + GEO.H });
                host.appendChild(svg);
                return svg;
            }

            function plotBox() {
                return {
                    x: GEO.padL,
                    y: GEO.padT,
                    w: GEO.W - GEO.padL - GEO.padR,
                    h: GEO.H - GEO.padT - GEO.padB
                };
            }

            function drawAxes(svg, box, axisMax) {
                for (var i = 0; i <= 4; i++) {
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
            }

            function drawDateLabels(svg, box, list) {
                var n = list.length;
                if (n === 0) return;
                var slot = box.w / n;
                var step = Math.ceil(n / 8);
                var i;
                for (i = 0; i < n; i += step) addDateLabel(svg, box, list, i, slot);
                if ((n - 1) % step !== 0) addDateLabel(svg, box, list, n - 1, slot);
            }

            function addDateLabel(svg, box, list, i, slot) {
                var d = String(list[i].date || '');
                svg.appendChild(svgText(box.x + slot * (i + 0.5), box.y + box.h + 16, 'middle', 10,
                    '#656d76', d.length >= 10 ? d.slice(5) : d));
            }

            function showEmpty(host, text) {
                host.textContent = '';
                var box = document.createElement('div');
                box.className = 'empty';
                box.textContent = text;
                host.appendChild(box);
            }

            /* ------------------------------ 柱状图：每日新增 ------------------------------ */

            function drawBars(host, list) {
                var svg = newChart(host);
                var box = plotBox();
                var n = list.length;
                var i, v, max = 0;

                for (i = 0; i < n; i++) {
                    v = Number(list[i].added) || 0;
                    if (v > max) max = v;
                }

                var axisMax = niceMax(max);
                drawAxes(svg, box, axisMax);
                drawDateLabels(svg, box, list);

                var slot = box.w / n;
                var barW = slot * 0.66;
                if (barW < 1) barW = 1;

                var peakIdx = -1;
                for (i = 0; i < n; i++) {
                    v = Number(list[i].added) || 0;
                    if (v > 0 && v === max && peakIdx < 0) peakIdx = i;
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

                var lastIdx = n - 1;
                var lastVal = Number(list[lastIdx].added) || 0;
                var sameNode = peakIdx === lastIdx;

                /* 最大值标注 */
                if (peakIdx >= 0) {
                    var px = box.x + slot * (peakIdx + 0.5);
                    var py = box.y + box.h - (max / axisMax * box.h) - 8;
                    if (py < box.y + 10) py = box.y + 10;
                    svg.appendChild(svgText(px, py, sameNode ? 'end' : 'middle', 11, '#24292f',
                        sameNode ? '峰值/末值 ' + max : '峰值 ' + max));
                }

                /* 末值标注（峰值恰好是最后一天时与峰值标注重合，只画一个） */
                if (!sameNode) {
                    var ly = box.y + box.h - (lastVal / axisMax * box.h) - 8;
                    if (ly < box.y + 10) ly = box.y + 10;
                    svg.appendChild(svgText(box.x + box.w, ly, 'end', 11, '#1f6feb',
                        '末值 ' + lastVal));
                }
            }

            /* ------------------------------ 折线图：累计账号数 ------------------------------ */

            function drawLine(host, list) {
                var svg = newChart(host);
                var box = plotBox();
                var n = list.length;
                var i, v, max = 0;

                for (i = 0; i < n; i++) {
                    v = Number(list[i].cumulative) || 0;
                    if (v > max) max = v;
                }

                var axisMax = niceMax(max);
                drawAxes(svg, box, axisMax);
                drawDateLabels(svg, box, list);

                var slot = box.w / n;
                var pts = [];
                var ys = [];
                for (i = 0; i < n; i++) {
                    v = Number(list[i].cumulative) || 0;
                    var x = box.x + slot * (i + 0.5);
                    var y = box.y + box.h - (v / axisMax * box.h);
                    pts.push(x + ',' + y);
                    ys.push({ x: x, y: y, v: v });
                }

                /* 折线下方淡色面积，便于看出增长量级 */
                var area = pts.slice();
                area.push(String(box.x + box.w) + ',' + String(box.y + box.h));
                area.push(String(box.x) + ',' + String(box.y + box.h));
                svg.appendChild(svgNode('polygon', {
                    points: area.join(' '),
                    fill: '#1f6feb',
                    'fill-opacity': 0.1,
                    stroke: 'none'
                }));

                svg.appendChild(svgNode('polyline', {
                    points: pts.join(' '),
                    fill: 'none',
                    stroke: '#1f6feb',
                    'stroke-width': 2,
                    'stroke-linejoin': 'round'
                }));

                svg.appendChild(svgNode('circle', {
                    cx: ys[n - 1].x,
                    cy: ys[n - 1].y,
                    r: 3,
                    fill: '#1f6feb'
                }));

                /* 首末值标注：始终画在曲线外侧，避免压住线本身 */
                var above = 8;
                var firstY = ys[0].y - above;
                if (firstY < box.y + 10) firstY = ys[0].y + 14;
                svg.appendChild(svgText(ys[0].x + 2, firstY, 'start', 11, '#656d76',
                    '起始 ' + ys[0].v));

                var lastY = ys[n - 1].y - above;
                if (lastY < box.y + 10) lastY = ys[n - 1].y + 14;
                svg.appendChild(svgText(ys[n - 1].x, lastY, 'end', 11, '#1f6feb',
                    '末值 ' + ys[n - 1].v));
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

            function renderTable(list, isEmpty) {
                var body = el('rows');
                if (!body) return;
                body.textContent = '';

                if (isEmpty || !list || list.length === 0) {
                    var tr0 = document.createElement('tr');
                    var td0 = document.createElement('td');
                    td0.className = 'empty';
                    td0.colSpan = 3;
                    td0.textContent = '暂无数据';
                    tr0.appendChild(td0);
                    body.appendChild(tr0);
                    return;
                }

                for (var i = list.length - 1; i >= 0; i--) {
                    var item = list[i] || {};
                    var row = document.createElement('tr');
                    appendCell(row, item.date, 'mono nowrap');
                    appendCell(row, fmtNum(item.added, 0), 'right mono');
                    appendCell(row, fmtNum(item.cumulative, 0), 'right mono');
                    body.appendChild(row);
                }
            }

            /* ------------------------------ 渲染 ------------------------------ */

            function render(d) {
                setText('stTotal', fmtNum(d.total, 0));
                setText('stToday', fmtNum(d.todayAdded, 0));
                setText('stLast7', fmtNum(d.last7, 0));
                setText('stLast30', fmtNum(d.last30, 0));
                setText('stOnline', fmtNum(d.online, 0));
                setText('stFirst', d.firstCreatedAt
                    ? '最早账号：' + fmtFull(d.firstCreatedAt)
                    : '最早账号：无可用创建时间');

                var list = d.series || [];
                var barHost = el('barHost');
                var lineHost = el('lineHost');

                if (list.length === 0 || !(Number(d.total) > 0)) {
                    if (barHost) showEmpty(barHost, '暂无账号数据');
                    if (lineHost) showEmpty(lineHost, '暂无账号数据');
                    renderTable([], true);
                    setText('barInfo', '区间内无数据');
                    setText('lineInfo', '区间内无数据');
                    return;
                }

                drawBars(barHost, list);
                drawLine(lineHost, list);
                renderTable(list, false);

                var i, sum = 0, peak = 0, v;
                for (i = 0; i < list.length; i++) {
                    v = Number(list[i].added) || 0;
                    sum += v;
                    if (v > peak) peak = v;
                }
                setText('barInfo', '区间 ' + d.days + ' 天 · 合计新增 ' + sum + ' 人 · 日均 ' +
                    fmtNum(sum / list.length, 1) + ' 人/天 · 单日峰值 ' + peak + ' 人/天');
                setText('lineInfo', '累计账号数由 ' + fmtNum(list[0].cumulative, 0) + ' 增至 ' +
                    fmtNum(list[list.length - 1].cumulative, 0) +
                    '（区间之前的存量账号计入起点，无创建时间的账号计入最早一天）');
            }

            /* ------------------------------ 取数 ------------------------------ */

            function load() {
                if (busy) return;
                var token = readToken();
                if (!token) {
                    showMsg('err', '尚未登录管理台：请先打开 /admin 完成管理员登录，再回到本页刷新。');
                    setText('tickInfo', '未登录');
                    return;
                }

                busy = true;
                fetch('/api/v1/admin/growth?days=' + days, { headers: headers(), cache: 'no-store' })
                    .then(function (r) {
                        if (r.status === 401) {
                            handle401();
                            return null;
                        }
                        return r.json();
                    })
                    .then(function (j) {
                        if (!j) return;
                        if (!j.ok) {
                            showMsg('err', '加载失败：' + errText(j));
                            setText('tickInfo', '加载失败');
                            return;
                        }
                        if (!j.data) {
                            showMsg('err', '加载失败：响应缺少 data');
                            setText('tickInfo', '加载失败');
                            return;
                        }
                        clearMsg();
                        render(j.data);
                        setText('tickInfo', '已加载 ' + days + ' 天 · ' +
                            fmtClock(Math.round(Date.now() / 1000)));
                    })
                    .catch(function (err) {
                        showMsg('err', '请求失败（网络中断或服务端异常）：' + err);
                        setText('tickInfo', '请求失败');
                    })
                    .then(function () {
                        busy = false;
                    });
            }

            /* ------------------------------ 启动 ------------------------------ */

            function buildRanges() {
                var box = el('ranges');
                if (!box) return;
                box.textContent = '';
                for (var i = 0; i < RANGES.length; i++) {
                    var btn = document.createElement('button');
                    btn.type = 'button';
                    btn.className = 'pill' + (RANGES[i] === days ? ' on' : '');
                    btn.textContent = RANGES[i] + ' 天';
                    btn.setAttribute('data-days', String(RANGES[i]));
                    btn.onclick = function () {
                        var next = Number(this.getAttribute('data-days'));
                        if (!(next > 0)) next = 30;
                        days = next;
                        buildRanges();
                        load();
                    };
                    box.appendChild(btn);
                }
            }

            function boot() {
                buildRanges();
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
