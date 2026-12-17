// Panel.cs —— 内置 Web 面板的三个基础页面与共用样式（全部内嵌，不依赖 CDN/外部资源）
// 路由：GET /auth/login、GET /user、GET /admin、GET /assets/panel.css
// 说明：2026-12-10 起 Yggdrasil 元数据已迁到 /api/yggdrasil/*，根路径 GET / 现由
//       Panel.IndexPage 提供（200 + meta refresh 进面板，并带 ALI 头），供 authlib-injector
//       用根地址做服务发现。本文件其余页面仍不使用根路径。
// 页面内所有请求都用相对路径（如 fetch('/api/v1/...')），换端口/域名无需改页面。
namespace Xyl;

internal static class Panel
{
    /// <summary>共用样式：GET /assets/panel.css</summary>
    internal const string Css = """
:root{--bg:#f6f7f9;--fg:#1f2328;--muted:#656d76;--line:#d0d7de;--accent:#1f6feb;--ok:#1a7f37;--err:#cf222e;--card:#fff}
*{box-sizing:border-box}
body{margin:0;font:14px/1.6 "Segoe UI",Tahoma,Arial,sans-serif;background:var(--bg);color:var(--fg)}
header{background:#24292f;color:#fff;padding:12px 20px;display:flex;gap:16px;align-items:center;justify-content:space-between}
header .brand{font-weight:600;letter-spacing:.5px}
header nav a{color:#c9d1d9;text-decoration:none;margin-left:14px}
header nav a:hover{color:#fff}
main{max-width:880px;margin:24px auto;padding:0 16px}
.card{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:20px;margin-bottom:18px}
h1{font-size:18px;margin:0 0 14px}
h2{font-size:15px;margin:0 0 10px;color:var(--muted);font-weight:600}
label{display:block;margin:10px 0 4px;color:var(--muted);font-size:13px}
input{width:100%;padding:8px 10px;border:1px solid var(--line);border-radius:6px;font:inherit;background:#fff}
input:focus{outline:2px solid rgba(31,111,235,.35);border-color:var(--accent)}
button{padding:8px 16px;border:1px solid var(--line);border-radius:6px;background:#f6f8fa;font:inherit;cursor:pointer}
button:hover{background:#eef1f4}
button.primary{background:var(--accent);border-color:var(--accent);color:#fff}
button.primary:hover{filter:brightness(1.08)}
button.danger{color:var(--err)}
.row{display:flex;gap:10px;align-items:center;flex-wrap:wrap}
.mt{margin-top:14px}
.msg{margin-top:12px;font-size:13px;min-height:20px}
.msg.err{color:var(--err)}
.msg.ok{color:var(--ok)}
.kv{display:grid;grid-template-columns:150px 1fr;gap:6px 14px;font-size:13px}
.kv .k{color:var(--muted)}
.mono{font-family:Consolas,"Courier New",monospace}
table{width:100%;border-collapse:collapse;font-size:13px}
th,td{text-align:left;padding:8px 6px;border-bottom:1px solid var(--line);vertical-align:middle}
th{color:var(--muted);font-weight:600}
.dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:6px;background:#8c959f}
.dot.on{background:var(--ok)}
/* ---- 面板 UI kit —— 所有功能页共用；功能页自己的样式请写在该页 <style> 里，不要改本文件 ---- */
header nav a.active{color:#fff;font-weight:600;border-bottom:2px solid #58a6ff;padding-bottom:2px}
main{max-width:1040px}
.grid{display:grid;gap:14px;grid-template-columns:repeat(auto-fit,minmax(200px,1fr))}
.grid-2{display:grid;gap:14px;grid-template-columns:repeat(auto-fit,minmax(320px,1fr))}
.stat{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:14px 16px}
.stat .k{color:var(--muted);font-size:12px;margin-bottom:6px}
.stat .v{font-size:22px;font-weight:600;font-family:Consolas,monospace}
.stat .sub{color:var(--muted);font-size:12px;margin-top:4px}
.toolbar{display:flex;gap:8px;align-items:center;flex-wrap:wrap;margin-bottom:12px}
.toolbar input,.toolbar select{width:auto;min-width:130px}
select,textarea{padding:8px 10px;border:1px solid var(--line);border-radius:6px;font:inherit;background:#fff}
textarea{width:100%;min-height:90px;resize:vertical;font-family:Consolas,monospace;font-size:13px}
.badge{display:inline-block;padding:1px 8px;border-radius:10px;font-size:12px;background:#eaeef2;color:var(--muted)}
.badge.ok{background:#dafbe1;color:var(--ok)}
.badge.warn{background:#fff8c5;color:#9a6700}
.badge.err{background:#ffebe9;color:var(--err)}
.badge.info{background:#ddf4ff;color:#0969da}
.table-wrap{max-height:460px;overflow:auto;border:1px solid var(--line);border-radius:8px}
.table-wrap table th{position:sticky;top:0;background:var(--card);z-index:1}
table.zebra tbody tr:nth-child(even){background:#fafbfc}
tbody tr:hover{background:#f3f6fa}
.pager{display:flex;gap:8px;align-items:center;margin-top:10px;color:var(--muted);font-size:13px}
.empty{padding:22px;text-align:center;color:var(--muted)}
.bar{height:6px;background:#eaeef2;border-radius:4px;overflow:hidden}
.bar>i{display:block;height:100%;background:var(--accent)}
.spark{display:block;width:100%;height:56px}
.code{background:#0d1117;color:#c9d1d9;padding:12px;border-radius:6px;overflow:auto;font:12px/1.5 Consolas,monospace;max-height:340px;white-space:pre-wrap;word-break:break-all}
.toasts{position:fixed;right:16px;bottom:16px;display:flex;flex-direction:column;gap:8px;z-index:50}
.toast{background:#24292f;color:#fff;padding:10px 14px;border-radius:6px;font-size:13px;box-shadow:0 4px 14px rgba(0,0,0,.2)}
.toast.err{background:#a40e26}
.toast.ok{background:#116329}
.right{text-align:right}
.nowrap{white-space:nowrap}
.small{font-size:12px}
.pill{display:inline-block;padding:2px 10px;border:1px solid var(--line);border-radius:12px;font-size:12px;cursor:pointer;background:#fff}
.pill.on{background:var(--accent);border-color:var(--accent);color:#fff}
.flex{display:flex;gap:10px;align-items:center;flex-wrap:wrap}
.grow{flex:1}
.hidden{display:none}
/* ---- 导航「全部功能」分组下拉（Features.NavHtml 输出契约）---- */
.nav-more{position:relative;display:inline-block}
.nav-more-btn{font:inherit;color:inherit;cursor:pointer;padding:0;margin-left:14px;border:0;background:none}
.nav-more-btn:hover{color:#fff}
.nav-more-btn .caret{font-size:.8em;opacity:.7;margin-left:.2em}
.nav-more-btn .nav-count{display:inline-block;min-width:1.4em;padding:0 .35em;border-radius:999px;font-size:.72em;background:rgba(255,255,255,.16);color:inherit;text-align:center;vertical-align:middle;margin-left:.35em}
.nav-more-panel{position:absolute;top:100%;right:0;left:auto;margin-top:.4rem;min-width:22rem;max-width:min(46rem,92vw);max-height:min(70vh,32rem);overflow:auto;background:var(--card);color:var(--fg);border:1px solid var(--line);border-radius:8px;box-shadow:0 12px 32px rgba(0,0,0,.28);z-index:200;padding:.5rem;text-align:left}
.nav-more-panel.hidden{display:none}
.nav-more-search{width:100%;padding:.45rem .6rem;margin-bottom:.4rem;border-radius:6px;border:1px solid var(--line);background:#fff;color:inherit;font:inherit;outline:none}
.nav-more-search:focus{border-color:var(--accent);outline:2px solid rgba(31,111,235,.35)}
.nav-more-list{display:flex;flex-direction:column;gap:.5rem}
.nav-group-title{font-size:.72em;text-transform:uppercase;letter-spacing:.06em;opacity:.55;padding:.25rem .4rem .15rem}
.nav-group-links{display:grid;grid-template-columns:repeat(auto-fill,minmax(9rem,1fr));gap:.15rem}
.nav-group-links a{display:block;padding:.3rem .45rem;border-radius:6px;color:inherit;text-decoration:none;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.nav-group-links a:hover{background:rgba(0,0,0,.06);color:var(--accent)}
.nav-group-links a.active{color:var(--accent);font-weight:600;background:rgba(31,111,235,.10);border-bottom:0;padding-bottom:.3rem}
.nav-more-empty{padding:.8rem .4rem;opacity:.6;font-size:.9em}
@media (max-width:720px){
  .nav-more-panel{min-width:0;width:92vw;left:auto;right:0}
  .nav-group-links{grid-template-columns:repeat(auto-fill,minmax(7rem,1fr))}
}
""";

