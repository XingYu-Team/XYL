
'use strict';
const fs = require('fs');
const vm = require('vm');
const path = require('path');
const root = path.join(__dirname, '..', '..');
const appSrc = fs.readFileSync(path.join(root, 'ui', 'app.js'), 'utf8');
const zhDict = JSON.parse(fs.readFileSync(path.join(root, 'ui', 'i18n', 'zh-CN.json'), 'utf8'));
const enDict = JSON.parse(fs.readFileSync(path.join(root, 'ui', 'i18n', 'en.json'), 'utf8'));
let currentLang = 'zh-CN';
function tt(key, params) {
  let v = (currentLang === 'en' ? enDict : zhDict)[key];
  if (v === undefined) v = zhDict[key];
  if (v === undefined) return key;
  if (params) v = v.replace(/\{(\w+)\}/g, function (m, n) { return params[n] === undefined ? m : String(params[n]); });
  return v;
}
const I18N = {
  t: tt,
  getLang: function () { return currentLang; },
  apply: function () { if (documentElement) documentElement.lang = currentLang; },
  whenReady: function (cb) { cb(); },
  setLang: function (lang, cb) { currentLang = lang === 'en' ? 'en' : 'zh-CN'; if (cb) cb(currentLang); },
  languages: ['zh-CN', 'en'],
  storageKey: 'xyl_lang',
};

