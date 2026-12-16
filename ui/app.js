// XYL 客户端前端逻辑（PCL 风格布局 + 星空主题）
'use strict';

(function () {
  const $ = (id) => document.getElementById(id);

  const el = {
    statusDot: $('statusDot'),
    mainnav: $('mainnav'),
    authSwitch: $('authSwitch'),
    avatar: $('avatar'),
    sideForm: $('sideForm'),
    sideUser: $('sideUser'),
    username: $('username'),
    password: $('password'),
    loginBtn: $('loginBtn'),
    loginHint: $('loginHint'),
    whoName: $('whoName'),
    whoUuid: $('whoUuid'),
    btnStart: $('btnStart'),
    startTitle: $('startTitle'),
    startSub: $('startSub'),
    btnVersions: $('btnVersions'),
    btnVersionSettings: $('btnVersionSettings'),
    heroVersion: $('heroVersion'),
    heroHint: $('heroHint'),
    versionList: $('versionList'),
    versionHint: $('versionHint'),
    refreshBtn: $('refreshBtn'),
    serverBase: $('serverBase'),
    saveServerBase: $('saveServerBase'),
    reloadServerBase: $('reloadServerBase'),
    serverBaseHint: $('serverBaseHint'),
    log: $('log'),
  };

  // 版本设置页（#sub-versionsettings）专用元素，id 统一 vs 前缀，避免撞既有 id
  const vsEl = {
    status: $('vsStatus'),
    memory: $('vsMemory'),
    memoryVal: $('vsMemoryVal'),
    javaExe: $('vsJavaExe'),
    javaProbe: $('vsJavaProbe'),
    javaAuto: $('vsJavaAuto'),
    javaPickWrap: $('vsJavaPickWrap'),
    javaPick: $('vsJavaPick'),
    javaHint: $('vsJavaHint'),
    jvmArgs: $('vsJvmArgs'),
    resW: $('vsResW'),
    resH: $('vsResH'),
    save: $('vsSave'),
    reload: $('vsReload'),
    hint: $('vsHint'),
  };

  let seq = 0;
  let session = null;       // { username, uuid, accessToken }
  let versions = [];        // 版本数组
  let selectedVersion = ''; // 当前选中版本 id
  let launching = false;
  let authMode = 'offline'; // 'offline' | 'skins'(XungYuSkins 外置登录)

  window.xylLog = function (msg) { log(msg); };

  // native 侧在游戏进程退出时调用（见 src/main/xyl_launch.cpp 的 ProcessWatcher）：
  //   window.__xylGameExit({ code: -1073741819, text: '0xC0000005', desc: '访问冲突' })
  // 退出码 0 视为正常关闭，只记一行；非 0 用醒目样式并提示去看日志。
  window.__xylGameExit = function (e) {
    const code = e && typeof e.code === 'number' ? e.code : null;
    const hex = (e && e.text) || (code === null ? '?' : '0x' + (code >>> 0).toString(16).toUpperCase());
    const desc = (e && e.desc) || '';
    launching = false;
    const hint = code === 0
      ? '游戏已正常退出'
      : '游戏异常退出：' + hex + (desc ? '（' + desc + '）' : '') + '，请查看上方日志';
    log(hint);
    return true;
  };

  function log(msg) {
    const text = String(msg == null ? '' : msg);
    if (text === '__XYL_LAUNCH_OK__') {
      setHero('游戏已启动，请在游戏窗口内操作', true);
      log('[ok] 启动完成');
      return;
    }
    if (text === '__XYL_LAUNCH_FAILED__') {
      setHero('启动失败，详见日志', false);
      log('[fail] 启动失败');
      return;
    }
    try { console.log('XYL ' + text); } catch (e) { /* ignore */ }
    const t = new Date().toTimeString().slice(0, 8);
    el.log.textContent += '[' + t + '] ' + text + '\n';
    el.log.scrollTop = el.log.scrollHeight;
  }

  function setStatus(ok, text) {
    el.statusDot.className = 'dot ' + (ok ? 'ok' : 'bad');
    el.statusDot.title = text || '';
    if (text) log(text);
  }

  function setHint(node, text, kind) {
    if (!node) return;
    node.textContent = text || '';
    node.className = 'hint' + (kind ? ' ' + kind : '');
  }

  function setHero(text, ok) {
    el.heroHint.textContent = text || '';
    el.heroHint.style.color = ok === true ? '#34d399' : (ok === false ? '#f87171' : '');
  }

  // ---------------- 导航 ----------------
  function initNavigation() {
    el.mainnav.addEventListener('click', (e) => {
      const btn = e.target.closest('.nav-item');
      if (!btn) return;
      const page = btn.dataset.page;
      document.querySelectorAll('.nav-item').forEach((n) => {
        n.classList.toggle('active', n === btn);
      });
      document.querySelectorAll('.page').forEach((p) => {
        p.classList.toggle('active', p.id === 'page-' + page);
      });
      if (page === 'settings') loadServerConfig();
    });

    // 左侧三个按钮 = 右侧子页切换
    const sideBtns = [el.btnStart, el.btnVersions, el.btnVersionSettings];
    sideBtns.forEach((btn) => {
      btn.addEventListener('click', () => {
        const sub = btn.dataset.sub;
        // 「开始游戏」在已登录且有版本时直接启动
        if (btn === el.btnStart && session && selectedVersion) {
          doLaunch();
          return;
        }
        showSubPage(sub, btn);
        if (btn === el.btnVersionSettings) vsEnter();
        if (btn === el.btnStart) {
          if (!session) setHero('请先在左侧登录', false);
          else if (!selectedVersion) setHero('请先选择游戏版本', false);
        }
      });
    });

    // XungYuSkins / 离线 切换
    el.authSwitch.addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      authMode = btn.dataset.mode === 'skins' ? 'skins' : 'offline';
      el.authSwitch.querySelectorAll('.pill').forEach((p) => {
        p.classList.toggle('active', p === btn);
      });
      setHint(el.loginHint, '', '');
      log('登录方式：' + (authMode === 'skins' ? 'XungYuSkins' : '离线'));
    });
  }

  function showSubPage(name, btn) {
    [el.btnStart, el.btnVersions, el.btnVersionSettings].forEach((b) => {
      b.classList.toggle('active', btn ? b === btn : b.dataset.sub === name);
    });
    document.querySelectorAll('.subpage').forEach((p) => {
      p.classList.toggle('active', p.id === 'sub-' + name);
    });
  }

  // ---------------- RPC ----------------
  function waitForRpc(timeoutMs) {
    return new Promise((resolve, reject) => {
      const started = Date.now();
      (function poll() {
        if (typeof window.xylRpc === 'function') { resolve(); return; }
        if (Date.now() - started > timeoutMs) {
          reject(new Error('xylRpc 未注入：message router 不可用'));
          return;
        }
        setTimeout(poll, 50);
      })();
    });
  }

  function rpc(path, method, body) {
    return new Promise((resolve, reject) => {
      const payload = { id: ++seq, path: path, method: method || 'GET' };
      if (body !== undefined && body !== null) payload.body = body;
      window.xylRpc({
        request: JSON.stringify(payload),
        onSuccess: (text) => {
          let json = null;
          try { json = JSON.parse(text); } catch (e) {
            log('响应不是合法 JSON：' + String(text).slice(0, 200));
          }
          resolve({ json: json, raw: text });
        },
        onFailure: (code, message) => {
          reject(new Error('RPC 失败(' + code + ')：' + message));
        },
      });
    });
  }

  async function checkHealth() {
    try {
      const res = await rpc('/api/v1/health');
      if (res.json && res.json.ok) {
        const d = res.json.data || {};
        setStatus(true, '服务端在线 · v' + (d.version || '?'));
        return true;
      }
      setStatus(false, '服务端响应异常');
      return false;
    } catch (e) {
      setStatus(false, '无法连接服务端');
      log('健康检查失败：' + e.message);
      return false;
    }
  }

  // ---------------- 登录 ----------------
  // 32 位无横线 UUID -> 8-4-4-4-12
  function formatUuid(s) {
    const h = String(s || '').replace(/-/g, '');
    if (h.length !== 32) return String(s || '');
    return h.slice(0, 8) + '-' + h.slice(8, 12) + '-' + h.slice(12, 16) +
      '-' + h.slice(16, 20) + '-' + h.slice(20);
  }

  // 登录成功后的统一收尾（两种模式共用）
  function finishLogin(username, uuid, token) {
    session = { username: username, uuid: uuid, accessToken: token || '0' };
    log('登录成功：' + username + ' / uuid=' + uuid);
    setHint(el.loginHint, '', '');

    el.sideForm.classList.add('hidden');
    el.sideUser.classList.remove('hidden');
    el.whoName.textContent = username;
    el.whoUuid.textContent = uuid;
    el.avatar.textContent = String(username || '?').slice(0, 1).toUpperCase();
    el.startSub.textContent = '未选择版本';
    setHero('已登录，请选择版本后开始游戏', null);

    if (!versions.length) loadVersions();
  }

  async function doLogin() {
    const username = el.username.value.trim();
    const password = el.password.value;
    if (!username) { setHint(el.loginHint, '请输入用户名', 'err'); return; }
    if (!password) { setHint(el.loginHint, '请输入密码', 'err'); return; }

    el.loginBtn.disabled = true;
    setHint(el.loginHint, '登录中…');
    try {
      if (authMode === 'skins') {
        // XungYuSkins：走 Yggdrasil 协议 /authserver/authenticate
        // 注意响应体不带 {ok,data} 信封，直接是 Yggdrasil 原生 JSON
        const res = await rpc('/authserver/authenticate', 'POST', {
          username: username,
          password: password,
          requestUser: true,
          agent: { name: 'Minecraft', version: 1 },
        });
        const r = res.json || {};
        if (r.accessToken) {
          const prof = r.selectedProfile || {};
          finishLogin(prof.name || username, formatUuid(prof.id || ''),
                      r.accessToken);
        } else {
          const msg = r.errorMessage || r.error || 'XungYuSkins 登录失败';
          setHint(el.loginHint, msg, 'err');
          log('XungYuSkins 登录失败：' + res.raw);
        }
      } else {
        // 离线：走本地信封接口
        const res = await rpc('/api/v1/auth/login', 'POST', {
          username: username,
          password: password,
        });
        const json = res.json || {};
        if (json.ok) {
          const d = json.data || {};
          finishLogin(d.username, d.uuid, d.accessToken || d.token);
        } else {
          const err = json.error || {};
          setHint(el.loginHint,
            (err.code || '错误') + '：' + (err.message || ''), 'err');
          log('登录失败：' + res.raw);
        }
      }
    } catch (e) {
      setHint(el.loginHint, e.message, 'err');
      log('登录异常：' + e.message);
    } finally {
      el.loginBtn.disabled = false;
    }
  }

  // ---------------- 版本 ----------------
  async function loadVersions() {
    setHint(el.versionHint, '拉取版本列表…');
    try {
      const res = await rpc('/api/v1/meta/versions');
      const json = res.json || {};
      if (!json.ok) {
        setHint(el.versionHint, '获取版本失败：' + JSON.stringify(json.error || {}), 'err');
        return;
      }
      const data = json.data || {};
      versions = Array.isArray(data.versions) ? data.versions : [];
      renderVersions();

      const latest = (data.latest && data.latest.release) || '';
      const preferred = versions.find((v) => v.id === '1.20.1');
      const pick = preferred ? preferred.id : (latest || (versions[0] && versions[0].id) || '');
      if (pick) selectVersion(pick);

      setHint(el.versionHint,
        '共 ' + versions.length + ' 个版本' + (latest ? '，最新正式版 ' + latest : ''), 'ok');
      log('版本列表已加载：' + versions.length + ' 条');
    } catch (e) {
      setHint(el.versionHint, e.message, 'err');
      log('版本加载异常：' + e.message);
    }
  }

  function renderVersions() {
    el.versionList.innerHTML = '';
    versions.forEach((v) => {
      const item = document.createElement('div');
      item.className = 'version-item';
      item.dataset.id = v.id;
      const idSpan = document.createElement('span');
      idSpan.className = 'version-id';
      idSpan.textContent = v.id;
      const typeSpan = document.createElement('span');
      typeSpan.className = 'version-type';
      typeSpan.textContent = v.type || '';
      item.appendChild(idSpan);
      item.appendChild(typeSpan);
      item.addEventListener('click', () => selectVersion(v.id));
      el.versionList.appendChild(item);
    });
  }

  function selectVersion(id) {
    selectedVersion = id;
    el.versionList.querySelectorAll('.version-item').forEach((n) => {
      n.classList.toggle('selected', n.dataset.id === id);
    });
    el.heroVersion.textContent = '版本 ' + id;
    if (session) {
      el.startSub.textContent = '点击启动 ' + id;
      setHero('准备就绪：' + id, null);
    }
  }

  // ---------------- 启动 ----------------
  async function doLaunch() {
    if (launching) return;
    if (!session) { setHero('请先登录', false); showSubPage('start', el.btnStart); return; }
    if (!selectedVersion) { setHero('请先选择版本', false); showSubPage('versions', el.btnVersions); return; }

    launching = true;
    el.btnStart.disabled = true;
    setHero('正在准备 ' + selectedVersion + '…', null);
    log('请求启动 ' + selectedVersion);
    try {
      const res = await rpc('/xyl/launch', 'POST', {
        version: selectedVersion,
        username: session.username,
        uuid: session.uuid,
        accessToken: session.accessToken,
      });
      const json = res.json || {};
      if (json.ok) {
        log('启动请求已受理，等待依赖准备…');
      } else {
        setHero('启动请求被拒绝', false);
      }
    } catch (e) {
      setHero('启动异常：' + e.message, false);
      log('启动异常：' + e.message);
    } finally {
      launching = false;
      el.btnStart.disabled = false;
    }
  }

  function escapeHtml(s) {
    return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({
      '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
    }[c]));
  }

  // ---------------- 标题栏 ----------------
  // 最大化按钮图标：普通窗口为 □(U+25A1)，已最大化为 ❐(U+2750)
  const ICON_MAXIMIZE = '\u25A1';
  const ICON_RESTORE = '\u2750';

  // 按窗口最大化状态刷新按钮文字与提示
  function applyWindowState(maximized) {
    const btn = $('btnMax');
    if (!btn) return;
    btn.textContent = maximized ? ICON_RESTORE : ICON_MAXIMIZE;
    btn.title = maximized ? '还原' : '最大化';
  }

  // 主动向宿主查询当前窗口状态（/xyl/window/state 返回 data.maximized）
  function syncWindowState() {
    rpc('/xyl/window/state').then((res) => {
      const d = (res.json && res.json.data) || {};
      applyWindowState(d.maximized === true);
    }).catch(() => {});
  }

  // 最大化开关：/xyl/window/maximize 会回传切换后的 data.maximized
  function toggleMaximize() {
    return rpc('/xyl/window/maximize').then((res) => {
      const d = (res.json && res.json.data) || {};
      if (typeof d.maximized === 'boolean') applyWindowState(d.maximized);
      else syncWindowState();
    }).catch(() => {});
  }

  function initTitlebar() {
    const bar = $('titlebar');
    if (bar) {
      bar.addEventListener('mousedown', (e) => {
        if (e.button !== 0) return;
        if (e.target.closest('.win-btns') || e.target.closest('.mainnav')) return;
        rpc('/xyl/window/drag').catch(() => {});
      });
      bar.addEventListener('dblclick', (e) => {
        if (e.target.closest('.win-btns') || e.target.closest('.mainnav')) return;
        toggleMaximize();
      });
    }
    const wire = (id, path) => {
      const node = $(id);
      if (node) node.addEventListener('click', () => { rpc(path).catch(() => {}); });
    };
    wire('btnMin', '/xyl/window/minimize');
    wire('btnClose', '/xyl/window/close');

    const maxBtn = $('btnMax');
    if (maxBtn) {
      maxBtn.addEventListener('click', () => { toggleMaximize(); });
    }

    // 系统快捷键 / 双击标题栏等途径也会改变窗口状态：定时轮询 + 尺寸变化时补一次
    setInterval(syncWindowState, 1200);
    window.addEventListener('resize', () => { syncWindowState(); });
  }

  // ---------------- 服务端地址配置 ----------------
  async function loadServerConfig() {
    if (!el.serverBase) return;
    try {
      const res = await rpc('/xyl/config/get');
      const json = res.json || {};
      if (json.ok) {
        const d = json.data || {};
        el.serverBase.value = d.serverBase || '';
        setHint(el.serverBaseHint, '当前：' + el.serverBase.value, '');
        log('读取服务端地址：' + el.serverBase.value);
      } else {
        setHint(el.serverBaseHint, '读取失败', 'err');
      }
    } catch (e) {
      setHint(el.serverBaseHint, e.message, 'err');
    }
  }

  async function saveServerConfig() {
    if (!el.serverBase) return;
    const base = el.serverBase.value.trim();
    if (!base) { setHint(el.serverBaseHint, '请输入地址', 'err'); return; }
    if (!/^https?:\/\//i.test(base)) {
      setHint(el.serverBaseHint, '必须以 http:// 或 https:// 开头', 'err');
      return;
    }
    try {
      const res = await rpc('/xyl/config/set', 'POST', { serverBase: base });
      const json = res.json || {};
      if (json.ok) {
        const saved = (json.data && json.data.serverBase) || base;
        el.serverBase.value = saved;
        setHint(el.serverBaseHint, '已保存：' + saved + '（立即生效）', 'ok');
        log('服务端地址已更新为 ' + saved);
      } else {
        const msg = (json.error && json.error.message) || res.raw;
        setHint(el.serverBaseHint, '保存失败：' + msg, 'err');
      }
    } catch (e) {
      setHint(el.serverBaseHint, e.message, 'err');
    }
  }

  // ---------------- 版本设置 ----------------
  // 后端契约（另一 agent 并行实现）：
  //   GET  /xyl/settings/get   -> {"ok":true,"data":{javaExe,javaAuto,memoryMb,jvmArgs[],width,height,versionId}}
  //   POST /xyl/settings/set   -> 同结构（字段可选），回保存后的完整对象
  //   GET  /xyl/java/candidates -> {"ok":true,"data":{found,source,candidates:[{path,source,exists}]}}
  // 后端未实现时 rpc 会 reject（或返回 ok:false）：一律降级成提示，不抛异常、不白屏。
  const VS_MEM_MIN = 512;
  const VS_MEM_MAX = 16384;
  const VS_MEM_STEP = 256;
  const VS_W_MIN = 640;
  const VS_W_MAX = 3840;
  const VS_H_MIN = 480;
  const VS_H_MAX = 2160;
  let vsJavaAuto = true;   // 与服务端 javaAuto 同步的本地状态
  let vsReady = false;     // 后端是否就绪（成功读过/写过一次）

  function vsTrim(s) {
    return String(s == null ? '' : s).replace(/^\s+|\s+$/g, '');
  }

  function vsClampInt(v, min, max, dflt) {
    let n = parseInt(String(v == null ? '' : v), 10);
    if (isNaN(n)) n = dflt;
    if (n < min) n = min;
    if (n > max) n = max;
    return n;
  }

  // 内存值对齐到 512 + k*256 的格点（滑条 step=256）
  function vsSnapMemory(v) {
    let n = vsClampInt(v, VS_MEM_MIN, VS_MEM_MAX, 2048);
    n = VS_MEM_MIN + Math.round((n - VS_MEM_MIN) / VS_MEM_STEP) * VS_MEM_STEP;
    if (n < VS_MEM_MIN) n = VS_MEM_MIN;
    if (n > VS_MEM_MAX) n = VS_MEM_MAX;
    return n;
  }

  function vsSetMemoryLabel(v) {
    if (vsEl.memoryVal) vsEl.memoryVal.textContent = String(v) + ' MB';
  }

  function vsAutoText() {
    return vsJavaAuto
      ? '自动探测：JAVA_HOME → 自带 runtime → 安装目录 → PATH'
      : '手动指定：保存后固定使用上面的路径';
  }

  function vsFillForm(d) {
    const data = d || {};
    const mem = vsSnapMemory(data.memoryMb);
    if (vsEl.memory) vsEl.memory.value = String(mem);
    vsSetMemoryLabel(mem);

    vsJavaAuto = data.javaAuto !== false;
    if (vsEl.javaExe) vsEl.javaExe.value = data.javaExe || '';

    const lines = [];
    if (Array.isArray(data.jvmArgs)) {
      data.jvmArgs.forEach((a) => {
        const s = vsTrim(a);
        if (s) lines.push(s);
      });
    }
    if (vsEl.jvmArgs) vsEl.jvmArgs.value = lines.join('\n');

    if (vsEl.resW) vsEl.resW.value = String(vsClampInt(data.width, VS_W_MIN, VS_W_MAX, 854));
    if (vsEl.resH) vsEl.resH.value = String(vsClampInt(data.height, VS_H_MIN, VS_H_MAX, 480));
    setHint(vsEl.javaHint, vsAutoText(), '');
  }

  // 后端未就绪：给出统一提示，页面保持可编辑（保存会失败但不会白屏）
  function vsNotReady(msg) {
    vsReady = false;
    if (vsEl.javaPickWrap) vsEl.javaPickWrap.classList.add('hidden');
    setHint(vsEl.status,
      '后端尚未就绪，保存将失败' + (msg ? '（' + msg + '）' : ''), 'err');
    setHint(vsEl.hint, '', '');
    log('版本设置：' + (msg || '后端尚未就绪'));
  }

  function vsLoad() {
    if (!vsEl.memory) return Promise.resolve();
    setHint(vsEl.status, '');
    setHint(vsEl.hint, '读取中…', '');
    if (typeof window.xylRpc !== 'function') {
      vsNotReady('xylRpc 未注入');
      return Promise.resolve();
    }
    return rpc('/xyl/settings/get').then((res) => {
      const json = res.json || {};
      if (!json.ok) {
        const err = json.error || {};
        vsNotReady(err.message || '读取失败');
        return;
      }
      vsReady = true;
      vsFillForm(json.data || {});
      setHint(vsEl.status, '');
      setHint(vsEl.hint, '已读取当前设置', 'ok');
      log('版本设置已读取');
    }).catch((e) => {
      vsNotReady(e && e.message ? e.message : '读取失败');
    });
  }

  // 进入页面时调用：只在后端没就绪时自动读，避免覆盖用户未保存的改动
  function vsEnter() {
    if (!vsReady) vsLoad();
  }

  function vsRenderJavaPick(list) {
    if (!vsEl.javaPick || !vsEl.javaPickWrap) return;
    const sel = vsEl.javaPick;
    while (sel.firstChild) sel.removeChild(sel.firstChild);
    if (!list.length) {
      vsEl.javaPickWrap.classList.add('hidden');
      return;
    }
    const ph = document.createElement('option');
    ph.value = '';
    ph.textContent = '（选择要使用的 Java）';
    sel.appendChild(ph);
    for (let i = 0; i < list.length && i < 8; i++) {
      const c = list[i];
      const opt = document.createElement('option');
      opt.value = c.path;
      opt.textContent = c.path + (c.source ? '  ·  ' + c.source : '');
      sel.appendChild(opt);
    }
    // 若当前显示的路径就在候选里，预选它
    const cur = vsEl.javaExe ? vsEl.javaExe.value : '';
    for (let j = 0; j < sel.options.length; j++) {
      if (cur && sel.options[j].value === cur) { sel.selectedIndex = j; break; }
    }
    vsEl.javaPickWrap.classList.remove('hidden');
  }

  function vsProbeJava() {
    if (!vsEl.javaProbe) return Promise.resolve();
    vsEl.javaProbe.disabled = true;
    setHint(vsEl.javaHint, '正在探测 Java…', '');
    const done = () => { vsEl.javaProbe.disabled = false; };
    if (typeof window.xylRpc !== 'function') {
      done();
      setHint(vsEl.javaHint, 'xylRpc 未注入，无法探测', 'err');
      return Promise.resolve();
    }
    return rpc('/xyl/java/candidates').then((res) => {
      const json = res.json || {};
      if (!json.ok) {
        const err = json.error || {};
        setHint(vsEl.javaHint, '探测失败：' + (err.message || '未知错误'), 'err');
        return;
      }
      const d = json.data || {};
      const all = Array.isArray(d.candidates) ? d.candidates : [];
      const usable = [];
      all.forEach((c) => {
        if (c && c.exists === true && c.path) usable.push(c);
      });
      // 自动模式（或输入框还空着）时，先填自动命中的路径，再渲染下拉，
      // 这样下拉里能预选到当前路径
      if (d.found && (vsJavaAuto || !vsEl.javaExe.value)) {
        vsEl.javaExe.value = d.found;
      }
      vsRenderJavaPick(usable);
      if (!usable.length) {
        setHint(vsEl.javaHint,
          '未找到可用的 Java（共探测 ' + all.length + ' 个候选），可手动填写路径', 'err');
      } else {
        setHint(vsEl.javaHint,
          '探测到 ' + usable.length + ' 个可用 Java' +
          (d.source ? '，自动命中 ' + d.source : '') + '；从下拉选一个即改为手动', 'ok');
      }
      log('Java 探测：' + usable.length + ' 可用 / 共 ' + all.length + ' 个候选');
    }).catch((e) => {
      setHint(vsEl.javaHint,
        '探测失败：' + (e && e.message ? e.message : '未知错误'), 'err');
    }).then(done, done);
  }

  // 下拉选中 → 填入输入框并改为手动模式
  function vsOnPickChange() {
    if (!vsEl.javaPick) return;
    const v = vsEl.javaPick.value;
    if (!v) return;
    vsEl.javaExe.value = v;
    vsJavaAuto = false;
    setHint(vsEl.javaHint, '已手动指定 Java：' + v + '，保存后生效', '');
    log('Java 路径改为手动：' + v);
  }

  function vsRestoreAuto() {
    vsJavaAuto = true;
    setHint(vsEl.javaHint, '已恢复自动探测，正在刷新命中的路径…', '');
    log('Java 恢复自动探测');
    vsProbeJava();
  }

  function vsSave() {
    if (!vsEl.memory) return Promise.resolve();
    const w = parseInt(String(vsEl.resW ? vsEl.resW.value : ''), 10);
    const h = parseInt(String(vsEl.resH ? vsEl.resH.value : ''), 10);
    if (isNaN(w) || w < VS_W_MIN || w > VS_W_MAX) {
      setHint(vsEl.hint, '宽度需在 ' + VS_W_MIN + ' ~ ' + VS_W_MAX + ' 之间', 'err');
      return Promise.resolve();
    }
    if (isNaN(h) || h < VS_H_MIN || h > VS_H_MAX) {
      setHint(vsEl.hint, '高度需在 ' + VS_H_MIN + ' ~ ' + VS_H_MAX + ' 之间', 'err');
      return Promise.resolve();
    }

    // textarea 一行一条 → 数组（去空行）
    const args = [];
    String(vsEl.jvmArgs ? vsEl.jvmArgs.value : '').split(/\r?\n/).forEach((line) => {
      const s = vsTrim(line);
      if (s) args.push(s);
    });

    const mem = vsSnapMemory(vsEl.memory.value);
    const payload = {
      javaExe: vsTrim(vsEl.javaExe ? vsEl.javaExe.value : ''),
      javaAuto: vsJavaAuto === true,
      memoryMb: mem,
      jvmArgs: args,
      width: w,
      height: h,
    };
    if (selectedVersion) payload.versionId = selectedVersion;

    setHint(vsEl.hint, '保存中…', '');
    if (vsEl.save) vsEl.save.disabled = true;
    const done = () => { if (vsEl.save) vsEl.save.disabled = false; };

    if (typeof window.xylRpc !== 'function') {
      done();
      setHint(vsEl.hint, '后端尚未就绪，保存将失败（xylRpc 未注入）', 'err');
      return Promise.resolve();
    }

    return rpc('/xyl/settings/set', 'POST', payload).then((res) => {
      const json = res.json || {};
      if (json.ok) {
        vsReady = true;
        setHint(vsEl.status, '');
        if (json.data && typeof json.data === 'object') vsFillForm(json.data);
        setHint(vsEl.hint,
          '已保存（' + (vsJavaAuto ? 'Java 自动探测' : 'Java 手动路径') + '）', 'ok');
        log('版本设置已保存：内存 ' + mem + ' MB，分辨率 ' + w + 'x' + h +
            '，JVM 参数 ' + args.length + ' 条');
      } else {
        const err = json.error || {};
        const msg = err.message || String(res.raw || '').slice(0, 160);
        setHint(vsEl.hint, '保存失败：' + msg, 'err');
        log('版本设置保存失败：' + msg);
      }
    }).catch((e) => {
      vsReady = false;
      setHint(vsEl.hint,
        '后端尚未就绪，保存将失败（' + (e && e.message ? e.message : '未知错误') + '）', 'err');
    }).then(done, done);
  }

  function initVersionSettings() {
    if (!vsEl.memory) return;
    vsEl.memory.addEventListener('input', () => {
      vsSetMemoryLabel(vsSnapMemory(vsEl.memory.value));
    });
    // 松手后把滑条值对齐格点，显示与提交值保持一致
    vsEl.memory.addEventListener('change', () => {
      const v = vsSnapMemory(vsEl.memory.value);
      vsEl.memory.value = String(v);
      vsSetMemoryLabel(v);
    });
    if (vsEl.javaProbe) vsEl.javaProbe.addEventListener('click', () => { vsProbeJava(); });
    if (vsEl.javaAuto) vsEl.javaAuto.addEventListener('click', () => { vsRestoreAuto(); });
    if (vsEl.javaPick) vsEl.javaPick.addEventListener('change', () => { vsOnPickChange(); });
    if (vsEl.save) vsEl.save.addEventListener('click', () => { vsSave(); });
    if (vsEl.reload) vsEl.reload.addEventListener('click', () => { vsLoad(); });
    vsSetMemoryLabel(vsSnapMemory(vsEl.memory.value));
    setHint(vsEl.javaHint, vsAutoText(), '');
  }

  function bind() {
    el.loginBtn.addEventListener('click', doLogin);
    el.password.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') doLogin();
    });
    el.refreshBtn.addEventListener('click', loadVersions);
    if (el.saveServerBase) {
      el.saveServerBase.addEventListener('click', saveServerConfig);
    }
    if (el.reloadServerBase) {
      el.reloadServerBase.addEventListener('click', loadServerConfig);
    }
  }

  async function boot() {
    log('页面已加载：' + location.href);
    log('视口 ' + window.innerWidth + 'x' + window.innerHeight +
        '，body 尺寸 ' + document.body.clientWidth + 'x' + document.body.clientHeight);
    log('xylRpc 可用=' + (typeof window.xylRpc === 'function'));
    bind();
    initNavigation();
    initTitlebar();
    initVersionSettings();

    const navs = Array.from(document.querySelectorAll('.nav-item')).map((n) => n.textContent.trim());
    const sides = Array.from(document.querySelectorAll('.side-btn')).map((n) => n.textContent.trim());
    log('主导航=' + navs.join('/') + '；左面板按钮=' + sides.join('/'));

    try {
      await waitForRpc(5000);
      log('RPC 通道已就绪');
      syncWindowState(); // 首次进入时对齐最大化按钮图标
      await checkHealth();
    } catch (e) {
      setStatus(false, 'RPC 通道不可用');
      log('初始化失败：' + e.message);
    }
  }

  boot();
})();
