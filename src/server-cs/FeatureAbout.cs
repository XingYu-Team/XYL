// FeatureAbout.cs —— 面板功能：关于 / 构建信息
// 路由：
//   GET  /admin/about          关于页（Shell.Admin 外壳 + 管理台导航项）
//   GET  /api/v1/admin/about   构建信息与运行时信息（需管理员 Bearer）
// 设计：
//   · 构建期信息（程序集版本、构建时间、运行时、OS、架构）全部在本进程内采集，不联网、不读外部资源；
//   · 构建时间取本程序集文件（xyl_server.dll）的 LastWriteTimeUtc：单文件发布时 Assembly.Location 为空，
//     此时给 0，页面显示 "-"（诚实优于编造时间）；
//   · 版本号固定 0.1.0，与核心路由 /api/v1/health 的 version 保持一致，本模块只展示、不另立版本来源；
//   · 页面骨架（品牌 / 功能区 / 接口能力 / 文档索引）服务端渲染；构建细节由前端凭管理员令牌拉接口后填充，
//     与 FeatureCache 的做法一致 —— 页面源码里不含任何只有管理员该看到的内容；
//   · 页面零外部资源：无 CDN、无外链 JS/CSS、无字体；前端一律 createElement + textContent，杜绝 XSS；
//   · 明确不提供"检查更新"：本项目"面板零外部请求"是硬约定，本页所有数据都来自当前进程。
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Xyl;

internal sealed class FeatureAbout : IFeature
{
    public string Id => "about";
    public string Title => "关于";

    // ------------------------------ 常量 ------------------------------

    private const string ServerName = "XYL";
    private const string Tagline = "Minecraft 外置登录服务端（Yggdrasil / authlib-injector）+ 内置管理面板";

    /// <summary>服务端版本：与 /api/v1/health 响应里的 version 字段一处同源。</summary>
    private const string ServerVersion = "0.1.0";

    /// <summary>Yggdrasil 前缀：直接复用响应层常量，避免两处各写一份字符串。</summary>
    private const string YggdrasilPrefix = Resp.YggdrasilApiLocation;