function ClassList() { this.set = {}; }
ClassList.prototype.add = function (c) { this.set[c] = 1; };
ClassList.prototype.remove = function (c) { delete this.set[c]; };
ClassList.prototype.contains = function (c) { return !!this.set[c]; };
ClassList.prototype.toggle = function (c, force) {
  if (force === undefined) { if (this.set[c]) delete this.set[c]; else this.set[c] = 1; }
  else if (force) this.set[c] = 1; else delete this.set[c];
};
function El(tag) {
  this.nodeType = 1; this.tagName = String(tag || 'div').toUpperCase();
  this.id = ''; this._className = ''; this.classList = new ClassList();
  this.attrs = {}; this.children = []; this.parentNode = null; this._text = '';
  this.style = {}; this.value = ''; this.type = ''; this.disabled = false; this.checked = false;
  this.scrollTop = 0; this.scrollHeight = 0; this.dataset = {}; this._handlers = {};
  this.defaultChecked = false;
}
Object.defineProperty(El.prototype, 'className', {
  get: function () { return this._className; },
  set: function (v) { this._className = String(v == null ? '' : v); this.classList.set = {}; this._className.split(/\s+/).forEach((c) => { if (c) this.classList.set[c] = 1; }); },
});
Object.defineProperty(El.prototype, 'textContent', {
  get: function () { let out = ''; for (let i = 0; i < this.children.length; i++) out += this.children[i].textContent || ''; return out; },
  set: function (v) { this.children = []; const txt = String(v == null ? '' : v); if (txt !== '') this.children.push({ nodeType: 3, textContent: txt, parentNode: this }); },
});
Object.defineProperty(El.prototype, 'innerHTML', {
  get: function () { return ''; },
  set: function (v) { if (v === '') this.children = []; },
});
Object.defineProperty(El.prototype, 'firstChild', { get: function () { return this.children.length ? this.children[0] : null; } });
El.prototype.appendChild = function (c) { c.parentNode = this; this.children.push(c); return c; };
El.prototype.removeChild = function (c) { const i = this.children.indexOf(c); if (i >= 0) { this.children.splice(i, 1); c.parentNode = null; } return c; };
El.prototype.setAttribute = function (k, v) { if (k === 'id') { this.id = String(v); return; } if (k === 'class') { this.className = String(v); return; } this.attrs[k] = String(v); };
El.prototype.getAttribute = function (k) { if (k === 'id') return this.id || null; if (k === 'class') return this.className || null; return this.attrs[k] === undefined ? null : this.attrs[k]; };
El.prototype.hasAttribute = function (k) { return this.getAttribute(k) !== null; };
El.prototype.removeAttribute = function (k) { delete this.attrs[k]; };
El.prototype.addEventListener = function (type, fn) { if (!this._handlers[type]) this._handlers[type] = []; this._handlers[type].push(fn); };
El.prototype.emit = function (type, ev) {
  ev = ev || {};
  const list = this._handlers[type] || [];
  return list.map(function (fn) { return fn(ev); });
};
El.prototype.focus = function () {};
El.prototype.select = function () {};
El.prototype.closest = function (sel) {
  if (sel === '.nav-item' && this.dataset && this.dataset.page) return this;
  return null;
};
El.prototype.querySelectorAll = function (sel) {
  const out = [];
  (function walk(n) { for (const c of n.children) { if (c.nodeType === 1) { if (matches(c, sel)) out.push(c); walk(c); } } })(this);
  return out;
};
El.prototype.querySelector = function (sel) { return this.querySelectorAll(sel)[0] || null; };
function matches(el, sel) {
  const s = String(sel || '').trim();
  if (s.charAt(0) === '.') return el.classList.contains(s.slice(1));
  return el.tagName === s.toUpperCase();
}
const els = {};
function getEl(id) {
  if (els[id]) return els[id];
  const e = new El('div'); e.id = id;
  if (id === 'dlReleaseOnly') { e.checked = true; e.defaultChecked = true; }
  if (id === 'srvPort') e.value = '25565';
  if (id === 'langSelect') e.value = 'zh-CN';
  if (id === 'dlCard' || id === 'dlPageCard' || id === 'sideUser') e.classList.add('hidden');
  els[id] = e; return e;
}
const navGame = new El('button'); navGame.dataset.page = 'game';
const navDownload = new El('button'); navDownload.dataset.page = 'download';
const navServer = new El('button'); navServer.dataset.page = 'server';
const navPlugins = new El('button'); navPlugins.dataset.page = 'plugins';
const navSettings = new El('button'); navSettings.dataset.page = 'settings';
const navMore = new El('button'); navMore.dataset.page = 'more';
const navItems = [navGame, navDownload, navServer, navPlugins, navSettings, navMore];
const pageGame = new El('section'); pageGame.id = 'page-game';
const pageDownload = new El('section'); pageDownload.id = 'page-download';
const pageServer = new El('section'); pageServer.id = 'page-server';
const pagePlugins = new El('section'); pagePlugins.id = 'page-plugins';
const pageSettings = new El('section'); pageSettings.id = 'page-settings';
const pageMore = new El('section'); pageMore.id = 'page-more';
const pages = [pageGame, pageDownload, pageServer, pagePlugins, pageSettings, pageMore];
const subStart = new El('div'); subStart.id = 'sub-start';
const subVersions = new El('div'); subVersions.id = 'sub-versions';
const subVersionSettings = new El('div'); subVersionSettings.id = 'sub-versionsettings';
const subpages = [subStart, subVersions, subVersionSettings];
const documentElement = new El('html');
const bodyEl = new El('body');
bodyEl.setAttribute = function (k, v) { this.attrs[k] = String(v); };
bodyEl.getAttribute = function (k) { return this.attrs[k] === undefined ? null : this.attrs[k]; };
let lastCopied = '';
const documentHandlers = {};
function emitDoc(type, ev) {
  ev = ev || {};
  if (!ev.preventDefault) ev.preventDefault = function () {};
  const list = documentHandlers[type] || [];
  list.forEach(function (fn) { fn(ev); });
}
const document = {
  readyState: 'complete',
  documentElement: documentElement,
  body: bodyEl,
  hidden: false,
  activeElement: bodyEl,
  createElement: function (tag) { return new El(tag); },
  createTextNode: function (t) { return { nodeType: 3, textContent: String(t), parentNode: null }; },
  getElementById: getEl,
  querySelectorAll: function (sel) {
    if (sel === '.nav-item') return navItems;
    if (sel === '.page') return pages;
    if (sel === '.subpage') return subpages;
    return [];
  },
  querySelector: function () { return null; },
  addEventListener: function (type, fn) { if (!documentHandlers[type]) documentHandlers[type] = []; documentHandlers[type].push(fn); },
  execCommand: function (cmd) {
    if (cmd !== 'copy') return false;
    for (let i = bodyEl.children.length - 1; i >= 0; i--) { if (bodyEl.children[i].tagName === 'TEXTAREA') lastCopied = bodyEl.children[i].value; }
    return true;
  },
};
const device = { navigator: { userAgent: 'Mozilla/5.0 Chrome/109.0.5414.120 Safari/537.36', clipboard: undefined } };
const store = {};
const windowListeners = {};
const intervals = [];
let intervalSeq = 0;
const RealDateNow = Date.now.bind(Date);
let clockScale = 1;
let clockBase = RealDateNow();
function fakeNow() { return clockBase + (RealDateNow() - clockBase) * clockScale; }
class FakeDate extends Date {
  constructor(...args) { if (args.length) { super(...args); } else { super(fakeNow()); } }
  static now() { return fakeNow(); }
}
const sandbox = {
  console: { log: function () {} },
  document: document,
  navigator: device.navigator,
  location: { href: 'xyl-app://ui/index.html', pathname: '/' },
  setTimeout: setTimeout,
  clearTimeout: clearTimeout,
  setInterval: function (fn, ms) { const id = ++intervalSeq; intervals.push({ id: id, fn: fn, ms: ms }); return id; },
  clearInterval: function (id) { intervals.forEach(function (it) { if (it.id === id) it.cleared = true; }); },
  URL: URL, Date: FakeDate, JSON: JSON, Math: Math, Promise: Promise, Number: Number, String: String, Array: Array, isFinite: isFinite, encodeURIComponent: encodeURIComponent,
  innerWidth: 1280, innerHeight: 720,
  addEventListener: function (type, fn) { if (!windowListeners[type]) windowListeners[type] = []; windowListeners[type].push(fn); },
  localStorage: { getItem: function (k) { return Object.prototype.hasOwnProperty.call(store, k) ? store[k] : null; }, setItem: function (k, v) { store[k] = String(v); } },
  matchMedia: function () { return { matches: false, addEventListener: function () {}, addListener: function () {} }; },
  confirm: function () { return true; },
  prompt: function () { return 'newpw'; },
  I18N: I18N,
};
vm.createContext(sandbox);
sandbox.window = sandbox;
sandbox.window.I18N = I18N;
sandbox.window.navigator = device.navigator;
vm.runInContext(appSrc, sandbox, { filename: 'ui/app.js' });

