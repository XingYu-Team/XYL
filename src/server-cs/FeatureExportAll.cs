// FeatureExportAll.cs —— 面板功能：整站数据导出（一个 zip 迁机）
//
// 页面：GET /admin/export
// 接口：GET /api/v1/admin/export       导出清单预览（白名单 / 排除项 / 计数）
//       GET /api/v1/admin/export/zip   打包下载 application/zip
//
// 职责：把"换机器后真正需要带走的数据"打成一个 zip：
//   users.json（账号库）、skins.json（皮肤元数据）、skins/<用户名>.png（皮肤图）、
//   若干小型站点状态文件（准入/封禁/公告/私信/维护），以及自描述的 manifest.json。
//
// 安全边界（本功能最容易出事的地方，改代码前先读这一段）：
//   1) 只打包**固定白名单**，逐项判断存在才写：绝不按目录遍历、绝不通配 glob，
//      因此 server.json / admin.password / *.pfx / *.pem / *.key 这类含管理员凭据、
//      证书口令的文件从结构上就不可能进 zip；
//   2) zip 条目名由常量拼接（用户名另经 Accounts.IsValidUsername 校验，
//      只可能是字母数字下划线），不含任何用户提供的路径片段，杜绝目录穿越；
//   3) manifest.json 只记文件名、字节数、计数与排除原因，**不含任何密码、哈希、令牌**；
//   4) 体积保护：预估或实际超过 50MB 一律中止并返回 500 TOO_LARGE，
//      不做"边压边发"（避免把进程内存打爆）；
//   5) 单文件读失败只跳过并在 manifest 的 skipped 里记一条，整体仍成功；
//   6) 两个接口第一行都走 Program.RequireAdmin；页面 HTML 里不含任何数据，
//      数字与清单全部由前端带管理员 Bearer 调接口取回。
using System.IO.Compression;
using System.Text;

namespace Xyl;

internal sealed class FeatureExportAll : IFeature
{
    private const string PagePath = "/admin/export";
    private const string ApiPath = "/api/v1/admin/export";
    private const string ZipPath = "/api/v1/admin/export/zip";

    /// <summary>打包总体积上限：超过就中止（50MB）。皮肤单张上限 256KB，
    /// 正常站点远到不了这个量级；真到了说明皮肤/缓存该先清理。</summary>
    private const long MaxTotalBytes = 50L * 1024 * 1024;

    /// <summary>皮肤在清单里的聚合展示路径（真正写进 zip 的是 skins/&lt;用户名&gt;.png）。</summary>
    private const string SkinPreviewPath = "skins/<用户名>.png";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>会被打包的小型站点状态文件（只读文件字节，不解析内容）。</summary>
    private static readonly (string Name, string Note)[] StateFiles =
    {
        ("access.json", "注册准入规则"),
        ("bans.json", "封禁规则"),
        ("notices.json", "站点公告"),
        ("messages.json", "玩家私信"),
        ("maintenance.json", "维护模式设置"),
    };

    /// <summary>被刻意排除的文件/目录及原因：页面的"被排除"栏完全由这张表驱动，
    /// 保证"页面上写的"和"代码里做的"永远是同一份口径。</summary>
    private static readonly Exclusion[] Excluded =
    {
        new("server.json", "含管理员凭据（adminPassword 哈希或明文）与证书口令"),
        new("admin.password", "管理员密码文件"),
        new("cert.pfx / *.pfx", "TLS 证书（含私钥与口令）"),
        new("*.pem / *.key", "私钥与密钥材料"),
        new("cache/", "版本元数据缓存，体积大且能自动重建"),
        new("backups/", "账号库历史备份，含旧密码哈希且体积大"),
        new("trash/", "回收站数据"),
        new("logs / *.log", "运行期日志"),
        new("audit.jsonl", "运行期审计日志，体积大且与迁机无关"),
        new("report.json", "运行期统计报表缓存，可重建"),
        new("*.dll / *.exe / *.pdb / web.config", "程序本体与宿主配置（迁机直接拷贝程序目录）"),
    };

