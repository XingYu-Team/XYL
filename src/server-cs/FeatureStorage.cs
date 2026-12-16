// FeatureStorage.cs —— 面板功能：存储与磁盘余量看板
//
// 页面：GET /admin/storage
// 接口：GET /api/v1/admin/storage
//
// 背景：users.json + backups/ + trash/ + cache/ + skins/ + skinpool/ + audit.jsonl 全在
//   同一块盘上。盘写满时 Accounts.Save() 返回 false，建号 / 改密 / 删号会全部失败，
//   而面板此前没有任何地方能看到余量。本功能把"还剩多少"直接摆出来。
//
// 安全边界（重要）：
//   1) 纯只读：本文件不包含任何 File.Delete / File.Move / File.Write* / Directory.Delete；
//      只做 Directory.Exists、EnumerateFileSystemInfos、FileInfo.Length 这类元信息读取。
//   2) 遍历有闸门：单个目录最多统计 MaxScanFiles 个文件、MaxScanDirs 个子目录，
//      触顶即停止累加并标记 truncated —— 防止在巨大目录（或误挂进来的整盘）上卡死请求。
//   3) 不跟进符号链接 / 联接点（ReparsePoint），避免目录环导致无限递归。
//   4) DriveInfo 对离线可移动盘、无权限卷会抛 IOException / UnauthorizedAccessException /
//      DriveNotFoundException，每项都单独 try/catch 降级成"读不到"，绝不让一项拖垮整个接口。
//   5) 页面 HTML 里不含任何真实数字，全部由前端带管理员 Bearer 调接口后 textContent 回填。
namespace Xyl;

internal sealed class FeatureStorage : IFeature
{
    private const string PagePath = "/admin/storage";
    private const string ApiPath = "/api/v1/admin/storage";

    private const long Giga = 1024L * 1024 * 1024;

    /// <summary>可用空间低于此值判 err（写满风险很高，尽快清理）。</summary>
    private const long FreeErrBytes = 1 * Giga;

    /// <summary>可用空间低于此值判 warn（还够用但需要留意）。</summary>
    private const long FreeWarnBytes = 5 * Giga;

    /// <summary>单个目录累计统计的文件数上限：触顶即停止累加并标记 truncated。</summary>
    private const int MaxScanFiles = 5000;

    /// <summary>单个目录访问的子目录数上限：防止"文件很少但目录极多"的树把请求拖住。</summary>
    private const int MaxScanDirs = 2000;

    /// <summary>需要统计的目录（相对 AppContext.BaseDirectory，输出时保留末尾斜杠便于阅读）。</summary>
    private static readonly string[] DirList =
    {
        "backups/",
        "trash/",
        "cache/",
        "skins/",
        "skinpool/",
    };

    /// <summary>需要统计的单文件（相对 AppContext.BaseDirectory）。</summary>
    private static readonly string[] FileList =
    {
        "users.json",
        "skins.json",
        "audit.jsonl",
        "audit.jsonl.1",
        "notices.json",
        "bans.json",
        "messages.json",
        "access.json",
        "tasks.json",
        "schedule.json",
        "report.json",
        "maintenance.json",
        "skinupload.json",
    };

    public string Id => "storage";