let ok = 0, bad = 0;
function check(name, cond, detail) { if (cond) { ok++; console.log('PASS ' + name); } else { bad++; console.log('FAIL ' + name + ' :: ' + detail); } }
function tick() { return new Promise(function (r) { setImmediate(r); }); }
async function settle() { for (let i = 0; i < 25; i++) await tick(); }
function clickNav(page) {
  let target = navItems.filter(function (n) { return n.dataset.page === page; })[0];
  els.mainnav.emit('click', { target: target });
}
function byText(node, text) { return (node.textContent || '').indexOf(text) >= 0; }
function wait(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }
function pluginRow(id) { return els.pluginList.children.filter(function (r) { return r.dataset.id === id; })[0]; }
function pluginActions(id) { const row = pluginRow(id); return row ? row.children[row.children.length - 1] : null; }
function pluginButtons(id) { const a = pluginActions(id); return a ? a.children.filter(function (c) { return c.tagName === 'BUTTON'; }) : []; }
function pluginBtn(id, op) { return pluginButtons(id).filter(function (b) { return b.dataset.op === op; })[0]; }
function pluginLabels(id) { return pluginButtons(id).map(function (b) { return b.textContent; }).join('|'); }

// ---- fake state/rpc ----
const state = {
  loginOk: true,
  versionsOk: true,
  versions: [
    { id: '1.20.1', type: 'release', releaseTime: '2023-06-12T13:25:00+00:00' },
    { id: '1.12.2', type: 'release', releaseTime: '2017-09-18T08:00:00+00:00' },
    { id: '1.19.2', type: 'release', releaseTime: '2022-08-05T11:00:00+00:00' },
    { id: '26.3', type: 'snapshot', releaseTime: '2026-03-01T00:00:00+00:00' }
  ],
  versionData: {
    '1.20.1': { id: '1.20.1', arguments: { game: [{ rules: [] }], jvm: [] } },
    '1.12.2': { id: '1.12.2', minecraftArguments: '--username x' },
    '1.19.2': { id: '1.19.2', arguments: { game: [{}] } },
    '26.3': { id: '26.3', arguments: { game: [{}] } }
  },
  localVersions: [],
  localFail: false,
  servers: [],
  setFail: false,
  pingCalls: [],
  launchCancelCalls: [],
  installCalls: [],
  installCancelCalls: [],
  launchCalls: [],
  openCalls: [],
  setCalls: 0,
  diagFail: false,
  settingsFail: false,
  openFail: false,
  healthFail: false,
  pluginRuntime: 'started',
  plugins: [
    { id: 'alpha', version: '1.2.3', state: 'ready', pid: 1234, uptimeMs: 3723000, restarts: 0 },
    { id: 'beta', version: '0.4.0', state: 'stopped', pid: 0, uptimeMs: 0, restarts: 2 },
    { id: 'gamma', version: '2.0.1', state: 'failed', pid: 0, uptimeMs: 0, restarts: 3 },
    { id: 'delta', version: '0.1.0', state: 'spawning', pid: 4321, uptimeMs: 1000, restarts: 1 }
  ],
  pluginListFail: false,
  pluginJobFail: false,
  pluginJobNoId: false,
  pluginPollFail: false,
  pluginPollAlwaysPending: false,
  pluginPollPendingCount: 1,
  pluginDoneOk: true,
  pluginDoneError: '',
  pluginJobs: [],
  pluginResultCalls: [],
  pluginJobSeq: 0,
  pluginJobPoll: null
};
function okData(data) { return { ok: true, data: data || {} }; }
function errData(code, message) { return { ok: false, error: { code: code, message: message } }; }
sandbox.window.xylRpc = function (req) {
  const payload = JSON.parse(req.request);
  const p = payload.path;
  const okResp = function (data) { req.onSuccess(JSON.stringify(okData(data))); };
  const errResp = function (code, message) { req.onSuccess(JSON.stringify(errData(code, message))); };
  if (p === '/api/v1/health') {
    if (state.healthFail) { req.onFailure(-2, 'health down'); return; }
    okResp({ version: '0.2.0' }); return;
  }
  if (p === '/xyl/window/state') { okResp({ maximized: false }); return; }
  if (p === '/xyl/config/get') { okResp({ serverBase: 'http://127.0.0.1:7010' }); return; }
  if (p === '/xyl/config/set') { okResp({ serverBase: payload.body.serverBase }); return; }
  if (p === '/api/v1/auth/login') {
    if (!state.loginOk) { errResp('BAD_CREDENTIALS', 'bad'); return; }
    okResp({ username: payload.body.username, uuid: 'uuid-1', token: 'tok' }); return;
  }
  if (p === '/api/v1/meta/versions') {
    if (!state.versionsOk) { errResp('UPSTREAM_ERROR', 'meta down'); return; }
    okResp({ versions: state.versions, latest: { release: '1.20.1' } }); return;
  }
  if (p.indexOf('/api/v1/meta/version/') === 0) {
    const id = decodeURIComponent(p.slice('/api/v1/meta/version/'.length));
    if (state.versionData[id]) okResp(state.versionData[id]); else errResp('NOT_FOUND', 'no ' + id);
    return;
  }
  if (p === '/xyl/versions/local') {
    if (state.localFail) { errResp('INTERNAL', 'local fail'); return; }
    okResp({ versions: state.localVersions.slice() }); return;
  }
  if (p === '/xyl/install') { state.installCalls.push(payload.body); okResp({ accepted: true, version: payload.body.version }); return; }
  if (p === '/xyl/install/cancel') { state.installCancelCalls.push(payload.body); okResp({ active: false }); return; }
  if (p === '/xyl/launch') { state.launchCalls.push(payload.body); okResp({}); return; }
  if (p === '/xyl/launch/cancel') { state.launchCancelCalls.push(payload.body); okResp({ cancelRequested: true, active: false }); return; }
  if (p === '/xyl/servers/get') { okResp({ servers: state.servers.slice() }); return; }
  if (p === '/xyl/servers/set') {
    state.setCalls++;
    if (state.setFail) { errResp('INTERNAL', 'save fail'); return; }
    state.servers = JSON.parse(JSON.stringify(payload.body.servers || []));
    okResp({ servers: state.servers.slice() }); return;
  }
  if (p === '/xyl/servers/ping') { state.pingCalls.push(payload.body); okResp({}); return; }
  if (p === '/xyl/diag/info') {
    if (state.diagFail) { errResp('INTERNAL', 'diag fail'); return; }
    okResp({ clientVersion: '0.1.0', cefVersion: '109.1.18', logPath: 'C:\\logs\\xyl.log', cefLogPath: 'C:\\logs\\cef.log', configDir: 'C:\\cfg', gameDir: 'C:\\game' });
    return;
  }
  if (p === '/xyl/settings/get') {
    if (state.settingsFail) { errResp('INTERNAL', 'settings fail'); return; }
    okResp({ javaExe: 'C:\\java\\bin\\java.exe', javaAuto: false, memoryMb: 4096, width: 1280, height: 720, jvmArgs: [] });
    return;
  }
  if (p === '/xyl/plugin/list') {
    if (state.pluginListFail) { errResp('INTERNAL', 'plugin list fail'); return; }
    okResp({ runtime: state.pluginRuntime, plugins: JSON.parse(JSON.stringify(state.plugins)) }); return;
  }
  if (p === '/xyl/plugin/job') {
    state.pluginJobs.push({ op: payload.body.op, id: payload.body.id });
    if (state.pluginJobFail) { errResp('PLUGIN_ERR', 'job rejected'); return; }
    if (state.pluginJobNoId) { okResp({}); return; }
    const jobId = 'job-' + (++state.pluginJobSeq);
    state.pluginJobPoll = { jobId: jobId, op: payload.body.op, id: payload.body.id, polls: 0 };
    okResp({ jobId: jobId }); return;
  }
  if (p === '/xyl/plugin/job/result') {
    state.pluginResultCalls.push(payload.body.jobId);
    if (state.pluginPollFail) { errResp('POLL_ERR', 'poll failed'); return; }
    const job = state.pluginJobPoll;
    if (!job || job.jobId !== payload.body.jobId) { errResp('NOT_FOUND', 'unknown job'); return; }
    job.polls++;
    if (state.pluginPollAlwaysPending || job.polls < state.pluginPollPendingCount) { okResp({ done: false }); return; }
    if (!state.pluginDoneOk) { okResp({ done: true, ok: false, error: { code: 'PLUGIN_FAIL', message: state.pluginDoneError || 'operation failed' } }); return; }
    const target = state.plugins.filter((x) => x.id === job.id)[0];
    if (target) {
      if (job.op === 'load') { target.state = 'ready'; target.pid = target.pid || 5000; target.uptimeMs = 1000; }
      if (job.op === 'unload') { target.state = 'stopped'; target.pid = 0; target.uptimeMs = 0; }
      if (job.op === 'restart') { target.state = 'ready'; target.pid = (target.pid || 4000) + 1; target.restarts = (target.restarts || 0) + 1; target.uptimeMs = 500; }
    }
    okResp({ done: true, ok: true, result: { op: job.op, id: job.id } }); return;
  }
  if (p === '/xyl/open-log-dir' || p === '/xyl/open-config-dir' || p === '/xyl/open-game-dir') {
    state.openCalls.push(p);
    if (state.openFail) { errResp('OPEN_FAILED', 'denied'); return; }
    okResp({ opened: true }); return;
  }
  okResp({});
};

