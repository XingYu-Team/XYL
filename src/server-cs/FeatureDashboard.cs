// FeatureDashboard.cs —— 面板功能：仪表盘
// 路由：
//   GET  /admin/dashboard          页面（Shell.Admin 外壳 + 管理台导航项）
//   GET  /api/v1/admin/metrics     指标 + 进程/系统信息（需管理员 Bearer）
// 设计：
//   · 指标全部来自 Metrics.Snapshot()，本模块只做"展开成小写驼峰"与补充系统信息，不自己记数；
//   · 页面完全内嵌（无 CDN、无外部 JS），前端一律 createElement + textContent，杜绝 XSS；
//   · 每 3 秒整体刷新一次：只重绘 DOM，不整页重载；可开自动刷新 / 暂停 / 手动刷新。
// 注意：MetricsSnapshot 是 record，直接序列化会得到 PascalCase，因此这里手工展开字段。
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Xyl;

internal sealed class FeatureDashboard : IFeature
{
    public string Id => "dashboard";
    public string Title => "仪表盘";

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/dashboard", "仪表盘");
        r.Page("/admin/dashboard", app => Shell.Admin("仪表盘", "/admin/dashboard", Page(app), head: Head, script: Script));
        r.Get("/api/v1/admin/metrics", MetricsApi);
    }

    // ------------------------------ 接口 ------------------------------

    private static async Task MetricsApi(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var snap = Metrics.Snapshot();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var workingSetMb = ReadWorkingSetMb();
        var gcMb = ReadGcMb();
        var uptimeSec = now - app.StartedAt;
        if (uptimeSec < 0) uptimeSec = 0;

        // 手工展开成小写驼峰（字段名是契约，测试按名字断言，不要直接 Json.Ok(snapshot)）
        var data = new
        {
            total = snap.Total,
            count2xx = snap.Count2xx,
            count3xx = snap.Count3xx,
            count4xx = snap.Count4xx,
            count5xx = snap.Count5xx,
            avgMs = snap.AvgMs,
            maxMs = snap.MaxMs,
            req60 = snap.RequestsLast60s,
            series = snap.Series.ToArray(),
            topPaths = snap.TopPaths.Select(p => new { path = p.Path, hits = p.Hits }).ToArray(),
            recent = snap.Recent.Select(s => new
            {
                at = s.At,
                method = s.Method,
                path = s.Path,
                status = s.Status,
                ms = s.Ms,
                ip = s.Ip,
            }).ToArray(),
            sys = new
            {
                os = RuntimeInformation.OSDescription,
                framework = RuntimeInformation.FrameworkDescription,
                cores = Environment.ProcessorCount,
                workingSetMb,
                gcMb,
                startedAt = app.StartedAt,
                uptimeSec,
                bind = app.Config.Bind,
                port = app.Config.Port,
                baseDir = AppContext.BaseDirectory,
                adminSessions = app.Admin.ActiveCount,
                features = Features.All.Select(f => new { id = f.Id, title = f.Title }).ToArray(),
            },
        };
        await Resp.Json(ctx, 200, Json.Ok(data));
    }

    /// <summary>进程工作集内存（MB，1 位小数）。读不到时返回 0，绝不让接口 500。</summary>
    private static double ReadWorkingSetMb()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return Math.Round(proc.WorkingSet64 / 1048576.0, 1);
        }
        catch (Exception ex)
        {
            Log.Warn($"仪表盘读取进程工作集失败: {ex.Message}");
            return 0;
        }
    }

    /// <summary>GC 托管堆内存（MB，1 位小数）。</summary>
    private static double ReadGcMb()
    {
        try
        {
            return Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1);
        }
        catch (Exception ex)
        {
            Log.Warn($"仪表盘读取 GC 内存失败: {ex.Message}");
            return 0;
        }
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 把静态骨架里的 @@FEATURES@@ 换成服务端渲染的面板功能清单。
    /// 这里进 HTML 的动态文本一律过 Shell.Esc，避免功能 id/title 里出现特殊字符时破页面。
    /// </summary>
    private static string Page(AppCtx app)
    {
        var sb = new StringBuilder();
        foreach (var f in Features.All)
        {
            sb.Append("<span class=\"pill mono\">")
              .Append(Shell.Esc(f.Id))
              .Append(" · ")
              .Append(Shell.Esc(f.Title))
              .Append("</span>");
        }
        if (sb.Length == 0) sb.Append("<span class=\"muted\">（未装配任何功能模块）</span>");
        return Layout.Replace("@@FEATURES@@", sb.ToString());
    }

    /// <summary>页面私有样式（只补少量排版，绝不改共享的 panel.css）。</summary>
    private const string Head = """
        <style>
        .stat .v{font-size:20px}
        #featBox{display:flex;gap:6px;flex-wrap:wrap;margin-top:4px}
        #sysBox>div{padding:2px 0}
        #topBody td.right{width:90px}
        </style>
        """;

    /// <summary>页面骨架（所有数字都由下面的脚本填充）。</summary>
    private const string Layout = """
        <div class="toolbar">
          <label style="margin:0;display:flex;gap:6px;align-items:center">
            <input type="checkbox" id="autoChk" checked style="width:auto;min-width:0">自动刷新（3 秒）
          </label>
          <button id="btnRefresh" type="button">立即刷新</button>
          <button id="btnPause" type="button">暂停</button>
          <span class="small muted" id="tickInfo">等待首次加载…</span>
        </div>
        <div id="errBox" class="msg"></div>

        <div class="grid">
          <div class="stat">
            <div class="k">请求总数</div>
            <div class="v" id="stTotal">-</div>
            <div class="sub">进程启动以来累计</div>
          </div>
          <div class="stat">
            <div class="k">最近 60 秒请求数</div>
            <div class="v" id="stReq60">-</div>
            <div class="sub">每秒采样求和</div>
          </div>
          <div class="stat">
            <div class="k">平均耗时</div>
            <div class="v" id="stAvg">-</div>
            <div class="sub">单位毫秒</div>
          </div>
          <div class="stat">
            <div class="k">最大耗时</div>
            <div class="v" id="stMax">-</div>
            <div class="sub">单位毫秒</div>
          </div>
          <div class="stat">
            <div class="k">用户数</div>
            <div class="v" id="stUsers">-</div>
            <div class="sub">账号库总数</div>
          </div>
          <div class="stat">
            <div class="k">在线数</div>
            <div class="v" id="stOnline">-</div>
            <div class="sub">活跃令牌数</div>
          </div>
          <div class="stat">
            <div class="k">缓存版本数</div>
            <div class="v" id="stCache">-</div>
            <div class="sub">versions 缓存条目</div>
          </div>
          <div class="stat">
            <div class="k">运行时长</div>
            <div class="v" id="stUptime">-</div>
            <div class="sub">自进程启动</div>
          </div>
        </div>

        <div class="card mt">
          <h2>状态码分布</h2>
          <div class="row" style="margin:6px 0 4px">
            <span class="badge ok">2xx</span>
            <span class="mono grow" id="c2">0</span>
            <span class="small muted nowrap" id="p2">-</span>
          </div>
          <div class="bar" style="margin-bottom:12px"><i id="b2" style="width:0%"></i></div>
          <div class="row" style="margin:6px 0 4px">
            <span class="badge info">3xx</span>
            <span class="mono grow" id="c3">0</span>
            <span class="small muted nowrap" id="p3">-</span>
          </div>
          <div class="bar" style="margin-bottom:12px"><i id="b3" style="width:0%"></i></div>
          <div class="row" style="margin:6px 0 4px">
            <span class="badge warn">4xx</span>
            <span class="mono grow" id="c4">0</span>
            <span class="small muted nowrap" id="p4">-</span>
          </div>
          <div class="bar" style="margin-bottom:12px"><i id="b4" style="width:0%"></i></div>
          <div class="row" style="margin:6px 0 4px">
            <span class="badge err">5xx</span>
            <span class="mono grow" id="c5">0</span>
            <span class="small muted nowrap" id="p5">-</span>
          </div>
          <div class="bar"><i id="b5" style="width:0%"></i></div>
        </div>

        <div class="card">
          <h2>最近 60 秒请求数趋势</h2>
          <canvas class="spark" id="spark" width="600" height="56"></canvas>
          <div class="small muted mt" id="sparkInfo">-</div>
        </div>

        <div class="card">
          <h2>TOP 路径</h2>
          <div class="table-wrap">
            <table class="zebra">
              <thead>
                <tr><th>路径</th><th class="right">次数</th></tr>
              </thead>
              <tbody id="topBody"></tbody>
            </table>
          </div>
        </div>

        <div class="card">
          <h2>最近请求</h2>
          <div class="table-wrap">
            <table class="zebra">
              <thead>
                <tr>
                  <th class="nowrap">时间</th>
                  <th>方法</th>
                  <th>路径</th>
                  <th>状态</th>
                  <th class="nowrap">耗时</th>
                  <th>来源 IP</th>
                </tr>
              </thead>
              <tbody id="recentBody"></tbody>
            </table>
          </div>
          <div class="small muted mt">最多显示最近 20 条（服务端只保留最近 300 条样本）。</div>
        </div>

        <div class="card">
          <h2>系统信息</h2>
          <div id="sysBox" class="kv"></div>
          <div class="mt small">
            <span class="muted">面板功能清单：</span>
            <span id="featBox">@@FEATURES@@</span>
          </div>
        </div>
        """;

    /// <summary>页面脚本（ES5 语法，无外部依赖）。</summary>
    private const string Script = """
        (function () {
            'use strict';

            var TOKEN_KEY = 'xyl_admin';
            var INTERVAL = 3000;
            var RECENT_MAX = 20;

            var token = null;
            var timer = null;
            var auto = true;
            var paused = false;
            var lastSeries = [];
            var lastOkAt = 0;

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
                var v = Number(value);
                if (isNaN(v)) return '-';
                var p = Math.pow(10, digits || 0);
                return Math.round(v * p) / p;
            }

            function fmtClock(unix) {
                if (!unix) return '-';
                var d = new Date(unix * 1000);
                return pad2(d.getHours()) + ':' + pad2(d.getMinutes()) + ':' + pad2(d.getSeconds());
            }

            function fmtFull(unix) {
                if (!unix) return '-';
                var d = new Date(unix * 1000);
                return d.getFullYear() + '-' + pad2(d.getMonth() + 1) + '-' + pad2(d.getDate()) +
                    ' ' + pad2(d.getHours()) + ':' + pad2(d.getMinutes()) + ':' + pad2(d.getSeconds());
            }

            function fmtDur(seconds) {
                var s = Math.floor(Number(seconds) || 0);
                if (s < 0) s = 0;
                var d = Math.floor(s / 86400);
                var h = Math.floor(s % 86400 / 3600);
                var m = Math.floor(s % 3600 / 60);
                var sec = s % 60;
                if (d > 0) return d + 'd' + pad2(h) + 'h' + pad2(m) + 'm' + pad2(sec) + 's';
                if (h > 0) return h + 'h' + pad2(m) + 'm' + pad2(sec) + 's';
                if (m > 0) return m + 'm' + pad2(sec) + 's';
                return sec + 's';
            }

            function readToken() {
                try {
                    token = localStorage.getItem(TOKEN_KEY);
                } catch (e) {
                    token = null;
                }
                return token;
            }

            function headers() {
                return token ? { 'Authorization': 'Bearer ' + token } : {};
            }

            function errText(j) {
                if (j && j.error && j.error.message) return String(j.error.message);
                return '未知错误';
            }

            function showError(msg) {
                var box = el('errBox');
                if (!box) return;
                box.className = 'msg err';
                box.textContent = msg;
            }

            function clearError() {
                var box = el('errBox');
                if (!box) return;
                box.className = 'msg';
                box.textContent = '';
            }

            function updateTickInfo(failed) {
                var parts = [];
                parts.push(auto && !paused ? '自动刷新：3 秒' : (paused ? '自动刷新：已暂停' : '自动刷新：关闭'));
                if (lastOkAt > 0) {
                    parts.push('上次成功：' + fmtClock(lastOkAt) + (failed === true ? '（最近一次失败）' : ''));
                }
                setText('tickInfo', parts.join(' · '));
            }

            function handle401() {
                token = null;
                try {
                    localStorage.removeItem(TOKEN_KEY);
                } catch (e) {
                    /* 忽略：localStorage 不可用时只影响自动重登 */
                }
                showError('管理员令牌无效或已过期：请到 /admin 页重新登录，本页会自动重试。');
            }

            /* ------------------------------ 绘制 ------------------------------ */

            function drawSpark(series) {
                lastSeries = series || [];
                var cv = el('spark');
                if (!cv || !cv.getContext) return;
                var ctx = cv.getContext('2d');
                if (!ctx) return;

                var dpr = window.devicePixelRatio || 1;
                if (dpr < 1) dpr = 1;
                var w = cv.clientWidth || 600;
                var h = cv.clientHeight || 56;
                cv.width = Math.max(1, Math.round(w * dpr));
                cv.height = Math.max(1, Math.round(h * dpr));
                ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
                ctx.clearRect(0, 0, w, h);

                /* 基线 */
                ctx.strokeStyle = '#eaeef2';
                ctx.lineWidth = 1;
                ctx.beginPath();
                ctx.moveTo(0, h - 0.5);
                ctx.lineTo(w, h - 0.5);
                ctx.stroke();

                var n = lastSeries.length;
                if (n === 0) return;

                var max = 1;
                var i;
                for (i = 0; i < n; i++) {
                    var v = Number(lastSeries[i]) || 0;
                    if (v > max) max = v;
                }
                var top = 6;
                var base = h - 2;
                var span = base - top;
                if (span < 4) span = 4;
                var step = w / n;

                /* 面积 */
                ctx.beginPath();
                ctx.moveTo(0, base);
                for (i = 0; i < n; i++) {
                    var ay = base - (Number(lastSeries[i]) || 0) / max * span;
                    ctx.lineTo(step * (i + 0.5), ay);
                }
                ctx.lineTo(w, base);
                ctx.closePath();
                ctx.fillStyle = 'rgba(31,111,235,0.14)';
                ctx.fill();

                /* 折线 */
                ctx.beginPath();
                for (i = 0; i < n; i++) {
                    var ly = base - (Number(lastSeries[i]) || 0) / max * span;
                    var lx = step * (i + 0.5);
                    if (i === 0) {
                        ctx.moveTo(lx, ly);
                    } else {
                        ctx.lineTo(lx, ly);
                    }
                }
                ctx.strokeStyle = '#1f6feb';
                ctx.lineWidth = 1.5;
                ctx.stroke();

                /* 峰值标注 */
                ctx.fillStyle = '#656d76';
                ctx.font = '11px Consolas,monospace';
                ctx.fillText('峰值 ' + max + '/s', 4, 12);
            }

            function setCode(digit, count, sum) {
                setText('c' + digit, count);
                var pct = sum > 0 ? Math.round(count * 1000 / sum) / 10 : 0;
                setText('p' + digit, sum > 0 ? pct + '%' : '-');
                var bar = el('b' + digit);
                if (bar) bar.style.width = pct + '%';
            }

            function appendCell(row, text, cls) {
                var td = document.createElement('td');
                if (cls) td.className = cls;
                if (text === null || text === undefined || text === '') {
                    td.textContent = '-';
                } else {
                    td.textContent = String(text);
                }
                row.appendChild(td);
                return td;
            }

            function statusBadge(code) {
                var c = Number(code) || 0;
                var cls = 'badge';
                if (c >= 500) cls = 'badge err';
                else if (c >= 400) cls = 'badge warn';
                else if (c >= 300) cls = 'badge info';
                else if (c >= 200) cls = 'badge ok';
                var span = document.createElement('span');
                span.className = cls;
                span.textContent = String(c);
                return span;
            }

            function renderTop(list) {
                var body = el('topBody');
                if (!body) return;
                body.textContent = '';
                if (!list || list.length === 0) {
                    var tr = document.createElement('tr');
                    var td = document.createElement('td');
                    td.className = 'empty';
                    td.colSpan = 2;
                    td.textContent = '暂无请求数据';
                    tr.appendChild(td);
                    body.appendChild(tr);
                    return;
                }
                for (var i = 0; i < list.length; i++) {
                    var item = list[i] || {};
                    var row = document.createElement('tr');
                    appendCell(row, item.path, 'mono');
                    var hitCell = document.createElement('td');
                    hitCell.className = 'right mono';
                    hitCell.textContent = String(Number(item.hits) || 0);
                    row.appendChild(hitCell);
                    body.appendChild(row);
                }
            }

            function renderRecent(list) {
                var body = el('recentBody');
                if (!body) return;
                body.textContent = '';
                var n = list ? list.length : 0;
                if (n > RECENT_MAX) n = RECENT_MAX;
                if (n === 0) {
                    var tr = document.createElement('tr');
                    var td = document.createElement('td');
                    td.className = 'empty';
                    td.colSpan = 6;
                    td.textContent = '暂无请求';
                    tr.appendChild(td);
                    body.appendChild(tr);
                    return;
                }
                for (var i = 0; i < n; i++) {
                    var s = list[i] || {};
                    var row = document.createElement('tr');
                    appendCell(row, fmtClock(s.at), 'mono nowrap');
                    appendCell(row, s.method, 'mono');
                    appendCell(row, s.path, 'mono');
                    var statusCell = document.createElement('td');
                    statusCell.appendChild(statusBadge(s.status));
                    row.appendChild(statusCell);
                    appendCell(row, fmtNum(s.ms, 0), 'mono nowrap');
                    appendCell(row, s.ip, 'mono small');
                    body.appendChild(row);
                }
            }

            function kvRow(box, key, value) {
                var k = document.createElement('div');
                k.className = 'k';
                k.textContent = key;
                var v = document.createElement('div');
                v.className = 'mono small';
                v.style.wordBreak = 'break-all';
                if (value === null || value === undefined || value === '') {
                    v.textContent = '-';
                } else {
                    v.textContent = String(value);
                }
                box.appendChild(k);
                box.appendChild(v);
            }

            function renderSys(sys) {
                var box = el('sysBox');
                if (!box) return;
                var s = sys || {};
                box.textContent = '';
                kvRow(box, '操作系统', s.os);
                kvRow(box, '.NET 版本', s.framework);
                kvRow(box, 'CPU 核数', s.cores);
                kvRow(box, '工作集内存', fmtNum(s.workingSetMb, 1) + ' MB');
                kvRow(box, 'GC 托管内存', fmtNum(s.gcMb, 1) + ' MB');
                kvRow(box, '进程启动时间', fmtFull(s.startedAt));
                kvRow(box, '运行时长', fmtDur(s.uptimeSec));
                kvRow(box, '服务监听地址', (s.bind || '-') + ':' + (s.port === undefined || s.port === null ? '-' : s.port));
                kvRow(box, '内容根目录', s.baseDir);
                kvRow(box, '管理员令牌数', s.adminSessions);
                setText('stUptime', fmtDur(s.uptimeSec));
            }

            function renderMetrics(d) {
                setText('stTotal', fmtNum(d.total, 0));
                setText('stReq60', fmtNum(d.req60, 0));
                setText('stAvg', fmtNum(d.avgMs, 1));
                setText('stMax', fmtNum(d.maxMs, 0));

                var c2 = Number(d.count2xx) || 0;
                var c3 = Number(d.count3xx) || 0;
                var c4 = Number(d.count4xx) || 0;
                var c5 = Number(d.count5xx) || 0;
                var sum = c2 + c3 + c4 + c5;
                setCode('2', c2, sum);
                setCode('3', c3, sum);
                setCode('4', c4, sum);
                setCode('5', c5, sum);

                var series = d.series || [];
                drawSpark(series);
                var peak = 0;
                var total = 0;
                for (var i = 0; i < series.length; i++) {
                    var v = Number(series[i]) || 0;
                    total += v;
                    if (v > peak) peak = v;
                }
                setText('sparkInfo', '峰值 ' + peak + ' 次/秒 · 60 秒合计 ' + total + ' 次 · 采样点 ' + series.length + ' 个');

                renderTop(d.topPaths || []);
                renderRecent(d.recent || []);
            }

            /* ------------------------------ 取数 ------------------------------ */

            function loadMetrics() {
                fetch('/api/v1/admin/metrics', { headers: headers(), cache: 'no-store' })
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
                            showError('指标加载失败：' + errText(j));
                            updateTickInfo(true);
                            return;
                        }
                        var d = j.data;
                        if (!d) {
                            showError('指标加载失败：响应缺少 data');
                            updateTickInfo(true);
                            return;
                        }
                        clearError();
                        lastOkAt = Math.round(Date.now() / 1000);
                        renderMetrics(d);
                        renderSys(d.sys || {});
                        updateTickInfo(false);
                    })
                    .catch(function (err) {
                        showError('指标请求失败（网络中断或服务端异常）：' + err);
                        updateTickInfo(true);
                    });
            }

            /* 用户数 / 在线数 / 缓存版本数 来自既有核心接口 /api/v1/admin/stats */
            function loadStats() {
                fetch('/api/v1/admin/stats', { headers: headers(), cache: 'no-store' })
                    .then(function (r) {
                        if (r.status === 401) {
                            handle401();
                            return null;
                        }
                        return r.json();
                    })
                    .then(function (j) {
                        if (!j || !j.ok || !j.data) return;
                        setText('stUsers', fmtNum(j.data.users, 0));
                        setText('stOnline', fmtNum(j.data.activeTokens, 0));
                        setText('stCache', fmtNum(j.data.versionsCached, 0));
                    })
                    .catch(function (err) {
                        showError('统计信息请求失败：' + err);
                    });
            }

            function tick() {
                if (!token) readToken();
                if (!token) {
                    showError('尚未登录管理台：请先打开 /admin 完成管理员登录，本页会自动重试。');
                    updateTickInfo(true);
                    return;
                }
                loadMetrics();
                loadStats();
                updateTickInfo(false);
            }

            function applyTimer() {
                if (timer) {
                    clearInterval(timer);
                    timer = null;
                }
                if (auto && !paused) timer = setInterval(tick, INTERVAL);
            }

            function boot() {
                var chk = el('autoChk');
                var pauseBtn = el('btnPause');
                var refreshBtn = el('btnRefresh');

                if (chk) {
                    auto = !!chk.checked;
                    chk.onchange = function () {
                        auto = !!chk.checked;
                        applyTimer();
                        updateTickInfo(false);
                    };
                }
                if (pauseBtn) {
                    pauseBtn.onclick = function () {
                        paused = !paused;
                        pauseBtn.textContent = paused ? '继续' : '暂停';
                        applyTimer();
                        updateTickInfo(false);
                        if (!paused) tick();
                    };
                }
                if (refreshBtn) {
                    refreshBtn.onclick = function () {
                        readToken();
                        tick();
                    };
                }

                if (window.addEventListener) {
                    window.addEventListener('resize', function () {
                        if (lastSeries.length > 0) drawSpark(lastSeries);
                    });
                }

                if (!readToken()) {
                    showError('尚未登录管理台：请先打开 /admin 完成管理员登录，本页会自动重试。');
                }
                tick();
                applyTimer();
            }

            boot();
        })();
        """;
}
