// i18n.js —— 客户端轻量国际化（ES5 写法，无框架、无构建链）。
// 字典：i18n/zh-CN.json、i18n/en.json（扁平 key -> 文案）；缺键回退中文，再缺回退 key。
// DOM：data-i18n（textContent）、data-i18n-placeholder、data-i18n-title、data-i18n-aria-label。
// 对外：window.I18N = { t, apply, setLang, getLang, whenReady, languages, storageKey }
(function (global) {
  'use strict';

  var DEFAULT_LANG = 'zh-CN';
  var LANGUAGES = ['zh-CN', 'en'];
  var STORAGE_KEY = 'xyl_lang';
  var dicts = {};
  var current = DEFAULT_LANG;
  var ready = false;
  var waiters = [];

  function normalizeLang(lang) {
    var s = String(lang == null ? '' : lang).replace(/_/g, '-');
    if (/^en/i.test(s)) { return 'en'; }
    if (/^zh/i.test(s)) { return 'zh-CN'; }
    return DEFAULT_LANG;
  }

  function savedLang() {
    try {
      var v = global.localStorage.getItem(STORAGE_KEY);
      return v ? normalizeLang(v) : DEFAULT_LANG;
    } catch (e) {
      return DEFAULT_LANG;
    }
  }

  function saveLang(lang) {
    try { global.localStorage.setItem(STORAGE_KEY, lang); } catch (e) { /* 忽略 */ }
  }

  function loadDict(lang, done) {
    var finished = false;
    function finish() {
      if (finished) { return; }
      finished = true;
      done();
    }
    var xhr = new XMLHttpRequest();
    xhr.open('GET', 'i18n/' + lang + '.json', true);
    if (xhr.overrideMimeType) { xhr.overrideMimeType('application/json; charset=utf-8'); }
    xhr.onreadystatechange = function () {
      if (xhr.readyState !== 4) { return; }
      var ok = (xhr.status === 0 || (xhr.status >= 200 && xhr.status < 300)) && xhr.responseText;
      var parsed = null;
      if (ok) {
        try { parsed = JSON.parse(xhr.responseText); } catch (e) { parsed = null; }
      }
      if (parsed && typeof parsed === 'object') {
        dicts[lang] = parsed;
      } else if (!dicts[lang]) {
        dicts[lang] = {};
      }
      finish();
    };
    xhr.onerror = finish;
    try { xhr.send(null); } catch (e) { if (!dicts[lang]) { dicts[lang] = {}; } finish(); }
  }

  function lookup(lang, key) {
    var d = dicts[lang];
    if (d && Object.prototype.hasOwnProperty.call(d, key)) { return d[key]; }
    return null;
  }

  // t(key[, params])：当前语言 -> 中文 -> key；{name} 用 params 替换（缺失保留原占位）。
  function t(key, params) {
    if (key === undefined || key === null) { return ''; }
    var k = String(key);
    var v = lookup(current, k);
    if (v === null) { v = lookup(DEFAULT_LANG, k); }
    if (v === null) { return k; }
    var s = String(v);
    if (params) {
      s = s.replace(/\{(\w+)\}/g, function (m, name) {
        if (Object.prototype.hasOwnProperty.call(params, name) &&
            params[name] !== undefined && params[name] !== null) {
          return String(params[name]);
        }
        return m;
      });
    }
    return s;
  }

  function each(root, selector, cb) {
    var list = (root && root.querySelectorAll) ? root.querySelectorAll(selector) : [];
    for (var i = 0; i < list.length; i++) { cb(list[i]); }
  }

  // 把当前语言应用到 DOM（data-i18n*）；同时同步 <html lang>。
  function apply(root) {
    var scope = root || global.document;
    if (!scope || !scope.querySelectorAll) { return; }
    if (global.document && global.document.documentElement) {
      global.document.documentElement.lang = current;
    }
    each(scope, '[data-i18n]', function (el) {
      var k = el.getAttribute('data-i18n');
      if (k) { el.textContent = t(k); }
    });
    each(scope, '[data-i18n-placeholder]', function (el) {
      var k = el.getAttribute('data-i18n-placeholder');
      if (k) { el.setAttribute('placeholder', t(k)); }
    });
    each(scope, '[data-i18n-title]', function (el) {
      var k = el.getAttribute('data-i18n-title');
      if (k) { el.setAttribute('title', t(k)); }
    });
    each(scope, '[data-i18n-aria-label]', function (el) {
      var k = el.getAttribute('data-i18n-aria-label');
      if (k) { el.setAttribute('aria-label', t(k)); }
    });
  }

  function loadInitial() {
    var lang = savedLang();
    var chain = [DEFAULT_LANG];
    if (lang !== DEFAULT_LANG) { chain.push(lang); }
    (function next(i) {
      if (i >= chain.length) {
        current = dicts[lang] ? lang : DEFAULT_LANG;
        ready = true;
        var list = waiters;
        waiters = [];
        for (var j = 0; j < list.length; j++) {
          try { list[j](); } catch (e) { /* 单个回调异常不影响其它 */ }
        }
        return;
      }
      loadDict(chain[i], function () { next(i + 1); });
    })(0);
  }

  function whenReady(cb) {
    if (typeof cb !== 'function') { return; }
    if (ready) {
      try { cb(); } catch (e) { /* 忽略 */ }
      return;
    }
    waiters.push(cb);
  }

  // 切换语言：持久化到 localStorage[xyl_lang]；缺少字典时异步加载后再切换。
  function setLang(lang, cb) {
    var target = normalizeLang(lang);
    saveLang(target);
    function finish() {
      current = dicts[target] ? target : DEFAULT_LANG;
      apply(global.document);
      if (typeof cb === 'function') {
        try { cb(current); } catch (e) { /* 忽略 */ }
      }
    }
    if (dicts[target]) { finish(); return; }
    loadDict(target, finish);
  }

  function getLang() { return current; }

  global.I18N = {
    t: t,
    apply: apply,
    setLang: setLang,
    getLang: getLang,
    whenReady: whenReady,
    languages: LANGUAGES,
    storageKey: STORAGE_KEY
  };

  loadInitial();
})(window);
