// BuiltInPages.cs —— 宿主内建 HTML 页：GET /（入口页）与 GET /admin/plugins（插件状态页，不计入 37 功能）。
// ALI 由 Web 层对 HTML 自动注入；页面脚本遵循 ES5、零 innerHTML、无定时器，令牌只从 localStorage 读（05 §3）。
namespace XingYu.Server.App;

internal static class BuiltInPages
{
    /// <summary>GET / —— 200 + meta refresh 跳面板（不是 302：authlib-injector 用根地址做服务发现时更稳）。</summary>
    public static string RootPage(bool adminEnabled)
    {
        var target = adminEnabled ? "/admin" : "/auth/login";
        return "<!doctype html>\n"
             + "<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
             + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
             + "<meta http-equiv=\"refresh\" content=\"0; url=" + target + "\">"
             + "<title>XYL 服务端</title>"
             + "<link rel=\"stylesheet\" href=\"/panel/asset/wwwroot/panel.css\"></head>"
             + "<body><header><span class=\"brand\">XYL</span></header>"
             + "<main><div class=\"card\"><h1>XYL 服务端</h1>"
             + "<p>正在前往 <a href=\"" + target + "\">" + target + "</a> …</p>"
             + "<p class=\"muted\">Yggdrasil API 前缀：<span class=\"mono\">/api/yggdrasil/</span></p>"
             + "</div></main></body></html>";
    }

    /// <summary>
    /// GET /admin/plugins —— 插件状态页（宿主内建）。页面壳本身不含数据，管理员令牌由前端从
    /// localStorage[xyl_admin] 读取后调用 /api/v1/admin/plugins；401 由 panel.js 统一处理。
    /// </summary>
    public const string PluginsPage = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>插件状态 · XYL</title>
<link rel="stylesheet" href="/panel/asset/wwwroot/panel.css">
<style>
table{width:100%;border-collapse:collapse;font-size:13px}
th,td{border-bottom:1px solid var(--line);padding:8px 6px;text-align:left;vertical-align:top}
th{color:var(--muted);font-weight:600;white-space:nowrap}
td.actions{white-space:nowrap}
td.actions button{margin-right:4px;padding:4px 10px;font-size:12px}
.mono{font-family:Consolas,Menlo,monospace}
</style>
</head>
<body>
<header><span class="brand">XYL</span><nav><a href="/admin">总览</a><a href="/admin/plugins" class="active">插件状态</a></nav></header>
<main>
  <div class="card">
    <h1>插件状态</h1>
    <p class="muted">宿主内建页（不计入 37 个面板功能）。v1 仅支持对 T3 特性插件启用/停用/重载；T1/T2 固定随宿主运行。停用持有 A 级端点的插件需二次确认。</p>
    <div id="msg" class="muted">正在加载…</div>
    <table>
      <thead><tr><th>id</th><th>名称</th><th>版本</th><th>层级</th><th>状态</th><th>依赖</th><th>最近日志</th><th>操作</th></tr></thead>
      <tbody id="pluginRows"></tbody>
    </table>
  </div>
</main>
<script src="/panel/asset/wwwroot/panel.js"></script>
<script>
(function () {
  'use strict';
  var rows = document.getElementById('pluginRows');
  var msgEl = document.getElementById('msg');
  function msg(text) { msgEl.textContent = text === undefined || text === null ? '' : String(text); }

  function clear(node) { while (node.firstChild) { node.removeChild(node.firstChild); } }

  function act(id, action, confirmed) {
    var body = { id: id };
    if (confirmed) { body.confirm = true; }
    window.XYL.adminPost('/api/v1/admin/plugins/' + action, body).then(function (j) {
      if (!j.ok && j.error && j.error.code === 'CONFIRMATION_REQUIRED' && !confirmed) {
        if (window.confirm(j.error.message)) { act(id, action, true); }
        return;
      }
      if (j.ok) {
        msg((j.data && j.data.message) ? j.data.message : '操作完成');
      } else {
        msg(window.XYL.message(j, '操作失败'));
      }
      load();
    });
  }

  function addRow(p) {
    var tr = document.createElement('tr');
    tr.appendChild(window.XYL.text('td', p.id, 'mono'));
    tr.appendChild(window.XYL.text('td', p.name));
    tr.appendChild(window.XYL.text('td', p.version));
    tr.appendChild(window.XYL.text('td', 'T' + p.tier));
    tr.appendChild(window.XYL.text('td', p.enabled ? '启用' : '停用'));
    tr.appendChild(window.XYL.text('td', (p.depends && p.depends.join) ? p.depends.join(', ') : '-'));
    tr.appendChild(window.XYL.text('td', p.lastLog ? p.lastLog : '-'));

    var actions = document.createElement('td');
    actions.className = 'actions';
    if (p.tier === 3) {
      var buttons = [
        { action: 'reload', label: '重载' },
        { action: 'enable', label: '启用' },
        { action: 'disable', label: '停用' }
      ];
      for (var b = 0; b < buttons.length; b++) {
        (function (action, label) {
          var btn = document.createElement('button');
          btn.type = 'button';
          btn.textContent = label;
          btn.addEventListener('click', function () { act(p.id, action, false); });
          actions.appendChild(btn);
        })(buttons[b].action, buttons[b].label);
      }
    } else {
      actions.appendChild(window.XYL.text('span', '固定（T' + p.tier + '）', 'muted'));
    }
    tr.appendChild(actions);
    rows.appendChild(tr);
  }

  function load() {
    window.XYL.adminGet('/api/v1/admin/plugins').then(function (j) {
      clear(rows);
      if (!j.ok) { msg(window.XYL.message(j, '加载失败')); return; }
      var list = (j.data && j.data.plugins) ? j.data.plugins : [];
      if (!list.length) { msg('没有插件记录'); return; }
      msg('共 ' + list.length + ' 个插件');
      for (var i = 0; i < list.length; i++) { addRow(list[i]); }
    });
  }

  load();
})();
</script>
</body>
</html>
""";
}