(async function () {
  await settle();
  check('boot completes', el('srvHint') !== null, '');

  // ---------- 下载页 ----------
  clickNav('download');
  await settle(); await settle();
  check('nav to download activates page', pageDownload.classList.contains('active') && !pageGame.classList.contains('active'), pageDownload.className);
  check('download versions loaded (release only default)', els.dlVersionList.children.length === 3, 'rows=' + els.dlVersionList.children.length);
  check('download list hint count', byText(els.dlListHint, '3'), els.dlListHint.textContent);
  // 搜索过滤
  els.dlSearch.value = '1.20';
  els.dlSearch.emit('input');
  check('download search filters', els.dlVersionList.children.length === 1 && els.dlVersionList.children[0].dataset.id === '1.20.1', 'rows=' + els.dlVersionList.children.length);
  els.dlSearch.value = '';
  els.dlSearch.emit('input');
  // 仅正式版关闭 → 4 条（含 26.3 snapshot）
  els.dlReleaseOnly.checked = false;
  els.dlReleaseOnly.emit('change');
  check('download release-only off shows snapshot', els.dlVersionList.children.length === 4, 'rows=' + els.dlVersionList.children.length);
  els.dlReleaseOnly.checked = true;
  els.dlReleaseOnly.emit('change');

  function dlRow(id) {
    return els.dlVersionList.children.filter(function (r) { return r.dataset.id === id; })[0];
  }
  function dlBtn(id) {
    const row = dlRow(id);
    if (!row) return null;
    return row.children.filter(function (c) { return c.tagName === 'BUTTON'; })[0];
  }

  // 安装：预检拦旧版
  dlBtn('1.12.2').emit('click');
  await settle(); await settle();
  check('download blocks old version', state.installCalls.length === 0 && byText(els.dlHint, '暂不可安装'), els.dlHint.textContent);
  // 安装 1.20.1
  dlBtn('1.20.1').emit('click');
  await settle(); await settle();
  check('download install called', state.installCalls.length === 1 && state.installCalls[0].version === '1.20.1', JSON.stringify(state.installCalls));
  // 进度事件出现在下载页卡片
  sandbox.window.__xylDownloadProgress({ active: true, stage: 'client', file: 'client.jar', unit: 'bytes', received: 50, total: 100, percent: -1 });
  check('download progress card visible', !els.dlPageCard.classList.contains('hidden') && els.dlPageStage.textContent === '下载客户端', els.dlPageStage.textContent);
  // 取消安装
  await els.dlPageCancel.emit('click')[0];
  await settle();
  check('download cancel calls install/cancel', state.installCancelCalls.length === 1 && els.dlPageCard.classList.contains('hidden'), 'cancel=' + state.installCancelCalls.length);
  // 安装完成事件 → 刷新已安装徽标
  state.localVersions = ['1.20.1'];
  sandbox.window.__xylInstallDone({ version: '1.20.1', ok: true });
  await settle(); await settle();
  check('install done refreshes installed badge', byText(els.dlHint, '安装完成') && byText(dlRow('1.20.1'), '已安装') && dlBtn('1.20.1').textContent === '重新安装', els.dlHint.textContent + ' / ' + dlRow('1.20.1').textContent);
  // /xyl/versions/local 失败 → 隐藏徽标 + 提示
  state.localFail = true;
  els.dlVersionsRefresh.emit('click');
  await settle(); await settle();
  check('local versions failure hint + no badge', byText(els.dlListHint, '读取已安装版本失败') && !byText(dlRow('1.20.1'), '已安装'), els.dlListHint.textContent + ' / ' + dlRow('1.20.1').textContent);
  state.localFail = false;
  els.dlVersionsRefresh.emit('click');
  await settle(); await settle();

  // ---------- 服务器页 ----------
  clickNav('server');
  await settle(); await settle();
  check('nav to server activates page', pageServer.classList.contains('active'), '');
  check('server empty state', byText(els.srvList, '还没有服务器'), els.srvList.textContent);
  els.srvName.value = 'Main'; els.srvHost.value = 'play.example.com'; els.srvPort.value = '25565'; els.srvFav.checked = false;
  els.srvForm.emit('submit', { preventDefault: function () {} });
  await settle(); await settle();
  check('server add saved', state.servers.length === 1 && state.servers[0].host === 'play.example.com' && els.srvList.children.length === 1, JSON.stringify(state.servers));
  // 重复 host:port 校验
  els.srvName.value = 'Dup'; els.srvHost.value = 'PLAY.EXAMPLE.COM'; els.srvPort.value = '25565';
  els.srvForm.emit('submit', { preventDefault: function () {} });
  await settle();
  check('server duplicate rejected', state.setCalls === 1 && byText(els.srvFormHint, '已存在相同的 host:port'), els.srvFormHint.textContent);
  // 添加第二台
  els.srvName.value = 'Second'; els.srvHost.value = 'mc.example.com'; els.srvPort.value = '25566'; els.srvFav.checked = true;
  els.srvForm.emit('submit', { preventDefault: function () {} });
  await settle(); await settle();
  check('server second add + favorite', state.servers.length === 2 && state.servers[1].favorite === true && els.srvList.children.length === 2, JSON.stringify(state.servers));

  function srvRow(i) { return els.srvList.children[i]; }
  function srvParts(i) {
    const row = srvRow(i);
    const main = row.children[0]; const status = row.children[1]; const actions = row.children[2];
    const star = main.children[0];
    return { row: row, star: star, ping: actions.children[0], join: actions.children[1], edit: actions.children[2], del: actions.children[3], status: status };
  }
  // 收藏切换保持顺序
  const beforeKeys = state.servers.map(function (s) { return s.host; }).join('|');
  srvParts(0).star.emit('click');
  await settle(); await settle();
  check('server favorite toggles without reorder', state.servers[0].favorite === true && state.servers.map(function (s) { return s.host; }).join('|') === beforeKeys, JSON.stringify(state.servers));
  // 编辑
  srvParts(0).edit.emit('click');
  check('server edit fills form', els.srvName.value === 'Main' && els.srvHost.value === 'play.example.com' && byText(els.srvEditHint, '正在编辑'), els.srvEditHint.textContent);
  els.srvName.value = 'Main Renamed';
  els.srvForm.emit('submit', { preventDefault: function () {} });
  await settle(); await settle();
  check('server edit saved', state.servers[0].name === 'Main Renamed' && state.servers.length === 2, JSON.stringify(state.servers));
  // 检测 + 状态事件（host 大小写不同）
  srvParts(0).ping.emit('click');
  await settle();
  check('server ping called + pinging row', state.pingCalls.length === 1 && byText(srvParts(0).status, '检测中'), srvParts(0).status.textContent);
  sandbox.window.__xylServerStatus({ host: 'PLAY.EXAMPLE.COM', port: 25565, online: true, latencyMs: 42, playersOnline: 3, playersMax: 20, version: '1.20.1', motd: 'Hello' });
  check('server online status event', byText(srvParts(0).status, '在线') && byText(srvParts(0).status, '42 ms') && byText(srvParts(0).status, '3/20') && byText(srvParts(0).status, 'Hello'), srvParts(0).status.textContent);
  sandbox.window.__xylServerStatus({ host: 'mc.example.com', port: 25566, online: false, error: 'refused' });
  check('server offline status event', byText(srvParts(1).status, '离线') && byText(srvParts(1).status, 'refused'), srvParts(1).status.textContent);
  let threw = false;
  try { sandbox.window.__xylServerStatus({ host: 'ghost', port: 1, online: true }); } catch (e) { threw = true; }
  check('server status unknown host tolerated', !threw, '');
  // 一键进服：未登录 → 切游戏页提示
  srvParts(0).join.emit('click');
  await settle();
  check('join without login switches game + prompt', pageGame.classList.contains('active') && byText(els.heroHint, '请先在左侧登录'), els.heroHint.textContent);
  // 登录但版本列表失败 → 无已选版本 → 一键进服提示选版本
  state.versionsOk = false;
  els.username.value = 'Alice'; els.password.value = 'pw';
  await els.loginBtn.emit('click')[0];
  await settle(); await settle();
  clickNav('server');
  await settle();
  srvParts(0).join.emit('click');
  await settle();
  check('join without version switches game + prompt', pageGame.classList.contains('active') && byText(els.heroHint, '请先选择游戏版本'), els.heroHint.textContent);
  // 加载版本并选中 1.20.1，再一键进服 → /xyl/launch 带 joinServer/joinPort 数字
  state.versionsOk = true;
  clickNav('game');
  await settle();
  await els.refreshBtn.emit('click')[0];
  await settle(); await settle();
  clickNav('server');
  await settle();
  srvParts(0).join.emit('click');
  await settle(); await settle();
  const lastLaunch = state.launchCalls[state.launchCalls.length - 1];
  check('join success passes joinServer/joinPort', !!lastLaunch && lastLaunch.joinServer === 'play.example.com' && lastLaunch.joinPort === 25565 && typeof lastLaunch.joinPort === 'number' && lastLaunch.version === '1.20.1', JSON.stringify(lastLaunch));
  // 删除：页面内两步确认（不用 window.confirm）
  srvParts(1).del.emit('click');
  await settle();
  let row1 = srvRow(1);
  const confirmBox = row1.children[2].children[0];
  check('delete first click shows inline confirm', row1.children[2].children.length === 1 && confirmBox.classList.contains('srv-confirm') && byText(confirmBox, '确定删除服务器') && confirmBox.getAttribute('role') === 'status' && confirmBox.getAttribute('aria-live') === 'polite', row1.children[2].textContent);
  check('delete not executed before confirm', state.servers.length === 2, JSON.stringify(state.servers));
  const cancelBtn = confirmBox.children[2];
  cancelBtn.emit('click');
  await settle();
  check('cancel restores row actions', state.servers.length === 2 && srvRow(1).children[2].children[0].tagName === 'BUTTON', srvRow(1).children[2].textContent);
  // Esc 取消
  srvRow(1).children[2].children[3].emit('click'); // 删除按钮（ping/join/edit/delete）
  await settle();
  emitDoc('keydown', { key: 'Escape', keyCode: 27 });
  await settle();
  check('Esc cancels inline confirm', state.servers.length === 2 && srvRow(1).children[2].children[0].tagName === 'BUTTON', srvRow(1).children[2].textContent);
  // 确认删除
  srvRow(1).children[2].children[3].emit('click');
  await settle();
  row1 = srvRow(1);
  row1.children[2].children[0].children[1].emit('click');
  await settle(); await settle();
  check('server delete saved after confirm', state.servers.length === 1 && state.servers[0].host === 'play.example.com', JSON.stringify(state.servers));

  // 回归：普通启动不带 joinServer/joinPort；游戏页进度取消走 /xyl/launch/cancel
  clickNav('game');
  await settle();
  await els.btnStart.emit('click')[0];
  await settle();
  const plainLaunch = state.launchCalls[state.launchCalls.length - 1];
  check('plain launch has no join fields', !!plainLaunch && plainLaunch.joinServer === undefined && plainLaunch.joinPort === undefined, JSON.stringify(plainLaunch));
  sandbox.window.__xylDownloadProgress({ active: true, stage: 'client', file: 'client.jar', unit: 'bytes', received: 10, total: 100, percent: -1 });
  check('game progress card visible', !els.dlCard.classList.contains('hidden'), '');
  await els.dlCancel.emit('click')[0];
  await settle();
  check('game cancel uses launch cancel', state.launchCancelCalls.length === 1 && els.dlCard.classList.contains('hidden'), 'calls=' + state.launchCancelCalls.length);

  // 回归：主题 / 字体缩放切换
  els.themeSelect.value = 'light';
  els.themeSelect.emit('change');
  check('theme switch still works', bodyEl.getAttribute('data-theme') === 'light', bodyEl.getAttribute('data-theme'));
  els.fontScaleSelect.value = '115';
  els.fontScaleSelect.emit('change');
  check('font scale switch still works', documentElement.getAttribute('data-font-scale') === '115', documentElement.getAttribute('data-font-scale'));

  // ---------- 设置页 ----------
  clickNav('settings');
  await settle(); await settle();
  check('settings page active', pageSettings.classList.contains('active'), '');
  check('settings dirs loaded', byText(els.dirInfo, 'C:\\cfg') && byText(els.dirInfo, 'C:\\game') && byText(els.dirInfo, 'C:\\logs\\xyl.log'), els.dirInfo.textContent);
  check('settings launch summary loaded', byText(els.launchSummary, '手动指定') && byText(els.launchSummary, '4096 MB') && byText(els.launchSummary, '1280'), els.launchSummary.textContent);
  els.openConfigDir.emit('click');
  await settle();
  check('settings open config dir', state.openCalls.indexOf('/xyl/open-config-dir') >= 0 && byText(els.dirHint, '已打开目录'), els.dirHint.textContent);
  state.openFail = true;
  els.openGameDir.emit('click');
  await settle();
  check('settings open game dir failure readable', byText(els.dirHint, '打开目录失败') && byText(els.dirHint, 'C:\\game'), els.dirHint.textContent);
  state.openFail = false;
  els.goVersionSettings.emit('click');
  await settle();
  check('go version settings switches game subpage', pageGame.classList.contains('active') && subVersionSettings.classList.contains('active'), subVersionSettings.className);
  check('version settings loaded via go button', getEl('vsMemory').value === '4096', getEl('vsMemory').value);
  // 设置读取失败降级
  state.diagFail = true; state.settingsFail = true;
  clickNav('settings');
  await settle(); await settle();
  check('settings diag failure degrades', els.dirInfo.textContent === '目录信息读取失败', els.dirInfo.textContent);
  check('settings/game settings failure degrades', els.launchSummary.textContent === '启动设置读取失败，可前往版本设置查看', els.launchSummary.textContent);
  state.diagFail = false; state.settingsFail = false;

  // ---------- 更多页 ----------
  clickNav('more');
  await settle(); await settle();
  check('more page active', pageMore.classList.contains('active'), '');
  check('about info filled', byText(els.aboutInfo, '0.1.0') && byText(els.aboutInfo, '109.1.18') && byText(els.aboutInfo, '0.2.0') && byText(els.aboutInfo, 'XYL'), els.aboutInfo.textContent);
  els.diagOpenConfig.emit('click');
  await settle();
  check('more open config dir', byText(els.diagHint, '已打开目录'), els.diagHint.textContent);
  els.diagOpenGame.emit('click');
  await settle();
  check('more open game dir', state.openCalls.indexOf('/xyl/open-game-dir') >= 0, JSON.stringify(state.openCalls));

  // ---------- 插件页 ----------
  clickNav('plugins');
  await settle(); await settle();
  check('nav to plugins activates page', pagePlugins.classList.contains('active') && !pageSettings.classList.contains('active'), pagePlugins.className);
  check('plugin runtime started + count', byText(els.pluginRuntime, '运行时') && byText(els.pluginRuntime, '已启动') && byText(els.pluginRuntime, '4 个'), els.pluginRuntime.textContent);
  check('plugin list rows 4', els.pluginList.children.filter(function (c) { return c.classList.contains('plugin-row'); }).length === 4, 'rows=' + els.pluginList.children.length);
  check('plugin metadata rendered', byText(pluginRow('alpha'), 'alpha') && byText(pluginRow('alpha'), '1.2.3') && byText(pluginRow('alpha'), 'ready') && byText(pluginRow('alpha'), '1234') && byText(pluginRow('alpha'), '1小时') && byText(pluginRow('alpha'), '2分钟') && byText(pluginRow('alpha'), '3秒') && byText(pluginRow('alpha'), '重启: 0'), pluginRow('alpha') ? pluginRow('alpha').textContent : '');
  check('ready plugin offers unload+restart', pluginLabels('alpha') === '卸载|重启', pluginLabels('alpha'));
  check('stopped/failed plugin offers load', pluginLabels('beta') === '加载' && pluginLabels('gamma') === '加载', pluginLabels('beta') + ' / ' + pluginLabels('gamma'));
  check('transition plugin no buttons + note', pluginButtons('delta').length === 0 && byText(pluginActions('delta'), '处理中'), pluginActions('delta') ? pluginActions('delta').textContent : '');

  // 启动 job：期间禁用按钮并显示进行中
  pluginBtn('beta', 'load').emit('click');
  check('job busy: hint + row busy + all buttons disabled', byText(els.pluginHint, '正在加载 beta…') && byText(pluginActions('beta'), '进行中') && pluginButtons('beta').every(function (b) { return b.disabled; }) && pluginButtons('alpha').every(function (b) { return b.disabled; }) && els.pluginRefresh.disabled === true, els.pluginHint.textContent + ' / refresh=' + els.pluginRefresh.disabled);
  await settle(); await settle(); await settle();
  check('load job done refreshes list', byText(els.pluginHint, '加载完成：beta') && pluginRow('beta') && byText(pluginRow('beta'), 'ready') && pluginLabels('beta') === '卸载|重启' && els.pluginRefresh.disabled === false, els.pluginHint.textContent + ' / ' + pluginLabels('beta'));

  // job failed
  state.pluginDoneOk = false; state.pluginDoneError = 'boom';
  pluginBtn('alpha', 'restart').emit('click');
  check('restart busy hint', byText(els.pluginHint, '正在重启 alpha…'), els.pluginHint.textContent);
  await settle(); await settle(); await settle();
  check('job failure shows error + refresh', byText(els.pluginHint, '重启失败（alpha）') && byText(els.pluginHint, 'boom') && pluginLabels('alpha') === '卸载|重启' && pluginButtons('alpha').every(function (b) { return !b.disabled; }), els.pluginHint.textContent);
  state.pluginDoneOk = true; state.pluginDoneError = '';

  // job rejected by native
  state.pluginJobFail = true;
  pluginBtn('beta', 'unload').emit('click');
  await settle(); await settle(); await settle();
  check('job rejected shows error', byText(els.pluginHint, '卸载失败（beta）') && byText(els.pluginHint, 'job rejected') && pluginButtons('beta').every(function (b) { return !b.disabled; }), els.pluginHint.textContent);
  state.pluginJobFail = false;

  // job accepted but no jobId
  state.pluginJobNoId = true;
  pluginBtn('beta', 'unload').emit('click');
  await settle(); await settle(); await settle();
  check('missing jobId shows error', byText(els.pluginHint, '缺少任务号') && pluginButtons('beta').every(function (b) { return !b.disabled; }), els.pluginHint.textContent);
  state.pluginJobNoId = false;

  // poll failures (3 consecutive)
  state.pluginPollFail = true;
  pluginBtn('beta', 'unload').emit('click');
  await wait(1100);
  await settle(); await settle(); await settle();
  check('poll failure after retries', byText(els.pluginHint, '查询卸载结果失败') && byText(els.pluginHint, 'poll failed') && pluginButtons('beta').every(function (b) { return !b.disabled; }), els.pluginHint.textContent);
  state.pluginPollFail = false;

  // overall timeout (accelerated fake clock: 400ms real ≈ 40s virtual)
  state.pluginPollAlwaysPending = true;
  clockBase = RealDateNow(); clockScale = 100;
  pluginBtn('beta', 'unload').emit('click');
  await wait(750);
  await settle(); await settle(); await settle();
  check('job timeout shows readable hint', byText(els.pluginHint, '超时') && byText(els.pluginHint, 'beta') && pluginButtons('beta').every(function (b) { return !b.disabled; }), els.pluginHint.textContent);
  state.pluginPollAlwaysPending = false; clockScale = 1; clockBase = RealDateNow();

  // runtime stopped
  state.pluginRuntime = 'stopped';
  els.pluginRefresh.emit('click');
  await settle(); await settle();
  check('runtime stopped shows hint + disables actions', byText(els.pluginRuntime, '未启动') && byText(els.pluginHint, '插件运行时未启动') && pluginButtons('beta').every(function (b) { return b.disabled; }) && els.pluginRefresh.disabled === false, els.pluginRuntime.textContent + ' / ' + els.pluginHint.textContent);
  state.pluginRuntime = 'started';
  els.pluginRefresh.emit('click');
  await settle(); await settle();

  // empty list
  const savedPlugins = state.plugins;
  state.plugins = [];
  els.pluginRefresh.emit('click');
  await settle(); await settle();
  check('empty plugin list shows guide', byText(els.pluginList, '当前没有发现插件') && byText(els.pluginList, '请确认插件已放入插件目录') && byText(els.pluginRuntime, '0 个'), els.pluginList.textContent);

  // list failure + recovery
  state.plugins = savedPlugins;
  state.pluginListFail = true;
  els.pluginRefresh.emit('click');
  await settle(); await settle();
  check('plugin list failure shows error', byText(els.pluginHint, '插件列表读取失败') && byText(els.pluginList, '插件列表读取失败') && byText(els.pluginRuntime, '运行时状态不可用'), els.pluginHint.textContent + ' / ' + els.pluginRuntime.textContent);
  state.pluginListFail = false;
  els.pluginRefresh.emit('click');
  await settle(); await settle();
  check('plugin list recovers', byText(els.pluginRuntime, '已启动') && pluginRow('alpha') !== undefined, els.pluginRuntime.textContent);

  // ---------- i18n 切换 ----------
  els.langSelect.value = 'en';
  els.langSelect.emit('change');
  await settle();
  check('i18n switch updates about labels', byText(els.aboutInfo, 'Client version') && byText(els.aboutInfo, 'CEF version'), els.aboutInfo.textContent);
  check('i18n switch updates download list text', byText(els.dlListHint, 'versions'), els.dlListHint.textContent);
  check('i18n switch updates server status text', byText(els.srvList, 'Online') || byText(els.srvList, 'Ping'), els.srvList.textContent);
  check('i18n switch updates plugin page labels', byText(els.pluginRuntime, 'Runtime') && byText(els.pluginList, 'Restart') && byText(els.pluginList, 'Unload'), els.pluginRuntime.textContent + ' / ' + els.pluginList.textContent);

  console.log('RESULT pass=' + ok + ' fail=' + bad);
  process.exit(bad ? 1 : 0);
})().catch(function (e) { console.log('HARNESS CRASH: ' + (e && e.stack || e)); process.exit(2); });

function el(id) { return getEl(id); }