    public string Title => "存储余量";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("存储与磁盘余量", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiStorage);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/storage —— 磁盘余量 + 目录/文件占用。
    /// 返回里的路径一律是相对运行目录的写法（baseDir 单独给出），便于前端与日志对齐。
    /// </summary>
    private static async Task ApiStorage(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var baseDir = "";
        try
        {
            baseDir = AppContext.BaseDirectory;
        }
        catch (Exception ex)
        {
            // 理论上不会失败，但取不到也不能让接口整体 500
            Log.Warn($"存储看板读取运行目录失败: {ex.Message}");
        }

        // 磁盘：读不到就是读不到，交给前端显示"无法读取"，不编造数字
        var disk = ReadDisk(baseDir);

        // 运行目录总占用：与各子目录分别统计，互相印证（总占用一定 >= 各子目录之和里的最大值）
        var baseScan = ScanDir("", "");

        var dirs = new List<object>(DirList.Length);
        foreach (var rel in DirList)
        {
            var one = ScanDir(rel, rel);
            dirs.Add(new
            {
                path = one.RelPath,
                bytes = one.Bytes,
                files = one.Files,
                exists = one.Exists,
                truncated = one.Truncated,
                unreadable = one.Unreadable,
            });
        }

        var files = new List<object>(FileList.Length);
        foreach (var name in FileList)
        {
            var (bytes, exists) = ScanFile(name);
            files.Add(new
            {
                name,
                bytes,
                exists,
            });
        }

        var usedBytes = disk.TotalBytes > disk.FreeBytes ? disk.TotalBytes - disk.FreeBytes : 0;

        var body = Json.Ok(new
        {
            disk = new
            {
                name = disk.Name,
                totalBytes = disk.TotalBytes,
                freeBytes = disk.FreeBytes,
                usedBytes,
                freePercent = disk.FreePercent,
                level = LevelOf(disk),
                readable = disk.Readable,
            },
            dirs,
            files,
            baseDir,
            totalBytes = baseScan.Bytes,
            pending = new
            {
                totalFiles = baseScan.Files,
                truncated = baseScan.Truncated,
                unreadable = baseScan.Unreadable,
            },
            warning = WarningOf(disk),
        });
        await Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 磁盘 ------------------------------

    private sealed record DiskInfo(
        string Name, long TotalBytes, long FreeBytes, double FreePercent, bool Readable);

    /// <summary>
    /// 读运行目录所在卷的容量。任何一步失败都降级为 Readable=false + 全 0，
    /// 由前端显示"无法读取"而不是显示成"可用 0 字节"。
    /// DriveInfo 的坑：离线可移动盘、网络盘、被拔出/未就绪的卷，IsReady / TotalSize /
    /// AvailableFreeSpace 都可能抛 IOException；非 Windows 上 Path.GetPathRoot 还可能给空串。
    /// </summary>
    private static DiskInfo ReadDisk(string baseDir)
    {
        var name = "";
        try
        {
            var root = "";
            if (!string.IsNullOrEmpty(baseDir))
            {
                try
                {
                    root = Path.GetPathRoot(baseDir) ?? "";
                }
                catch (Exception ex)
                {
                    Log.Warn($"存储看板解析盘符失败: {ex.Message}");
                }
            }

            if (string.IsNullOrEmpty(root))
            {
                Log.Warn("存储看板取不到运行目录所在卷，磁盘信息降级为不可读");
                return new DiskInfo("", 0, 0, 0, false);
            }

            // "D:\" → "D:"，前端直接显示盘符
            name = root.TrimEnd('\\', '/');
            if (name.Length == 0) name = root;

            var di = new DriveInfo(root);
            if (!di.IsReady)
            {
                Log.Warn($"存储看板: 卷 {name} 未就绪（可能是离线的可移动盘）");
                return new DiskInfo(name, 0, 0, 0, false);
            }

            var total = di.TotalSize;
            var free = di.AvailableFreeSpace;
            if (total <= 0 || free < 0)
            {
                Log.Warn($"存储看板: 卷 {name} 容量数据异常（total={total}, free={free}）");
                return new DiskInfo(name, 0, 0, 0, false);
            }
            if (free > total) free = total; // 极少数聚合卷会给出这种数据，夹一下免得百分比为负

            var percent = Math.Round(free * 100.0 / total, 2);
            return new DiskInfo(name, total, free, percent, true);
        }
        catch (DriveNotFoundException ex)
        {
            Log.Warn($"存储看板: 盘不存在或已离线 [{name}]: {ex.Message}");
            return new DiskInfo(name, 0, 0, 0, false);
        }
        catch (IOException ex)
        {
            // 可移动盘被拔出、卷未挂载、设备读错误都会走到这里
            Log.Warn($"存储看板: 读取磁盘信息 IO 失败 [{name}]: {ex.Message}");
            return new DiskInfo(name, 0, 0, 0, false);
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Warn($"存储看板: 无权读取磁盘信息 [{name}]: {ex.Message}");
            return new DiskInfo(name, 0, 0, 0, false);
        }
        catch (Exception ex)
        {
            // 兜底：任何意外（老框架缺 API、卷类型特殊）都只降级这一项
            Log.Error($"存储看板: 读取磁盘信息未预期失败 [{name}]: {ex.Message}");
            return new DiskInfo(name, 0, 0, 0, false);
        }
    }

    /// <summary>free &lt; 1GB → err；&lt; 5GB → warn；其余 ok。读不到磁盘按 err 处理（宁可报警）。</summary>
    private static string LevelOf(DiskInfo disk)
    {
        if (!disk.Readable) return "err";
        if (disk.FreeBytes < FreeErrBytes) return "err";
        if (disk.FreeBytes < FreeWarnBytes) return "warn";
        return "ok";
    }

    /// <summary>无风险时返回空串；有风险时用大白话写清后果与建议（前端直接 textContent 显示）。</summary>
    private static string WarningOf(DiskInfo disk)
    {
        if (!disk.Readable)
        {
            return "读不到运行目录所在磁盘的容量信息（可能是可移动盘已拔出、卷未就绪或权限不足）。"
                 + "在确认磁盘状态之前，请先假定写入可能失败：建号 / 改密 / 删号都依赖落盘。";
        }
        var level = LevelOf(disk);
        if (level == "ok") return "";

        var head = level == "err"
            ? "磁盘快满了："
            : "磁盘余量偏低：";
        return head
             + $"运行目录所在卷 {disk.Name} 只剩 {Shell.Bytes(disk.FreeBytes)} 可用（占总容量 {disk.FreePercent}%）。"
             + "磁盘写满后 Accounts.Save() 会返回 false，建号 / 改密 / 删号会全部失败，"
             + "而日志里只会留一行 ERROR，面板其他地方看不到原因。"
             + "建议尽快腾空间：清理旧备份（backups/，最多保留 30 份）、"
             + "清空删号快照（trash/，最多 50 份）、清理版本缓存（cache/），"
             + "并检查 audit.jsonl 是否该轮转。";
    }

    // ------------------------------ 目录 / 文件统计 ------------------------------

    private sealed record DirUsage(
        string RelPath, long Bytes, int Files, bool Exists, bool Truncated, int Unreadable);

    private static DirUsage ScanDir(string rel, string label)
    {
        var files = 0;
        var unreadable = 0;
        long bytes = 0;
        var truncated = false;

        string full;
        try
        {
            full = rel.Length == 0
                ? AppContext.BaseDirectory
                : Path.Combine(AppContext.BaseDirectory, rel);
        }
        catch (Exception ex)
        {
            Log.Warn($"存储看板: 拼路径失败 [{label}]: {ex.Message}");
            return new DirUsage(label, 0, 0, false, false, 0);
        }

        var exists = false;
        try
        {
            exists = Directory.Exists(full);
        }
        catch (Exception ex)
        {
            // 路径非法（盘符已消失等）也算"不存在"
            Log.Warn($"存储看板: 目录探测失败 [{label}]: {ex.Message}");
            return new DirUsage(label, 0, 0, false, false, 0);
        }
        if (!exists) return new DirUsage(label, 0, 0, false, false, 0);

        // 广度优先：显式队列而不是递归，深度不受调用栈限制，也方便随时按闸门中断
        var pending = new Queue<string>();
        pending.Enqueue(full);
        var dirsSeen = 0;

        while (pending.Count > 0)
        {
            if (files > MaxScanFiles || dirsSeen > MaxScanDirs)
            {
                truncated = true;
                break;
            }

            var cur = pending.Dequeue();
            dirsSeen++;

            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(cur).EnumerateFileSystemInfos();
            }
            catch (Exception ex)
            {
                // 单个子目录不可读（权限 / 被占用 / 中途被删）：记一笔，继续统计其余部分
                unreadable++;
                Log.Warn($"存储看板: 无法枚举目录 [{cur}]: {ex.Message}");
                continue;
            }

            try
            {
                foreach (var entry in entries)
                {
                    if (files > MaxScanFiles)
                    {
                        truncated = true;
                        break;
                    }

                    FileAttributes attr;
                    try
                    {
                        attr = entry.Attributes;
                    }
                    catch (Exception)
                    {
                        unreadable++;
                        continue; // 属性都读不到就当它不存在，别把整个目录算成失败
                    }

                    // 符号链接 / 联接点一律不跟进：既不重复计算，也避免目录环
                    if ((attr & FileAttributes.ReparsePoint) != 0) continue;

                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        pending.Enqueue(entry.FullName);
                        continue;
                    }

                    files++;
                    var fi = entry as FileInfo;
                    if (fi is null) continue;
                    try
                    {
                        bytes += fi.Length;
                    }
                    catch (Exception ex)
                    {
                        unreadable++;
                        Log.Warn($"存储看板: 读文件大小失败 [{fi.FullName}]: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                // 枚举中途抛错（设备断开等）：保留已统计部分
                unreadable++;
                Log.Warn($"存储看板: 枚举目录中断 [{cur}]: {ex.Message}");
            }
        }

        return new DirUsage(label, bytes, files, true, truncated, unreadable);
    }

    /// <summary>单个文件的大小；不存在或读不到返回 Exists=false。</summary>
    private static (long Bytes, bool Exists) ScanFile(string name)
    {
        try
        {
            var fi = new FileInfo(Path.Combine(AppContext.BaseDirectory, name));
            if (!fi.Exists) return (0, false);
            return (fi.Length, true);
        }
        catch (Exception ex)
        {
            Log.Warn($"存储看板: 读文件信息失败 [{name}]: {ex.Message}");
            return (0, false);
        }
    }

    // ------------------------------ 页面 ------------------------------
    // 注意：body 里只有静态标签与占位 id，没有任何真实数字或路径；
    // 所有数据由脚本带管理员令牌调 /api/v1/admin/storage 取回后 textContent 写入。

    /// <summary>本页专用微调样式（共享 panel.css 不能改）。</summary>
    private const string Head =
        "<style>" +
        "/* panel.css 里没有 .muted 与 .msg.warn 的规则，本页补上（只作用于本页） */" +
        ".muted{color:var(--muted)}" +
        ".msg.warn{color:#9a6700}" +
        "#dirRows td.p, #fileRows td.p{overflow-wrap:anywhere}" +
        "#dBar{min-width:1px}" +
        "#riskBody ul{margin:6px 0 0;padding-left:20px}" +
        "#riskBody li{margin:2px 0}" +
        "</style>";

    private const string Body = """
<div class="card">
  <h1>存储与磁盘余量</h1>
  <p class="muted small">本页<b>只读</b>：只统计文件的大小与数量，<b>不会删除、移动或写入任何一个文件</b>。</p>
  <div class="toolbar">
    <button id="btnScan" type="button">重新扫描</button>
    <span class="grow"></span>
    <span class="small muted" id="scanAt">-</span>
  </div>
  <div id="msg" class="msg"></div>
</div>

<div class="card">
  <h2>磁盘</h2>
  <div class="grid">
    <div class="stat">
      <div class="k">总容量</div>
      <div class="v mono" id="dTotal">-</div>
      <div class="sub" id="dName">运行目录所在卷</div>
    </div>
    <div class="stat">
      <div class="k">已用</div>
      <div class="v mono" id="dUsed">-</div>
      <div class="sub" id="dUsedSub">-</div>
    </div>
    <div class="stat">
      <div class="k">可用</div>
      <div class="v mono" id="dFree">-</div>
      <div class="sub" id="dFreeSub">-</div>
    </div>
    <div class="stat">
      <div class="k">状态</div>
      <div class="v"><span class="badge" id="dLevel">-</span></div>
      <div class="sub" id="dLevelSub">-</div>
    </div>
  </div>
  <div class="bar mt"><i id="dBar" style="width:0%"></i></div>
  <p class="small muted mt" id="dHint">-</p>
</div>

<div class="card">
  <h2>目录占用</h2>
  <div class="table-wrap">
    <table class="zebra">
      <thead><tr><th>目录</th><th class="right">大小</th><th class="right">文件数</th><th>状态</th></tr></thead>
      <tbody id="dirRows"></tbody>
    </table>
  </div>
  <p class="small muted mt">单个目录最多统计 5000 个文件 / 2000 个子目录，触顶即停止累加并标记「已截断」——
    这是为了防止在超大目录上把请求卡死。符号链接与联接点不跟进。</p>
</div>

<div class="card">
  <h2>文件占用</h2>
  <div class="table-wrap">
    <table class="zebra">
      <thead><tr><th>文件</th><th class="right">大小</th><th>状态</th></tr></thead>
      <tbody id="fileRows"></tbody>
    </table>
  </div>
</div>

<div class="card">
  <h2>风险提示</h2>
  <div id="riskBody"><span class="muted small">正在读取…</span></div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 createElement + textContent）------------------------------

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var scanBtn = document.getElementById('btnScan');
  var scanAt = document.getElementById('scanAt');
  var dirRows = document.getElementById('dirRows');
  var fileRows = document.getElementById('fileRows');
  var riskBody = document.getElementById('riskBody');
  var dBar = document.getElementById('dBar');

  var scanning = false;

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

  function nowText(){
    var d = new Date();
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + ' ' +
      pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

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

  function fail401(){
    atoken = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = (text === null || text === undefined) ? '' : String(text);
    tr.appendChild(td);
    return td;
  }

  function badge(text, cls){
    var el = document.createElement('span');
    el.className = 'badge' + (cls ? ' ' + cls : '');
    el.textContent = text;
    return el;
  }

  /* ---------------- 磁盘卡 ---------------- */

  function renderDisk(d){
    var total = Number(d.totalBytes) || 0;
    var free = Number(d.freeBytes) || 0;
    var used = Number(d.usedBytes) || 0;
    var pct = Number(d.freePercent) || 0;
    var readable = (d.readable !== false) && total > 0;

    setText('dName', d.name ? ('卷 ' + d.name + '（运行目录所在）') : '运行目录所在卷');
    setText('dTotal', readable ? fmtBytes(total) : '-');
    setText('dUsed', readable ? fmtBytes(used) : '-');
    setText('dFree', readable ? fmtBytes(free) : '-');
    setText('dUsedSub', readable && total > 0 ? (two(Math.round(used / total * 1000) / 10) + '% 已用') : '-');
    setText('dFreeSub', readable ? (String(pct) + '% 可用') : '-');

    var lv = document.getElementById('dLevel');
    var level = String(d.level || 'ok');
    if (!readable) {
      if (lv) { lv.className = 'badge err'; lv.textContent = '无法读取'; }
      setText('dLevelSub', '磁盘未就绪或权限不足');
      dBar.style.width = '0%';
      setText('dHint', '读不到容量信息：可能是可移动盘已拔出、卷未就绪或权限不足。');
      return;
    }

    if (lv) {
      if (level === 'err') { lv.className = 'badge err'; lv.textContent = '空间告急'; }
      else if (level === 'warn') { lv.className = 'badge warn'; lv.textContent = '余量偏低'; }
      else { lv.className = 'badge ok'; lv.textContent = '充足'; }
    }
    setText('dLevelSub', level === 'err' ? '可用 < 1GB' : (level === 'warn' ? '可用 < 5GB' : '可用 ≥ 5GB'));

    /* 进度条表示"已用比例"，比可用比例更直观 */
    var usedPct = total > 0 ? (used / total * 100) : 0;
    if (usedPct < 0) usedPct = 0;
    if (usedPct > 100) usedPct = 100;
    dBar.style.width = (Math.round(usedPct * 10) / 10) + '%';

    setText('dHint', '进度条表示已用比例。可用空间低于 5GB 时写入就可能开始失败。');
  }

  /* ---------------- 目录表 ---------------- */

  function dirRow(label, bytes, files, exists, truncated, unreadable){
    var tr = document.createElement('tr');
    cell(tr, label, 'mono p');
    cell(tr, exists ? fmtBytes(bytes) : '-', 'right mono nowrap');
    cell(tr, exists ? String(files) : '-', 'right mono nowrap');

    var td = document.createElement('td');
    if (!exists) {
      td.appendChild(badge('不存在', ''));
    } else if (truncated) {
      td.appendChild(badge('已截断', 'warn'));
    } else if (unreadable > 0) {
      td.appendChild(badge('部分不可读 ' + unreadable, 'warn'));
    } else {
      td.appendChild(badge('已统计', 'ok'));
    }
    tr.appendChild(td);
    return tr;
  }

  function renderDirs(dirs, baseDir, totalBytes, pending){
    dirRows.textContent = '';

    var p = pending || {};
    var baseTrunc = (p.truncated === true);
    dirRows.appendChild(dirRow(
      '运行目录总占用',
      Number(totalBytes) || 0,
      Number(p.totalFiles) || 0,
      true,
      baseTrunc,
      Number(p.unreadable) || 0
    ));

    for (var i = 0; i < dirs.length; i++) {
      var d = dirs[i] || {};
      dirRows.appendChild(dirRow(
        String(d.path || ''),
        Number(d.bytes) || 0,
        Number(d.files) || 0,
        d.exists === true,
        d.truncated === true,
        Number(d.unreadable) || 0
      ));
    }

    var sub = document.createElement('tr');
    var tdL = document.createElement('td');
    tdL.className = 'small muted';
    tdL.setAttribute('colspan', '4');
    tdL.textContent = '统计基准：' + String(baseDir || '-');
    sub.appendChild(tdL);
    dirRows.appendChild(sub);
  }

  /* ---------------- 文件表 ---------------- */

  function renderFiles(files){
    fileRows.textContent = '';
    for (var i = 0; i < files.length; i++) {
      var f = files[i] || {};
      var tr = document.createElement('tr');
      cell(tr, String(f.name || ''), 'mono p');
      cell(tr, f.exists === true ? fmtBytes(Number(f.bytes) || 0) : '-', 'right mono nowrap');
      var td = document.createElement('td');
      if (f.exists === true) td.appendChild(badge('存在', 'ok'));
      else td.appendChild(badge('不存在', ''));
      tr.appendChild(td);
      fileRows.appendChild(tr);
    }
  }

  /* ---------------- 风险提示 ---------------- */

  function renderRisk(level, warning, d){
    riskBody.textContent = '';

    var readable = (d && d.readable !== false) && (Number(d && d.totalBytes) > 0);
    var lv = String(level || 'ok');

    if (readable && lv === 'ok') {
      var ok = document.createElement('p');
      ok.className = 'small muted';
      ok.textContent = '当前可用空间充足（可用 ' + fmtBytes(Number(d.freeBytes) || 0) +
        '，共 ' + fmtBytes(Number(d.totalBytes) || 0) + '），暂无落盘风险。';
      riskBody.appendChild(ok);

      var tip = document.createElement('p');
      tip.className = 'small muted';
      tip.textContent = '提醒：备份（backups/）最多 30 份、删号快照（trash/）最多 50 份，' +
        '长期运行后 ' + 'audit.jsonl 也会持续增长，建议定期看一眼这里的数字。';
      riskBody.appendChild(tip);
      return;
    }

    var head = document.createElement('p');
    head.className = 'msg ' + (lv === 'err' ? 'err' : 'warn');
    head.textContent = warning || (readable
      ? '磁盘余量偏低，请留意。'
      : '读不到磁盘容量信息，请先确认磁盘状态。');
    riskBody.appendChild(head);

    var title = document.createElement('p');
    title.className = 'small';
    title.textContent = '怎么办：';
    riskBody.appendChild(title);

    var ul = document.createElement('ul');
    var items = [
      '清理旧备份：backups/ 里只留必要的几份（上限 30 份，但不需要留满）。',
      '清理删号快照：trash/ 里的快照（上限 50 份）确认不再需要就可以删。',
      '清理版本缓存：cache/ 里的 version_*.json 被删后下次请求会自动重建。',
      '检查 audit.jsonl：审计日志持续追加，必要时让它轮转到 audit.jsonl.1 之外。',
      '扩容或搬家：若以上都不够，把整个运行目录迁到更大的盘。'
    ];
    for (var i = 0; i < items.length; i++) {
      var li = document.createElement('li');
      li.className = 'small';
      li.textContent = items[i];
      ul.appendChild(li);
    }
    riskBody.appendChild(ul);

    var warn = document.createElement('p');
    warn.className = 'small muted mt';
    warn.textContent = '为什么要看这个：磁盘写满时 Accounts.Save() 返回 false，' +
      '建号 / 改密 / 删号会全部失败，日志里只留一行 ERROR —— 面板其他页面看不出原因。';
    riskBody.appendChild(warn);
  }

  /* ---------------- 加载 ---------------- */

  function load(){
    if (scanning) return;
    scanning = true;
    scanBtn.disabled = true;
    setMsg('正在扫描…');

    fetch('/api/v1/admin/storage', {headers: hdr(), cache: 'no-store'}).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    }).then(function(j){
      scanning = false;
      scanBtn.disabled = false;
      if (!j) { if (!msg.textContent) setMsg('读取失败', 'err'); return; }
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var disk = d.disk || {};
      renderDisk(disk);
      renderDirs(d.dirs || [], d.baseDir, d.totalBytes, d.pending);
      renderFiles(d.files || []);
      renderRisk(disk.level, d.warning, disk);

      scanAt.textContent = '扫描于 ' + nowText();
      if (disk.level === 'err') setMsg('磁盘可用空间告急，请尽快清理。', 'err');
      else if (disk.level === 'warn') setMsg('磁盘余量偏低，建议清理旧备份与缓存。', 'warn');
      else setMsg('');
    });
  }

  scanBtn.onclick = load;

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    scanAt.textContent = '-';
  }
})();
""";
}