    /// <summary>
    /// GET / —— 入口页。返回 200 + meta refresh 到面板，而不是 302：
    /// authlib-injector 用根地址做服务发现时，200 + HTML 比 302 更稳（不必依赖它跟随重定向）。
    /// 管理台未启用时指向登录页，避免把用户送到一个 404。
    /// </summary>
    internal static string IndexPage(bool adminEnabled)
    {
        var target = adminEnabled ? "/admin" : "/auth/login";
        return "<!doctype html>\n"
             + "<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
             + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
             + "<meta http-equiv=\"refresh\" content=\"0; url=" + target + "\">"
             + "<title>XYL 服务端</title>"
             + "<link rel=\"stylesheet\" href=\"/assets/panel.css\"></head>"
             + "<body><header><span class=\"brand\">XYL</span></header>"
             + "<main><div class=\"card\"><h1>XYL 服务端</h1>"
             + "<p>正在前往 <a href=\"" + target + "\">" + target + "</a> …</p>"
             + "<p class=\"muted\">Yggdrasil API 前缀：<span class=\"mono\">/api/yggdrasil/</span></p>"
             + "</div></main></body></html>";
    }

    /// <summary>GET /auth/login —— 网页登录表单</summary>
    internal const string LoginPage = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>XYL 登录</title>
<link rel="stylesheet" href="/assets/panel.css">
</head>
<body>
<header><span class="brand">XYL</span><nav><a href="/auth/login">登录</a><a href="/user">我的账号</a></nav></header>
<main>
  <div class="card" style="max-width:420px;margin:40px auto">
    <h1>登录 XYL</h1>
    <form id="f" autocomplete="on">
      <label for="u">用户名</label>
      <input id="u" name="username" autocomplete="username" maxlength="16" required>
      <label for="p">密码</label>
      <input id="p" name="password" type="password" autocomplete="current-password" maxlength="64" required>
      <div class="mt"><button class="primary" type="submit">登录</button></div>
    </form>
    <div id="msg" class="msg"></div>
  </div>
</main>
<script>
(function(){
  var f=document.getElementById('f'),msg=document.getElementById('msg');
  f.addEventListener('submit',function(e){
    e.preventDefault();
    msg.className='msg';msg.textContent='登录中…';
    fetch('/api/v1/auth/login',{
      method:'POST',
      headers:{'Content-Type':'application/json'},
      body:JSON.stringify({username:document.getElementById('u').value,password:document.getElementById('p').value})
    }).then(function(r){return r.json();}).then(function(j){
      if(j&&j.ok){
        localStorage.setItem('xyl_token',j.data.token);
        localStorage.setItem('xyl_user',j.data.username);
        location.href='/user';
      }else{
        msg.className='msg err';
        msg.textContent=(j&&j.error&&j.error.message)||'登录失败';
      }
    }).catch(function(err){msg.className='msg err';msg.textContent='网络错误：'+err;});
  });
})();
</script>
</body>
</html>
""";

    /// <summary>GET /user —— 用户自助页（未登录跳登录页）</summary>
    internal const string UserPage = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>XYL 我的账号</title>
<link rel="stylesheet" href="/assets/panel.css">
</head>
<body>
<header><span class="brand">XYL</span><nav><a href="/user">我的账号</a><a href="/admin">管理台</a></nav></header>
<main>
  <div class="card">
    <h1>我的账号</h1>
    <div id="info" class="muted">加载中…</div>
    <div class="row mt"><button id="logout">退出登录</button><button id="reload">刷新</button></div>
  </div>
  <div class="card">
    <h2>修改密码</h2>
    <form id="pf">
      <label for="op">原密码</label>
      <input id="op" type="password" maxlength="64" autocomplete="current-password" required>
      <label for="np">新密码（1-64 位）</label>
      <input id="np" type="password" maxlength="64" autocomplete="new-password" required>
      <label for="np2">确认新密码</label>
      <input id="np2" type="password" maxlength="64" autocomplete="new-password" required>
      <div class="mt"><button class="primary" type="submit">修改密码</button></div>
    </form>
    <div id="pmsg" class="msg"></div>
  </div>
</main>
<script>
(function(){
  var token=localStorage.getItem('xyl_token');
  if(!token){location.href='/auth/login';return;}
  var info=document.getElementById('info');
  var pmsg=document.getElementById('pmsg');

  function fmt(ts){
    if(!ts)return '-';
    var d=new Date(ts*1000);
    return d.toLocaleString();
  }
  function authHeader(){return {'Authorization':'Bearer '+token};}

  function load(){
    info.textContent='加载中…';
    fetch('/api/v1/auth/me',{headers:authHeader()}).then(function(r){
      if(r.status===401){localStorage.removeItem('xyl_token');location.href='/auth/login';return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){info.textContent='加载失败：'+(j.error&&j.error.message||'未知');return;}
      // 用 DOM 与 textContent 渲染，天然避免 HTML 注入
      info.className='kv';
      info.textContent='';
      var rows=[['用户名',j.data.username],['UUID',j.data.uuid],['令牌签发时间',fmt(j.data.issuedAt)]];
      rows.forEach(function(pair){
        var k=document.createElement('div');k.className='k';k.textContent=pair[0];
        var v=document.createElement('div');v.className='mono';v.textContent=pair[1];
        info.appendChild(k);info.appendChild(v);
      });
    }).catch(function(err){info.textContent='网络错误：'+err;});
  }

  document.getElementById('reload').addEventListener('click',load);
  document.getElementById('logout').addEventListener('click',function(){
    fetch('/api/v1/auth/logout',{method:'POST',headers:authHeader()}).catch(function(){}).then(function(){
      localStorage.removeItem('xyl_token');location.href='/auth/login';
    });
  });
  document.getElementById('pf').addEventListener('submit',function(e){
    e.preventDefault();
    var op=document.getElementById('op').value,np=document.getElementById('np').value,np2=document.getElementById('np2').value;
    if(np!==np2){pmsg.className='msg err';pmsg.textContent='两次输入的新密码不一致';return;}
    pmsg.className='msg';pmsg.textContent='提交中…';
    fetch('/api/v1/user/password',{
      method:'POST',
      headers:{'Content-Type':'application/json','Authorization':'Bearer '+token},
      body:JSON.stringify({oldPassword:op,newPassword:np})
    }).then(function(r){return r.json();}).then(function(j){
      if(j&&j.ok){
        pmsg.className='msg ok';pmsg.textContent='密码已修改，请用新密码重新登录…';
        localStorage.removeItem('xyl_token');
        setTimeout(function(){location.href='/auth/login';},1200);
      }else{
        pmsg.className='msg err';pmsg.textContent=(j&&j.error&&j.error.message)||'修改失败';
      }
    }).catch(function(err){pmsg.className='msg err';pmsg.textContent='网络错误：'+err;});
  });
  load();
})();
</script>
</body>
</html>
""";