    private const string WarnText =
        "此导出包含 users.json（内有玩家密码哈希，可离线爆破），请妥善保管：不要上传公共网盘/代码仓库/聊天群，传完即删。";

    public string Id => "export";

    public string Title => "数据导出";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("整站数据导出", PagePath, PageBody(), Head, Script));
        r.Get(ApiPath, ApiPreview);
        r.Get(ZipPath, ApiZip);
    }

    // ------------------------------ 数据模型 ------------------------------

    /// <summary>一个待打包源文件：zip 里的条目名 + 磁盘绝对路径 + 预估字节数 + 说明。</summary>
    private sealed record SourceFile(string Entry, string FullPath, long Bytes, string Note, bool IsSkin);

    /// <summary>已读入内存的文件（打包用）。</summary>
    private sealed record LoadedFile(string Entry, byte[] Bytes, string Note);

    /// <summary>一条排除说明。</summary>
    private sealed record Exclusion(string Name, string Reason);

    // ------------------------------ 接口：清单预览 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/export —— 导出清单预览。
    /// 只做 FileInfo 探测（不解码文件内容），因此毫秒级返回。
    /// </summary>
    private static async Task ApiPreview(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var srcs = BuildSources(app, out var missingSkins);
        var skinCount = srcs.Count(s => s.IsSkin);
        var skinBytes = srcs.Where(s => s.IsSkin).Sum(s => s.Bytes);
        var totalBytes = srcs.Sum(s => s.Bytes);

        var included = new List<object>(srcs.Count + 1);
        var skinsAdded = false;
        foreach (var s in srcs)
        {
            if (s.IsSkin)
            {
                // 皮肤可能有几十上百张：清单里聚合为一行，避免页面被刷屏
                if (skinsAdded) continue;
                skinsAdded = true;
                var note = $"皮肤 {skinCount} 张";
                if (missingSkins > 0) note += $"（另有 {missingSkins} 张磁盘文件缺失，导出时跳过）";
                included.Add(new { path = SkinPreviewPath, bytes = skinBytes, note });
                continue;
            }
            included.Add(new { path = s.Entry, bytes = s.Bytes, note = s.Note });
        }

        var (cacheFiles, cacheBytes) = app.Meta.CacheUsage();

        var body = Json.Ok(new
        {
            included,
            excluded = Excluded.Select(e => new { name = e.Name, reason = e.Reason }),
            counts = new
            {
                users = app.Accounts.UserCount,
                skins = SkinStore.Count,
                files = srcs.Count,
            },
            // 附加信息（不影响上面的契约字段）：预览会展示的总体积与不打包的缓存占用
            totalBytes,
            cache = new { files = cacheFiles, bytes = cacheBytes },
            limitBytes = MaxTotalBytes,
            warning = WarnText,
        });
        await Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 接口：打包下载 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/export/zip —— 打包并下载。
    /// 顺序：鉴权 → 探测清单 → 预估体积（超限直接 500）→ 逐个读入内存（单个失败记 skipped）
    /// → 组装 zip（最后写 manifest.json）→ 设 Content-Disposition 再 Resp.Bytes。
    /// </summary>
    private static async Task ApiZip(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var srcs = BuildSources(app, out var missingSkins);

        // 第一道体积闸门：按文件长度预估，读都不读，避免为一个注定失败的请求做无用功
        var planned = srcs.Sum(s => s.Bytes);
        if (planned > MaxTotalBytes)
        {
            await TooLarge(ctx, planned);
            return;
        }

        var skipped = new List<(string Path, string Reason)>();
        if (missingSkins > 0)
            skipped.Add(("skins/*", $"{missingSkins} 张皮肤在磁盘上找不到对应文件，已跳过"));

        var loaded = new List<LoadedFile>(srcs.Count);
        long sum = 0;
        foreach (var s in srcs)
        {
            try
            {
                var bytes = File.ReadAllBytes(s.FullPath);
                sum += bytes.Length;
                // 第二道体积闸门：文件可能在探测之后变大，读入后再核一次
                if (sum > MaxTotalBytes)
                {
                    await TooLarge(ctx, sum);
                    return;
                }
                loaded.Add(new LoadedFile(s.Entry, bytes, s.Note));
            }
            catch (Exception ex)
            {
                // 单文件读失败不拖垮整次导出：跳过并留痕，由 manifest 告知服主
                skipped.Add((s.Entry, "读取失败: " + Brief(ex)));
                Log.Warn($"导出跳过文件 {s.Entry}: {ex.Message}");
            }
        }

        byte[] zip;
        try
        {
            zip = ComposeZip(app, loaded, skipped);
        }
        catch (Exception ex)
        {
            Log.Error($"整站数据导出打包失败: {ex}");
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "打包失败，请查看服务端日志"));
            return;
        }

        Log.Info($"整站数据导出: {loaded.Count} 个文件，{Shell.Bytes(zip.Length)}，跳过 {skipped.Count} 项");

        // 先设头再写正文：Resp.Bytes 会设状态码与 Content-Length，不会清掉已设的头
        var fileName = "xyl-export-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip";
        ctx.Response.Headers["Content-Disposition"] = "attachment; filename=\"" + fileName + "\"";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        await Resp.Bytes(ctx, 200, "application/zip", zip);
    }

    private static Task TooLarge(HttpContext ctx, long bytes) =>
        Resp.Json(ctx, 500, Json.Error("TOO_LARGE",
            $"待打包数据约 {Shell.Bytes(bytes)}，超过 {Shell.Bytes(MaxTotalBytes)} 上限；" +
            "请先清理皮肤或 cache 后再导出"));

    // ------------------------------ 打包核心 ------------------------------

    /// <summary>把已读入的文件 + manifest.json 写成 zip（内存中完成，体积已受上限约束）。</summary>
    private static byte[] ComposeZip(AppCtx app, List<LoadedFile> loaded,
        List<(string Path, string Reason)> skipped)
    {
        var manifest = BuildManifest(app, loaded, skipped);

        using var buffer = new MemoryStream(1 << 20);
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var f in loaded)
            {
                // 条目名是白名单里的常量拼接，不带任何磁盘绝对路径，天然无目录穿越
                var entry = archive.CreateEntry(f.Entry, CompressionLevel.Optimal);
                using var es = entry.Open();
                es.Write(f.Bytes, 0, f.Bytes.Length);
            }

            // manifest 放最后：此时 skipped 已经收集完整（包括读失败的那些）
            var man = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using var ms = man.Open();
            ms.Write(manifest, 0, manifest.Length);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// 生成 manifest.json：导出时间、服务器版本、计数、文件清单、跳过项、排除项与警告。
    /// 这里**只写文件名/字节数/说明**，绝不写 users.json 里的任何字段，也不写令牌。
    /// </summary>
    private static byte[] BuildManifest(AppCtx app, List<LoadedFile> loaded,
        List<(string Path, string Reason)> skipped)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var manifest = new
        {
            format = "xyl-export/1",
            exportedAt = now,
            exportedAtText = Shell.Time(now),
            serverVersion = ServerVersion(),
            counts = new
            {
                users = app.Accounts.UserCount,
                skins = SkinStore.Count,
                files = loaded.Count,
            },
            files = loaded.Select(f => new { path = f.Entry, bytes = f.Bytes.Length, note = f.Note }),
            skipped = skipped.Select(s => new { path = s.Path, reason = s.Reason }),
            excluded = Excluded.Select(e => new { name = e.Name, reason = e.Reason }),
            warning = WarnText,
        };
        return Utf8NoBom.GetBytes(Json.Serialize(manifest) + "\n");
    }

    /// <summary>程序集版本（"关于"页的 ServerVersion 是私有常量，这里取同样的构建信息来源）。</summary>
    private static string ServerVersion()
    {
        try
        {
            return typeof(FeatureExportAll).Assembly.GetName().Version?.ToString() ?? "-";
        }
        catch
        {
            return "-";
        }
    }

    // ------------------------------ 白名单装配 ------------------------------

    /// <summary>
    /// 逐项装配白名单：只加入"确实存在"的文件。缺文件不是错误（比如站点没设封禁、
    /// 没开维护），导出照常进行。missingSkins 返回磁盘上缺失的皮肤张数，供清单提示。
    /// </summary>
    private static List<SourceFile> BuildSources(AppCtx app, out int missingSkins)
    {
        var baseDir = AppContext.BaseDirectory;
        var list = new List<SourceFile>(16);
        missingSkins = 0;

        // 1) 账号库：优先用 Accounts 自己的路径（装配方式变了也还是对的）
        var usersPath = UsersPath(app);
        var usersBytes = Probe(usersPath);
        if (usersBytes >= 0)
            list.Add(new SourceFile("users.json", usersPath, usersBytes, "账号库（含密码哈希）", false));

        // 2) 皮肤元数据：用户名 → 模型/时间。导出后恢复时靠它把 <用户名>.png 映射回 UUID 文件名
        var skinsMapPath = Path.Combine(baseDir, "skins.json");
        var skinsMapBytes = Probe(skinsMapPath);
        if (skinsMapBytes >= 0)
            list.Add(new SourceFile("skins.json", skinsMapPath, skinsMapBytes, "皮肤元数据（用户名 → 模型/时间）", false));

        // 3) 皮肤 PNG：zip 里用可读的 <用户名>.png 命名（用户名只允许字母数字下划线）
        foreach (var skin in SkinStore.List())
        {
            var diskName = Accounts.StripDashes(skin.Uuid) + ".png";
            var path = Path.Combine(baseDir, "skins", diskName);
            var bytes = Probe(path);
            if (bytes < 0)
            {
                missingSkins++;
                continue;
            }

            var entryName = "skins/" + (Accounts.IsValidUsername(skin.Username)
                ? skin.Username
                : Accounts.StripDashes(skin.Uuid)) + ".png";
            list.Add(new SourceFile(entryName, path, bytes, $"玩家 {skin.Username} 的皮肤（{skin.Model}）", true));
        }

        // 4) 小型站点状态文件
        foreach (var (name, note) in StateFiles)
        {
            var path = Path.Combine(baseDir, name);
            var bytes = Probe(path);
            if (bytes >= 0) list.Add(new SourceFile(name, path, bytes, note, false));
        }

        return list;
    }

    /// <summary>账号库路径：Accounts.FilePath 取不到时退回运行目录下的 users.json。</summary>
    private static string UsersPath(AppCtx app)
    {
        try
        {
            var path = app.Accounts.FilePath;
            if (!string.IsNullOrEmpty(path)) return path;
        }
        catch (Exception ex)
        {
            Log.Warn($"读取 Accounts.FilePath 失败，退回 users.json: {ex.Message}");
        }
        return Path.Combine(AppContext.BaseDirectory, "users.json");
    }

    /// <summary>探测文件长度：不存在或读不到一律 -1（调用方据此跳过该项）。</summary>
    private static long Probe(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : -1L;
        }
        catch (Exception ex)
        {
            Log.Warn($"导出探测文件失败 {path}: {ex.Message}");
            return -1L;
        }
    }

    /// <summary>异常压成一行（写进 manifest 的 skipped，避免塞进整段堆栈）。</summary>
    private static string Brief(Exception ex)
    {
        var msg = ex.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return msg.Length > 160 ? msg[..160] + "…" : msg;
    }

    // ------------------------------ 页面骨架 ------------------------------
    // 注意：这里只有占位符 "-"，所有真实数字与清单都由脚本经鉴权接口取回后写入，
    // 因此未登录的访客从页面源码里看不到账号数、皮肤数或任何文件名。

    private const string Head =
        "<style>" +
        "#incList .xrow,#excList .xrow{padding:4px 0;border-bottom:1px dashed #eaeef2}" +
        "#incList .xrow:last-child,#excList .xrow:last-child{border-bottom:none}" +
        "#incList .mono,#excList .mono{overflow-wrap:anywhere}" +
        ".warnbox{border-left:4px solid #cf222e;background:#fff5f5;padding:10px 12px;border-radius:6px}" +
        "</style>";

    /// <summary>
    /// 页面正文：唯一一处动态文本是服务器版本号，按约定必须经 Shell.Esc 转义后再拼进 HTML。
    /// 其余数字与清单全部由前端经鉴权接口取回，页面源码里不含任何站点数据。
    /// </summary>
    private static string PageBody() => Body.Replace("@@VERSION@@", Shell.Esc(ServerVersion()));

    private const string Body = """
<div class="card">
  <h1>整站数据导出</h1>
  <p class="muted small">把换机器时真正需要带走的数据打成一个 zip：账号库、皮肤、站点配置与一份自描述的 manifest。运行期数据（缓存、备份、回收站、日志、报表）一律不打包。</p>
  <div class="warnbox mt">
    <p><span class="badge err">安全警告</span> <b>此导出包含 <code>users.json</code>（内有玩家密码哈希，可离线爆破），请妥善保管</b></p>
    <p class="small">不要上传到公共网盘、代码仓库或聊天群；传输完请立即删除临时副本。zip 里的玩家私信、封禁记录同样按敏感数据处理。</p>
    <p class="small muted">你的 <code>server.json</code>（管理员密码哈希、证书口令）与证书文件不会被包含在 zip 内：迁机时请手动单独拷贝这些文件，并在新机器上重新设置管理员密码。</p>
  </div>
</div>

<div class="card">
  <h2>概况</h2>
  <div class="grid">
    <div class="stat">
      <div class="k">账号数</div>
      <div class="v" id="s-users">-</div>
      <div class="sub">账号库里的玩家数</div>
    </div>
    <div class="stat">
      <div class="k">皮肤数</div>
      <div class="v" id="s-skins">-</div>
      <div class="sub">皮肤库记录数</div>
    </div>
    <div class="stat">
      <div class="k">缓存占用</div>
      <div class="v" id="s-cache">-</div>
      <div class="sub">cache/ 目录（不打包）</div>
    </div>
    <div class="stat">
      <div class="k">可导出文件数</div>
      <div class="v" id="s-files">-</div>
      <div class="sub">白名单文件数（另加 manifest.json）</div>
    </div>
  </div>
  <div class="toolbar mt">
    <button id="btnDl" type="button" class="primary">下载整站数据（zip）</button>
    <button id="btnRefresh" type="button">刷新清单</button>
    <span class="grow"></span>
    <span class="small muted" id="sizeHint"></span>
  </div>
  <div id="msg" class="msg"></div>
  <p class="muted small">下载走带管理员令牌的 fetch + blob（普通 &lt;a href&gt; 带不了 Bearer 头）。数据量大时打包需要几秒，请勿重复点击。</p>
</div>

<div class="card">
  <h2>导出清单预览</h2>
  <p class="muted small">左栏是会被打进 zip 的文件，右栏是被刻意排除的文件与原因 —— 一目了然，避免把凭据带出去。清单由鉴权接口实时生成，页面源码里不含任何数据。</p>
  <div class="grid grid-2">
    <div>
      <h3>会被打包 <span class="badge ok">白名单</span></h3>
      <div id="incList" class="small"></div>
      <div id="incEmpty" class="empty hidden">没有可打包的文件</div>
    </div>
    <div>
      <h3>被排除 <span class="badge err">不含凭据</span></h3>
      <div id="excList" class="small"></div>
    </div>
  </div>
  <p class="muted small mt">单个文件读取失败会被跳过，并在 zip 内的 <code>manifest.json</code> 的 <code>skipped</code> 里留一条记录，整体导出仍然成功。</p>
</div>

<div class="card">
  <h2>不会被打包的内容</h2>
  <ul class="small">
    <li><code>server.json</code>、<code>admin.password</code>、<code>*.pfx / *.pem / *.key</code>：含管理员凭据与证书口令</li>
    <li><code>cache/</code>：版本元数据缓存，体积大且能自动重建</li>
    <li><code>backups/</code>、<code>trash/</code>：历史备份与回收站，体积大且与迁机无关</li>
    <li><code>logs</code>、<code>audit.jsonl</code>、<code>report.json</code>：运行期日志与报表</li>
    <li>程序本体（<code>*.dll / *.exe / *.pdb / web.config</code>）：迁机时直接拷贝程序目录</li>
  </ul>
  <p class="muted small">zip 内的 <code>manifest.json</code> 记录了导出时间、服务器版本、文件清单、跳过项与排除原因；它本身不含任何密码、哈希或令牌。</p>
  <p class="muted small">当前服务器版本 <span class="mono">v@@VERSION@@</span>（同一版本号会写进 manifest.json，便于确认迁机前后一致）。</p>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 createElement + textContent）------------------------------
    // 页面里没有 innerHTML：清单里的文件名/说明一律 textContent 赋值，天然免疫注入。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var incList = document.getElementById('incList');
  var excList = document.getElementById('excList');
  var incEmpty = document.getElementById('incEmpty');
  var sizeHint = document.getElementById('sizeHint');
  var dlBtn = document.getElementById('btnDl');
  var refreshBtn = document.getElementById('btnRefresh');

  var busy = false; // 打包进行中，防止重复点击

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function setText(id, text){
    var el = document.getElementById(id);
    if (el) el.textContent = text;
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  function one(x){ return String(Math.round(x * 10) / 10); }
  function two(x){ return String(Math.round(x * 100) / 100); }

  /* 与 Shell.Bytes 同格式：B / KB / MB / GB */
  function fmtBytes(b){
    var v = Number(b);
    if (!isFinite(v) || v < 0) v = 0;
    if (v < 1024) return v + ' B';
    if (v < 1048576) return one(v / 1024) + ' KB';
    if (v < 1073741824) return one(v / 1048576) + ' MB';
    return two(v / 1073741824) + ' GB';
  }

  function fmtNum(n){
    var v = Number(n);
    return isFinite(v) ? String(v) : '-';
  }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  /* 统一请求：401 就地提示并清掉本地令牌；解析失败返回 null（调用方按"网络/解析错误"处理） */
  function api(url){
    return fetch(url, {headers: hdr(), cache: 'no-store'}).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    });
  }

  /* 一行清单项：徽标 + 等宽文件名 + 体积/说明 */
  function row(list, badgeCls, badgeText, name, meta, note){
    var box = document.createElement('div');
    box.className = 'xrow';

    var badge = document.createElement('span');
    badge.className = 'badge ' + badgeCls;
    badge.textContent = badgeText;
    box.appendChild(badge);

    var nm = document.createElement('span');
    nm.className = 'mono';
    nm.textContent = ' ' + name;
    box.appendChild(nm);

    if (meta) {
      var m = document.createElement('span');
      m.className = 'small muted nowrap';
      m.textContent = ' ' + meta;
      box.appendChild(m);
    }

    if (note) {
      var p = document.createElement('div');
      p.className = 'small muted';
      p.textContent = note;
      box.appendChild(p);
    }

    list.appendChild(box);
  }

  function clearList(el){
    while (el.firstChild) el.removeChild(el.firstChild);
  }

  function load(){
    return api('/api/v1/admin/export').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('清单加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var c = d.counts || {};
      var cache = d.cache || {};

      setText('s-users', fmtNum(c.users));
      setText('s-skins', fmtNum(c.skins));
      setText('s-files', fmtNum(c.files));
      setText('s-cache', fmtBytes(cache.bytes));

      clearList(incList);
      clearList(excList);

      var inc = d.included || [];
      var total = 0;
      for (var i = 0; i < inc.length; i++) {
        var it = inc[i] || {};
        total += Number(it.bytes) || 0;
        row(incList, 'ok', '打包', String(it.path || ''), fmtBytes(it.bytes), it.note || '');
      }
      if (!inc.length) {
        incEmpty.classList.remove('hidden');
      } else {
        incEmpty.classList.add('hidden');
      }

      var exc = d.excluded || [];
      for (var k = 0; k < exc.length; k++) {
        var ex = exc[k] || {};
        row(excList, 'err', '排除', String(ex.name || ''), '', ex.reason || '');
      }

      sizeHint.textContent = '预计未压缩合计 ' + fmtBytes(total) + '（上限 ' + fmtBytes(d.limitBytes) + '）';

      if (inc.length) {
        setMsg('清单已就绪，可以下载。', 'ok');
      } else if (atoken) {
        setMsg('当前没有可打包的文件：账号库与皮肤库可能都还是空的。', 'warn');
      }
    });
  }

  function stamp(){
    var d = new Date();
    return '' + d.getFullYear() + pad(d.getMonth() + 1) + pad(d.getDate()) +
      '-' + pad(d.getHours()) + pad(d.getMinutes()) + pad(d.getSeconds());
  }

  /* 下载：fetch + blob + createObjectURL（<a href> 带不了 Bearer，所以不用直链） */
  function download(){
    if (busy) return;
    if (!atoken) { setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err'); return; }

    busy = true;
    dlBtn.disabled = true;
    setMsg('正在打包…（数据量大时可能需要几秒，请勿关闭页面）');

    fetch('/api/v1/admin/export/zip', {headers: hdr(), cache: 'no-store'}).then(function(r){
      var ct = (r.headers.get('Content-Type') || '').toLowerCase();

      if (r.status === 401) {
        busy = false; dlBtn.disabled = false;
        fail401();
        return;
      }
      if (!r.ok) {
        busy = false; dlBtn.disabled = false;
        if (ct.indexOf('json') >= 0) {
          return r.json().then(function(j){
            setMsg('导出失败：' + errText(j), 'err');
          }, function(){
            setMsg('导出失败：HTTP ' + r.status, 'err');
          });
        }
        setMsg('导出失败：HTTP ' + r.status, 'err');
        return;
      }

      var cd = r.headers.get('Content-Disposition') || '';
      var hit = /filename="([^"]+)"/i.exec(cd);
      var name = hit ? hit[1] : ('xyl-export-' + stamp() + '.zip');

      return r.blob().then(function(blob){
        busy = false;
        dlBtn.disabled = false;
        if (!blob || !blob.size) { setMsg('导出失败：返回内容为空', 'err'); return; }

        var url = URL.createObjectURL(blob);
        var a = document.createElement('a');
        a.href = url;
        a.download = name;
        a.style.display = 'none';
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        setTimeout(function(){ URL.revokeObjectURL(url); }, 5000);

        setMsg('已开始下载：' + name + '（' + fmtBytes(blob.size) + '）。请妥善保管，含玩家密码哈希。', 'ok');
      }, function(){
        busy = false; dlBtn.disabled = false;
        setMsg('导出失败：无法读取下载内容', 'err');
      });
    }, function(){
      busy = false; dlBtn.disabled = false;
      setMsg('网络错误：无法连接服务端', 'err');
    });
  }

  /* ---------------- 事件绑定（无定时器：只在用户动作后拉数据） ---------------- */

  dlBtn.onclick = download;
  refreshBtn.onclick = function(){ load(); };

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    incEmpty.classList.remove('hidden');
    incEmpty.textContent = '未登录管理台，无法读取导出清单';
    excList.textContent = '';
  }
})();
""";
}
