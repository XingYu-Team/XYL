/* panel.js —— 面板公共脚本（ES5，无框架、零 HTML 注入、无定时器）
 * 约定：令牌只从 localStorage 读（xyl_admin / xyl_token），绝不写入历史或剪贴板；
 *       管理接口收到 401 时清 localStorage[xyl_admin] 并 location.replace('/admin')；
 *       用户接口收到 401 时清 localStorage[xyl_token] 并 location.replace('/auth/login')。
 * 导航：页面带 <div id="xyl-nav"></div> 且为空时，本脚本请求 GET /panel/nav 后用 DOM API 渲染
 *       （总览 / 全部功能▾ / 插件 / 我的账号）；PanelCore 基础页已服务端渲染，本脚本不覆盖。
 * 导出 window.XYL；全部动态文本一律 createElement + textContent。
 */
(function () {
    'use strict';

    var W = window;

    function storageGet(key) {
        try { return W.localStorage.getItem(key); } catch (e) { return null; }
    }
    function storageSet(key, value) {
        try { W.localStorage.setItem(key, value); } catch (e) { /* 隐私模式等：忽略 */ }
    }
    function storageRemove(key) {
        try { W.localStorage.removeItem(key); } catch (e) { /* 忽略 */ }
    }

    function adminToken() { return storageGet('xyl_admin'); }
    function userToken() { return storageGet('xyl_token'); }

    function onAdminUnauthorized() {
        storageRemove('xyl_admin');
        W.location.replace('/admin');
    }
    function onUserUnauthorized() {
        storageRemove('xyl_token');
        W.location.replace('/auth/login');
    }

    function request(method, url, body, token, onUnauthorized) {
        var headers = {};
        var hasBody = body !== undefined && body !== null;
        if (hasBody) { headers['Content-Type'] = 'application/json'; }
        if (token) { headers['Authorization'] = 'Bearer ' + token; }
        var opts = { method: method, headers: headers, credentials: 'same-origin' };
        if (hasBody) { opts.body = JSON.stringify(body); }
        return W.fetch(url, opts).then(function (r) {
            if (r.status === 401) {
                if (onUnauthorized) { onUnauthorized(); }
                return { ok: false, status: 401, error: { code: 'UNAUTHORIZED', message: '未授权或令牌已过期' } };
            }
            return r.text().then(function (txt) {
                var j;
                try {
                    j = txt ? JSON.parse(txt) : { ok: false, status: r.status, error: { code: 'EMPTY_RESPONSE', message: '空响应' } };
                } catch (e) {
                    return { ok: false, status: r.status, error: { code: 'BAD_RESPONSE', message: '响应不是 JSON' } };
                }
                if (j && typeof j === 'object' && j.status === undefined) { j.status = r.status; }
                return j;
            });
        }, function (err) {
            return { ok: false, status: 0, error: { code: 'NETWORK', message: '网络错误：' + err } };
        });
    }

    var XYL = {
        adminToken: adminToken,
        userToken: userToken,
        setAdminToken: function (t) { storageSet('xyl_admin', t); },
        setUserToken: function (t) { storageSet('xyl_token', t); },
        clearAdminToken: function () { storageRemove('xyl_admin'); },
        clearUserToken: function () { storageRemove('xyl_token'); },
        onAdminUnauthorized: onAdminUnauthorized,
        onUserUnauthorized: onUserUnauthorized,
        /* 无令牌请求（登录端点等），不触发 401 跳转 */
        post: function (url, body) { return request('POST', url, body || {}, null, null); },
        get: function (url) { return request('GET', url, null, null, null); },
        /* 管理台请求：401 → 清 xyl_admin + location.replace('/admin') */
        adminGet: function (url) { return request('GET', url, null, adminToken(), onAdminUnauthorized); },
        adminPost: function (url, body) { return request('POST', url, body || {}, adminToken(), onAdminUnauthorized); },
        /* 用户自助请求：401 → 清 xyl_token + location.replace('/auth/login') */
        userGet: function (url) { return request('GET', url, null, userToken(), onUserUnauthorized); },
        userPost: function (url, body) { return request('POST', url, body || {}, userToken(), onUserUnauthorized); },
        /* 通用：显式传入令牌 */
        request: request,
        /* 错误文案：优先 error.message，否则回退 */
        message: function (j, fallback) {
            if (j && j.error && j.error.message) { return j.error.message; }
            return fallback || '操作失败';
        },
        /* 元素工具：动态文本一律 textContent，禁止直接赋值 HTML */
        text: function (tag, text, cls) {
            var el = document.createElement(tag);
            if (cls) { el.className = cls; }
            el.textContent = text === undefined || text === null ? '' : String(text);
            return el;
        },
        fmtTime: function (ts) {
            if (!ts) { return '-'; }
            return new Date(ts * 1000).toLocaleString();
        }
    };

    W.XYL = XYL;

    /* ================= 导航渲染 ================= */

    var NAV_KNOWN_ORDER = ['账号与访问', '数据与备份', '内容与皮肤', '观测', '运维', '安全', '工具'];
    var NAV_FALLBACK = '其他';

    function navGroupOf(item) {
        var g = item && item.group ? String(item.group).replace(/^\s+|\s+$/g, '') : '';
        return g === '' ? NAV_FALLBACK : g;
    }

    function navEl(tag, cls, text) {
        var e = document.createElement(tag);
        if (cls) { e.className = cls; }
        if (text !== undefined && text !== null) { e.textContent = String(text); }
        return e;
    }

    function clearChildren(node) {
        while (node.firstChild) { node.removeChild(node.firstChild); }
    }

    function currentPath() { return W.location.pathname || ''; }

    /* 分组顺序与 NavRenderer（服务端）一致：旧 7 组 → 其它已申报组（首次出现序）→ 其他 兜底。 */
    function groupNavItems(items) {
        var i, j;
        var uniq = [];
        var seenHref = {};
        for (i = 0; i < items.length; i++) {
            var it = items[i] || {};
            var href = it.href || '';
            if (href === '' || href === '/admin' || href === '/admin/plugins') { continue; }
            if (seenHref[href]) { continue; }
            seenHref[href] = 1;
            uniq.push(it);
        }
        var ordered = [];
        var byTitle = {};
        function ensure(title) {
            if (!byTitle[title]) {
                byTitle[title] = { title: title, items: [] };
                ordered.push(byTitle[title]);
            }
            return byTitle[title];
        }
        for (j = 0; j < NAV_KNOWN_ORDER.length; j++) {
            for (i = 0; i < uniq.length; i++) {
                if (navGroupOf(uniq[i]) === NAV_KNOWN_ORDER[j]) { ensure(NAV_KNOWN_ORDER[j]); break; }
            }
        }
        for (i = 0; i < uniq.length; i++) {
            var g = navGroupOf(uniq[i]);
            if (g !== NAV_FALLBACK && NAV_KNOWN_ORDER.indexOf(g) < 0) { ensure(g); }
        }
        for (i = 0; i < uniq.length; i++) {
            if (navGroupOf(uniq[i]) === NAV_FALLBACK) { ensure(NAV_FALLBACK); break; }
        }
        for (i = 0; i < uniq.length; i++) {
            byTitle[navGroupOf(uniq[i])].items.push(uniq[i]);
        }
        return { groups: ordered, count: uniq.length };
    }

    function fixedNavLink(f, active) {
        var href = (f && f.href) || '#';
        var a = document.createElement('a');
        a.setAttribute('href', href);
        a.textContent = (f && f.label) || '';
        if (active) { a.className = 'active'; }
        return a;
    }

    function buildMoreNav(groups, count, current) {
        var wrap = navEl('div', 'nav-more');
        var btn = navEl('button', 'nav-more-btn');
        btn.type = 'button';
        btn.id = 'navAllBtn';
        btn.setAttribute('aria-expanded', 'false');
        btn.appendChild(document.createTextNode('全部功能 '));
        btn.appendChild(navEl('span', 'caret', '\u25BE'));
        btn.appendChild(document.createTextNode(' '));
        btn.appendChild(navEl('span', 'nav-count', String(count)));
        wrap.appendChild(btn);

        var panel = navEl('div', 'nav-more-panel hidden');
        panel.id = 'navAllPanel';
        var search = navEl('input', 'nav-more-search');
        search.type = 'search';
        search.id = 'navAllSearch';
        search.setAttribute('placeholder', '搜索功能（Ctrl+K）');
        search.setAttribute('autocomplete', 'off');
        panel.appendChild(search);

        var list = navEl('div', 'nav-more-list');
        list.id = 'navAllList';
        for (var gi = 0; gi < groups.length; gi++) {
            var g = groups[gi];
            var gdiv = navEl('div', 'nav-group');
            gdiv.appendChild(navEl('div', 'nav-group-title', g.title));
            var links = navEl('div', 'nav-group-links');
            for (var ii = 0; ii < g.items.length; ii++) {
                var item = g.items[ii];
                var a = document.createElement('a');
                a.setAttribute('href', item.href || '#');
                a.textContent = item.label || item.href || '';
                if (item.href === current && current !== '/admin' && current !== '/admin/plugins') {
                    a.className = 'active';
                }
                links.appendChild(a);
            }
            gdiv.appendChild(links);
            list.appendChild(gdiv);
        }
        var empty = navEl('div', 'nav-more-empty hidden', '没有匹配的功能');
        empty.id = 'navAllEmpty';
        list.appendChild(empty);
        panel.appendChild(list);
        wrap.appendChild(panel);
        return wrap;
    }

    /* 用 DOM API 把导航画进容器（零直接 HTML 赋值）。data = {items:[{group,href,label,owner}],fixed:[{href,label}]} */
    function renderNav(host, data) {
        if (!host) { return; }
        clearChildren(host);
        var items = (data && data.items) || [];
        var fixed = (data && data.fixed) || [];
        var grouped = groupNavItems(items);
        var current = currentPath();

        var header = document.createElement('header');
        header.appendChild(navEl('span', 'brand', 'XYL 管理台'));
        var nav = document.createElement('nav');
        if (fixed.length > 0) {
            nav.appendChild(fixedNavLink(fixed[0], current === fixed[0].href));
        }
        nav.appendChild(buildMoreNav(grouped.groups, grouped.count, current));
        for (var i = 1; i < fixed.length; i++) {
            nav.appendChild(fixedNavLink(fixed[i], current === fixed[i].href));
        }
        header.appendChild(nav);
        host.appendChild(header);
        bindNav();
    }

    /* ================= 导航「全部功能」下拉交互 ================= */

    function bindNav() {
        var btn = document.getElementById('navAllBtn');
        var panel = document.getElementById('navAllPanel');
        var search = document.getElementById('navAllSearch');
        var empty = document.getElementById('navAllEmpty');
        if (!btn || !panel || !search || !empty) { return; }
        if (btn.getAttribute('data-nav-bound') === '1') { return; }
        btn.setAttribute('data-nav-bound', '1');
        var wrap = btn.parentNode;

        function isOpen() { return !panel.classList.contains('hidden'); }
        function openPanel() {
            panel.classList.remove('hidden');
            btn.setAttribute('aria-expanded', 'true');
            if (search.focus) { search.focus(); }
            if (search.select) { search.select(); }
        }
        function closePanel() {
            panel.classList.add('hidden');
            btn.setAttribute('aria-expanded', 'false');
        }

        btn.addEventListener('click', function (e) {
            e.preventDefault();
            if (isOpen()) { closePanel(); } else { openPanel(); }
        });

        document.addEventListener('click', function (e) {
            if (!isOpen()) { return; }
            var t = e.target;
            if (wrap && wrap.contains && wrap.contains(t)) { return; }
            if (t && t.closest && t.closest('.nav-more')) { return; }
            closePanel();
        });

        document.addEventListener('keydown', function (e) {
            if (e.key === 'Escape' || e.keyCode === 27) {
                if (isOpen()) { closePanel(); }
                return;
            }
            if ((e.ctrlKey || e.metaKey) && (e.key === 'k' || e.key === 'K')) {
                e.preventDefault();
                openPanel();
            }
        });

        search.addEventListener('input', function () {
            var q = (search.value || '').toLowerCase().trim();
            var groups = panel.querySelectorAll('.nav-group');
            var shown = 0;
            for (var i = 0; i < groups.length; i++) {
                var g = groups[i];
                if (q === '' || (g.textContent || '').toLowerCase().indexOf(q) >= 0) {
                    g.classList.remove('hidden');
                    shown++;
                } else {
                    g.classList.add('hidden');
                }
            }
            if (shown === 0) { empty.classList.remove('hidden'); } else { empty.classList.add('hidden'); }
        });
    }

    /* 功能页壳：<div id="xyl-nav"></div> 为空时拉取 /panel/nav 客户端渲染；已服务端渲染则不动。 */
    function initClientNav() {
        var host = document.getElementById('xyl-nav');
        if (!host) { return; }
        if (host.firstChild) { bindNav(); return; }
        XYL.get('/panel/nav').then(function (j) {
            if (!j || !j.ok || !j.data) { return; }
            if (host.firstChild) { return; }
            renderNav(host, j.data);
        });
    }

    XYL.renderNav = renderNav;

    function initAll() {
        bindNav();
        initClientNav();
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', initAll);
    } else {
        initAll();
    }
})();