    /// <summary>管理台主体（不含 html/head/header，由 Shell.Admin 套壳）。</summary>
    private const string AdminBody = """
  <div id="loginBox" class="card" style="max-width:420px;margin:40px auto">
    <h1>管理员登录</h1>
    <form id="af">
      <label for="ap">管理员密码</label>
      <input id="ap" type="password" autocomplete="current-password" required>
      <div class="mt"><button class="primary" type="submit">登录</button></div>
    </form>
    <div id="amsg" class="msg"></div>
  </div>

  <div id="panel" class="hidden">
    <div class="card">
      <h1>服务状态</h1>
      <div id="stats" class="kv"></div>
      <div class="row mt"><button id="refresh">刷新</button><button id="exit">退出管理</button></div>
    </div>
    <div class="card">
      <h1>用户列表</h1>
      <table>
        <thead><tr><th>用户名</th><th>UUID</th><th>创建时间</th><th>状态</th><th>操作</th></tr></thead>
        <tbody id="users"></tbody>
      </table>
      <div id="umsg" class="msg"></div>
    </div>
  </div>
""";

    /// <summary>管理台脚本（由 Shell.Admin 放进 &lt;script&gt;）。</summary>
    private const string AdminScript = """
(function(){
  var atoken=localStorage.getItem('xyl_admin');
  var loginBox=document.getElementById('loginBox');
  var panel=document.getElementById('panel');
  var amsg=document.getElementById('amsg');
  var umsg=document.getElementById('umsg');
  var statsEl=document.getElementById('stats');
  var usersEl=document.getElementById('users');

  function h(){return {'Authorization':'Bearer '+atoken};}
  function fmt(ts){return ts?new Date(ts*1000).toLocaleString():'-';}

  function showLogin(){
    loginBox.classList.remove('hidden');
    panel.classList.add('hidden');
  }
  function showPanel(){
    loginBox.classList.add('hidden');
    panel.classList.remove('hidden');
  }
  function fail401(){
    localStorage.removeItem('xyl_admin');
    atoken=null;
    showLogin();
    amsg.className='msg err';
    amsg.textContent='管理员令牌无效或已过期，请重新登录';
  }

  function cell(tr,text,cls){
    var td=document.createElement('td');
    if(cls)td.className=cls;
    td.textContent=text;
    tr.appendChild(td);
    return td;
  }

  function loadStats(){
    fetch('/api/v1/admin/stats',{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){statsEl.textContent='加载失败：'+(j.error&&j.error.message||'未知');return;}
      statsEl.textContent='';
      var rows=[
        ['用户总数',String(j.data.users)],
        ['活跃令牌数',String(j.data.activeTokens)],
        ['已缓存版本数',String(j.data.versionsCached)],
        ['监听地址',j.data.bind+':'+j.data.port]
      ];
      rows.forEach(function(p){
        var k=document.createElement('div');k.className='k';k.textContent=p[0];
        var v=document.createElement('div');v.className='mono';v.textContent=p[1];
        statsEl.appendChild(k);statsEl.appendChild(v);
      });
    }).catch(function(err){statsEl.textContent='网络错误：'+err;});
  }

  function loadUsers(){
    fetch('/api/v1/admin/users',{headers:h()}).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){umsg.className='msg err';umsg.textContent='加载失败：'+(j.error&&j.error.message||'未知');return;}
      usersEl.textContent='';
      j.data.forEach(function(u){
        var tr=document.createElement('tr');
        // 用户名/uuid 一律用 textContent 写入，杜绝存储型 XSS
        cell(tr,u.username,'mono');
        cell(tr,u.uuid,'mono muted');
        cell(tr,fmt(u.createdAt),'muted');
        var st=document.createElement('td');
        var dot=document.createElement('span');
        dot.className='dot'+(u.iconline?' on':'');
        st.appendChild(dot);
        st.appendChild(document.createTextNode(u.iconline?'在线':'离线'));
        tr.appendChild(st);
        var op=document.createElement('td');
        var b1=document.createElement('button');b1.textContent='重置密码';
        b1.addEventListener('click',function(){resetPwd(u.username);});
        var b2=document.createElement('button');b2.textContent='踢下线';b2.className='danger';
        b2.style.marginLeft='6px';
        b2.addEventListener('click',function(){kick(u.username);});
        op.appendChild(b1);op.appendChild(b2);
        tr.appendChild(op);
        usersEl.appendChild(tr);
      });
      if(!j.data.length){umsg.className='msg';umsg.textContent='暂无用户';}
    }).catch(function(err){umsg.className='msg err';umsg.textContent='网络错误：'+err;});
  }

  function resetPwd(name){
    var np=prompt('为用户「'+name+'」设置新密码（1-64 位）：','');
    if(np===null)return;
    if(np.length<1||np.length>64){umsg.className='msg err';umsg.textContent='新密码长度需为 1-64 位';return;}
    fetch('/api/v1/admin/reset',{
      method:'POST',
      headers:{'Content-Type':'application/json','Authorization':'Bearer '+atoken},
      body:JSON.stringify({username:name,newPassword:np})
    }).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      umsg.className=j.ok?'msg ok':'msg err';
      umsg.textContent=j.ok?('已重置「'+name+'」的密码，并吊销其全部令牌'):('重置失败：'+(j.error&&j.error.message||'未知'));
      loadUsers();
    }).catch(function(err){umsg.className='msg err';umsg.textContent='网络错误：'+err;});
  }

  function kick(name){
    if(!confirm('确认踢下线「'+name+'」？该用户全部令牌将被吊销。'))return;
    fetch('/api/v1/admin/kick',{
      method:'POST',
      headers:{'Content-Type':'application/json','Authorization':'Bearer '+atoken},
      body:JSON.stringify({username:name})
    }).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      umsg.className=j.ok?'msg ok':'msg err';
      umsg.textContent=j.ok?('已将「'+name+'」踢下线'):('操作失败：'+(j.error&&j.error.message||'未知'));
      loadUsers();
    }).catch(function(err){umsg.className='msg err';umsg.textContent='网络错误：'+err;});
  }

  function loadAll(){loadStats();loadUsers();}

  document.getElementById('af').addEventListener('submit',function(e){
    e.preventDefault();
    amsg.className='msg';amsg.textContent='登录中…';
    fetch('/api/v1/admin/login',{
      method:'POST',headers:{'Content-Type':'application/json'},
      body:JSON.stringify({password:document.getElementById('ap').value})
    }).then(function(r){return r.json();}).then(function(j){
      if(j&&j.ok){
        atoken=j.data.token;
        localStorage.setItem('xyl_admin',atoken);
        amsg.textContent='';
        showPanel();
        loadAll();
      }else{
        amsg.className='msg err';
        amsg.textContent=(j&&j.error&&j.error.message)||'登录失败';
      }
    }).catch(function(err){amsg.className='msg err';amsg.textContent='网络错误：'+err;});
  });

  document.getElementById('refresh').addEventListener('click',loadAll);
  document.getElementById('exit').addEventListener('click',function(){
    localStorage.removeItem('xyl_admin');atoken=null;showLogin();
  });

  if(atoken){showPanel();loadAll();}else{showLogin();}
})();
""";

    /// <summary>GET /admin —— 管理台（仅在配置了 adminPassword 时提供）。导航栏由 Shell 动态生成。</summary>
    internal static string AdminPage() =>
        Shell.Admin("XYL 管理台", "/admin", AdminBody, script: AdminScript);
}