    private const string HealthPath = "/api/v1/health";
    private const string StatusPath = "/status";
    private const string NoticePath = "/notice";

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/about", "关于");
        r.Page("/admin/about", app => Shell.Admin("关于", "/admin/about", Page(app), head: Head, script: Script));
        r.Get("/api/v1/admin/about", AboutApi);
    }

    // ------------------------------ 数据模型 ------------------------------

    /// <summary>进程内不变的构建期信息（只采集一次）。</summary>
    private sealed record BuildInfo(string AssemblyVersion, long BuildTime, string Framework, string Os, string Arch);

    /// <summary>文档索引条目：只放仓库内相对路径与用途，绝不读文件内容。</summary>
    private sealed record DocEntry(string Path, string Desc);

    /// <summary>一次性聚合的"关于"快照，页面与接口共用同一份取数逻辑，避免两处口径漂移。</summary>
    private sealed record AboutSnapshot(
        string Name,
        string Tagline,
        string ServerVersion,
        string AssemblyVersion,
        long BuildTime,
        string Framework,
        string Os,
        string Arch,
        int ProcessId,
        long StartedAt,
        long UptimeSec,
        IReadOnlyList<FeatureInfo> Features,
        IReadOnlyList<DocEntry> Docs);

    private static readonly DocEntry[] DocsIndex =
    {
        new("docs/API.md", "接口契约"),
        new("docs/SECURITY.md", "安全与部署"),
        new("docs/PANEL.md", "面板模块机制"),
        new("docs/HANDOFF.md", "进度交接"),
        new("docs/PITFALLS.md", "踩坑记录"),
    };

    /// <summary>构建期信息缓存：这些值在进程生命周期内不会变，没必要每次请求都做反射与文件探测。</summary>
    private static readonly Lazy<BuildInfo> Build = new(ReadBuild);

    /// <summary>采集一次快照：构建期信息走缓存，运行期信息（PID / 启动时间 / 运行时长 / 功能清单）每次现算。</summary>
    private static AboutSnapshot Collect(AppCtx app)
    {
        var b = Build.Value;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var uptime = now - app.StartedAt;
        // 系统时钟回拨时 uptime 可能为负，钳到 0，别让页面出现 "-3s"
        if (uptime < 0) uptime = 0;

        return new AboutSnapshot(
            ServerName,
            Tagline,
            ServerVersion,
            b.AssemblyVersion,
            b.BuildTime,
            b.Framework,
            b.Os,
            b.Arch,
            Environment.ProcessId,
            app.StartedAt,
            uptime,
            Features.All,
            DocsIndex);
    }

    /// <summary>
    /// 读构建期信息。每一段都独立 try/catch：任何一项取不到都退回 "-" / 0，
    /// 绝不让"关于"页因为某个平台差异而 500。
    /// </summary>
    private static BuildInfo ReadBuild()
    {
        Assembly asm = typeof(FeatureAbout).Assembly;

        var assemblyVersion = "-";
        try
        {
            assemblyVersion = asm.GetName().Version?.ToString() ?? "-";
        }
        catch (Exception ex)
        {
            Log.Warn($"关于页读取程序集版本失败: {ex.Message}");
        }

        long buildTime = 0;
        try
        {
            var location = asm.Location;
            // 单文件发布时 Location 是空串；取不到就保持 0，页面显示 "-"
            if (!string.IsNullOrEmpty(location) && File.Exists(location))
            {
                var utc = DateTime.SpecifyKind(File.GetLastWriteTimeUtc(location), DateTimeKind.Utc);
                buildTime = new DateTimeOffset(utc).ToUnixTimeSeconds();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"关于页读取构建时间失败: {ex.Message}");
        }

        var framework = "-";
        try
        {
            framework = RuntimeInformation.FrameworkDescription;
        }
        catch (Exception ex)
        {
            Log.Warn($"关于页读取 .NET 运行时描述失败: {ex.Message}");
        }

        var os = "-";
        try
        {
            os = RuntimeInformation.OSDescription;
        }
        catch (Exception ex)
        {
            Log.Warn($"关于页读取操作系统描述失败: {ex.Message}");
        }

        var arch = "-";
        try
        {
            arch = RuntimeInformation.ProcessArchitecture.ToString();
        }
        catch (Exception ex)
        {
            Log.Warn($"关于页读取进程架构失败: {ex.Message}");
        }

        return new BuildInfo(assemblyVersion, buildTime, framework, os, arch);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/about：构建信息（字段名是契约，手工展开成小写驼峰）。</summary>
    private static async Task AboutApi(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        AboutSnapshot d;
        try
        {
            d = Collect(app);
        }
        catch (Exception ex)
        {
            // 采集链路理论上全兜底了，这里再兜一层：接口宁可报错也不要抛到框架
            Log.Error($"关于页采集信息失败: {ex}");
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "构建信息采集失败"));
            return;
        }

        var data = new
        {
            name = d.Name,
            tagline = d.Tagline,
            serverVersion = d.ServerVersion,
            assemblyVersion = d.AssemblyVersion,
            buildTime = d.BuildTime,
            framework = d.Framework,
            os = d.Os,
            arch = d.Arch,
            processId = d.ProcessId,
            startedAt = d.StartedAt,
            uptimeSec = d.UptimeSec,
            features = new
            {
                count = d.Features.Count,
                items = d.Features.Select(f => new { id = f.Id, title = f.Title }).ToArray(),
            },
            endpoints = new
            {
                yggdrasil = YggdrasilPrefix,
                ali = YggdrasilPrefix,
                health = HealthPath,
                status = StatusPath,
                notice = NoticePath,
            },
            docs = d.Docs.Select(x => new { path = x.Path, desc = x.Desc }).ToArray(),
        };
        await Resp.Json(ctx, 200, Json.Ok(data));
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>服务端渲染骨架；进 HTML 的动态文本一律过 Shell.Esc。</summary>
    private static string Page(AppCtx app)
    {
        AboutSnapshot d;
        try
        {
            d = Collect(app);
        }
        catch (Exception ex)
        {
            // 极端情况下退回空壳：页面结构还在，前端会提示读取失败
            Log.Error($"关于页渲染失败: {ex}");
            d = new AboutSnapshot(ServerName, Tagline, ServerVersion, "-", 0, "-", "-", "-", 0, 0, 0,
                Array.Empty<FeatureInfo>(), DocsIndex);
        }

        return Layout
            .Replace("@@NAME@@", Shell.Esc(d.Name))
            .Replace("@@TAGLINE@@", Shell.Esc(d.Tagline))
            .Replace("@@VERSION@@", Shell.Esc(d.ServerVersion))
            .Replace("@@UPTIME@@", Shell.Esc(Shell.Duration(d.UptimeSec)))
            .Replace("@@STARTED@@", Shell.Esc(Shell.Time(d.StartedAt)))
            .Replace("@@COUNT@@", d.Features.Count.ToString())
            .Replace("@@FEATURES@@", FeaturesRows(d.Features))
            .Replace("@@DOCS@@", DocsRows(d.Docs));
    }

    /// <summary>面板功能区表格行（id + 名称）。</summary>
    private static string FeaturesRows(IReadOnlyList<FeatureInfo> items)
    {
        if (items.Count == 0)
            return "          <tr><td class=\"empty\" colspan=\"2\">未装配任何功能模块</td></tr>\n";

        var sb = new StringBuilder(items.Count * 96);
        foreach (var f in items)
        {
            sb.Append("          <tr><td class=\"mono nowrap\">").Append(Shell.Esc(f.Id))
              .Append("</td><td>").Append(Shell.Esc(f.Title)).Append("</td></tr>\n");
        }
        return sb.ToString();
    }

    /// <summary>文档索引表格行：只列相对路径 + 用途文本。</summary>
    private static string DocsRows(IReadOnlyList<DocEntry> docs)
    {
        if (docs.Count == 0)
            return "          <tr><td class=\"empty\" colspan=\"2\">暂无文档索引</td></tr>\n";

        var sb = new StringBuilder(docs.Count * 96);
        foreach (var doc in docs)
        {
            sb.Append("          <tr><td class=\"mono nowrap\">").Append(Shell.Esc(doc.Path))
              .Append("</td><td>").Append(Shell.Esc(doc.Desc)).Append("</td></tr>\n");
        }
        return sb.ToString();
    }

    /// <summary>页面私有样式（只补少量排版与 .muted 定义，绝不改共享的 panel.css）。</summary>
    private const string Head = """
        <style>
        .muted{color:var(--muted)}
        #buildBox>span{padding:2px 0;word-break:break-all}
        #sumText{margin:0}
        </style>
        """;

    /// <summary>
    /// 页面骨架。@@FEATURES@@ / @@DOCS@@ 由服务端渲染（都是公开信息）；
    /// 构建细节留空给脚本填，未登录管理台时只显示提示，不泄露内容。
    /// </summary>
    private const string Layout = """
        <div class="toolbar">
          <button id="btnRefresh" type="button">刷新构建信息</button>
          <button id="btnCopy" type="button">复制为纯文本</button>
          <span class="small muted" id="copyMsg"></span>
        </div>
        <div id="errBox" class="msg"></div>

        <div class="card">
          <h1>@@NAME@@</h1>
          <p class="muted">@@TAGLINE@@</p>
          <div class="row">
            <span class="badge ok">版本 @@VERSION@@</span>
            <span class="badge info">面板功能 @@COUNT@@ 个</span>
            <span class="badge">已运行 @@UPTIME@@</span>
            <span class="badge">启动于 @@STARTED@@</span>
          </div>
        </div>

        <div class="card">
          <h2>构建与服务信息</h2>
          <div class="kv" id="buildBox">
            <span class="k">状态</span><span class="muted">正在读取…（需要管理台登录）</span>
          </div>
          <p class="small muted mt">数据全部取自本进程；时间按浏览器本地时区显示。</p>
        </div>

        <div class="card">
          <h2>面板功能区</h2>
          <p class="small muted">当前进程已装配的功能模块，总数 = @@COUNT@@。
            新增功能只需新增一个 Feature 文件，无需改动任何既有文件。</p>
          <div class="table-wrap">
            <table class="zebra">
              <thead>
                <tr><th class="nowrap">ID</th><th>名称</th></tr>
              </thead>
              <tbody>
        @@FEATURES@@
              </tbody>
            </table>
          </div>
        </div>

        <div class="card">
          <h2>接口能力</h2>
          <div class="kv">
            <span class="k">Yggdrasil 前缀</span>
            <span><a class="mono" href="/api/yggdrasil/">/api/yggdrasil/</a></span>
            <span class="k">ALI 头</span>
            <span><span class="mono">X-Authlib-Injector-API-Location: /api/yggdrasil/</span>
              <span class="small muted">启动器据此自动发现 Yggdrasil 前缀，无需手写完整 API 路径。</span></span>
            <span class="k">健康检查</span>
            <span><a class="mono" href="/api/v1/health">/api/v1/health</a></span>
            <span class="k">公开状态页</span>
            <span><a class="mono" href="/status">/status</a></span>
            <span class="k">公告页</span>
            <span><a class="mono" href="/notice">/notice</a></span>
          </div>
          <p class="small muted mt">以上均为相对路径，换域名或端口后无需修改。</p>
        </div>

        <div class="card">
          <h2>文档索引</h2>
          <div class="table-wrap">
            <table class="zebra">
              <thead>
                <tr><th class="nowrap">路径</th><th>用途</th></tr>
              </thead>
              <tbody>
        @@DOCS@@
              </tbody>
            </table>
          </div>
          <p class="small muted mt">只列仓库内相对路径，本页不读取文档内容。</p>
        </div>

        <div class="card">
          <h2>复制为纯文本</h2>
          <p class="small muted">点上方按钮复制当前构建摘要（纯文本，不含任何管理员凭据）。</p>
          <pre class="code hidden" id="sumText"></pre>
        </div>

        <p class="small muted">本页不联网检查更新：所有信息都来自当前进程与本地程序集文件，不访问任何外部服务。</p>
        """;

    /// <summary>页面脚本（ES5 语法，无外部依赖）。</summary>
    private const string Script = """
        (function () {
            'use strict';

            var TOKEN_KEY = 'xyl_admin';
            var token = null;
            var lastData = null;

            function el(id) {
                return document.getElementById(id);
            }

            function pad2(n) {
                return n < 10 ? '0' + n : '' + n;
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

            function setCopyMsg(text, ok) {
                var box = el('copyMsg');
                if (!box) return;
                box.className = ok ? 'small msg ok' : 'small msg err';
                box.textContent = text;
            }

            function kvRow(box, key, value) {
                var k = document.createElement('span');
                k.className = 'k';
                k.textContent = key;
                var v = document.createElement('span');
                v.className = 'mono small';
                if (value === null || value === undefined || value === '') {
                    v.textContent = '-';
                } else {
                    v.textContent = String(value);
                }
                box.appendChild(k);
                box.appendChild(v);
            }

            function renderBuild(d) {
                var box = el('buildBox');
                if (!box) return;
                box.textContent = '';
                kvRow(box, '服务端版本', d.serverVersion);
                kvRow(box, '程序集版本', d.assemblyVersion);
                kvRow(box, '构建时间', fmtFull(d.buildTime));
                kvRow(box, '.NET 运行时', d.framework);
                kvRow(box, '操作系统', d.os);
                kvRow(box, '进程架构', d.arch);
                kvRow(box, '进程 PID', d.processId);
                kvRow(box, '进程启动时间', fmtFull(d.startedAt));
                kvRow(box, '运行时长', fmtDur(d.uptimeSec));
            }

            /* 摘要纯文本：只拼已拿到的字段，不含凭据、不含服务器本地路径 */
            function summary(d) {
                var lines = [];
                lines.push((d.name || 'XYL') + ' ' + (d.serverVersion || '-') + ' —— ' + (d.tagline || ''));
                lines.push('程序集版本: ' + (d.assemblyVersion || '-'));
                lines.push('构建时间: ' + fmtFull(d.buildTime));
                lines.push('.NET 运行时: ' + (d.framework || '-'));
                lines.push('操作系统: ' + (d.os || '-'));
                lines.push('进程架构: ' + (d.arch || '-'));
                lines.push('进程 PID: ' + (d.processId === undefined || d.processId === null ? '-' : d.processId));
                lines.push('进程启动时间: ' + fmtFull(d.startedAt));
                lines.push('运行时长: ' + fmtDur(d.uptimeSec));

                var f = d.features || {};
                var items = f.items || [];
                var ids = [];
                for (var i = 0; i < items.length; i++) {
                    ids.push(items[i].id + '=' + items[i].title);
                }
                lines.push('面板功能(' + (f.count === undefined || f.count === null ? items.length : f.count) + '): ' +
                    (ids.length ? ids.join(', ') : '-'));

                var e = d.endpoints || {};
                lines.push('Yggdrasil: ' + (e.yggdrasil || '-'));
                lines.push('健康检查: ' + (e.health || '-'));
                lines.push('公开状态页: ' + (e.status || '-'));
                lines.push('公告页: ' + (e.notice || '-'));
                lines.push('本信息由服务端本地采集，不联网检查更新。');
                return lines.join('\n');
            }

            function load() {
                if (!readToken()) {
                    showError('尚未登录管理台：请先打开 /admin 完成管理员登录，再点"刷新构建信息"。');
                    return;
                }
                clearError();
                fetch('/api/v1/admin/about', { headers: headers(), cache: 'no-store' })
                    .then(function (r) {
                        if (r.status === 401) {
                            token = null;
                            try {
                                localStorage.removeItem(TOKEN_KEY);
                            } catch (e) {
                                /* 忽略：localStorage 不可用时只影响自动重登 */
                            }
                            showError('管理员令牌无效或已过期：请到 /admin 页重新登录。');
                            return null;
                        }
                        return r.json();
                    })
                    .then(function (j) {
                        if (!j) return;
                        if (!j.ok || !j.data) {
                            var m = (j.error && j.error.message) ? j.error.message : '响应缺少 data';
                            showError('构建信息读取失败：' + m);
                            return;
                        }
                        lastData = j.data;
                        renderBuild(lastData);
                    })
                    .catch(function (err) {
                        showError('构建信息请求失败（网络中断或服务端异常）：' + err);
                    });
            }

            function legacyCopy(text) {
                var ta = document.createElement('textarea');
                ta.value = text;
                ta.setAttribute('readonly', 'readonly');
                ta.style.position = 'fixed';
                ta.style.top = '-1000px';
                document.body.appendChild(ta);
                var ok = false;
                try {
                    ta.select();
                    ok = document.execCommand('copy');
                } catch (e) {
                    ok = false;
                }
                document.body.removeChild(ta);
                return ok;
            }

            /* 复制失败时把摘要展开，让用户手动选中复制 */
            function revealSummary(text) {
                var pre = el('sumText');
                if (!pre) return;
                pre.textContent = text;
                pre.className = 'code';
            }

            function copySummary() {
                if (!lastData) {
                    setCopyMsg('还没取到构建信息：请先登录管理台并点"刷新构建信息"。', false);
                    return;
                }
                var text = summary(lastData);
                var pre = el('sumText');
                if (pre) pre.textContent = text;

                var nav = window.navigator;
                var clip = nav ? nav.clipboard : null;
                if (clip && clip.writeText) {
                    clip.writeText(text).then(function () {
                        setCopyMsg('已复制到剪贴板。', true);
                    })['catch'](function () {
                        if (legacyCopy(text)) {
                            setCopyMsg('已复制到剪贴板。', true);
                        } else {
                            revealSummary(text);
                            setCopyMsg('浏览器拒绝了剪贴板写入：摘要已展开，请手动选中复制。', false);
                        }
                    });
                    return;
                }
                if (legacyCopy(text)) {
                    setCopyMsg('已复制到剪贴板。', true);
                } else {
                    revealSummary(text);
                    setCopyMsg('当前浏览器不支持自动复制：摘要已展开，请手动选中复制。', false);
                }
            }

            function boot() {
                var refreshBtn = el('btnRefresh');
                var copyBtn = el('btnCopy');
                if (refreshBtn) refreshBtn.onclick = function () { load(); };
                if (copyBtn) copyBtn.onclick = copySummary;
                load();
            }

            if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', boot);
            } else {
                boot();
            }
        })();
        """;
}
