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
