// XYL 客户端前端逻辑（PCL 风格布局 + 星空主题）
'use strict';

(function () {
  const $ = (id) => document.getElementById(id);
  const I18N = window.I18N;
  const t = I18N ? I18N.t : function (key) { return key; };

  const el = {
    statusDot: $('statusDot'),
    status: $('status'),
    mainnav: $('mainnav'),
    authSwitch: $('authSwitch'),
    avatar: $('avatar'),
    sideForm: $('sideForm'),
    sideUser: $('sideUser'),
    logoutBtn: $('logoutBtn'),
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
    langSelect: $('langSelect'),
    themeSelect: $('themeSelect'),
    fontScaleSelect: $('fontScaleSelect'),
    securityWarn: $('securityWarn'),
    dlCard: $('dlCard'),
    dlPercent: $('dlPercent'),
    dlBar: $('dlBar'),
    dlBarTrack: $('dlBarTrack'),
    dlStage: $('dlStage'),
    dlDetail: $('dlDetail'),
    dlSteps: $('dlSteps'),
    dlCancel: $('dlCancel'),
    diagInfo: $('diagInfo'),
    diagHint: $('diagHint'),
    diagText: $('diagText'),
    diagRefresh: $('diagRefresh'),
    diagOpenLog: $('diagOpenLog'),
    diagOpenConfig: $('diagOpenConfig'),
    diagOpenGame: $('diagOpenGame'),
    diagCopy: $('diagCopy'),
    aboutInfo: $('aboutInfo'),
    dlVersionsRefresh: $('dlVersionsRefresh'),
    dlSearch: $('dlSearch'),
    dlReleaseOnly: $('dlReleaseOnly'),
    dlHint: $('dlHint'),
    dlListHint: $('dlListHint'),
    dlVersionList: $('dlVersionList'),
    dlPageCard: $('dlPageCard'),
    dlPagePercent: $('dlPagePercent'),
    dlPageBar: $('dlPageBar'),
    dlPageBarTrack: $('dlPageBarTrack'),
    dlPageStage: $('dlPageStage'),
    dlPageDetail: $('dlPageDetail'),
    dlPageSteps: $('dlPageSteps'),
    dlPageCancel: $('dlPageCancel'),
    srvRefresh: $('srvRefresh'),
    srvPingAll: $('srvPingAll'),
    srvList: $('srvList'),
    srvHint: $('srvHint'),
    srvEditHint: $('srvEditHint'),
    srvForm: $('srvForm'),
    srvName: $('srvName'),
    srvHost: $('srvHost'),
    srvPort: $('srvPort'),
    srvFav: $('srvFav'),
    srvSave: $('srvSave'),
    srvClear: $('srvClear'),
    srvFormHint: $('srvFormHint'),
    dirInfo: $('dirInfo'),
    openConfigDir: $('openConfigDir'),
    openGameDir: $('openGameDir'),
    openLogDirBtn: $('openLogDirBtn'),
    dirHint: $('dirHint'),
    launchSummary: $('launchSummary'),
    goVersionSettings: $('goVersionSettings'),
    launchHint: $('launchHint'),
    pluginRefresh: $('pluginRefresh'),
    pluginRuntime: $('pluginRuntime'),
    pluginHint: $('pluginHint'),
    pluginList: $('pluginList'),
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
  const LOG_MAX_LINES = 2000;  // 日志区最多保留约 2000 行（超出移除最旧，保留 1800 行）
  const LOG_KEEP_LINES = 1800;
  let logLineCount = 0;
  let dlActiveKind = 'launch';     // 'launch' | 'install'：进度卡取消按钮按此分派
  let dlInstalling = false;
  let dlInstallingVersion = '';
  let dlVersionItems = [];
  let dlLocalVersions = {};
  let dlVersionsLoaded = false;
  let dlVersionsLoading = false;
  let dlVersionsError = '';
  let dlLocalLoaded = false;
  let dlLocalError = false;
  let servers = [];
  let serversLoaded = false;
  let serversLoading = false;
  let serverEditingKey = '';
  let srvConfirmDeleteKey = '';
  let serverPingState = {};
  let serverPingTimers = {};
  let pingAllRunning = false;
  let settingsDirs = null;
  let launchSettings = null;
  let pluginRuntimeState = 'unknown';
  let pluginItems = [];
  let pluginsLoaded = false;
  let pluginsLoading = false;
  let pluginsError = '';
  let pluginsLoadPromise = null;
  let pluginsBusy = null;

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
      ? t('gameexit.ok')
      : t('gameexit.fail', {
          hex: hex,
          desc: desc ? t('gameexit.descWrap', { desc: desc }) : '',
        });
    log(hint);
    return true;
  };

  // 安装完成/失败/取消回调（native /xyl/install 后台流程；无需登录）
  window.__xylInstallDone = function (e) {
    const ev = e || {};
    const version = ev.version ? String(ev.version) : '';
    dlInstalling = false;
    dlInstallingVersion = '';
    dlHide();
    if (ev.ok === true) {
      setHint(el.dlHint, t('download.installDone', { v: version }), 'ok');
      log(t('log.installDone', { v: version }));
    } else if (ev.cancelled) {
      setHint(el.dlHint, t('download.installCancelled', { v: version }), 'ok');
      log(t('log.installCancelled', { v: version }));
    } else {
      const msg = ev.message ? String(ev.message) : t('common.unknown');
      setHint(el.dlHint, t('download.installFailed', { v: version, msg: msg }), 'err');
      log(t('log.installFailed', { v: version, msg: msg }));
    }
    loadDownloadLocal(true);
  };

  // 服务器检测结果回调（按 host:port 匹配；大小写/已删除对象容错）
  window.__xylServerStatus = function (e) {
    if (!e || typeof e !== 'object') return;
    const key = srvKey(e.host, e.port);
    let found = false;
    for (let i = 0; i < servers.length; i++) {
      if (srvKeyOf(servers[i]) === key) { found = true; break; }
    }
    if (!found) return;
    if (serverPingTimers[key]) { clearTimeout(serverPingTimers[key]); serverPingTimers[key] = null; }
    if (e.online === true) {
      serverPingState[key] = {
        status: 'online',
        data: {
          latencyMs: e.latencyMs,
          playersOnline: e.playersOnline,
          playersMax: e.playersMax,
          version: e.version,
          motd: e.motd,
        },
      };
    } else {
      serverPingState[key] = { status: 'offline', error: e.error ? String(e.error) : '' };
    }
    srvRenderList();
  };

  function log(msg) {
    const text = String(msg == null ? '' : msg);
    if (text === '__XYL_LAUNCH_OK__') {
      setHero(t('hero.launched'), true);
      log(t('launch.ok'));
      dlHide();
      return;
    }
    if (text === '__XYL_LAUNCH_FAILED__') {
      setHero(t('hero.launchFailed'), false);
      log(t('launch.failed'));
      dlHide();
      return;
    }
    try { console.log('XYL ' + text); } catch (e) { /* ignore */ }
    const ts = new Date().toTimeString().slice(0, 8);
    const block = '[' + ts + '] ' + text + '\n';
    el.log.textContent += block;
    logLineCount += block.split('\n').length - 1;
    if (logLineCount > LOG_MAX_LINES) trimLogIfNeeded();
    el.log.scrollTop = el.log.scrollHeight;
  }

  // 日志超过上限时裁掉最旧的行（保留最近 LOG_KEEP_LINES 行，避免每行都做 split）
  function trimLogIfNeeded() {
    const raw = el.log.textContent || '';
    const lines = raw.split('\n');
    const trailing = lines.length > 0 && lines[lines.length - 1] === '';
    const body = trailing ? lines.slice(0, lines.length - 1) : lines;
    if (body.length <= LOG_MAX_LINES) { logLineCount = body.length; return; }
    const keep = body.slice(body.length - LOG_KEEP_LINES);
    el.log.textContent = keep.join('\n') + '\n';
    logLineCount = keep.length;
  }

  function setStatus(ok, text, silent) {
    el.statusDot.className = 'dot ' + (ok ? 'ok' : 'bad');
    el.statusDot.title = text || '';
    // 状态点同时作为 aria-live 区域（#status）的可读文本
    if (el.status) {
      el.status.title = text || '';
      el.status.setAttribute('aria-label', text || '');
    }
    // 30s 轮询等静默刷新不往日志区追加，避免刷屏
    if (text && !silent) log(text);
  }

  function setHint(node, text, kind) {
    if (!node) return;
    node.textContent = text || '';
    node.className = 'hint' + (kind ? ' ' + kind : '');
  }

  function setHero(text, ok) {
    el.heroHint.textContent = text || '';
    el.heroHint.style.color = ok === true ? 'var(--ok)' : (ok === false ? 'var(--err)' : '');
  }

  // ---------------- i18n / 安全提示 ----------------
  function whenI18nReady() {
    return new Promise((resolve) => {
      if (!window.I18N) { resolve(); return; }
      window.I18N.whenReady(resolve);
    });
  }

  let currentServerBase = '';

  function isLoopbackHost(host) {
    let h = String(host || '').toLowerCase();
    if (h.charAt(0) === '[' && h.charAt(h.length - 1) === ']') h = h.slice(1, -1);
    h = h.replace(/\.$/, '');
    return h === 'localhost' || h === '::1' || h === '0:0:0:0:0:0:0:1' ||
      /^127(?:\.\d{1,3}){3}$/.test(h);
  }

  function parseServerBase(base) {
    const s = String(base || '').trim();
    if (!s) return null;
    try {
      const u = new URL(s);
      return { scheme: String(u.protocol || '').replace(':', '').toLowerCase(), host: u.hostname };
    } catch (e) {
      return null;
    }
  }

  // 非回环 http:// → 明文传输登录密码/令牌的安全提示；回环或 https 返回空串。
  function plainHttpWarning(base) {
    const p = parseServerBase(base);
    if (!p || p.scheme !== 'http' || !p.host) return '';
    if (isLoopbackHost(p.host)) return '';
    return t('security.plainHttp', { host: p.host });
  }

  function refreshSecurityWarning(base) {
    if (base !== undefined) currentServerBase = String(base || '').trim();
    const warn = plainHttpWarning(currentServerBase);
    const box = el.securityWarn;
    if (box) {
      box.textContent = warn;
      box.classList.toggle('hidden', !warn);
    }
    return warn;
  }

  async function probeServerBase() {
    try {
      const res = await rpc('/xyl/config/get');
      const json = res.json || {};
      if (json.ok) refreshSecurityWarning((json.data && json.data.serverBase) || '');
    } catch (e) { /* 配置接口不可用时忽略：仅失去警告，不影响连接 */ }
  }

  function isTlsError(text) {
    return /12175|SECURE_FAILURE|certificate|证书|SSL|TLS|schannel/i.test(String(text || ''));
  }

  function rawSnippet(raw) {
    const s = String(raw == null ? '' : raw).replace(/<[^>]*>/g, ' ').replace(/\s+/g, ' ').trim();
    return s.length > 160 ? s.slice(0, 160) + '…' : s;
  }

  // 当前语言切换后重算静态文案 + 按当前状态重算动态文案（不重译已写入的日志/提示）。
  function refreshUiLanguage() {
    const blockInfo = selectedVersion ? versionChecks[selectedVersion] : null;
    if (I18N) {
      I18N.apply(document);
    }
    if (el.langSelect && I18N) el.langSelect.value = I18N.getLang();

    if (el.startSub) {
      if (session) {
        el.startSub.textContent = (blockInfo && blockInfo.status === 'blocked')
          ? t('game.startSub.blocked')
          : (selectedVersion ? t('game.startSub.launch', { v: selectedVersion }) : t('game.startSub.noVersion'));
      } else {
        el.startSub.textContent = t('game.startSub.notLoggedIn');
      }
    }
    if (el.heroVersion) {
      el.heroVersion.textContent = selectedVersion
        ? t('hero.version', { v: selectedVersion })
        : t('game.hero.initial');
    }
    if (!launching && el.heroHint) {
      if (blockInfo && blockInfo.status === 'blocked') setHero(versionBlockedMessage(selectedVersion), false);
      else if (session && selectedVersion) setHero(t('hero.ready', { v: selectedVersion }), null);
      else if (session) setHero(t('hero.loggedInPick'), null);
      else setHero(t('game.hero.initialSub'), null);
    }
    if (el.serverBase && el.serverBase.value) {
      setHint(el.serverBaseHint, t('settings.current', { v: el.serverBase.value }), '');
      refreshSecurityWarning(el.serverBase.value);
    }
    if (el.themeSelect) el.themeSelect.value = themePref;
    if (el.fontScaleSelect) {
      el.fontScaleSelect.value = document.documentElement.getAttribute('data-font-scale') || '100';
    }
    refreshVersionBadges();
    if (el.diagInfo && el.diagInfo.firstChild) renderDiagInfo();
    if (el.aboutInfo && el.aboutInfo.firstChild) renderAbout();
    if (settingsDirs) renderSettingsDirs();
    if (launchSettings) renderLaunchSummary();
    if (dlVersionsLoaded || dlVersionsLoading) dlRenderList();
    if (serversLoaded) srvRenderList();
    if (pluginsLoaded || pluginsLoading || pluginsError || pluginsBusy) { renderPluginRuntime(); renderPluginList(); }
    dlRepaint();
  }

  // ---------------- 外观：主题 / 字体缩放 ----------------
  const FONT_SCALES = ['90', '100', '115', '130'];
  let themePref = 'dark';
  let systemThemeMql = null;

  function readStoredPref(key, fallback, allowed) {
    try {
      const v = localStorage.getItem(key);
      return allowed.indexOf(v) >= 0 ? v : fallback;
    } catch (e) {
      return fallback;
    }
  }

  function writeStoredPref(key, value) {
    try { localStorage.setItem(key, value); } catch (e) { /* 隐私模式等：忽略 */ }
  }

  function effectiveTheme() {
    if (themePref !== 'system') return themePref;
    // 手动选择优先；仅「跟随系统」时查询 prefers-color-scheme。
    // Win7/旧环境不支持或不可靠时回落暗色，不依赖它。
    try {
      if (window.matchMedia) {
        if (window.matchMedia('(prefers-color-scheme: light)').matches) return 'light';
        if (window.matchMedia('(prefers-color-scheme: dark)').matches) return 'dark';
      }
    } catch (e) { /* 忽略 */ }
    return 'dark';
  }

  function applyTheme(pref, persist) {
    const next = (pref === 'light' || pref === 'system' || pref === 'dark') ? pref : 'dark';
    themePref = next;
    if (persist) writeStoredPref('xyl_theme', next);
    document.body.setAttribute('data-theme', effectiveTheme());
    if (el.themeSelect) el.themeSelect.value = next;
  }

  function applyFontScale(scale, persist) {
    const value = FONT_SCALES.indexOf(String(scale)) >= 0 ? String(scale) : '100';
    document.documentElement.setAttribute('data-font-scale', value);
    if (el.fontScaleSelect) el.fontScaleSelect.value = value;
    if (persist) writeStoredPref('xyl_font_scale', value);
  }

  function applyDisplayPrefs() {
    applyTheme(readStoredPref('xyl_theme', 'dark', ['dark', 'light', 'system']), false);
    applyFontScale(readStoredPref('xyl_font_scale', '100', FONT_SCALES), false);
  }

  // 跟随系统时监听系统配色变化（不可用则忽略，回落暗色/当前值）
  function bindSystemTheme() {
    if (systemThemeMql || typeof window.matchMedia !== 'function') return;
    try {
      systemThemeMql = window.matchMedia('(prefers-color-scheme: light)');
      const onChange = () => { if (themePref === 'system') applyTheme('system', false); };
      if (systemThemeMql.addEventListener) systemThemeMql.addEventListener('change', onChange);
      else if (systemThemeMql.addListener) systemThemeMql.addListener(onChange);
    } catch (e) {
      systemThemeMql = null;
    }
  }

  // ---------------- 下载 / 安装进度（A5 + 第一版下载页） ----------------
  // native 经 window.__xylDownloadProgress 上报（launch 与 install 复用同一事件）：
  //   {active, stage:'client'|'libraries'|'assetIndex'|'assets', file, unit:'bytes'|'files',
  //    received, total, percent, index, count}
  // 同时驱动游戏页进度卡与下载页进度卡；active=false 立即收起；DOM 刷新 100ms 节流。
  var DL_THROTTLE_MS = 100;
  var dlState = null;
  var dlLastPaint = 0;
  var dlPending = false;
  var dlTimer = null;

  function dlFormatBytes(n) {
    n = Number(n);
    if (!isFinite(n) || n < 0) return '?';
    if (n < 1024) return Math.round(n) + ' B';
    if (n < 1048576) return (n / 1024).toFixed(1) + ' KB';
    if (n < 1073741824) return (n / 1048576).toFixed(1) + ' MB';
    return (n / 1073741824).toFixed(2) + ' GB';
  }

  function dlPercentOf(ev) {
    if (typeof ev.percent === 'number' && ev.percent >= 0) {
      return Math.max(0, Math.min(100, ev.percent));
    }
    var total = Number(ev.total);
    var received = Number(ev.received);
    if (isFinite(total) && total > 0 && isFinite(received)) {
      return Math.max(0, Math.min(100, received * 100 / total));
    }
    var count = Number(ev.count);
    var index = Number(ev.index);
    if (isFinite(count) && count > 0 && isFinite(index)) {
      return Math.max(0, Math.min(100, index * 100 / count));
    }
    return -1;
  }

  var DL_STAGES = ['client', 'libraries', 'assetIndex', 'assets'];

  // 两张进度卡（游戏页 + 下载页）共用同一套 DOM 结构
  function dlTargets() {
    return [
      { card: el.dlCard, percent: el.dlPercent, bar: el.dlBar, track: el.dlBarTrack, stage: el.dlStage, detail: el.dlDetail, steps: el.dlSteps, cancel: el.dlCancel },
      { card: el.dlPageCard, percent: el.dlPagePercent, bar: el.dlPageBar, track: el.dlPageBarTrack, stage: el.dlPageStage, detail: el.dlPageDetail, steps: el.dlPageSteps, cancel: el.dlPageCancel },
    ];
  }

  function dlMarkSteps(stage, stepsEl) {
    var host = stepsEl || el.dlSteps;
    if (!host || !host.querySelectorAll) return;
    var cur = String(stage || '');
    var curIdx = DL_STAGES.indexOf(cur);
    var nodes = host.querySelectorAll('.dl-step');
    for (var i = 0; i < nodes.length; i++) {
      var s = String(nodes[i].getAttribute('data-stage') || '');
      var sIdx = DL_STAGES.indexOf(s);
      var isCurrent = cur !== '' && s === cur;
      var isDone = curIdx >= 0 && sIdx >= 0 && sIdx < curIdx;
      if (isCurrent) { nodes[i].classList.add('current'); } else { nodes[i].classList.remove('current'); }
      if (isDone) { nodes[i].classList.add('done'); } else { nodes[i].classList.remove('done'); }
    }
  }

  function dlStageKey(stage) {
    switch (String(stage || '')) {
      case 'client': return 'progress.stage.client';
      case 'libraries': return 'progress.stage.libraries';
      case 'assetIndex': return 'progress.stage.assetIndex';
      case 'assets': return 'progress.stage.assets';
      default: return 'progress.stageUnknown';
    }
  }

  function dlPaint() {
    var ev = dlState;
    if (!ev) return;
    var pct = dlPercentOf(ev);
    var stageText = t(dlStageKey(ev.stage));
    var percentText = pct >= 0
      ? t('progress.percent', { percent: Math.round(pct) })
      : t('progress.percentUnknown');

    var detail = '';
    var isFiles = ev.unit === 'files' || ev.stage === 'assets';
    var received = Number(ev.received);
    var total = Number(ev.total);
    if (isFiles) {
      if (!isFinite(received) && isFinite(Number(ev.index))) received = Number(ev.index);
      if ((!isFinite(total) || total <= 0) && isFinite(Number(ev.count))) total = Number(ev.count);
      detail = (isFinite(total) && total > 0)
        ? t('progress.files', { received: isFinite(received) ? received : 0, total: total })
        : t('progress.filesUnknown', { received: isFinite(received) ? received : 0 });
    } else if (isFinite(total) && total > 0 && isFinite(received)) {
      detail = t('progress.bytes', { received: dlFormatBytes(received), total: dlFormatBytes(total) });
    } else if (isFinite(received)) {
      detail = t('progress.bytesUnknown', { received: dlFormatBytes(received) });
    }
    if (ev.file) detail = detail ? String(ev.file) + ' · ' + detail : String(ev.file);

    var targets = dlTargets();
    for (var ti = 0; ti < targets.length; ti++) {
      var tg = targets[ti];
      if (!tg.card) continue;
      if (tg.stage) tg.stage.textContent = stageText;
      if (tg.percent) tg.percent.textContent = percentText;
      if (tg.bar) tg.bar.style.width = (pct >= 0 ? pct : 0) + '%';
      dlMarkSteps(ev.stage, tg.steps);
      if (tg.detail) tg.detail.textContent = detail;
      if (tg.track) {
        if (pct >= 0) tg.track.setAttribute('aria-valuenow', String(Math.round(pct)));
        else tg.track.removeAttribute('aria-valuenow');
        tg.track.setAttribute('aria-valuetext', stageText + (detail ? ' · ' + detail : ''));
      }
    }
  }

  function dlRepaint() {
    if (!dlState) return;
    if ((el.dlCard && !el.dlCard.classList.contains('hidden')) ||
        (el.dlPageCard && !el.dlPageCard.classList.contains('hidden'))) dlPaint();
  }

  function dlHide() {
    dlState = null;
    dlPending = false;
    if (dlTimer) { clearTimeout(dlTimer); dlTimer = null; }
    var targets = dlTargets();
    for (var ti = 0; ti < targets.length; ti++) {
      var tg = targets[ti];
      if (tg.card) tg.card.classList.add('hidden');
      if (tg.bar) tg.bar.style.width = '0%';
      if (tg.stage) tg.stage.textContent = t('progress.preparing');
      if (tg.detail) tg.detail.textContent = '';
      if (tg.percent) tg.percent.textContent = t('progress.percentUnknown');
      dlMarkSteps('', tg.steps);
      if (tg.track) {
        tg.track.removeAttribute('aria-valuenow');
        tg.track.setAttribute('aria-valuetext', '');
      }
      if (tg.cancel) tg.cancel.disabled = false;
    }
    dlActiveKind = 'launch';
  }

  function dlHandleProgress(e) {
    if (!e || typeof e !== 'object') return;
    if (e.active === false) { dlHide(); return; }
    if (e.active !== true) return;
    dlState = e;
    var targets = dlTargets();
    for (var ti = 0; ti < targets.length; ti++) {
      if (targets[ti].card) targets[ti].card.classList.remove('hidden');
      if (targets[ti].cancel) targets[ti].cancel.disabled = false;
    }
    var now = Date.now();
    if (now - dlLastPaint >= DL_THROTTLE_MS) {
      dlLastPaint = now;
      dlPending = false;
      dlPaint();
      return;
    }
    dlPending = true;
    if (!dlTimer) {
      var wait = DL_THROTTLE_MS - (now - dlLastPaint);
      if (wait < 0) wait = 0;
      dlTimer = setTimeout(function () {
        dlTimer = null;
        dlLastPaint = Date.now();
        if (dlPending) {
          dlPending = false;
          dlPaint();
        }
      }, wait);
    }
  }

  window.__xylDownloadProgress = dlHandleProgress;

  // ---------------- 导航 ----------------
  function activatePage(page) {
    document.querySelectorAll('.nav-item').forEach((n) => {
      const active = n.dataset.page === page;
      n.classList.toggle('active', active);
      if (active) n.setAttribute('aria-current', 'page'); else n.removeAttribute('aria-current');
    });
    document.querySelectorAll('.page').forEach((p) => {
      p.classList.toggle('active', p.id === 'page-' + page);
    });
    if (page !== 'server') srvConfirmDeleteKey = '';
    if (page === 'settings') { loadServerConfig(); loadSettingsDirs(); loadLaunchSummary(); }
    if (page === 'more') loadDiagnostics();
    if (page === 'download') loadDownloadPage();
    if (page === 'server') loadServers();
    if (page === 'plugins') loadPlugins();
  }



  // ---------------- 导航 ----------------
  function initNavigation() {
    el.mainnav.addEventListener('click', (e) => {
      const btn = e.target.closest('.nav-item');
      if (!btn) return;
      activatePage(btn.dataset.page);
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
          if (!session) setHero(t('hero.needLoginSide'), false);
          else if (!selectedVersion) setHero(t('hero.needVersionSide'), false);
        }
      });
    });

    // XungYuSkins / 离线 切换
    el.authSwitch.addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      authMode = btn.dataset.mode === 'skins' ? 'skins' : 'offline';
      el.authSwitch.querySelectorAll('.pill').forEach((p) => {
        const active = p === btn;
        p.classList.toggle('active', active);
        p.setAttribute('aria-pressed', active ? 'true' : 'false');
      });
      setHint(el.loginHint, '', '');
      log(t('log.authMode', { mode: authMode === 'skins' ? 'XungYuSkins' : t('auth.offline') }));
    });
  }

  function showSubPage(name, btn) {
    [el.btnStart, el.btnVersions, el.btnVersionSettings].forEach((b) => {
      const active = btn ? b === btn : b.dataset.sub === name;
      b.classList.toggle('active', active);
      if (active) b.setAttribute('aria-current', 'page'); else b.removeAttribute('aria-current');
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
          reject(new Error(t('rpc.notInjected')));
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
            log(t('log.badJson', { text: String(text).slice(0, 200) }));
          }
          resolve({ json: json, raw: text });
        },
        onFailure: (code, message) => {
          const raw = String(message == null ? '' : message);
          const detail = isTlsError(raw)
            ? t('rpc.tlsError', { detail: raw })
            : t('rpc.failed', { code: code, message: raw });
          reject(new Error(detail));
        },
      });
    });
  }

  // 最近一次 health 结果（诊断页复用）；silent=true 时只更新状态点，不写日志（30s 轮询用）。
  let lastHealth = { ok: false, version: '', text: '' };
  let healthTimer = null;
  let healthPolling = false;
  let healthPending = false;

  async function checkHealth(silent) {
    try {
      const res = await rpc('/api/v1/health');
      if (res.json && res.json.ok) {
        const d = res.json.data || {};
        const ver = d.version || '?';
        lastHealth = { ok: true, version: ver, text: t('status.online', { v: ver }) };
        setStatus(true, lastHealth.text, silent);
        return true;
      }
      lastHealth = { ok: false, version: '', text: t('status.badResponse') };
      setStatus(false, lastHealth.text, silent);
      return false;
    } catch (e) {
      const msg = e && e.message ? e.message : '';
      lastHealth = {
        ok: false,
        version: '',
        text: msg ? t('status.unreachableDetail', { msg: msg }) : t('status.unreachable'),
      };
      setStatus(false, lastHealth.text, silent);
      return false;
    }
  }

  // 约 30s 低频刷新服务端状态：只有一个 timer；上一轮未回时不叠跑；页面卸载时清理。
  function startHealthPolling() {
    if (healthPolling || typeof setInterval !== 'function') return;
    healthPolling = true;
    healthTimer = setInterval(function () {
      if (document.hidden) return;
      if (healthPending) return;
      healthPending = true;
      checkHealth(true).then(function () { healthPending = false; }, function () { healthPending = false; });
    }, 30000);
  }

  function stopHealthPolling() {
    healthPolling = false;
    healthPending = false;
    if (healthTimer) { clearInterval(healthTimer); healthTimer = null; }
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
    log(t('log.loginOk', { user: username, uuid: uuid }));
    setHint(el.loginHint, '', '');

    el.sideForm.classList.add('hidden');
    el.sideUser.classList.remove('hidden');
    el.whoName.textContent = username;
    el.whoUuid.textContent = uuid;
    el.avatar.textContent = String(username || '?').slice(0, 1).toUpperCase();
    el.startSub.textContent = t('game.startSub.noVersion');
    setHero(t('hero.loggedInPick'), null);

    if (!versions.length) loadVersions();
    if (el.logoutBtn) el.logoutBtn.disabled = false;
  }

  // 清理页面会话/用户态并回到登录表单（登出、切换服务端后共用；不做 token 持久化）。
  function resetToLogin(message, kind) {
    session = null;
    dlHide();
    el.sideForm.classList.remove('hidden');
    el.sideUser.classList.add('hidden');
    el.whoName.textContent = '—';
    el.whoUuid.textContent = '—';
    el.avatar.textContent = '?';
    el.password.value = '';
    el.startSub.textContent = t('game.startSub.notLoggedIn');
    setHero(t('hero.needLoginSide'), false);
    setHint(el.loginHint, message || '', kind || '');
    if (el.logoutBtn) el.logoutBtn.disabled = false;
    // 回到游戏页的开始子页，保证左侧登录表单可见
    document.querySelectorAll('.nav-item').forEach((n) => {
      const active = n.dataset.page === 'game';
      n.classList.toggle('active', active);
      if (active) n.setAttribute('aria-current', 'page'); else n.removeAttribute('aria-current');
    });
    document.querySelectorAll('.page').forEach((p) => {
      p.classList.toggle('active', p.id === 'page-game');
    });
    showSubPage('start', null);
  }

  // 登出 / 切换账号：调用 /api/v1/auth/logout；失败也继续清理页面会话并回登录表单。
  async function doLogout() {
    if (el.logoutBtn) el.logoutBtn.disabled = true;
    try {
      await rpc('/api/v1/auth/logout', 'POST', {});
    } catch (e) {
      log(t('log.logoutFailed', { msg: e && e.message ? e.message : t('common.unknown') }));
    }
    resetToLogin(t('auth.loggedOut'), 'ok');
    log(t('log.loggedOut'));
  }

  async function doLogin() {
    const username = el.username.value.trim();
    const password = el.password.value;
    if (!username) { setHint(el.loginHint, t('login.needUser'), 'err'); return; }
    if (!password) { setHint(el.loginHint, t('login.needPass'), 'err'); return; }
    if (!currentServerBase) await probeServerBase();

    el.loginBtn.disabled = true;
    setHint(el.loginHint, t('login.busy'));
    try {
      if (authMode === 'skins') {
        // XungYuSkins：走 Yggdrasil 协议（v2 契约前缀 /api/yggdrasil/；native 侧按 ServerBase 拼接）
        // 注意响应体不带 {ok,data} 信封，直接是 Yggdrasil 原生 JSON（403 也可能以 JSON 正文回传）
        const res = await rpc('/api/yggdrasil/authserver/authenticate', 'POST', {
          username: username,
          password: password,
          requestUser: true,
          agent: { name: 'Minecraft', version: 1 },
        });
        if (!res.json) {
          setHint(el.loginHint,
            t('login.badResponse', { detail: rawSnippet(res.raw) }), 'err');
          log(t('log.skinsFail', { raw: rawSnippet(res.raw) }));
          return;
        }
        const r = res.json || {};
        if (r.accessToken) {
          const prof = r.selectedProfile || {};
          finishLogin(prof.name || username, formatUuid(prof.id || ''),
                      r.accessToken);
        } else {
          const msg = r.errorMessage || r.error || t('login.skinsFailed');
          setHint(el.loginHint, msg, 'err');
          log(t('log.skinsFail', { raw: rawSnippet(res.raw) }));
        }
      } else {
        // 离线：走本地信封接口
        const res = await rpc('/api/v1/auth/login', 'POST', {
          username: username,
          password: password,
        });
        if (!res.json) {
          setHint(el.loginHint,
            t('login.badResponse', { detail: rawSnippet(res.raw) }), 'err');
          log(t('log.loginFail', { raw: rawSnippet(res.raw) }));
          return;
        }
        const json = res.json || {};
        if (json.ok) {
          const d = json.data || {};
          finishLogin(d.username, d.uuid, d.accessToken || d.token);
        } else {
          const err = json.error || {};
          setHint(el.loginHint,
            t('login.errorPrefix', { code: err.code || t('common.error'), message: err.message || '' }), 'err');
          log(t('log.loginFail', { raw: rawSnippet(res.raw) }));
        }
      }
    } catch (e) {
      setHint(el.loginHint, e.message, 'err');
      log(t('log.loginException', { msg: e.message }));
    } finally {
      el.loginBtn.disabled = false;
    }
  }

  // ---------------- 版本 ----------------
  async function loadVersions() {
    setHint(el.versionHint, t('versions.loading'));
    try {
      const res = await rpc('/api/v1/meta/versions');
      const json = res.json || {};
      if (!json.ok) {
        setHint(el.versionHint, t('versions.failed', { detail: JSON.stringify(json.error || {}) }), 'err');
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
        latest ? t('versions.countLatest', { n: versions.length, latest: latest })
               : t('versions.count', { n: versions.length }), 'ok');
      log(t('log.versionsLoaded', { n: versions.length }));
    } catch (e) {
      setHint(el.versionHint, e.message, 'err');
      log(t('log.versionsFail', { msg: e.message }));
    }
  }

  // ---------------- 版本预检（R3-N1） ----------------
  // 选中版本时经 rpc GET /api/v1/meta/version/{id}（服务端 A 级代理，{ok:true,data:<version json>}）判定：
  //   26.x（id 以 26. 开头）→ 资源索引不兼容；缺 arguments.game（旧版 minecraftArguments 等）→ 旧格式不兼容；
  //   有 arguments.game 的版本（如 1.20.1）→ 可用；取数失败按可用处理并提示。判定结果按版本 id 缓存。
  const versionChecks = {}; // id -> { status:'checking'|'ok'|'blocked', reason, fallback, promise }

  function classifyVersion(id, data) {
    const d = data || {};
    const vid = String(id || '');
    // 26.x 保守判定：id 以 26. 开头即按不可启动处理（资源索引结构不兼容）
    if (/^26\./.test(vid) || /^26\./.test(String(d.id || ''))) {
      return { blocked: true, reason: 'versions.blocked.26' };
    }
    if (!(d.arguments && Array.isArray(d.arguments.game) && d.arguments.game.length > 0)) {
      return { blocked: true, reason: 'versions.blocked.old' };
    }
    return { blocked: false, reason: '' };
  }

  function versionBlocked(id) {
    const info = versionChecks[id];
    return !!(info && info.status === 'blocked');
  }

  function versionBlockedMessage(id) {
    const info = versionChecks[id];
    if (!info || info.status !== 'blocked') return '';
    return info.reason === 'versions.blocked.26' ? t('versions.blocked.26') : t('versions.blocked.old');
  }

  // 版本列表项标注：阻塞项加 blocked 类 + 徽标 + title 原因（仍然可选中，选中后会展示原因）
  function annotateVersionItem(id) {
    if (!el.versionList) return;
    const info = versionChecks[id];
    const blocked = !!(info && info.status === 'blocked');
    el.versionList.querySelectorAll('.version-item').forEach((item) => {
      if (item.dataset.id !== id) return;
      item.classList.toggle('blocked', blocked);
      if (blocked) {
        item.title = versionBlockedMessage(id);
        let badge = item.querySelector('.version-blocked-badge');
        if (!badge) {
          badge = document.createElement('span');
          badge.className = 'version-badge blocked version-blocked-badge';
          item.appendChild(badge);
        }
        badge.textContent = t('versions.badge.blocked');
      } else {
        item.removeAttribute('title');
        const badge = item.querySelector('.version-blocked-badge');
        if (badge && badge.parentNode) badge.parentNode.removeChild(badge);
      }
    });
  }

  function refreshVersionBadges() {
    if (!el.versionList) return;
    el.versionList.querySelectorAll('.version-item').forEach((item) => {
      if (item.classList.contains('blocked')) {
        const msg = versionBlockedMessage(item.dataset.id);
        item.title = msg;
        const badge = item.querySelector('.version-blocked-badge');
        if (badge) badge.textContent = t('versions.badge.blocked');
      }
    });
  }

  function updateStartState() {
    if (!el.btnStart) return;
    el.btnStart.disabled = !!launching || versionBlocked(selectedVersion);
  }

  // 把判定结果应用到 UI（列表标注 + 开始按钮/文案/hero）；只对当前选中项改主界面。
  function applyVersionCheckUi(id) {
    annotateVersionItem(id);
    if (id !== selectedVersion) return;
    const info = versionChecks[id];
    if (!info || info.status === 'checking') return;
    if (info.status === 'blocked') {
      el.startSub.textContent = t('game.startSub.blocked');
      setHero(versionBlockedMessage(id), false);
      updateStartState();
      return;
    }
    if (info.fallback) {
      setHint(el.versionHint, t('versions.check.fail'), 'warn');
    } else if (el.versionHint && el.versionHint.className.indexOf('warn') >= 0) {
      setHint(el.versionHint, '', '');
    }
    updateStartState();
    if (session) {
      el.startSub.textContent = t('game.startSub.launch', { v: id });
      setHero(t('hero.ready', { v: id }), null);
    } else {
      setHero(t('game.hero.initialSub'), null);
    }
  }

  function checkVersion(id) {
    if (!id) return Promise.resolve(null);
    const cached = versionChecks[id];
    if (cached && cached.status !== 'checking') return Promise.resolve(cached);
    if (cached && cached.promise) return cached.promise;
    const entry = { status: 'checking', reason: '', fallback: false, promise: null };
    versionChecks[id] = entry;
    entry.promise = rpc('/api/v1/meta/version/' + encodeURIComponent(id)).then((res) => {
      const json = res.json || {};
      if (!json.ok || !json.data) {
        entry.status = 'ok';
        entry.fallback = true;
      } else {
        const verdict = classifyVersion(id, json.data);
        entry.status = verdict.blocked ? 'blocked' : 'ok';
        entry.reason = verdict.reason || '';
        entry.fallback = false;
        if (verdict.blocked) {
          log(t('log.versionBlocked', {
            id: id,
            reason: verdict.reason === 'versions.blocked.26' ? t('versions.blocked.26') : t('versions.blocked.old'),
          }));
        }
      }
      entry.promise = null;
      applyVersionCheckUi(id);
      return entry;
    }).catch((e) => {
      entry.status = 'ok';
      entry.fallback = true;
      entry.promise = null;
      log(t('log.versionCheckFail', { id: id, msg: e && e.message ? e.message : t('common.unknown') }));
      applyVersionCheckUi(id);
      return entry;
    });
    return entry.promise;
  }

  function renderVersions() {
    clearNode(el.versionList);
    versions.forEach((v) => {
      // 版本项用原生 button：天然可 Tab 聚焦、Enter/Space 触发，无需额外键盘补丁
      const item = document.createElement('button');
      item.type = 'button';
      item.className = 'version-item';
      item.dataset.id = v.id;
      item.setAttribute('aria-pressed', 'false');
      const idSpan = document.createElement('span');
      idSpan.className = 'version-id';
      idSpan.textContent = v.id;
      const typeSpan = document.createElement('span');
      typeSpan.className = 'version-type';
      typeSpan.textContent = v.type || '';
      item.appendChild(idSpan);
      item.appendChild(typeSpan);
      const pre = versionChecks[v.id];
      if (pre && pre.status === 'blocked') {
        item.classList.add('blocked');
        item.title = versionBlockedMessage(v.id);
        const badge = document.createElement('span');
        badge.className = 'version-badge blocked version-blocked-badge';
        badge.textContent = t('versions.badge.blocked');
        item.appendChild(badge);
      }
      item.addEventListener('click', () => selectVersion(v.id));
      el.versionList.appendChild(item);
    });
  }

  function selectVersion(id) {
    selectedVersion = id;
    el.versionList.querySelectorAll('.version-item').forEach((n) => {
      const selected = n.dataset.id === id;
      n.classList.toggle('selected', selected);
      n.setAttribute('aria-pressed', selected ? 'true' : 'false');
    });
    el.heroVersion.textContent = t('hero.version', { v: id });
    const cached = versionChecks[id];
    if (cached && cached.status === 'blocked') { applyVersionCheckUi(id); return; }
    if (cached && cached.status === 'ok') { applyVersionCheckUi(id); return; }
    if (session) {
      el.startSub.textContent = t('game.startSub.launch', { v: id });
      setHero(t('hero.ready', { v: id }), null);
    }
    updateStartState();
    if (!cached) setHero(t('versions.check.loading'), null);
    checkVersion(id);
  }

  // ---------------- 启动 ----------------
  async function doLaunch(join) {
    if (launching) return;
    if (!session) { setHero(t('hero.needLogin'), false); showSubPage('start', el.btnStart); return; }
    if (!selectedVersion) { setHero(t('hero.needVersion'), false); showSubPage('versions', el.btnVersions); return; }

    // 版本预检：没缓存就取一次；正在检查则等它结束；不可启动则拒绝并展示原因
    if (!versionChecks[selectedVersion]) {
      await checkVersion(selectedVersion);
    } else if (versionChecks[selectedVersion].status === 'checking' && versionChecks[selectedVersion].promise) {
      await versionChecks[selectedVersion].promise;
    }
    if (versionBlocked(selectedVersion)) {
      setHero(versionBlockedMessage(selectedVersion), false);
      showSubPage('start', el.btnStart);
      return;
    }

    launching = true;
    dlActiveKind = 'launch';
    el.btnStart.disabled = true;
    setHero(t('hero.preparing', { v: selectedVersion }), null);
    log(t('log.launchReq', { v: selectedVersion }));
    const launchPayload = {
      version: selectedVersion,
      username: session.username,
      uuid: session.uuid,
      accessToken: session.accessToken,
    };
    // 一键进服：仅当传入了非空 host 与合法数字端口时才附带 joinServer/joinPort
    if (join && join.joinServer && isFinite(Number(join.joinPort))) {
      launchPayload.joinServer = String(join.joinServer);
      launchPayload.joinPort = Number(join.joinPort);
      log(t('log.joinServer', { host: String(join.joinServer), port: Number(join.joinPort) }));
    }
    try {
      const res = await rpc('/xyl/launch', 'POST', launchPayload);
      const json = res.json || {};
      if (json.ok) {
        log(t('log.launchAccepted'));
      } else {
        setHero(t('hero.launchRejected'), false);
      }
    } catch (e) {
      setHero(t('hero.launchException', { msg: e.message }), false);
      log(t('log.launchException', { msg: e.message }));
    } finally {
      launching = false;
      updateStartState();
    }
  }

  // ---------------- 下载取消（R3-N2） ----------------
  // 本地命令 /xyl/launch/cancel（w08 提供）：取消后立即收起进度并允许再次启动；native 侧随后会发 active:false。
  async function cancelDownload() {
    if (el.dlCancel) el.dlCancel.disabled = true;
    try {
      await rpc('/xyl/launch/cancel', 'POST', {});
      log(t('log.downloadCancelled'));
    } catch (e) {
      log(t('log.downloadCancelFailed', { msg: e && e.message ? e.message : t('common.unknown') }));
    }
    dlHide();
    launching = false;
    updateStartState();
    setHero(t('hero.downloadCancelled'), null);
    if (el.dlCancel) el.dlCancel.disabled = false;
  }

  // 取消当前进度：安装走 /xyl/install/cancel，游戏启动走 /xyl/launch/cancel
  async function cancelCurrentProgress() {
    if (dlActiveKind === 'install') { await cancelInstall(); return; }
    await cancelDownload();
  }

  async function cancelInstall() {
    if (el.dlPageCancel) el.dlPageCancel.disabled = true;
    if (el.dlCancel) el.dlCancel.disabled = true;
    let ok = false;
    try {
      const res = await rpc('/xyl/install/cancel', 'POST', {});
      const json = res.json || {};
      ok = !!json.ok;
      if (ok) {
        log(t('log.installCancelRequested'));
      } else {
        setHint(el.dlHint, t('download.cancelFailed', { msg: (json.error && json.error.message) || t('common.unknown') }), 'err');
      }
    } catch (e) {
      setHint(el.dlHint, t('download.cancelFailed', { msg: e && e.message ? e.message : t('common.unknown') }), 'err');
    }
    if (ok) {
      dlInstalling = false;
      dlInstallingVersion = '';
      dlHide();
      setHint(el.dlHint, t('download.cancelled'), 'ok');
      dlRenderList();
    }
    if (el.dlPageCancel) el.dlPageCancel.disabled = false;
    if (el.dlCancel) el.dlCancel.disabled = false;
  }

  // ---------------- 通用 DOM 小工具（客户端页新代码用） ----------------
  function mkEl(tag, cls, text) {
    const e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== undefined && text !== null) e.textContent = String(text);
    return e;
  }

  function clearNode(node) {
    if (!node) return;
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function renderKv(node, rows) {
    if (!node) return;
    clearNode(node);
    node.className = 'kv';
    rows.forEach((row) => {
      const k = document.createElement('div');
      k.className = 'k';
      k.textContent = row[0];
      const v = document.createElement('div');
      v.className = 'mono path-line';
      v.textContent = row[1] === undefined || row[1] === null ? '-' : String(row[1]);
      node.appendChild(k);
      node.appendChild(v);
    });
  }

  // ---------------- 下载页（第一版） ----------------
  function dlIsInstalled(id) {
    return !!dlLocalVersions[String(id)];
  }

  function dlVersionDate(v) {
    const raw = String((v && (v.releaseTime || v.time)) || '');
    return raw ? raw.slice(0, 10) : '-';
  }

  function dlSortedVersions() {
    return dlVersionItems.slice().sort((a, b) => {
      const da = Date.parse((a && (a.releaseTime || a.time)) || '') || 0;
      const db = Date.parse((b && (b.releaseTime || b.time)) || '') || 0;
      if (db !== da) return db - da;
      return String((b && b.id) || '').localeCompare(String((a && a.id) || ''));
    });
  }

  function dlApplyFilters() {
    const q = String(el.dlSearch ? el.dlSearch.value : '').trim().toLowerCase();
    const releaseOnly = !!(el.dlReleaseOnly && el.dlReleaseOnly.checked);
    return dlSortedVersions().filter((v) => {
      if (!v || !v.id) return false;
      if (releaseOnly && String(v.type || '') !== 'release') return false;
      if (q && String(v.id).toLowerCase().indexOf(q) < 0) return false;
      return true;
    });
  }

  function dlRenderList() {
    if (!el.dlVersionList) return;
    clearNode(el.dlVersionList);

    if (dlVersionsLoading) {
      setHint(el.dlListHint, t('download.loading'), '');
      return;
    }
    if (dlVersionsError) {
      setHint(el.dlListHint, t('download.loadFailedDetail', { msg: dlVersionsError }), 'err');
      return;
    }
    if (!dlVersionsLoaded) {
      setHint(el.dlListHint, t('download.loading'), '');
      return;
    }

    const matched = dlApplyFilters();
    const limit = 200;
    const shown = matched.slice(0, limit);

    if (dlLocalError) {
      setHint(el.dlListHint, t('download.localFailed'), 'warn');
    } else if (matched.length === 0) {
      setHint(el.dlListHint, t('download.empty'), '');
    } else if (matched.length > shown.length) {
      setHint(el.dlListHint, t('download.showing', { matched: matched.length, shown: shown.length }), '');
    } else {
      setHint(el.dlListHint, t('download.count', { n: matched.length }), '');
    }

    if (!shown.length) {
      el.dlVersionList.appendChild(mkEl('div', 'empty-line', t('download.empty')));
      return;
    }

    shown.forEach((v) => {
      const row = mkEl('div', 'dl-version-row');
      row.dataset.id = v.id;
      const main = mkEl('div', 'dl-version-main');
      main.appendChild(mkEl('span', 'version-id', v.id));
      if (v.type) {
        main.appendChild(mkEl('span', 'badge ' + (v.type === 'release' ? 'info' : 'warn'), v.type));
      }
      if (dlIsInstalled(v.id)) {
        main.appendChild(mkEl('span', 'badge ok', t('download.installed')));
      }
      row.appendChild(main);
      row.appendChild(mkEl('span', 'dl-version-date', dlVersionDate(v)));
      const installingThis = dlInstalling && dlInstallingVersion === v.id;
      const btn = mkEl('button', 'ghost dl-install-btn', installingThis ? t('download.installing') : (dlIsInstalled(v.id) ? t('download.reinstall') : t('download.install')));
      btn.type = 'button';
      btn.disabled = installingThis;
      btn.setAttribute('aria-label', t('download.installAria', { v: v.id }));
      btn.addEventListener('click', () => { startInstall(v.id); });
      row.appendChild(btn);
      el.dlVersionList.appendChild(row);
    });
  }

  function loadDownloadVersions(force) {
    if (dlVersionsLoading) return Promise.resolve();
    if (dlVersionsLoaded && !force) { dlRenderList(); return Promise.resolve(); }
    dlVersionsLoading = true;
    dlVersionsError = '';
    dlRenderList();
    return rpc('/api/v1/meta/versions').then((res) => {
      dlVersionsLoading = false;
      const json = res.json || {};
      if (!json.ok) {
        dlVersionsLoaded = false;
        dlVersionItems = [];
        dlVersionsError = (json.error && json.error.message) || t('common.unknown');
        dlRenderList();
        return;
      }
      const data = json.data || {};
      dlVersionItems = Array.isArray(data.versions) ? data.versions : [];
      dlVersionsLoaded = true;
      dlVersionsError = '';
      dlRenderList();
    }).catch((e) => {
      dlVersionsLoading = false;
      dlVersionsLoaded = false;
      dlVersionItems = [];
      dlVersionsError = e && e.message ? e.message : t('common.unknown');
      dlRenderList();
    });
  }

  function loadDownloadLocal(force) {
    if (dlLocalLoaded && !force) return Promise.resolve();
    return rpc('/xyl/versions/local').then((res) => {
      const json = res.json || {};
      dlLocalLoaded = true;
      if (!json.ok) {
        dlLocalError = true;
        dlLocalVersions = {};
        dlRenderList();
        return;
      }
      const data = json.data || {};
      const list = Array.isArray(data.versions) ? data.versions : [];
      const map = {};
      list.forEach((id) => { if (id) map[String(id)] = true; });
      dlLocalVersions = map;
      dlLocalError = false;
      dlRenderList();
    }).catch(() => {
      dlLocalLoaded = true;
      dlLocalError = true;
      dlLocalVersions = {};
      dlRenderList();
    });
  }

  function loadDownloadPage(force) {
    loadDownloadVersions(force);
    loadDownloadLocal(force);
  }

  async function startInstall(id) {
    if (!id) return;
    if (dlInstalling) {
      setHint(el.dlHint, t('download.busy'), 'warn');
      return;
    }
    // 先占用安装槽（防止预检期间重复点击）；预检失败/启动失败时释放
    dlInstalling = true;
    dlInstallingVersion = id;
    dlActiveKind = 'install';
    setHint(el.dlHint, t('versions.check.loading'), '');
    dlRenderList();
    // 先用现有版本预检拦掉 26.x / 旧版不可用
    let check = versionChecks[id];
    if (!check) {
      check = await checkVersion(id);
    } else if (check.status === 'checking' && check.promise) {
      check = await check.promise;
    }
    if (versionBlocked(id)) {
      dlInstalling = false;
      dlInstallingVersion = '';
      dlActiveKind = 'launch';
      setHint(el.dlHint, t('download.blocked', { v: id, reason: versionBlockedMessage(id) }), 'err');
      log(t('log.installBlocked', { v: id, reason: versionBlockedMessage(id) }));
      dlRenderList();
      return;
    }

    setHint(el.dlHint, t('download.starting', { v: id }), '');
    try {
      const res = await rpc('/xyl/install', 'POST', { version: id });
      const json = res.json || {};
      if (json.ok && json.data && json.data.accepted) {
        log(t('log.installStarted', { v: id }));
      } else {
        dlInstalling = false;
        dlInstallingVersion = '';
        dlActiveKind = 'launch';
        const msg = (json.error && json.error.message) || t('common.unknown');
        setHint(el.dlHint, t('download.startFailed', { v: id, msg: msg }), 'err');
        log(t('log.installStartFailed', { v: id, msg: msg }));
        dlRenderList();
      }
    } catch (e) {
      dlInstalling = false;
      dlInstallingVersion = '';
      dlActiveKind = 'launch';
      const msg = e && e.message ? e.message : t('common.unknown');
      setHint(el.dlHint, t('download.startFailed', { v: id, msg: msg }), 'err');
      log(t('log.installStartFailed', { v: id, msg: msg }));
      dlRenderList();
    }
  }

  // ---------------- 服务器页（第一版） ----------------
  function srvKey(host, port) {
    return String(host == null ? '' : host).trim().toLowerCase() + ':' + Number(port);
  }

  function srvKeyOf(s) {
    return srvKey(s && s.host, s && s.port);
  }

  function srvNormalize(list) {
    const out = [];
    if (!Array.isArray(list)) return out;
    list.forEach((raw) => {
      if (!raw || !raw.host) return;
      const host = String(raw.host).trim();
      if (!host) return;
      const portNum = Number(raw.port);
      const port = isFinite(portNum) && portNum >= 1 && portNum <= 65535 ? Math.floor(portNum) : 25565;
      out.push({
        name: raw.name ? String(raw.name).trim() : host,
        host: host,
        port: port,
        favorite: raw.favorite === true,
      });
    });
    return out;
  }

  function srvStatusInfo(s) {
    const st = serverPingState[srvKeyOf(s)] || { status: 'idle' };
    if (st.status === 'pinging') return { cls: 'pinging', text: t('server.status.pinging') };
    if (st.status === 'online') {
      const d = st.data || {};
      let text = t('server.status.online');
      const parts = [];
      if (d.latencyMs !== undefined && d.latencyMs !== null) parts.push(String(d.latencyMs) + ' ms');
      if (d.playersOnline !== undefined && d.playersOnline !== null && d.playersMax !== undefined && d.playersMax !== null) {
        parts.push(t('server.players', { online: d.playersOnline, max: d.playersMax }));
      }
      if (d.version) parts.push(String(d.version));
      if (d.motd) parts.push(String(d.motd));
      if (parts.length) text += ' · ' + parts.join(' · ');
      return { cls: 'online', text: text };
    }
    if (st.status === 'offline') {
      return { cls: 'offline', text: t('server.status.offline') + (st.error ? ' · ' + st.error : '') };
    }
    return { cls: 'idle', text: t('server.status.idle') };
  }

  function srvRenderList() {
    if (!el.srvList) return;
    clearNode(el.srvList);
    if (!serversLoaded) {
      el.srvList.appendChild(mkEl('div', 'empty-line', t('server.loading')));
      return;
    }
    if (!servers.length) {
      el.srvList.appendChild(mkEl('div', 'empty-line', t('server.empty')));
      return;
    }
    servers.forEach((s, i) => {
      const row = mkEl('div', 'srv-row');
      row.dataset.key = srvKeyOf(s);
      const main = mkEl('div', 'srv-row-main');
      const star = mkEl('button', 'srv-star' + (s.favorite ? ' on' : ''), s.favorite ? '★' : '☆');
      star.type = 'button';
      star.setAttribute('aria-pressed', s.favorite ? 'true' : 'false');
      star.setAttribute('aria-label', t('server.favoriteToggle', { name: s.name }));
      star.addEventListener('click', () => { srvToggleFavorite(i); });
      main.appendChild(star);
      main.appendChild(mkEl('span', 'srv-name', s.name));
      main.appendChild(mkEl('span', 'mono srv-addr', s.host + ':' + s.port));
      row.appendChild(main);

      const st = srvStatusInfo(s);
      row.appendChild(mkEl('div', 'srv-status ' + st.cls, st.text));

      const actions = mkEl('div', 'srv-actions');
      const rowKey = srvKeyOf(s);
      if (srvConfirmDeleteKey === rowKey) {
        // 页面内两步确认（CEF 未实现 JSDialogHandler，原生确认框不可靠）
        const confirmBox = mkEl('div', 'srv-confirm');
        confirmBox.setAttribute('role', 'status');
        confirmBox.setAttribute('aria-live', 'polite');
        confirmBox.appendChild(mkEl('span', 'srv-confirm-text', t('server.deleteConfirm', { name: s.name, host: s.host, port: s.port })));
        const yesBtn = mkEl('button', 'ghost srv-btn srv-btn-danger srv-confirm-del', t('server.deleteConfirmBtn'));
        yesBtn.type = 'button';
        yesBtn.dataset.key = rowKey;
        yesBtn.setAttribute('aria-label', t('server.deleteConfirmAria', { name: s.name }));
        yesBtn.addEventListener('click', () => { srvDeleteConfirmed(rowKey); });
        const noBtn = mkEl('button', 'ghost srv-btn srv-confirm-cancel', t('server.cancel'));
        noBtn.type = 'button';
        noBtn.dataset.key = rowKey;
        noBtn.setAttribute('aria-label', t('server.cancelDeleteAria', { name: s.name }));
        noBtn.addEventListener('click', () => { srvCancelDelete(rowKey); });
        confirmBox.appendChild(yesBtn);
        confirmBox.appendChild(noBtn);
        actions.appendChild(confirmBox);
      } else {
        const pingBtn = mkEl('button', 'ghost srv-btn', t('server.ping'));
        pingBtn.type = 'button';
        pingBtn.disabled = st.cls === 'pinging';
        pingBtn.setAttribute('aria-label', t('server.pingAria', { name: s.name }));
        pingBtn.addEventListener('click', () => { srvPingServer(s); });
        actions.appendChild(pingBtn);

        const joinBtn = mkEl('button', 'primary srv-btn', t('server.join'));
        joinBtn.type = 'button';
        joinBtn.setAttribute('aria-label', t('server.joinAria', { name: s.name }));
        joinBtn.addEventListener('click', () => { srvJoin(s); });
        actions.appendChild(joinBtn);

        const editBtn = mkEl('button', 'ghost srv-btn', t('server.edit'));
        editBtn.type = 'button';
        editBtn.setAttribute('aria-label', t('server.editAria', { name: s.name }));
        editBtn.addEventListener('click', () => { srvFillForm(s); });
        actions.appendChild(editBtn);

        const delBtn = mkEl('button', 'ghost srv-btn srv-btn-danger srv-del-btn', t('server.delete'));
        delBtn.type = 'button';
        delBtn.dataset.key = rowKey;
        delBtn.setAttribute('aria-label', t('server.deleteAria', { name: s.name }));
        delBtn.addEventListener('click', () => { srvDelete(i); });
        actions.appendChild(delBtn);
      }

      row.appendChild(actions);
      el.srvList.appendChild(row);
    });
  }

  function loadServers(force) {
    if (serversLoading) return;
    if (serversLoaded && !force) { srvRenderList(); return; }
    serversLoading = true;
    srvConfirmDeleteKey = '';
    setHint(el.srvHint, t('server.loading'), '');
    rpc('/xyl/servers/get').then((res) => {
      serversLoading = false;
      const json = res.json || {};
      if (!json.ok) {
        serversLoaded = false;
        setHint(el.srvHint, t('server.loadFailed', { msg: (json.error && json.error.message) || t('common.unknown') }), 'err');
        srvRenderList();
        return;
      }
      const data = json.data || {};
      servers = srvNormalize(data.servers);
      serversLoaded = true;
      serverPingState = {};
      srvRenderList();
      setHint(el.srvHint, '', '');
    }).catch((e) => {
      serversLoading = false;
      serversLoaded = false;
      setHint(el.srvHint, t('server.loadFailed', { msg: e && e.message ? e.message : t('common.unknown') }), 'err');
      srvRenderList();
    });
  }

  function srvPersist(next, okMsg) {
    return rpc('/xyl/servers/set', 'POST', { servers: next }).then((res) => {
      const json = res.json || {};
      if (!json.ok) {
        setHint(el.srvHint, t('server.saveFailed', { msg: (json.error && json.error.message) || t('common.unknown') }), 'err');
        return false;
      }
      const data = json.data || {};
      servers = srvNormalize(data.servers || next);
      serversLoaded = true;
      srvRenderList();
      setHint(el.srvHint, okMsg || t('server.saved'), 'ok');
      return true;
    }).catch((e) => {
      setHint(el.srvHint, t('server.saveFailed', { msg: e && e.message ? e.message : t('common.unknown') }), 'err');
      return false;
    });
  }

  function srvClearForm() {
    serverEditingKey = '';
    if (el.srvName) el.srvName.value = '';
    if (el.srvHost) el.srvHost.value = '';
    if (el.srvPort) el.srvPort.value = '25565';
    if (el.srvFav) el.srvFav.checked = false;
    setHint(el.srvEditHint, '', '');
    setHint(el.srvFormHint, '', '');
  }

  function srvFillForm(s) {
    if (!s) return;
    serverEditingKey = srvKeyOf(s);
    if (el.srvName) el.srvName.value = s.name || '';
    if (el.srvHost) el.srvHost.value = s.host || '';
    if (el.srvPort) el.srvPort.value = String(s.port || 25565);
    if (el.srvFav) el.srvFav.checked = s.favorite === true;
    setHint(el.srvEditHint, t('server.editing', { name: s.name }), '');
    setHint(el.srvFormHint, '', '');
    if (el.srvName && el.srvName.focus) el.srvName.focus();
  }

  function srvValidateForm() {
    const name = String(el.srvName ? el.srvName.value : '').trim();
    const host = String(el.srvHost ? el.srvHost.value : '').trim();
    const portRaw = String(el.srvPort ? el.srvPort.value : '').trim();
    const fav = !!(el.srvFav && el.srvFav.checked);
    if (!name) return { error: t('server.err.name') };
    if (name.length > 32) return { error: t('server.err.nameLong') };
    if (!host) return { error: t('server.err.host') };
    if (host.length > 255 || /[\s/]/.test(host) || host.indexOf('://') >= 0) return { error: t('server.err.hostInvalid') };
    if (!/^\d+$/.test(portRaw)) return { error: t('server.err.port') };
    const port = Number(portRaw);
    if (port < 1 || port > 65535) return { error: t('server.err.port') };
    const key = srvKey(host, port);
    for (let i = 0; i < servers.length; i++) {
      if (srvKeyOf(servers[i]) === key && srvKeyOf(servers[i]) !== serverEditingKey) {
        return { error: t('server.err.dup') };
      }
    }
    return { server: { name: name, host: host, port: port, favorite: fav } };
  }

  async function srvSaveForm(e) {
    if (e && e.preventDefault) e.preventDefault();
    const v = srvValidateForm();
    if (v.error) {
      setHint(el.srvFormHint, v.error, 'err');
      return;
    }
    const next = servers.slice();
    let idx = -1;
    if (serverEditingKey) {
      for (let i = 0; i < next.length; i++) {
        if (srvKeyOf(next[i]) === serverEditingKey) { idx = i; break; }
      }
    }
    if (idx >= 0) next[idx] = v.server; else next.push(v.server);
    const ok = await srvPersist(next, serverEditingKey ? t('server.updated') : t('server.added'));
    if (ok) {
      srvClearForm();
      setHint(el.srvFormHint, '', '');
    }
  }

  async function srvToggleFavorite(i) {
    if (i < 0 || i >= servers.length) return;
    const next = servers.map((s, j) => ({
      name: s.name,
      host: s.host,
      port: s.port,
      favorite: j === i ? !s.favorite : s.favorite,
    }));
    await srvPersist(next, t('server.saved'));
  }

  // 两步确认：首次点删除只切换为行内“确认删除 / 取消”，不弹原生确认框
  function srvFocusByKey(key, cls) {
    if (!el.srvList || !el.srvList.querySelectorAll) return;
    const list = el.srvList.querySelectorAll('.' + cls);
    for (let i = 0; i < list.length; i++) {
      if (list[i].dataset.key === key && list[i].focus) { list[i].focus(); return; }
    }
  }

  function srvDelete(i) {
    if (i < 0 || i >= servers.length) return;
    const key = srvKeyOf(servers[i]);
    srvConfirmDeleteKey = key;
    srvRenderList();
    srvFocusByKey(key, 'srv-confirm-del');
  }

  function srvCancelDelete(key) {
    if (!key) return;
    srvConfirmDeleteKey = '';
    srvRenderList();
    srvFocusByKey(key, 'srv-del-btn');
  }

  async function srvDeleteConfirmed(key) {
    if (!key) return;
    let idx = -1;
    for (let i = 0; i < servers.length; i++) {
      if (srvKeyOf(servers[i]) === key) { idx = i; break; }
    }
    if (idx < 0) {
      srvConfirmDeleteKey = '';
      srvRenderList();
      return;
    }
    const next = servers.filter((x, j) => j !== idx);
    const ok = await srvPersist(next, t('server.deleted'));
    if (ok) {
      srvConfirmDeleteKey = '';
      if (serverEditingKey === key) srvClearForm();
      delete serverPingState[key];
      if (serverPingTimers[key]) { clearTimeout(serverPingTimers[key]); delete serverPingTimers[key]; }
    }
  }

  function srvPingServer(s) {
    const key = srvKeyOf(s);
    const cur = serverPingState[key];
    if (cur && cur.status === 'pinging') return;
    if (serverPingTimers[key]) { clearTimeout(serverPingTimers[key]); serverPingTimers[key] = null; }
    serverPingState[key] = { status: 'pinging' };
    srvRenderList();
    serverPingTimers[key] = setTimeout(function () {
      serverPingTimers[key] = null;
      const st = serverPingState[key];
      if (st && st.status === 'pinging') {
        serverPingState[key] = { status: 'offline', error: t('server.status.timeout') };
        srvRenderList();
      }
    }, 8000);
    rpc('/xyl/servers/ping', 'POST', { host: s.host, port: Number(s.port) }).then((res) => {
      const json = res.json || {};
      if (!json.ok) {
        if (serverPingTimers[key]) { clearTimeout(serverPingTimers[key]); serverPingTimers[key] = null; }
        serverPingState[key] = { status: 'offline', error: (json.error && json.error.message) || t('common.unknown') };
        srvRenderList();
      }
    }).catch((e) => {
      if (serverPingTimers[key]) { clearTimeout(serverPingTimers[key]); serverPingTimers[key] = null; }
      serverPingState[key] = { status: 'offline', error: e && e.message ? e.message : t('common.unknown') };
      srvRenderList();
    });
  }

  function srvPingAll() {
    if (pingAllRunning || !servers.length) return;
    pingAllRunning = true;
    const list = servers.slice();
    let i = 0;
    (function next() {
      if (i >= list.length) { pingAllRunning = false; return; }
      const s = list[i++];
      srvPingServer(s);
      setTimeout(next, 150);
    })();
  }

  function srvJoin(s) {
    if (!s) return;
    if (!session) {
      activatePage('game');
      showSubPage('start', el.btnStart);
      setHero(t('hero.needLoginSide'), false);
      return;
    }
    if (!selectedVersion) {
      activatePage('game');
      showSubPage('start', el.btnStart);
      setHero(t('hero.needVersionSide'), false);
      return;
    }
    activatePage('game');
    showSubPage('start', el.btnStart);
    doLaunch({ joinServer: s.host, joinPort: Number(s.port) });
  }

  // ---------------- 设置页：目录 / 启动摘要 / 更多页：关于与目录 ----------------
  function renderSettingsDirs() {
    if (!el.dirInfo || !settingsDirs) return;
    renderKv(el.dirInfo, [
      [t('settings.dirs.configDir'), diagValue(settingsDirs.configDir, t('more.diag.unavailable'))],
      [t('settings.dirs.gameDir'), diagValue(settingsDirs.gameDir, t('more.diag.unavailable'))],
      [t('settings.dirs.logPath'), diagValue(settingsDirs.logPath, t('more.diag.unavailable'))],
    ]);
  }

  function loadSettingsDirs() {
    if (!el.dirInfo) return;
    setHint(el.dirHint, '', '');
    el.dirInfo.className = 'muted';
    el.dirInfo.textContent = t('settings.dirs.loading');
    rpc('/xyl/diag/info').then((res) => {
      const json = res.json || {};
      if (!json.ok || !json.data) {
        settingsDirs = null;
        el.dirInfo.className = 'muted';
        el.dirInfo.textContent = t('settings.dirs.loadFailed');
        return;
      }
      const d = json.data || {};
      diagState.configDir = normalizeDiagValue(d.configDir);
      diagState.gameDir = normalizeDiagValue(d.gameDir);
      diagState.logPath = normalizeDiagValue(d.logPath);
      settingsDirs = {
        configDir: diagState.configDir,
        gameDir: diagState.gameDir,
        logPath: diagState.logPath,
      };
      renderSettingsDirs();
    }).catch(() => {
      settingsDirs = null;
      el.dirInfo.className = 'muted';
      el.dirInfo.textContent = t('settings.dirs.loadFailed');
    });
  }

  function renderLaunchSummary() {
    if (!el.launchSummary || !launchSettings) return;
    const d = launchSettings;
    let javaText = d.javaAuto === false ? t('settings.launch.javaManual') : t('settings.launch.javaAuto');
    if (d.javaExe) javaText += ' · ' + String(d.javaExe);
    const mem = d.memoryMb !== undefined && d.memoryMb !== null ? String(d.memoryMb) + ' MB' : '-';
    const res = d.width && d.height ? String(d.width) + ' × ' + String(d.height) : '-';
    renderKv(el.launchSummary, [
      [t('settings.launch.java'), javaText],
      [t('settings.launch.memory'), mem],
      [t('settings.launch.resolution'), res],
    ]);
  }

  function loadLaunchSummary() {
    if (!el.launchSummary) return;
    setHint(el.launchHint, '', '');
    el.launchSummary.className = 'muted';
    el.launchSummary.textContent = t('settings.launch.loading');
    rpc('/xyl/settings/get').then((res) => {
      const json = res.json || {};
      if (!json.ok || !json.data) {
        launchSettings = null;
        el.launchSummary.className = 'muted';
        el.launchSummary.textContent = t('settings.launch.loadFailed');
        return;
      }
      const d = json.data || {};
      launchSettings = {
        javaAuto: d.javaAuto,
        javaExe: d.javaExe,
        memoryMb: d.memoryMb,
        width: d.width,
        height: d.height,
      };
      renderLaunchSummary();
    }).catch(() => {
      launchSettings = null;
      el.launchSummary.className = 'muted';
      el.launchSummary.textContent = t('settings.launch.loadFailed');
    });
  }

  function renderAbout() {
    if (!el.aboutInfo) return;
    const serverVer = lastHealth && lastHealth.ok ? (lastHealth.version || '?') : t('more.diag.unavailable');
    renderKv(el.aboutInfo, [
      [t('more.about.project'), t('more.about.projectName')],
      [t('more.about.client'), diagValue(diagState.clientVersion, t('more.diag.unknown'))],
      [t('more.about.cef'), diagValue(diagCefVersion(), t('more.diag.unknown'))],
      [t('more.about.server'), serverVer],
    ]);
  }

  function goVersionSettings() {
    activatePage('game');
    showSubPage('versionsettings', el.btnVersionSettings);
    vsEnter();
  }

  // 打开固定目录（配置/游戏/日志）；失败显示可读错误与路径
  async function openFixedDir(kind, hintEl) {
    const map = {
      config: { rpc: '/xyl/open-config-dir', path: diagState.configDir || '' },
      game: { rpc: '/xyl/open-game-dir', path: diagState.gameDir || '' },
      log: { rpc: '/xyl/open-log-dir', path: diagState.logPath || '' },
    };
    const cfg = map[kind];
    if (!cfg) return;
    setHint(hintEl, t('settings.dirs.opening'), '');
    try {
      const res = await rpc(cfg.rpc, 'POST', {});
      const json = res.json || {};
      if (json.ok) {
        setHint(hintEl, t('settings.dirs.opened'), 'ok');
        return;
      }
      const msg = (json.error && json.error.message) || t('common.unknown');
      setHint(hintEl, t('settings.dirs.openFail', { msg: msg, path: diagValue(cfg.path, t('more.diag.unavailable')) }), 'err');
    } catch (e) {
      setHint(hintEl, t('settings.dirs.openFail', {
        msg: e && e.message ? e.message : t('common.unknown'),
        path: diagValue(cfg.path, t('more.diag.unavailable')),
      }), 'err');
    }
  }

  // ---------------- 插件页（第一版：管理 / 状态） ----------------
  const PLUGIN_POLL_INTERVAL_MS = 400;
  const PLUGIN_JOB_TIMEOUT_MS = 30000;
  const PLUGIN_RPC_TIMEOUT_MS = 5000;
  const PLUGIN_POLL_MAX_FAILS = 3;

  function pluginDelay(ms) {
    return new Promise(function (resolve) { setTimeout(resolve, ms); });
  }

  // 给单次 RPC 加超时，避免某个请求永不回调时任务永久卡在“进行中”
  function pluginAwait(promise, ms) {
    return new Promise(function (resolve, reject) {
      let settled = false;
      const timer = setTimeout(function () {
        if (settled) return;
        settled = true;
        reject(new Error(t('plugins.requestTimeout')));
      }, ms);
      promise.then(function (v) {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        resolve(v);
      }, function (e) {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        reject(e);
      });
    });
  }

  function pluginRuntimeStarted() {
    return pluginRuntimeState === 'started';
  }

  function pluginStateIsRunning(st) {
    return st === 'ready' || st === 'loaded' || st === 'running' || st === 'active' || st === 'started' || st === 'online';
  }

  function pluginStateIsTransition(st) {
    return st === 'spawning' || st === 'connecting' || st === 'handshaking' || st === 'stopping'
      || st === 'starting' || st === 'loading' || st === 'unloading' || st === 'restarting';
  }

  function pluginStateClass(st) {
    if (pluginStateIsRunning(st)) return 'ok';
    if (pluginStateIsTransition(st)) return 'warn';
    if (st === 'failed' || st === 'error' || st === 'crashed') return 'err';
    return 'idle';
  }

  function pluginOpsForState(st) {
    if (pluginStateIsRunning(st)) return ['unload', 'restart'];
    if (pluginStateIsTransition(st)) return [];
    if (st === 'discovered' || st === 'stopped' || st === 'failed' || st === 'unloaded'
      || st === 'inactive' || st === 'error' || st === 'crashed') return ['load'];
    return ['load', 'unload', 'restart'];
  }

  function pluginFormatVersion(v) {
    return v === undefined || v === null || v === '' ? '—' : String(v);
  }

  function pluginFormatPid(pid) {
    const n = Number(pid);
    return isFinite(n) && n > 0 ? String(Math.floor(n)) : '—';
  }

  function pluginFormatRestarts(n) {
    const v = Number(n);
    return isFinite(v) && v >= 0 ? String(Math.floor(v)) : '—';
  }

  function pluginFormatUptime(ms) {
    const n = Number(ms);
    if (!isFinite(n) || n < 0) return '—';
    if (n < 1000) return '0' + t('plugins.time.s');
    const total = Math.floor(n / 1000);
    const h = Math.floor(total / 3600);
    const m = Math.floor((total % 3600) / 60);
    const sec = total % 60;
    const parts = [];
    if (h > 0) parts.push(h + t('plugins.time.h'));
    if (h > 0 || m > 0) parts.push(m + t('plugins.time.m'));
    parts.push(sec + t('plugins.time.s'));
    return parts.join(' ');
  }

  function renderPluginRuntime() {
    if (!el.pluginRuntime) return;
    if (!pluginsLoaded) {
      el.pluginRuntime.className = 'muted';
      el.pluginRuntime.textContent = pluginsLoading ? t('plugins.loading')
        : (pluginsError ? t('plugins.runtimeUnavailable') : t('plugins.loading'));
      return;
    }
    let key = 'plugins.runtime.unknown';
    if (pluginRuntimeState === 'started') key = 'plugins.runtime.started';
    else if (pluginRuntimeState === 'stopped') key = 'plugins.runtime.stopped';
    renderKv(el.pluginRuntime, [
      [t('plugins.runtime'), t(key)],
      [t('plugins.countLabel'), t('plugins.countValue', { n: pluginItems.length })],
    ]);
  }

  function renderPluginList() {
    if (!el.pluginList) return;
    if (el.pluginRefresh) el.pluginRefresh.disabled = !!pluginsBusy;
    clearNode(el.pluginList);

    if (pluginsLoading) {
      el.pluginList.appendChild(mkEl('div', 'empty-line', t('plugins.loading')));
      return;
    }
    if (pluginsError) {
      el.pluginList.appendChild(mkEl('div', 'empty-line', t('plugins.loadFailed', { msg: pluginsError })));
      return;
    }
    if (!pluginsLoaded) {
      el.pluginList.appendChild(mkEl('div', 'empty-line', t('plugins.loading')));
      return;
    }
    if (!pluginItems.length) {
      el.pluginList.appendChild(mkEl('div', 'empty-line', t('plugins.empty')));
      el.pluginList.appendChild(mkEl('div', 'empty-line', t('plugins.emptyHint')));
      return;
    }

    pluginItems.forEach((p) => {
      if (!p || typeof p !== 'object') return;
      const rawId = p.id === undefined || p.id === null ? '' : String(p.id);
      const id = rawId || '—';
      const rawState = p.state === undefined || p.state === null || p.state === '' ? 'unknown' : String(p.state);
      const st = rawState.toLowerCase();
      const busyThis = !!(pluginsBusy && pluginsBusy.id === rawId);

      const row = mkEl('div', 'plugin-row' + (busyThis ? ' busy' : ''));
      row.dataset.id = rawId;
      const main = mkEl('div', 'plugin-main');
      const head = mkEl('div', 'plugin-headline');
      head.appendChild(mkEl('span', 'plugin-id', id));
      head.appendChild(mkEl('span', 'plugin-state ' + pluginStateClass(st), rawState));
      main.appendChild(head);

      const meta = mkEl('div', 'plugin-meta');
      meta.appendChild(mkEl('span', 'plugin-meta-item', t('plugins.meta.version') + ': ' + pluginFormatVersion(p.version)));
      meta.appendChild(mkEl('span', 'plugin-meta-item', t('plugins.meta.pid') + ': ' + pluginFormatPid(p.pid)));
      meta.appendChild(mkEl('span', 'plugin-meta-item', t('plugins.meta.uptime') + ': ' + pluginFormatUptime(p.uptimeMs)));
      meta.appendChild(mkEl('span', 'plugin-meta-item', t('plugins.meta.restarts') + ': ' + pluginFormatRestarts(p.restarts)));
      main.appendChild(meta);
      row.appendChild(main);

      const actions = mkEl('div', 'plugin-actions');
      const ops = pluginOpsForState(st);
      if (busyThis) actions.appendChild(mkEl('span', 'plugin-busy', t('plugins.rowBusy')));
      if (!ops.length) {
        if (!busyThis) actions.appendChild(mkEl('span', 'plugin-note', t('plugins.stateTransition')));
      } else {
        ops.forEach((op) => {
          const btn = mkEl('button', (op === 'load' ? 'primary' : 'ghost') + ' plugin-action', t('plugins.op.' + op));
          btn.type = 'button';
          btn.dataset.op = op;
          btn.dataset.id = rawId;
          btn.disabled = !!pluginsBusy || !pluginRuntimeStarted() || !rawId;
          btn.setAttribute('aria-label', t('plugins.op.' + op + 'Aria', { id: id }));
          btn.addEventListener('click', () => { startPluginJob(op, rawId); });
          actions.appendChild(btn);
        });
      }
      row.appendChild(actions);
      el.pluginList.appendChild(row);
    });
  }

  function loadPlugins(force) {
    if (pluginsLoading && pluginsLoadPromise) return pluginsLoadPromise;
    if (pluginsLoaded && !force) {
      renderPluginRuntime();
      renderPluginList();
      return Promise.resolve();
    }
    pluginsLoading = true;
    pluginsError = '';
    setHint(el.pluginHint, t('plugins.loading'), '');
    renderPluginRuntime();
    renderPluginList();
    const p = rpc('/xyl/plugin/list').then((res) => {
      pluginsLoading = false;
      pluginsLoadPromise = null;
      const json = res.json || {};
      if (!json.ok) {
        pluginsLoaded = false;
        pluginsError = (json.error && json.error.message) || t('common.unknown');
        pluginItems = [];
        renderPluginRuntime();
        renderPluginList();
        setHint(el.pluginHint, t('plugins.loadFailed', { msg: pluginsError }), 'err');
        return;
      }
      const data = json.data || {};
      pluginRuntimeState = data.runtime ? String(data.runtime).toLowerCase() : 'unknown';
      pluginItems = Array.isArray(data.plugins) ? data.plugins.slice() : [];
      pluginsLoaded = true;
      pluginsError = '';
      renderPluginRuntime();
      renderPluginList();
      if (pluginsBusy) {
        setHint(el.pluginHint, t('plugins.working.' + pluginsBusy.op, { id: pluginsBusy.id }), '');
      } else if (pluginRuntimeState !== 'started') {
        setHint(el.pluginHint, t('plugins.runtimeStopped'), 'warn');
      } else {
        setHint(el.pluginHint, '', '');
      }
    }).catch((e) => {
      pluginsLoading = false;
      pluginsLoadPromise = null;
      pluginsLoaded = false;
      pluginsError = e && e.message ? e.message : t('common.unknown');
      pluginItems = [];
      renderPluginRuntime();
      renderPluginList();
      setHint(el.pluginHint, t('plugins.loadFailed', { msg: pluginsError }), 'err');
    });
    pluginsLoadPromise = p;
    return p;
  }

  async function finishPluginJob(msg, kind) {
    pluginsBusy = null;
    await loadPlugins(true);
    setHint(el.pluginHint, msg, kind);
  }

  async function startPluginJob(op, id) {
    if (!id || pluginsBusy) return;
    if (!pluginRuntimeStarted()) {
      setHint(el.pluginHint, t('plugins.runtimeStopped'), 'warn');
      return;
    }
    const jobIdStr = String(id);
    const opLabel = t('plugins.op.' + op);
    pluginsBusy = { id: jobIdStr, op: op };
    renderPluginList();
    setHint(el.pluginHint, t('plugins.working.' + op, { id: jobIdStr }), '');

    let jobId = '';
    try {
      const res = await pluginAwait(rpc('/xyl/plugin/job', 'POST', { op: op, id: jobIdStr }), PLUGIN_RPC_TIMEOUT_MS);
      const json = res.json || {};
      if (!json.ok) {
        const msg = (json.error && json.error.message) || t('common.unknown');
        await finishPluginJob(t('plugins.jobFailed', { id: jobIdStr, op: opLabel, msg: msg }), 'err');
        return;
      }
      const data = json.data || {};
      jobId = data.jobId === undefined || data.jobId === null ? '' : String(data.jobId);
      if (!jobId) {
        await finishPluginJob(t('plugins.jobFailed', { id: jobIdStr, op: opLabel, msg: t('plugins.badResponse') }), 'err');
        return;
      }
    } catch (e) {
      const msg = e && e.message ? e.message : t('common.unknown');
      await finishPluginJob(t('plugins.jobFailed', { id: jobIdStr, op: opLabel, msg: msg }), 'err');
      return;
    }

    const deadline = Date.now() + PLUGIN_JOB_TIMEOUT_MS;
    let consecutiveFails = 0;
    let lastErr = '';
    let finalMsg = '';
    let finalKind = 'ok';
    while (true) {
      if (Date.now() >= deadline) {
        finalMsg = t('plugins.jobTimeout', { id: jobIdStr, op: opLabel });
        finalKind = 'warn';
        break;
      }
      let json = null;
      try {
        const res = await pluginAwait(rpc('/xyl/plugin/job/result', 'POST', { jobId: jobId }), PLUGIN_RPC_TIMEOUT_MS);
        json = res.json || {};
      } catch (e) {
        json = null;
        lastErr = e && e.message ? e.message : t('common.unknown');
      }
      if (!json || !json.ok) {
        consecutiveFails++;
        if (json && json.error && json.error.message) lastErr = String(json.error.message);
        if (!lastErr) lastErr = t('common.unknown');
        if (consecutiveFails >= PLUGIN_POLL_MAX_FAILS) {
          finalMsg = t('plugins.jobPollFailed', { id: jobIdStr, op: opLabel, msg: lastErr });
          finalKind = 'err';
          break;
        }
      } else {
        consecutiveFails = 0;
        const data = json.data || {};
        if (data.done === true) {
          if (data.ok === true) {
            finalMsg = t('plugins.jobDone', { id: jobIdStr, op: opLabel });
            finalKind = 'ok';
          } else {
            const msg = (data.error && data.error.message) || t('common.unknown');
            finalMsg = t('plugins.jobFailed', { id: jobIdStr, op: opLabel, msg: msg });
            finalKind = 'err';
          }
          break;
        }
      }
      if (Date.now() + PLUGIN_POLL_INTERVAL_MS > deadline) {
        finalMsg = t('plugins.jobTimeout', { id: jobIdStr, op: opLabel });
        finalKind = 'warn';
        break;
      }
      await pluginDelay(PLUGIN_POLL_INTERVAL_MS);
    }
    await finishPluginJob(finalMsg, finalKind);
  }

  // ---------------- 诊断（R3-N3，“更多”页最小切片） ----------------
  let diagState = { clientVersion: '', cefVersion: '', logPath: '', cefLogPath: '', configDir: '', gameDir: '' };
  const DIAG_LOG_TAIL_LINES = 40;

  function chromeVersionFromUa() {
    const m = /(?:Chrome|Chromium)\/([0-9.]+)/i.exec(navigator.userAgent || '');
    return m ? m[1] : '';
  }

  function diagCefVersion() {
    if (diagState.cefVersion) return diagState.cefVersion;
    const uaVer = chromeVersionFromUa();
    return uaVer ? ('CEF ' + uaVer) : '';
  }

  function recentLogTail(maxLines) {
    const raw = el.log ? (el.log.textContent || '') : '';
    const lines = raw.split('\n');
    if (lines.length && lines[lines.length - 1] === '') lines.pop();
    return lines.slice(Math.max(0, lines.length - maxLines)).join('\n');
  }

  function diagValue(v, fallback) {
    return v ? String(v) : fallback;
  }

  function buildDiagText() {
    const d = diagState;
    const healthText = lastHealth.ok
      ? t('more.diag.online', { version: lastHealth.version || '?' })
      : t('more.diag.offline');
    const tail = recentLogTail(DIAG_LOG_TAIL_LINES);
    return [
      t('more.diag.field.clientVersion') + ': ' + diagValue(d.clientVersion, t('more.diag.unknown')),
      t('more.diag.field.cefVersion') + ': ' + diagValue(diagCefVersion(), t('more.diag.unknown')),
      t('more.diag.field.userAgent') + ': ' + (navigator.userAgent || t('more.diag.unknown')),
      t('more.diag.field.server') + ': ' + healthText,
      t('more.diag.field.logPath') + ': ' + diagValue(d.logPath, t('more.diag.unavailable')),
      t('more.diag.field.cefLogPath') + ': ' + diagValue(d.cefLogPath, t('more.diag.unavailable')),
      t('more.diag.field.recentLog') + ':',
      tail || t('more.diag.none'),
    ].join('\n');
  }

  function renderDiagInfo() {
    if (!el.diagInfo) return;
    while (el.diagInfo.firstChild) el.diagInfo.removeChild(el.diagInfo.firstChild);
    const d = diagState;
    const healthText = lastHealth.ok
      ? t('more.diag.online', { version: lastHealth.version || '?' })
      : t('more.diag.offline');
    const rows = [
      [t('more.diag.field.clientVersion'), diagValue(d.clientVersion, t('more.diag.unknown'))],
      [t('more.diag.field.cefVersion'), diagValue(diagCefVersion(), t('more.diag.unknown'))],
      [t('more.diag.field.server'), healthText],
      [t('more.diag.field.logPath'), diagValue(d.logPath, t('more.diag.unavailable'))],
      [t('more.diag.field.cefLogPath'), diagValue(d.cefLogPath, t('more.diag.unavailable'))],
    ];
    rows.forEach((row) => {
      const k = document.createElement('div');
      k.className = 'k';
      k.textContent = row[0];
      const v = document.createElement('div');
      v.className = 'mono';
      v.textContent = row[1];
      el.diagInfo.appendChild(k);
      el.diagInfo.appendChild(v);
    });
    if (el.diagText) el.diagText.textContent = buildDiagText();
    renderAbout();
  }

  // native 取不到版本时可能返回字符串 "unknown"；统一按空串走 i18n 的“未知”/UA 回退
  function normalizeDiagValue(v) {
    const s = v == null ? '' : String(v);
    return s.toLowerCase() === 'unknown' ? '' : s;
  }

  // 优先 rpc /xyl/diag/info；失败时用 navigator.userAgent / 占位（不抛异常、不白屏）。
  async function loadDiagnostics() {
    if (!el.diagInfo) return;
    setHint(el.diagHint, t('more.diag.loading'), '');
    await checkHealth(true); // 静默刷新 health，供诊断页显示服务端版本（不追加日志）
    let info = { clientVersion: '', cefVersion: '', logPath: '', cefLogPath: '', configDir: '', gameDir: '' };
    try {
      const res = await rpc('/xyl/diag/info');
      const json = res.json || {};
      if (json.ok && json.data) {
        info = {
          clientVersion: normalizeDiagValue(json.data.clientVersion),
          cefVersion: normalizeDiagValue(json.data.cefVersion),
          logPath: normalizeDiagValue(json.data.logPath),
          cefLogPath: normalizeDiagValue(json.data.cefLogPath),
          configDir: normalizeDiagValue(json.data.configDir),
          gameDir: normalizeDiagValue(json.data.gameDir),
        };
      }
    } catch (e) { /* 诊断接口不可用：回落 UA / 占位 */ }
    diagState = info;
    renderDiagInfo();
    setHint(el.diagHint, '', '');
  }

  function fallbackCopyText(text) {
    try {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.setAttribute('readonly', '');
      ta.style.position = 'fixed';
      ta.style.left = '-9999px';
      ta.style.top = '0';
      document.body.appendChild(ta);
      if (ta.focus) ta.focus();
      if (ta.select) ta.select();
      let ok = false;
      try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
      document.body.removeChild(ta);
      return !!ok;
    } catch (e) {
      return false;
    }
  }

  function copyTextWithFallback(text, done) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      try {
        navigator.clipboard.writeText(text).then(
          function () { done(true); },
          function () { done(fallbackCopyText(text)); }
        );
        return;
      } catch (e) { /* 回退 textarea + execCommand */ }
    }
    done(fallbackCopyText(text));
  }

  async function copyDiagnostics() {
    if (!el.diagInfo) return;
    if (!diagState.clientVersion && !diagState.cefVersion && !diagState.logPath && !diagState.cefLogPath) {
      await loadDiagnostics();
    }
    const text = buildDiagText();
    copyTextWithFallback(text, function (ok) {
      setHint(el.diagHint, ok ? t('more.diag.copySuccess') : t('more.diag.copyFail'), ok ? 'ok' : 'err');
    });
  }

  async function openLogDir() {
    setHint(el.diagHint, t('more.diag.openingLogDir'), '');
    try {
      const res = await rpc('/xyl/open-log-dir', 'POST', {});
      const json = res.json || {};
      if (json.ok) {
        setHint(el.diagHint, t('more.diag.openSuccess'), 'ok');
        return;
      }
      const msg = (json.error && json.error.message) || t('common.unknown');
      setHint(el.diagHint, t('more.diag.openFail', { msg: msg, path: diagState.logPath || t('more.diag.unavailable') }), 'err');
    } catch (e) {
      setHint(el.diagHint, t('more.diag.openFail', {
        msg: e && e.message ? e.message : t('common.unknown'),
        path: diagState.logPath || t('more.diag.unavailable'),
      }), 'err');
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
    btn.title = maximized ? t('win.restore') : t('win.max');
    btn.setAttribute('aria-label', btn.title);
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

  // 地址比较：忽略首尾空白、末尾斜杠与大小写（scheme/host 大小写不敏感）。
  function normalizeServerBaseForCompare(base) {
    return String(base == null ? '' : base).trim().replace(/\/+$/, '').toLowerCase();
  }

  function sameServerBase(a, b) {
    return normalizeServerBaseForCompare(a) === normalizeServerBaseForCompare(b);
  }

  // 用户把 Yggdrasil API 前缀当根地址填 → 明确提示只填根地址（如 http://host:port）。
  function yggdrasilSuffixError(base) {
    if (/\/api\/yggdrasil\/?$/i.test(String(base == null ? '' : base).trim())) {
      return t('settings.yggdrasilSuffix');
    }
    return '';
  }

  // ---------------- 服务端地址配置 ----------------
  async function loadServerConfig() {
    if (!el.serverBase) return;
    try {
      const res = await rpc('/xyl/config/get');
      const json = res.json || {};
      if (json.ok) {
        const d = json.data || {};
        const base = d.serverBase || '';
        el.serverBase.value = base;
        const suffixErr = yggdrasilSuffixError(base);
        if (suffixErr) {
          setHint(el.serverBaseHint, suffixErr, 'err');
        } else {
          setHint(el.serverBaseHint, t('settings.current', { v: base }), '');
        }
        refreshSecurityWarning(base);
        log(t('log.serverLoaded', { v: base }));
      } else {
        setHint(el.serverBaseHint, t('settings.readFailed'), 'err');
      }
    } catch (e) {
      setHint(el.serverBaseHint, e.message, 'err');
    }
  }

  async function saveServerConfig() {
    if (!el.serverBase) return;
    const base = el.serverBase.value.trim();
    if (!base) { setHint(el.serverBaseHint, t('settings.needAddress'), 'err'); return; }
    if (!/^https?:\/\//i.test(base)) {
      setHint(el.serverBaseHint, t('settings.badScheme'), 'err');
      return;
    }
    // 只填根地址：带 /api/yggdrasil 前缀会让 RPC 拼出重复路径（native 侧也会去后缀，这里先拦截提示）。
    const suffixErr = yggdrasilSuffixError(base);
    if (suffixErr) {
      setHint(el.serverBaseHint, suffixErr, 'err');
      log(t('log.serverSuffix', { url: base }));
      return;
    }
    // 非回环 http://：保存前先给出明文警告（不拦截保存；返回后仍会再次提示）。
    const warn = plainHttpWarning(base);
    if (warn) {
      setHint(el.serverBaseHint, warn, 'err');
      log(t('log.plainHttp', { host: parseServerBase(base).host }));
    }
    try {
      const res = await rpc('/xyl/config/set', 'POST', { serverBase: base });
      const json = res.json || {};
      if (json.ok) {
        const saved = (json.data && json.data.serverBase) || base;
        const previousBase = currentServerBase;
        el.serverBase.value = saved;
        const savedWarn = refreshSecurityWarning(saved);
        const savedText = t('settings.saved', { v: saved });
        setHint(el.serverBaseHint,
          savedWarn ? savedText + ' ' + savedWarn : savedText,
          savedWarn ? 'err' : 'ok');
        log(t('log.serverSaved', { v: saved }));
        // 切换到另一个服务端：清页面 session/用户态并回登录表单（native token 由 w04 配套清理）。
        if (previousBase !== '' && !sameServerBase(previousBase, saved)) {
          resetToLogin(t('settings.serverSwitched'), 'ok');
          log(t('log.serverSwitched', { from: previousBase, to: saved }));
          checkHealth();
        }
      } else {
        const msg = (json.error && json.error.message) || res.raw;
        setHint(el.serverBaseHint, t('settings.saveFailed', { msg: msg }), 'err');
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
      ? t('vs.java.autoText')
      : t('vs.java.manualText');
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
      msg ? t('vs.notReady', { msg: msg }) : t('vs.notReadyNoMsg'), 'err');
    setHint(vsEl.hint, '', '');
    log(t('log.vsNotReady', { msg: msg || t('vs.notReadyNoMsg') }));
  }

  function vsLoad() {
    if (!vsEl.memory) return Promise.resolve();
    setHint(vsEl.status, '');
    setHint(vsEl.hint, t('vs.reading'), '');
    if (typeof window.xylRpc !== 'function') {
      vsNotReady(t('rpc.notInjected'));
      return Promise.resolve();
    }
    return rpc('/xyl/settings/get').then((res) => {
      const json = res.json || {};
      if (!json.ok) {
        const err = json.error || {};
        vsNotReady(err.message || t('vs.readFailed'));
        return;
      }
      vsReady = true;
      vsFillForm(json.data || {});
      setHint(vsEl.status, '');
      setHint(vsEl.hint, t('vs.loaded'), 'ok');
      log(t('log.vsLoaded'));
    }).catch((e) => {
      vsNotReady(e && e.message ? e.message : t('vs.readFailed'));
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
    ph.textContent = t('vs.java.pickPlaceholder');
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
    setHint(vsEl.javaHint, t('vs.java.probing'), '');
    const done = () => { vsEl.javaProbe.disabled = false; };
    if (typeof window.xylRpc !== 'function') {
      done();
      setHint(vsEl.javaHint, t('vs.java.probeNoRpc'), 'err');
      return Promise.resolve();
    }
    return rpc('/xyl/java/candidates').then((res) => {
      const json = res.json || {};
      if (!json.ok) {
        const err = json.error || {};
        setHint(vsEl.javaHint, t('vs.java.probeFailed', { msg: err.message || t('common.unknown') }), 'err');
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
        setHint(vsEl.javaHint, t('vs.java.none', { n: all.length }), 'err');
      } else {
        setHint(vsEl.javaHint,
          t('vs.java.found', {
            n: usable.length,
            source: d.source ? t('vs.java.foundSource', { source: d.source }) : '',
          }), 'ok');
      }
      log(t('log.javaProbe', { n: usable.length, total: all.length }));
    }).catch((e) => {
      setHint(vsEl.javaHint,
        t('vs.java.probeFailed', { msg: e && e.message ? e.message : t('common.unknown') }), 'err');
    }).then(done, done);
  }

  // 下拉选中 → 填入输入框并改为手动模式
  function vsOnPickChange() {
    if (!vsEl.javaPick) return;
    const v = vsEl.javaPick.value;
    if (!v) return;
    vsEl.javaExe.value = v;
    vsJavaAuto = false;
    setHint(vsEl.javaHint, t('vs.java.manualSet', { path: v }), '');
    log(t('log.javaManual', { path: v }));
  }

  function vsRestoreAuto() {
    vsJavaAuto = true;
    setHint(vsEl.javaHint, t('vs.java.autoRestored'), '');
    log(t('log.javaAuto'));
    vsProbeJava();
  }

  function vsSave() {
    if (!vsEl.memory) return Promise.resolve();
    const w = parseInt(String(vsEl.resW ? vsEl.resW.value : ''), 10);
    const h = parseInt(String(vsEl.resH ? vsEl.resH.value : ''), 10);
    if (isNaN(w) || w < VS_W_MIN || w > VS_W_MAX) {
      setHint(vsEl.hint, t('vs.widthRange', { min: VS_W_MIN, max: VS_W_MAX }), 'err');
      return Promise.resolve();
    }
    if (isNaN(h) || h < VS_H_MIN || h > VS_H_MAX) {
      setHint(vsEl.hint, t('vs.heightRange', { min: VS_H_MIN, max: VS_H_MAX }), 'err');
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

    setHint(vsEl.hint, t('vs.saving'), '');
    if (vsEl.save) vsEl.save.disabled = true;
    const done = () => { if (vsEl.save) vsEl.save.disabled = false; };

    if (typeof window.xylRpc !== 'function') {
      done();
      setHint(vsEl.hint, t('vs.notReadyNoRpc'), 'err');
      return Promise.resolve();
    }

    return rpc('/xyl/settings/set', 'POST', payload).then((res) => {
      const json = res.json || {};
      if (json.ok) {
        vsReady = true;
        setHint(vsEl.status, '');
        if (json.data && typeof json.data === 'object') vsFillForm(json.data);
        setHint(vsEl.hint,
          t('vs.saved', { mode: vsJavaAuto ? t('vs.saved.auto') : t('vs.saved.manual') }), 'ok');
        log(t('log.vsSaved', { mem: mem, w: w, h: h, n: args.length }));
      } else {
        const err = json.error || {};
        const msg = err.message || String(res.raw || '').slice(0, 160);
        setHint(vsEl.hint, t('vs.saveFailed', { msg: msg }), 'err');
        log(t('log.vsSaveFail', { msg: msg }));
      }
    }).catch((e) => {
      vsReady = false;
      setHint(vsEl.hint,
        t('vs.notReady', { msg: e && e.message ? e.message : t('common.unknown') }), 'err');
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
    document.addEventListener('keydown', function (e) {
      if (!srvConfirmDeleteKey) return;
      if (e.key === 'Escape' || e.keyCode === 27) {
        if (e.preventDefault) e.preventDefault();
        srvCancelDelete(srvConfirmDeleteKey);
      }
    });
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
    if (el.logoutBtn) {
      el.logoutBtn.addEventListener('click', doLogout);
    }
    if (el.dlCancel) {
      el.dlCancel.addEventListener('click', cancelCurrentProgress);
    }
    if (el.dlPageCancel) {
      el.dlPageCancel.addEventListener('click', cancelCurrentProgress);
    }
    if (el.dlVersionsRefresh) {
      el.dlVersionsRefresh.addEventListener('click', () => { loadDownloadPage(true); });
    }
    if (el.dlSearch) {
      el.dlSearch.addEventListener('input', dlRenderList);
    }
    if (el.dlReleaseOnly) {
      el.dlReleaseOnly.addEventListener('change', dlRenderList);
    }
    if (el.srvRefresh) {
      el.srvRefresh.addEventListener('click', () => { loadServers(true); });
    }
    if (el.srvPingAll) {
      el.srvPingAll.addEventListener('click', srvPingAll);
    }
    if (el.srvForm) {
      el.srvForm.addEventListener('submit', srvSaveForm);
    }
    if (el.srvClear) {
      el.srvClear.addEventListener('click', function () {
        srvClearForm();
        setHint(el.srvFormHint, '', '');
      });
    }
    if (el.openConfigDir) {
      el.openConfigDir.addEventListener('click', () => { openFixedDir('config', el.dirHint); });
    }
    if (el.openGameDir) {
      el.openGameDir.addEventListener('click', () => { openFixedDir('game', el.dirHint); });
    }
    if (el.openLogDirBtn) {
      el.openLogDirBtn.addEventListener('click', () => { openFixedDir('log', el.dirHint); });
    }
    if (el.goVersionSettings) {
      el.goVersionSettings.addEventListener('click', goVersionSettings);
    }
    if (el.pluginRefresh) {
      el.pluginRefresh.addEventListener('click', () => {
        if (!pluginsBusy) loadPlugins(true);
      });
    }
    if (el.diagRefresh) {
      el.diagRefresh.addEventListener('click', loadDiagnostics);
    }
    if (el.diagOpenLog) {
      el.diagOpenLog.addEventListener('click', openLogDir);
    }
    if (el.diagOpenConfig) {
      el.diagOpenConfig.addEventListener('click', () => { openFixedDir('config', el.diagHint); });
    }
    if (el.diagOpenGame) {
      el.diagOpenGame.addEventListener('click', () => { openFixedDir('game', el.diagHint); });
    }
    if (el.diagCopy) {
      el.diagCopy.addEventListener('click', copyDiagnostics);
    }
    if (el.langSelect) {
      el.langSelect.addEventListener('change', () => {
        const lang = el.langSelect.value;
        if (!I18N) return;
        I18N.setLang(lang, () => {
          refreshUiLanguage();
          log(t('log.langChanged', { lang: I18N.getLang() }));
        });
      });
    }
    if (el.themeSelect) {
      el.themeSelect.addEventListener('change', () => {
        applyTheme(el.themeSelect.value, true);
        const themeLabel = themePref === 'light' ? 'settings.theme.light'
          : (themePref === 'system' ? 'settings.theme.system' : 'settings.theme.dark');
        log(t('log.themeChanged', { theme: t(themeLabel) }));
      });
    }
    if (el.fontScaleSelect) {
      el.fontScaleSelect.addEventListener('change', () => {
        applyFontScale(el.fontScaleSelect.value, true);
        log(t('log.fontScaleChanged', { scale: el.fontScaleSelect.value }));
      });
    }
  }

  async function boot() {
    // 先应用已保存的主题/字体缩放（index.html 首屏内联脚本已提前设置过，这里同步状态/下拉值）
    applyDisplayPrefs();
    bindSystemTheme();
    await whenI18nReady();
    refreshUiLanguage();

    log(t('log.pageLoaded', { href: location.href }));
    log(t('log.viewport', {
      vw: window.innerWidth,
      vh: window.innerHeight,
      bw: document.body.clientWidth,
      bh: document.body.clientHeight,
    }));
    log(t('log.rpcAvailable', {
      available: typeof window.xylRpc === 'function' ? 'true' : 'false',
    }));
    bind();
    window.addEventListener('beforeunload', stopHealthPolling);
    window.addEventListener('pagehide', stopHealthPolling);
    initNavigation();
    initTitlebar();
    initVersionSettings();

    const navs = Array.from(document.querySelectorAll('.nav-item')).map((n) => n.textContent.trim());
    const sides = Array.from(document.querySelectorAll('.side-btn')).map((n) => n.textContent.trim());
    log(t('log.navItems', { navs: navs.join('/'), sides: sides.join('/') }));

    try {
      await waitForRpc(5000);
      log(t('log.rpcReady'));
      syncWindowState(); // 首次进入时对齐最大化按钮图标
      await checkHealth();
      startHealthPolling(); // 之后每 30s 静默刷新状态点（单 timer，防叠跑）
      await probeServerBase(); // 启动时探测当前服务端地址，非回环 http 立即给出明文警告
    } catch (e) {
      setStatus(false, t('status.rpcUnavailable'));
      log(t('log.initFail', { msg: e.message }));
    }
  }

  boot();
})();
