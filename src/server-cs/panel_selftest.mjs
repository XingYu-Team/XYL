// panel-selftest.mjs —— 内置 Web 面板（含全部功能模块）集成自测
// 用法：node .scratch/panel-selftest.mjs [baseUrl] [adminPassword]
// 前提：build-server-cs\out\xyl_server.exe 已启动，server.json 里 adminPassword 与参数一致
// 输出：控制台 PASS/FAIL + .scratch/panel-logs/result.txt；有失败则退出码 1
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';

// ---- 生成一张合法的 64x64 PNG（纯 Node，不依赖外部库）----
// 用于测皮肤上传：SkinStore 会校验 PNG magic 与 IHDR 尺寸（必须 64x64 或 64x32）。
const CRC_TABLE = (() => {
  const t = new Int32Array(256);
  for (let n = 0; n < 256; n++) {
    let c = n;
    for (let k = 0; k < 8; k++) c = (c & 1) ? (0xEDB88320 ^ (c >>> 1)) : (c >>> 1);
    t[n] = c;
  }
  return t;
})();
function crc32(buf) {
  let c = -1;
  for (let i = 0; i < buf.length; i++) c = CRC_TABLE[(c ^ buf[i]) & 0xFF] ^ (c >>> 8);
  return (c ^ -1) >>> 0;
}
function pngChunk(type, data) {
  const len = Buffer.alloc(4); len.writeUInt32BE(data.length);
  const t = Buffer.from(type, 'ascii');
  const crc = Buffer.alloc(4); crc.writeUInt32BE(crc32(Buffer.concat([t, data])));
  return Buffer.concat([len, t, data, crc]);
}
function makeTestPngBase64(w = 64, h = 64) {
  const stride = 1 + w * 3;
  const raw = Buffer.alloc(h * stride);
  for (let y = 0; y < h; y++) {
    const off = y * stride;
    raw[off] = 0;                       // filter: none
    for (let x = 0; x < w; x++) {
      raw[off + 1 + x * 3] = (x * 4) & 0xFF;
      raw[off + 2 + x * 3] = (y * 4) & 0xFF;
      raw[off + 3 + x * 3] = 128;
    }
  }
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(w, 0); ihdr.writeUInt32BE(h, 4);
  ihdr[8] = 8; ihdr[9] = 2; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
  const sig = Buffer.from([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
  return Buffer.concat([sig, pngChunk('IHDR', ihdr), pngChunk('IDAT', zlib.deflateSync(raw)),
                        pngChunk('IEND', Buffer.alloc(0))]).toString('base64');
}

const BASE = (process.argv[2] || 'http://127.0.0.1:7010').replace(/\/+$/, '');
const ADMIN_PW = process.argv[3] || 'adminpw-test';
const NEW_ADMIN_PW = 'TestAdminPw-1';
const TEST_USER = 'PanelTest1';
const TEST_USER_PW = 'pw-panel-1';
// 限流测试专用：必须是"已存在的账号 + 错密码"才能产生真正的登录失败。
// 注意：本项目 /api/v1/auth/login 对不存在的用户名会自动注册并返回 200，
// 所以拿随机用户名 + 错密码打过去根本不算失败，测不出限流。
const RATE_USER = 'PanelRate1';
const RATE_USER_PW = 'right-pw-1';

const outDir = path.join('.scratch', 'panel-logs');
fs.mkdirSync(outDir, { recursive: true });
const lines = [];
let pass = 0, fail = 0;

function log(s) { lines.push(s); console.log(s); }
function ok(name, cond, detail) {
  if (cond) { pass++; log(`  PASS  ${name}`); }
  else { fail++; log(`  FAIL  ${name}${detail !== undefined ? '  << ' + String(detail).slice(0, 300) : ''}`); }
}
function section(t) { log(''); log(`=== ${t} ===`); }

async function req(method, p, opt = {}) {
  const headers = {};
  if (opt.token) headers['Authorization'] = 'Bearer ' + opt.token;
  if (opt.body !== undefined) headers['Content-Type'] = 'application/json';
  if (opt.headers) Object.assign(headers, opt.headers);
  const r = await fetch(BASE + p, {
    method,
    headers,
    body: opt.body === undefined ? undefined : JSON.stringify(opt.body),
    redirect: 'manual',
  });
  const text = await r.text();
  let json = null;
  try { json = JSON.parse(text); } catch { /* 非 JSON */ }
  return { status: r.status, headers: r.headers, text, json };
}

const J = (r) => (r.json && r.json.data) || {};
const has = (o, k) => o !== null && o !== undefined && Object.prototype.hasOwnProperty.call(o, k);

async function main() {
  log(`base=${BASE}`);

  // ---------------------------------------------------------------- 登录
  section('0. 管理员登录');
  let r = await req('POST', '/api/v1/admin/login', { body: { password: ADMIN_PW } });
  ok('admin/login 200', r.status === 200, r.status + ' ' + r.text);
  let admin = J(r).token;
  ok('拿到管理员 token', typeof admin === 'string' && admin.length === 64, admin);
  if (!admin) { finish(); return; }

  // 预清理：上一次运行若中途失败可能留下测试账号，先删掉，保证脚本可重复运行
  for (const u of [TEST_USER, RATE_USER]) {
    await req('POST', '/api/v1/admin/users/delete', { token: admin, body: { username: u, confirm: u } });
  }

  // ---------------------------------------------------------------- 页面
  section('1. 功能页面（HTML + ALI 头 + 导航）');
  const pages = ['/admin/dashboard', '/admin/logs', '/admin/audit', '/admin/users',
                 '/admin/sessions', '/admin/cache', '/admin/security', '/status'];
  for (const p of pages) {
    r = await req('GET', p);
    ok(`GET ${p} 200`, r.status === 200, r.status);
    ok(`GET ${p} 是 HTML`, /^<!doctype html>/i.test(r.text.trim()), r.text.slice(0, 60));
    ok(`GET ${p} 带 ALI`, r.headers.get('x-authlib-injector-api-location') === '/api/yggdrasil/',
      r.headers.get('x-authlib-injector-api-location'));
    ok(`GET ${p} 不是 JSON 信封`, !/^\s*\{\s*"ok"/.test(r.text), r.text.slice(0, 60));
  }
  r = await req('GET', '/admin');
  ok('/admin 导航含功能入口', /href="\/admin\/dashboard"/.test(r.text) && /href="\/admin\/logs"/.test(r.text), '');

  // ---------------------------------------------------------------- 功能清单
  section('2. 功能装配清单');
  r = await req('GET', '/api/v1/admin/features', { token: admin });
  ok('admin/features 200', r.status === 200, r.status + ' ' + r.text);
  const feats = (J(r).features) || [];
  const ids = feats.map(f => f.id);
  for (const want of ['dashboard', 'logs', 'audit', 'users', 'sessions', 'cache', 'status', 'security']) {
    ok(`已装配 ${want}`, ids.includes(want), ids.join(','));
  }

  // ---------------------------------------------------------------- 仪表盘
  section('3. 仪表盘 /api/v1/admin/metrics');
  r = await req('GET', '/api/v1/admin/metrics', { token: admin });
  ok('metrics 200', r.status === 200, r.status + ' ' + r.text);
  let d = J(r);
  for (const k of ['total', 'count2xx', 'count4xx', 'avgMs', 'maxMs', 'req60', 'series', 'topPaths', 'recent', 'sys']) {
    ok(`metrics 含 ${k}`, has(d, k), r.text.slice(0, 200));
  }
  ok('metrics.series 是 60 元素数组', Array.isArray(d.series) && d.series.length === 60, d.series && d.series.length);
  ok('metrics.sys 含 os/uptimeSec/bind', has(d.sys, 'os') && has(d.sys, 'uptimeSec') && has(d.sys, 'bind'), JSON.stringify(d.sys || {}).slice(0, 200));
  ok('metrics.total > 0', d.total > 0, d.total);

  // ---------------------------------------------------------------- 日志
  section('4. 实时日志');
  r = await req('GET', '/api/v1/admin/logs?limit=50', { token: admin });
  ok('logs 200', r.status === 200, r.status + ' ' + r.text);
  d = J(r);
  ok('logs 含 seq/total/lines', has(d, 'seq') && has(d, 'total') && Array.isArray(d.lines), r.text.slice(0, 200));
  ok('logs 有内容（服务端已在跑）', d.total > 0, d.total);
  const maxSeq = d.seq;
  ok('logs 行结构 seq/level/text', d.lines.length === 0 || (has(d.lines[0], 'seq') && has(d.lines[0], 'level') && has(d.lines[0], 'text')), JSON.stringify(d.lines[0] || {}));
  r = await req('GET', `/api/v1/admin/logs?after=${maxSeq}`, { token: admin });
  // 说明：日志里含 ACCESS 记录，本请求自身结束后也会追加一行，所以 after=最大seq
  // 之后不可能"一条都没有"。真正要验的增量语义是：绝不重复返回旧行（seq 全部 > after）。
  {
    const got = J(r).lines || [];
    ok('logs 增量语义正确（不重复旧行）', got.every(l => l.seq > maxSeq), JSON.stringify(got.map(l => l.seq)));
    ok('logs 增量只带回本次请求自身的新行', got.length <= 1, got.length);
  }
  r = await req('GET', '/api/v1/admin/logs?level=ERROR&limit=10', { token: admin });
  ok('logs 级别过滤 200', r.status === 200, r.status);
  ok('logs 级别过滤只含 ERROR', (J(r).lines || []).every(l => l.level === 'ERROR'), JSON.stringify((J(r).lines || []).slice(0, 2)));
  r = await req('GET', '/api/v1/admin/logs/download', { token: admin });
  ok('logs 下载 200', r.status === 200, r.status);
  ok('logs 下载是 text/plain', /text\/plain/.test(r.headers.get('content-type') || ''), r.headers.get('content-type'));
  ok('logs 下载带 attachment', /attachment/.test(r.headers.get('content-disposition') || ''), r.headers.get('content-disposition'));
  r = await req('GET', '/api/v1/admin/logs');
  ok('logs 无 token 401', r.status === 401, r.status);

  // ---------------------------------------------------------------- 用户管理
  section('5. 用户管理');
  r = await req('GET', '/api/v1/admin/users/list?size=5', { token: admin });
  ok('users/list 200', r.status === 200, r.status + ' ' + r.text);
  d = J(r);
  ok('users/list 含 items/total/page/size', has(d, 'items') && has(d, 'total') && has(d, 'page') && has(d, 'size'), r.text.slice(0, 200));
  ok('users/list 条目字段齐全', !d.items.length || ['username', 'uuid', 'createdAt', 'online', 'tokenCount'].every(k => has(d.items[0], k)), JSON.stringify(d.items[0] || {}));

  r = await req('POST', '/api/v1/admin/users/create', { token: admin, body: { username: TEST_USER, password: TEST_USER_PW } });
  ok('users/create 200', r.status === 200, r.status + ' ' + r.text);
  ok('users/create 返回 uuid', typeof J(r).uuid === 'string' && J(r).uuid.length === 36, J(r).uuid);
  r = await req('POST', '/api/v1/admin/users/create', { token: admin, body: { username: TEST_USER, password: TEST_USER_PW } });
  ok('重复建号 400 USER_EXISTS', r.status === 400 && /USER_EXISTS/.test(r.text), r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/users/create', { token: admin, body: { username: 'ab', password: 'x' } });
  ok('非法用户名 400', r.status === 400, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/users/create', { body: { username: 'NoTok1', password: 'x' } });
  ok('建号无 token 401', r.status === 401, r.status);

  r = await req('GET', `/api/v1/admin/users/list?q=${TEST_USER}`, { token: admin });
  ok('搜索命中新用户', (J(r).items || []).some(u => u.username === TEST_USER), r.text.slice(0, 200));

  r = await req('GET', '/api/v1/admin/users/export.csv', { token: admin });
  ok('users CSV 200', r.status === 200, r.status);
  ok('users CSV 是 text/csv', /text\/csv/.test(r.headers.get('content-type') || ''), r.headers.get('content-type'));
  ok('users CSV 含表头与用户名', /用户名/.test(r.text) && r.text.includes(TEST_USER), r.text.split('\n')[0]);

  // ---------------------------------------------------------------- 用户登录 → 会话
  section('6. 会话令牌');
  r = await req('POST', '/api/v1/auth/login', { body: { username: TEST_USER, password: TEST_USER_PW } });
  ok('用户登录 200', r.status === 200, r.status + ' ' + r.text);
  const userToken = J(r).token;
  ok('用户 token 64 hex', typeof userToken === 'string' && /^[0-9a-f]{64}$/.test(userToken), userToken);

  r = await req('GET', '/api/v1/admin/sessions', { token: admin });
  ok('sessions 200', r.status === 200, r.status + ' ' + r.text);
  d = J(r);
  ok('sessions 含 items/byUser/total', has(d, 'items') && has(d, 'byUser') && has(d, 'total'), r.text.slice(0, 200));
  ok('sessions 条目字段齐全', !d.items.length || ['tokenPrefix', 'username', 'issuedAt', 'ageSec'].every(k => has(d.items[0], k)), JSON.stringify(d.items[0] || {}));
  ok('sessions 只给前缀（不泄露全量令牌）', !d.items.some(i => i.tokenPrefix && i.tokenPrefix.length >= 32), JSON.stringify(d.items.slice(0, 2)));
  const mine = d.items.find(i => i.username === TEST_USER);
  ok('sessions 中出现测试用户', !!mine, JSON.stringify(d.items.slice(0, 3)));
  if (mine) {
    r = await req('POST', '/api/v1/admin/sessions/revoke', { token: admin, body: { tokenPrefix: mine.tokenPrefix } });
    ok('按前缀吊销 200', r.status === 200, r.status + ' ' + r.text);
    r = await req('GET', '/api/v1/auth/me', { token: userToken });
    ok('被吊销后 me 401', r.status === 401, r.status);
  }
  r = await req('POST', '/api/v1/admin/sessions/revoke', { token: admin, body: { tokenPrefix: 'deadbeef' } });
  ok('不存在的令牌前缀 404', r.status === 404, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/sessions/revoke-all', { token: admin, body: {} });
  ok('revoke-all 缺 confirm 400', r.status === 400 && /CONFIRM/.test(r.text), r.status + ' ' + r.text);

  // ---------------------------------------------------------------- 审计
  section('7. 审计留痕');
  r = await req('GET', '/api/v1/admin/audit?limit=50', { token: admin });
  ok('audit 200', r.status === 200, r.status + ' ' + r.text);
  d = J(r);
  ok('audit 含 items/total', Array.isArray(d.items) && has(d, 'total'), r.text.slice(0, 200));
  ok('audit 记录了 session/revoke 动作',
    (d.items || []).some(i => /sessions\/revoke/.test(i.path)), JSON.stringify((d.items || []).map(i => i.path)));
  ok('audit 条目字段齐全', !d.items.length || ['at', 'method', 'path', 'status', 'ms', 'ip', 'action', 'result'].every(k => has(d.items[0], k)), JSON.stringify(d.items[0] || {}));
  ok('audit 不记录 GET 页面噪声', !(d.items || []).some(i => /^\/admin\//.test(i.path) && i.method === 'GET'), '');
  r = await req('GET', '/api/v1/admin/audit/export.csv', { token: admin });
  ok('audit CSV 200', r.status === 200, r.status);
  ok('audit CSV 是 text/csv', /text\/csv/.test(r.headers.get('content-type') || ''), r.headers.get('content-type'));

  // ---------------------------------------------------------------- 缓存
  section('8. 版本缓存');
  r = await req('GET', '/api/v1/admin/cache', { token: admin });
  ok('cache 200', r.status === 200, r.status + ' ' + r.text);
  d = J(r);
  ok('cache 含 manifest/usage/items', has(d, 'manifest') && has(d, 'usage') && Array.isArray(d.items), r.text.slice(0, 200));
  ok('cache.manifest 字段齐全', ['cached', 'ageSec', 'bytes', 'versions'].every(k => has(d.manifest, k)), JSON.stringify(d.manifest || {}));
  ok('cache.usage 字段齐全', has(d.usage, 'count') && has(d.usage, 'bytes'), JSON.stringify(d.usage || {}));
  r = await req('POST', '/api/v1/admin/cache/warm', { token: admin, body: { ids: [] } });
  ok('warm 空数组 400', r.status === 400, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/cache/delete', { token: admin, body: { id: 'no-such-version-xyz' } });
  ok('delete 不存在 404', r.status === 404, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/cache/delete', { token: admin, body: { all: true } });
  ok('delete all 缺 confirm 400', r.status === 400 && /CONFIRM/.test(r.text), r.status + ' ' + r.text);

  // ---------------------------------------------------------------- 公开状态页
  section('9. 公开状态页');
  r = await req('GET', '/api/v1/status');
  ok('api/v1/status 无需鉴权 200', r.status === 200, r.status + ' ' + r.text);
  d = J(r);
  for (const k of ['name', 'version', 'uptimeSec', 'users', 'online', 'versionsCached', 'ali', 'endpoints']) {
    ok(`status 含 ${k}`, has(d, k), r.text.slice(0, 200));
  }
  ok('status.ali=/api/yggdrasil/', d.ali === '/api/yggdrasil/', d.ali);
  ok('公开 JSON 不带 ALI 头', !r.headers.get('x-authlib-injector-api-location'), r.headers.get('x-authlib-injector-api-location'));
  ok('status 不泄露 bind/admin 字段', !/"bind"|adminEnabled|adminPassword/.test(r.text), r.text.slice(0, 200));

  // ---------------------------------------------------------------- 安全
  section('10. 安全自检与限流');
  r = await req('GET', '/api/v1/admin/security', { token: admin });
  ok('security 200', r.status === 200, r.status + ' ' + r.text);
  d = J(r);
  ok('security 含 limit/checks', has(d, 'limit') && Array.isArray(d.checks), r.text.slice(0, 200));
  ok('security 检查项字段齐全', !d.checks.length || ['id', 'title', 'ok', 'severity', 'detail'].every(k => has(d.checks[0], k)), JSON.stringify(d.checks[0] || {}));
  ok('security 自检项数量 >= 9', (d.checks || []).length >= 9, (d.checks || []).length);
  ok('自检含新增项 secret-storage/tls/trusted-proxies/security-headers',
    ['secret-storage', 'tls', 'trusted-proxies', 'security-headers'].every(id => (d.checks || []).some(c => c.id === id)),
    (d.checks || []).map(c => c.id).join(','));
  ok('自检 9 项全部 ok（哈希密码 + HTTPS + 不信任 XFF + 安全响应头）',
    (d.checks || []).length > 0 && (d.checks || []).every(c => c.ok),
    (d.checks || []).filter(c => !c.ok).map(c => c.id + '=' + c.severity).join(','));

  // 安全响应头（CSP / nosniff / 防点击劫持 等）
  {
    const pg = await req('GET', '/admin');
    for (const h of ['x-content-type-options', 'x-frame-options', 'referrer-policy',
                     'content-security-policy', 'permissions-policy']) {
      ok(`/admin 带安全响应头 ${h}`, !!pg.headers.get(h), pg.headers.get(h));
    }
  }

  // X-Forwarded-For 默认不被采信：伪造该头后，审计里记录的仍是连接对端地址
  {
    await req('POST', '/api/v1/admin/kick', {
      token: admin, body: { username: 'Ghost-Xff-1' }, headers: { 'X-Forwarded-For': '9.9.9.9' },
    });
    const au = await req('GET', '/api/v1/admin/audit?limit=30', { token: admin });
    const hit = ((J(au).items) || []).find(i => /kick/.test(i.path));
    ok('伪造 X-Forwarded-For 不被采信（审计记为连接对端）',
      !!hit && hit.ip === '127.0.0.1', hit ? hit.ip : '(未找到 kick 记录)');
  }

  // 限流：只统计"已存在账号 + 错密码"造成的失败。
  // （本项目 /api/v1/auth/login 对不存在的用户名会自动注册并返回 200，
  //   所以拿随机用户名 + 错密码根本不算失败，测不出限流——第一版测试就错在这里。）
  r = await req('POST', '/api/v1/admin/users/create', { token: admin, body: { username: RATE_USER, password: RATE_USER_PW } });
  ok('准备限流测试账号', r.status === 200, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/security/limit', { token: admin, body: { failLimit: 2, windowSec: 60 } });
  ok('调整限流 200', r.status === 200, r.status + ' ' + r.text);
  const statuses = [];
  for (let i = 0; i < 3; i++) {
    const rr = await req('POST', '/api/v1/auth/login', { body: { username: RATE_USER, password: 'definitely-wrong' } });
    statuses.push(rr.status);
    if (i === 2) {
      ok('第 3 次失败被限流 429', rr.status === 429, rr.status + ' ' + rr.text);
      ok('429 带 Retry-After', Number(rr.headers.get('retry-after') || 0) > 0, rr.headers.get('retry-after'));
      ok('429 信封 code=RATE_LIMITED', /RATE_LIMITED/.test(rr.text), rr.text.slice(0, 200));
    }
  }
  ok('前两次是 401（未被误限流）', statuses[0] === 401 && statuses[1] === 401, statuses.join(','));
  r = await req('GET', '/api/v1/health');
  ok('限流不影响公开健康检查', r.status === 200, r.status);
  // 恢复默认阈值（同时清空计数）
  r = await req('POST', '/api/v1/admin/security/limit', { token: admin, body: { failLimit: 5, windowSec: 60 } });
  ok('恢复限流阈值 200', r.status === 200, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/auth/login', { body: { username: TEST_USER, password: TEST_USER_PW } });
  ok('恢复后不再被限流', r.status === 200, r.status + ' ' + r.text);

  // ---------------------------------------------------------------- 管理员改密
  section('11. 管理员运行期改密');
  r = await req('POST', '/api/v1/admin/password', { token: admin, body: { oldPassword: 'wrong-old', newPassword: NEW_ADMIN_PW } });
  ok('原密码错 401', r.status === 401, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/password', { token: admin, body: { oldPassword: ADMIN_PW, newPassword: NEW_ADMIN_PW } });
  ok('改密 200', r.status === 200, r.status + ' ' + r.text);
  r = await req('GET', '/api/v1/admin/stats', { token: admin });
  ok('改密后旧管理员令牌失效 401', r.status === 401, r.status);
  r = await req('POST', '/api/v1/admin/login', { body: { password: NEW_ADMIN_PW } });
  ok('新密码可登录', r.status === 200, r.status + ' ' + r.text);
  admin = J(r).token;
  r = await req('POST', '/api/v1/admin/password', { token: admin, body: { oldPassword: NEW_ADMIN_PW, newPassword: ADMIN_PW } });
  ok('改回原密码 200', r.status === 200, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/login', { body: { password: ADMIN_PW } });
  ok('原密码恢复可用', r.status === 200, r.status);
  // 关键：改密（含改回）会吊销全部管理员令牌，必须重新取一个，否则后续接口全 401
  admin = J(r).token;
  ok('改密后重新登录拿到新令牌', typeof admin === 'string' && admin.length === 64, admin);

  // ---------------------------------------------------------------- 皮肤（XungYuSkins）
  section('13. 皮肤管理');
  const pngB64 = makeTestPngBase64();
  r = await req('GET', '/api/v1/admin/skins', { token: admin });
  ok('skins 200', r.status === 200, r.status + ' ' + r.text);
  ok('skins 含 count/totalBytes/items', has(J(r), 'count') && has(J(r), 'totalBytes') && Array.isArray(J(r).items), r.text.slice(0, 200));
  r = await req('POST', '/api/v1/admin/skins/upload', { token: admin, body: { username: TEST_USER, model: 'classic', pngBase64: pngB64 } });
  ok('上传皮肤 200', r.status === 200, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/skins/upload', { token: admin, body: { username: TEST_USER, model: 'classic', pngBase64: 'bm90LWEtcG5n' } });
  ok('非 PNG 被拒 400', r.status === 400, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/skins/upload', { token: admin, body: { username: 'NoSuchUserX', model: 'classic', pngBase64: pngB64 } });
  ok('账号不存在 404', r.status === 404, r.status + ' ' + r.text);
  {
    const list = J(await req('GET', `/api/v1/admin/users/list?q=${TEST_USER}`, { token: admin })).items || [];
    const rawUuid = (list[0] && list[0].uuid) || '';
    const uuid = rawUuid.replace(/-/g, '');
    const prof = await req('GET', `/api/yggdrasil/sessionserver/session/minecraft/profile/${uuid}`);
    const props = (prof.json && prof.json.properties) || [];
    ok('有皮肤后 profile 带 textures 属性', props.length > 0 && props[0].name === 'textures', JSON.stringify(props).slice(0, 200));
    if (props.length > 0) {
      let decoded = null;
      try { decoded = JSON.parse(Buffer.from(props[0].value, 'base64').toString('utf8')); } catch { /* 非 base64 */ }
      ok('textures 可解码且含 SKIN.url', !!(decoded && decoded.textures && decoded.textures.SKIN && decoded.textures.SKIN.url), JSON.stringify(decoded).slice(0, 200));
    }
    const png = await req('GET', `/skins/${uuid}.png`);
    ok('纹理 URL 可访问且是 image/png', png.status === 200 && /image\/png/.test(png.headers.get('content-type') || ''), png.status + ' ' + png.headers.get('content-type'));
  }
  r = await req('POST', '/api/v1/admin/skins/delete', { token: admin, body: { username: TEST_USER, confirm: 'not-the-same' } });
  ok('删皮肤 confirm 不符 400', r.status === 400 && /CONFIRM/.test(r.text), r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/skins/delete', { token: admin, body: { username: TEST_USER, confirm: TEST_USER } });
  ok('删除皮肤 200', r.status === 200, r.status + ' ' + r.text);

  // ---------------------------------------------------------------- 备份与恢复
  section('14. 备份与恢复');
  r = await req('GET', '/api/v1/admin/backup', { token: admin });
  ok('backup 200', r.status === 200, r.status + ' ' + r.text);
  ok('backup 含 usersFile/userCount/backups', ['usersFile', 'userCount', 'backups'].every(k => has(J(r), k)), r.text.slice(0, 200));
  r = await req('POST', '/api/v1/admin/backup/create', { token: admin, body: {} });
  ok('创建备份 200', r.status === 200, r.status + ' ' + r.text);
  const bName = J(r).name || '';
  ok('备份文件名符合 users-yyyyMMdd-HHmmss.json', /^users-\d{8}-\d{6}\.json$/.test(bName), bName);
  r = await req('GET', `/api/v1/admin/backup/download?name=${encodeURIComponent(bName)}`, { token: admin });
  ok('下载备份 200 且是 JSON', r.status === 200 && /application\/json/.test(r.headers.get('content-type') || ''), r.status + ' ' + r.headers.get('content-type'));
  r = await req('GET', '/api/v1/admin/backup/download?name=' + encodeURIComponent('../../server.json'), { token: admin });
  ok('路径穿越被拒 400', r.status === 400, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/backup/restore', { token: admin, body: { name: bName } });
  ok('restore 缺 confirm 400', r.status === 400 && /CONFIRM/.test(r.text), r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/backup/restore', { token: admin, body: { confirm: 'RESTORE', name: bName } });
  ok('恢复备份 200', r.status === 200, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/backup/delete', { token: admin, body: { name: bName } });
  ok('删除备份 200', r.status === 200, r.status + ' ' + r.text);

  // ---------------------------------------------------------------- API 调试台
  section('15. API 调试台');
  r = await req('GET', '/admin/apiconsole');
  ok('/admin/apiconsole 200 且是 HTML', r.status === 200 && /^<!doctype html>/i.test(r.text.trim()), r.status);
  r = await req('GET', '/api/v1/admin/apiconsole/info', { token: admin });
  ok('apiconsole/info 200', r.status === 200, r.status + ' ' + r.text);
  ok('info 含 shortcuts/features', Array.isArray(J(r).shortcuts) && Array.isArray(J(r).features), r.text.slice(0, 200));
  ok('info 的 shortcuts 有 label/method/path', !(J(r).shortcuts || []).length || ['label', 'method', 'path'].every(k => has(J(r).shortcuts[0], k)), JSON.stringify((J(r).shortcuts || [])[0] || {}));
  r = await req('GET', '/api/v1/admin/apiconsole/info');
  ok('info 无 token 401', r.status === 401, r.status);

  // ---------------------------------------------------------------- 定时任务
  section('16. 定时任务');
  r = await req('GET', '/api/v1/admin/tasks', { token: admin });
  ok('tasks 200', r.status === 200, r.status + ' ' + r.text);
  const tIds = ((J(r).items) || []).map(i => i.id);
  ok('含 backup-users/prune-cache/compact-audit', ['backup-users', 'prune-cache', 'compact-audit'].every(id => tIds.includes(id)), tIds.join(','));
  ok('任务字段齐全', !(J(r).items || []).length || ['id', 'title', 'enabled', 'intervalMinutes', 'successCount', 'failCount'].every(k => has(J(r).items[0], k)), JSON.stringify((J(r).items || [])[0] || {}));
  r = await req('POST', '/api/v1/admin/tasks/run', { token: admin, body: { id: 'backup-users' } });
  ok('立即运行 backup-users 成功', r.status === 200 && J(r).ok === true, r.status + ' ' + r.text);
  {
    const au = await req('GET', '/api/v1/admin/backup', { token: admin });
    const names = ((J(au).backups) || []).map(b => b.name);
    ok('自动备份用 auto-users- 前缀（与手动备份互不覆盖）', names.some(n => /^auto-users-/.test(n)), names.join(','));
    ok('手动备份页能列出自动备份', names.some(n => /^auto-users-/.test(n)), names.join(','));
  }
  r = await req('POST', '/api/v1/admin/tasks/config', { token: admin, body: { id: 'no-such-task' } });
  ok('未知任务 404', r.status === 404, r.status + ' ' + r.text);
  r = await req('POST', '/api/v1/admin/tasks/config', { token: admin, body: { id: 'prune-cache', intervalMinutes: 1 } });
  ok('间隔越界 400', r.status === 400, r.status + ' ' + r.text);
  r = await req('GET', '/api/v1/admin/tasks/history?limit=10', { token: admin });
  ok('tasks/history 200 含 items', r.status === 200 && Array.isArray(J(r).items), r.status + ' ' + r.text);

  // ---------------------------------------------------------------- 清理测试用户
  section('17. 清理');
  const adminTok = admin;
  r = await req('POST', '/api/v1/admin/users/delete', { token: adminTok, body: { username: TEST_USER, confirm: TEST_USER } });
  ok('删除测试用户 200', r.status === 200, r.status + ' ' + r.text);
  ok('删除返回 revokedTokens', has(J(r), 'revokedTokens'), r.text.slice(0, 200));
  r = await req('POST', '/api/v1/admin/users/delete', { token: adminTok, body: { username: RATE_USER, confirm: RATE_USER } });
  ok('删除限流测试账号 200', r.status === 200, r.status + ' ' + r.text);

  finish();
}

function finish() {
  log('');
  log(`结果：PASS ${pass} / FAIL ${fail}`);
  fs.writeFileSync(path.join(outDir, 'result.txt'), lines.join('\n'), 'utf8');
  if (fail > 0) process.exitCode = 1;
}

main().catch((e) => {
  log('! 测试脚本异常: ' + (e && e.stack || e));
  fail++;
  finish();
});
