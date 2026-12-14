// FeatureSkins.cs —— 面板功能：皮肤管理（XungYuSkins 服务端侧）
//
// 页面：GET  /admin/skins
// 接口：GET  /api/v1/admin/skins          皮肤清单 + 占用统计
//       POST /api/v1/admin/skins/upload   上传/覆盖玩家皮肤（JSON 里的 base64 PNG）
//       POST /api/v1/admin/skins/delete   删除玩家皮肤（需 confirm 与用户名一致）
//
// 职责：把 SkinStore 管理的皮肤库（skins/<uuid>.png + skins.json）可视化并可操作。
// 本文件只调用 SkinStore 的公开方法，不改动它，也不承担 Yggdrasil 侧逻辑
// （textures 属性由 SkinStore.TexturesProperty 注入 profile）。
//
// 安全边界（重要）：
//   1) 三个接口一律 RequireAdmin：皮肤是玩家可见资产，读写都必须管理员令牌；
//   2) 页面 HTML 里**不含任何皮肤数据**：清单由前端带 Bearer 调接口取回，
//      页面源码不泄露用户名与 UUID；
//   3) 进 HTML 的动态文本全部过 Shell.Esc；前端只用 createElement + textContent，
//      演示图 src 由 uuid 白名单字符拼出，含任何非 hex/横线字符就整行降级为纯文本；
//   4) 上传体积：base64 撑到 ~350KB，超过 Resp.ReadBody 的 64KB 上限，
//      所以上传接口自带 1MB 流式读取闸门，超限一律 413 PAYLOAD_TOO_LARGE；
//   5) PNG 的 magic / 尺寸（64x64 或 64x32）/ 256KB 体积校验全在 SkinStore.Set 里，
//      这里只负责解码与错误原文透传，避免两处校验逻辑漂移。
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureSkins : IFeature
{
    private const string PagePath = "/admin/skins";
    private const string ApiPath = "/api/v1/admin/skins";
    private const string UploadPath = "/api/v1/admin/skins/upload";
    private const string DeletePath = "/api/v1/admin/skins/delete";

    /// <summary>上传请求体上限：一份皮肤 PNG 最大 256KB，base64 后约 341KB，
    /// 留出 JSON 外壳余量后取 1MB；远小于默认请求体上限，正常请求不会被误杀。</summary>
    private const int MaxUploadBody = 1024 * 1024;

    /// <summary>与 SkinStore.ValidatePng 的上限保持一致：前端据此提前拦截，省一次往返。</summary>
    private const int MaxSkinBytes = 256 * 1024;

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "#rows img.skin{width:48px;height:48px;image-rendering:pixelated;" +
        "border:1px solid #d0d7de;border-radius:4px;background:#f6f8fa;display:block}" +
        "#upName{min-width:160px}" +
        "</style>";

    public string Id => "skins";

    public string Title => "皮肤管理";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("皮肤管理", PagePath, BodyHtml(), Head, Script));
        r.Get(ApiPath, ApiList);
        r.Post(UploadPath, ApiUpload);
        r.Post(DeletePath, ApiDelete);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/skins —— 皮肤清单快照。
    /// items 按用户名升序（SkinStore.List 已排序）；url 是相对本站的纹理路径，
    /// 与 Yggdrasil textures 属性里的 /skins/&lt;uuid&gt;.png 一致，便于在管理台上直接预览。
    /// </summary>
    private static async Task ApiList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var entries = SkinStore.List();
        long totalBytes = 0;
        foreach (var e in entries) totalBytes += e.Bytes;

        var body = Json.Ok(new
        {
            count = entries.Count,
            totalBytes,
            items = entries.Select(e => new
            {
                username = e.Username,
                uuid = e.Uuid,
                model = e.Model,
                updatedAt = e.UpdatedAt,
                bytes = e.Bytes,
                url = "/skins/" + Accounts.StripDashes(e.Uuid) + ".png",
            }),
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>
    /// POST /api/v1/admin/skins/upload —— 体 {"username","model","pngBase64"}。
    /// 注意：**不能**用 Resp.ReadBody（64KB 上限），base64 正常就在 340KB 量级，
    /// 因此走本文件的自带流式读取（1MB 上限，超限 413）。
    /// 保存前的所有校验都在 SkinStore.Set 内部，失败时把它给的 Error 原文回给前端。
    /// </summary>
    private static async Task ApiUpload(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var text = await ReadBodyLimited(ctx, MaxUploadBody);
        if (text is null)
        {
            await Resp.Json(ctx, 413,
                Json.Error("PAYLOAD_TOO_LARGE", $"上传请求体超过 {MaxUploadBody} 字节上限（皮肤 PNG 上限 {MaxSkinBytes} 字节）"));
            return;
        }
        if (!Program.TryParseObject(text, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象");
            return;
        }

        if (!Program.TryString(root, "pngBase64", out var b64))
        {
            await BadRequest(ctx, "缺少字符串字段 pngBase64（应为 PNG 文件的 base64，不带 data: 前缀）");
            return;
        }
        // 容错：前端若误把 data URL 整串发来，这里顺手剥掉前缀
        var comma = b64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
        if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
            b64 = b64[(comma + "base64,".Length)..];

        byte[] png;
        try
        {
            png = Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            await BadRequest(ctx, "pngBase64 不是合法的 base64 字符串");
            return;
        }
        if (png.Length == 0)
        {
            await BadRequest(ctx, "pngBase64 解码后为空，无法作为皮肤");
            return;
        }

        if (!Program.TryString(root, "username", out var rawName))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }
        var username = rawName.Trim();
        if (!Accounts.IsValidUsername(username))
        {
            await BadRequest(ctx, "用户名非法（长度或字符不符合账号规则）");
            return;
        }
        if (!app.Accounts.UserExists(username))
        {
            await Resp.Json(ctx, 404,
                Json.Error("NOT_FOUND", $"账号不存在: {username}（请先让玩家登录一次，或由管理员在用户管理里建号）"));
            return;
        }

        var model = "classic";
        if (Program.TryString(root, "model", out var rawModel)) model = rawModel.Trim();
        var normModel = model == "slim" ? "slim" : "classic";
        var (ok, error) = SkinStore.Set(username, png, normModel);
        if (!ok)
        {
            await BadRequest(ctx, string.IsNullOrEmpty(error) ? "皮肤校验未通过" : error);
            return;
        }

        Log.Info($"管理台上传皮肤: {username}（{normModel}，{png.Length} 字节）");
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            saved = true,
            username,
            model = normModel,
            bytes = png.Length,
        }));
    }

    /// <summary>
    /// POST /api/v1/admin/skins/delete —— 体 {"username":"Steve","confirm":"Steve"}。
    /// confirm 必须与 username 完全一致（大小写敏感），防止误删他人皮肤；
    /// 删除后玩家会退回默认皮肤（Yggdrasil profile 不再带 textures 属性）。
    /// </summary>
    private static async Task ApiDelete(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await BadRequest(ctx, "请求体超过 64KB 上限");
            return;
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象");
            return;
        }

        if (!Program.TryString(root, "username", out var rawName))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }
        var username = rawName.Trim();
        if (!Program.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, username, StringComparison.Ordinal))
        {
            await Resp.Json(ctx, 400,
                Json.Error("CONFIRM_MISMATCH", "confirm 必须与 username 完全一致（用于二次确认）"));
            return;
        }

        if (!SkinStore.Delete(username))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"该玩家没有已保存的皮肤: {username}"));
            return;
        }

        Log.Info($"管理台删除皮肤: {username}");
        await Resp.Json(ctx, 200, Json.Ok(new { deleted = true, username }));
    }

    // ------------------------------ 请求体工具 ------------------------------

    /// <summary>
    /// 读请求体（指定上限，默认 1MB）。返回 null 表示超限（调用方回 413）。
    /// 先看 ContentLength 快速拒绝，再流式累计，避免声明长度作假时把内存吃满。
    /// </summary>
    private static async Task<string?> ReadBodyLimited(HttpContext ctx, int max)
    {
        if (ctx.Request.ContentLength is long len && len > max) return null;
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        var total = 0;
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf)) > 0)
        {
            total += n;
            if (total > max) return null;
            ms.Write(buf, 0, n);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static Task BadRequest(HttpContext ctx, string message) =>
        Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", message));

    // ------------------------------ 页面骨架 ------------------------------
    // 注意：这里只有占位符 "-"，真实数字与条目由脚本经鉴权接口取回后写入。
    // {{BASE}} 在渲染时替换为纹理基址（服务端配置的公网 origin + /skins/<uuid>.png）。

    private const string BodyTemplate = """
<div class="card">
  <h1>皮肤管理</h1>
  <p class="muted small">玩家皮肤存放在服务端 <span class="mono">skins/&lt;uuid&gt;.png</span>，元数据在 <span class="mono">skins.json</span>。上传后 Yggdrasil profile 会自动带上 textures 属性，客户端下次进入世界或按 F5 重载皮肤即可看到。图片必须是 <b>64x64 或 64x32</b> 的 PNG，单文件不超过 256KB。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">已存皮肤数</div>
      <div class="v" id="c-count">-</div>
      <div class="sub">有皮肤的玩家数（每人一份）</div>
    </div>
    <div class="stat">
      <div class="k">总占用</div>
      <div class="v" id="c-bytes">-</div>
      <div class="sub">全部 PNG 文件字节数</div>
    </div>
    <div class="stat">
      <div class="k">纹理基址</div>
      <div class="v mono" id="c-base" style="font-size:13px;overflow-wrap:anywhere">{{BASE}}</div>
      <div class="sub">接口返回的 url 为相对路径 /skins/&lt;uuid&gt;.png</div>
    </div>
  </div>
</div>

<div class="card">
  <h2>已保存皮肤</h2>
  <div class="toolbar">
    <input id="q" type="search" placeholder="按用户名搜索…" autocomplete="off">
    <button id="btnRefresh" type="button">刷新</button>
    <span class="grow"></span>
    <span class="small muted" id="countNote"></span>
  </div>
  <div id="msg" class="msg"></div>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr>
        <th>用户名</th><th>UUID</th><th>模型</th><th>预览</th><th>大小</th><th>更新时间</th><th class="right">操作</th>
      </tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">暂无已保存皮肤</div>
  <div class="small mt muted">删除后该玩家会立刻退回默认皮肤（Steve/Alex），直到重新上传。</div>
</div>

<div class="card">
  <h2>上传皮肤</h2>
  <p class="muted small">账号必须<b>已存在</b>；皮肤会按 UUID 覆盖旧文件。提交时浏览器会把 PNG 读成 base64 一次性 POST 给服务端。</p>
  <div class="toolbar">
    <input id="upName" type="text" placeholder="玩家用户名" autocomplete="off" spellcheck="false">
    <select id="upModel">
      <option value="classic" selected>classic（64x64 / Steve）</option>
      <option value="slim">slim（64x64 纤细手臂 / Alex）</option>
    </select>
    <input id="upFile" type="file" accept="image/png">
    <button id="btnUpload" type="button" class="primary">上传</button>
  </div>
  <div id="upMsg" class="msg"></div>
  <div class="kv mt">
    <span class="k">文件要求</span><span class="small">PNG 格式，尺寸 64x64 或 64x32，≤ 256KB</span>
    <span class="k">覆盖规则</span><span class="small">同名（同 UUID）直接覆盖，无需先删除</span>
    <span class="k">生效时机</span><span class="small">客户端重载皮肤后生效（Yggdrasil profile 的 textures 属性）</span>
  </div>
</div>
""";

    /// <summary>把纹理基址填进模板；整串先转义再替换，避免 origin 里出现引号等字符破坏 HTML。</summary>
    private static string BodyHtml()
    {
        var origin = SkinStore.PublicOrigin.TrimEnd('/');
        var baseUrl = origin + "/skins/<uuid>.png";
        return BodyTemplate.Replace("{{BASE}}", Shell.Esc(baseUrl));
    }

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------
    // 不用 innerHTML 拼任何数据；用户名/UUID/错误消息一律 textContent 赋值，天然免疫注入。
    // 预览图 src 只在 uuid 全部由 0-9a-fA-F 与横线构成时才设置，否则该行只显示文字。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var upMsg = document.getElementById('upMsg');
  var wrap = document.getElementById('wrap');
  var rowsEl = document.getElementById('rows');
  var empty = document.getElementById('empty');
  var countNote = document.getElementById('countNote');
  var q = document.getElementById('q');
  var upName = document.getElementById('upName');
  var upModel = document.getElementById('upModel');
  var upFile = document.getElementById('upFile');
  var upBtn = document.getElementById('btnUpload');

  var MAX_BYTES = 262144;   // 256KB，与服务端一致
  var items = [];           // {username, uuid, model, updatedAt, bytes, url}
  var uploading = false;

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function setUpMsg(text, cls){
    upMsg.className = 'msg' + (cls ? ' ' + cls : '');
    upMsg.textContent = text || '';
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

  /* 与 Shell.Time 同格式：yyyy-MM-dd HH:mm:ss（这里用浏览器本地时区） */
  function fmtTime(ts){
    if (!ts) return '-';
    var d = new Date(ts * 1000);
    if (isNaN(d.getTime())) return '-';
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

  function clip(text, max){
    var s = String(text || '');
    return s.length > max ? s.slice(0, max) + '…' : s;
  }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  /* 统一请求：401 就地提示并清掉本地令牌；解析失败返回 null（调用方按"网络/解析错误"处理） */
  function api(url, payload){
    var opt = {headers: hdr(), cache: 'no-store'};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    });
  }

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = (text === null || text === undefined) ? '' : String(text);
    tr.appendChild(td);
    return td;
  }

  /* 去掉横线后必须是 32 位十六进制，否则不拼进 img.src（防注入 / 防脏数据） */
  function safeUuid(u){
    var s = String(u || '').replace(/-/g, '').toLowerCase();
    return /^[0-9a-f]{32}$/.test(s) ? s : '';
  }

  /* 一行：预览图用 createElement 生成，src 只由已验证的 uuid 拼出 */
  function rowOf(it){
    var tr = document.createElement('tr');
    cell(tr, it.username, 'mono');
    cell(tr, it.uuid, 'mono small');
    cell(tr, it.model === 'slim' ? 'slim' : 'classic');
    var tdImg = document.createElement('td');
    var uuid = safeUuid(it.uuid);
    if (uuid) {
      var img = document.createElement('img');
      img.className = 'skin';
      img.alt = it.username + ' 的皮肤';
      img.width = 48;
      img.height = 48;
      img.src = '/skins/' + uuid + '.png';
      tdImg.appendChild(img);
    } else {
      tdImg.textContent = 'UUID 非法';
      tdImg.className = 'small muted';
    }
    tr.appendChild(tdImg);
    cell(tr, fmtBytes(it.bytes), 'mono nowrap');
    cell(tr, fmtTime(it.updatedAt), 'nowrap');
    var td = cell(tr, '', 'right nowrap');
    var btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'danger';
    btn.textContent = '删除';
    btn.setAttribute('data-act', 'del');
    btn.setAttribute('data-name', it.username);
    td.appendChild(btn);
    return tr;
  }

  /* 用户名前端过滤 + 重绘（纯本地，不请求服务端） */
  function render(){
    var kw = (q.value || '').trim().toLowerCase();
    var show = [];
    for (var i = 0; i < items.length; i++) {
      if (kw && String(items[i].username).toLowerCase().indexOf(kw) < 0) continue;
      show.push(items[i]);
    }

    rowsEl.textContent = '';
    for (var k = 0; k < show.length; k++) rowsEl.appendChild(rowOf(show[k]));

    if (show.length) {
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    } else {
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
      empty.textContent = items.length ? '没有匹配的用户名' : '暂无已保存皮肤';
    }
    countNote.textContent = items.length
      ? ('显示 ' + show.length + ' / ' + items.length + ' 条')
      : '';
    return show.length;
  }

  function load(){
    return api('/api/v1/admin/skins').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var list = d.items || [];
      items = [];
      for (var i = 0; i < list.length; i++) {
        items.push({
          username: String(list[i].username || ''),
          uuid: String(list[i].uuid || ''),
          model: String(list[i].model || 'classic'),
          updatedAt: Number(list[i].updatedAt) || 0,
          bytes: Number(list[i].bytes) || 0,
          url: String(list[i].url || '')
        });
      }

      setText('c-count', String(d.count === undefined ? items.length : Number(d.count) || 0));
      setText('c-bytes', fmtBytes(d.totalBytes));

      var shown = render();
      setMsg('共 ' + items.length + ' 份皮肤' + (shown === items.length ? '' : '（当前搜索显示 ' + shown + ' 份）'));
    });
  }

  function delOne(name){
    if (!name) return;
    if (!atoken) { setMsg('尚未登录管理台，无法删除', 'err'); return; }
    if (!window.confirm('确认删除玩家 "' + name + '" 的皮肤？\n删除后玩家会退回默认皮肤。')) return;

    api('/api/v1/admin/skins/delete', {username: name, confirm: name}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('删除失败：' + errText(j), 'err'); return; }
      setMsg('已删除 ' + name + ' 的皮肤', 'ok');
      load();
    });
  }

  /* 取文件名后缀（不区分大小写），非 .png 直接拒 */
  function looksPng(file){
    var name = String(file.name || '').toLowerCase();
    return name.length > 4 && name.slice(-4) === '.png';
  }

  function upload(){
    if (uploading) return;

    var name = (upName.value || '').replace(/^\s+|\s+$/g, '');
    if (!name) { setUpMsg('请先填写玩家用户名', 'err'); upName.focus(); return; }

    var files = upFile.files;
    var file = (files && files.length) ? files[0] : null;
    if (!file) { setUpMsg('请选择一个 PNG 皮肤文件', 'err'); return; }
    if (!looksPng(file)) { setUpMsg('只接受 .png 文件（当前：' + clip(file.name, 60) + '）', 'err'); return; }
    if (!file.size) { setUpMsg('文件为空，请重新选择', 'err'); return; }
    if (file.size > MAX_BYTES) {
      setUpMsg('文件过大：' + fmtBytes(file.size) + '，上限 ' + fmtBytes(MAX_BYTES), 'err');
      return;
    }
    if (!atoken) { setUpMsg('尚未登录管理台，无法上传', 'err'); return; }

    uploading = true;
    upBtn.disabled = true;
    setUpMsg('正在读取并上传…（' + fmtBytes(file.size) + '）');

    var reader = new FileReader();
    reader.onerror = function(){
      uploading = false;
      upBtn.disabled = false;
      setUpMsg('读取本地文件失败，请重新选择文件', 'err');
    };
    reader.onload = function(){
      var raw = String(reader.result || '');
      var comma = raw.indexOf('base64,');
      var b64 = comma >= 0 ? raw.slice(comma + 7) : '';
      if (!b64) {
        uploading = false;
        upBtn.disabled = false;
        setUpMsg('读取结果不是 data URL，无法提取 base64', 'err');
        return;
      }

      api('/api/v1/admin/skins/upload', {username: name, model: upModel.value, pngBase64: b64}).then(function(j){
        uploading = false;
        upBtn.disabled = false;
        if (!j) { setUpMsg('上传失败：网络错误或响应不可解析', 'err'); return; }
        if (!j.ok) {
          /* 服务端不给过时，把它的错误原文显示出来（含 PNG 尺寸/magic 的具体原因） */
          setUpMsg('上传失败：' + errText(j), 'err');
          return;
        }
        var d = j.data || {};
        setUpMsg('已保存 ' + (d.username || name) + ' 的皮肤（' + (d.model === 'slim' ? 'slim' : 'classic') +
          '，' + fmtBytes(d.bytes) + '）', 'ok');
        upFile.value = '';
        load();
      });
    };
    reader.readAsDataURL(file);
  }

  /* ---------------- 事件绑定（无定时器：只在用户动作后拉数据） ---------------- */

  q.oninput = function(){ render(); };
  document.getElementById('btnRefresh').onclick = function(){ load(); };
  upBtn.onclick = upload;
  upModel.onchange = function(){
    setUpMsg('');
  };

  /* 删除按钮走事件委托：重绘后无需重新绑定，也不会泄漏闭包 */
  rowsEl.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== rowsEl) {
      if (t.getAttribute && t.getAttribute('data-act') === 'del') {
        delOne(t.getAttribute('data-name'));
        return;
      }
      t = t.parentNode;
    }
  };

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    render();
    wrap.classList.add('hidden');
    empty.classList.remove('hidden');
    empty.textContent = '未登录管理台，无法读取皮肤清单';
  }
})();
""";
}
