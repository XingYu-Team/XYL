// check-i18n.js —— 本地小检查（node，不参与运行时加载、不改 C++/CEF）：
//   1) en.json 必须覆盖 zh-CN.json 全部键，且键集完全一致；
//   2) 英文值非空；
//   3) 同一键在 zh/en 中的 {placeholder} 占位符集合一致。
// 用法：node ui/check-i18n.js（在工作区根执行；通过退出码 0/1 回报）。
'use strict';

const fs = require('fs');
const path = require('path');

const dir = path.join(__dirname, 'i18n');
const zh = JSON.parse(fs.readFileSync(path.join(dir, 'zh-CN.json'), 'utf8'));
const en = JSON.parse(fs.readFileSync(path.join(dir, 'en.json'), 'utf8'));

function placeholders(s) {
  const m = String(s == null ? '' : s).match(/\{\w+\}/g);
  return (m || []).slice().sort().join(',');
}

const zhKeys = Object.keys(zh).sort();
const enKeys = Object.keys(en).sort();
const missing = zhKeys.filter((k) => !(k in en));
const extra = enKeys.filter((k) => !(k in zh));
const empty = enKeys.filter((k) => typeof en[k] !== 'string' || en[k].trim() === '');
const badPlaceholders = zhKeys.filter(
  (k) => (k in en) && placeholders(zh[k]) !== placeholders(en[k])
);

let ok = true;
if (missing.length) { ok = false; console.log('MISSING in en: ' + missing.join(', ')); }
if (extra.length) { ok = false; console.log('EXTRA in en (not in zh): ' + extra.join(', ')); }
if (empty.length) { ok = false; console.log('EMPTY en values: ' + empty.join(', ')); }
if (badPlaceholders.length) { ok = false; console.log('PLACEHOLDER mismatch: ' + badPlaceholders.join(', ')); }

if (ok) {
  console.log('i18n OK: zh=' + zhKeys.length + ' keys, en=' + enKeys.length + ' keys, placeholders match');
}
process.exit(ok ? 0 : 1);
