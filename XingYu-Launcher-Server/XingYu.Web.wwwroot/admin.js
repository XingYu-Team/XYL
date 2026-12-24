/* admin.js —— /admin 管理台总览脚本（ES5，零 HTML 注入；令牌 = localStorage[xyl_admin]）
 * 401 由 panel.js 统一处理：清 xyl_admin + location.replace('/admin') 回到登录卡片。
 */
(function () {
    'use strict';
    var XYL = window.XYL;
    var loginBox = document.getElementById('loginBox');
    var panel = document.getElementById('panel');
    var amsg = document.getElementById('amsg');
    var umsg = document.getElementById('umsg');
    var statsEl = document.getElementById('stats');
    var usersEl = document.getElementById('users');
    if (!loginBox || !panel || !statsEl || !usersEl) { return; }

    function showLogin() {
        loginBox.classList.remove('hidden');
        panel.classList.add('hidden');
    }
    function showPanel() {
        loginBox.classList.add('hidden');
        panel.classList.remove('hidden');
    }
    function cell(tr, text, cls) {
        var td = document.createElement('td');
        if (cls) { td.className = cls; }
        td.textContent = text === undefined || text === null ? '' : String(text);
        tr.appendChild(td);
        return td;
    }

    function loadStats() {
        statsEl.textContent = '加载中…';
        XYL.adminGet('/api/v1/admin/stats').then(function (j) {
            if (!j || j.status === 401) { return; }
            if (!j.ok) {
                statsEl.textContent = '加载失败：' + XYL.message(j, '未知');
                return;
            }
            statsEl.textContent = '';
            var d = j.data || {};
            var rows = [
                ['用户总数', String(d.users)],
                ['活跃令牌数', String(d.activeTokens)],
                ['已缓存版本数', String(d.versionsCached)],
                ['监听地址', String(d.bind) + ':' + String(d.port)]
            ];
            for (var i = 0; i < rows.length; i++) {
                var k = document.createElement('div');
                k.className = 'k';
                k.textContent = rows[i][0];
                var v = document.createElement('div');
                v.className = 'mono';
                v.textContent = rows[i][1];
                statsEl.appendChild(k);
                statsEl.appendChild(v);
            }
        });
    }

    function resetPwd(name) {
        var np = window.prompt('为用户「' + name + '」设置新密码（1-64 位）：', '');
        if (np === null) { return; }
        if (np.length < 1 || np.length > 64) {
            umsg.className = 'msg err';
            umsg.textContent = '新密码长度需为 1-64 位';
            return;
        }
        XYL.adminPost('/api/v1/admin/reset', { username: name, newPassword: np }).then(function (j) {
            if (!j || j.status === 401) { return; }
            umsg.className = j.ok ? 'msg ok' : 'msg err';
            umsg.textContent = j.ok ? ('已重置「' + name + '」的密码，并吊销其全部令牌') : ('重置失败：' + XYL.message(j, '未知'));
            loadUsers();
        });
    }

    function kick(name) {
        if (!window.confirm('确认踢下线「' + name + '」？该用户全部令牌将被吊销。')) { return; }
        XYL.adminPost('/api/v1/admin/kick', { username: name }).then(function (j) {
            if (!j || j.status === 401) { return; }
            umsg.className = j.ok ? 'msg ok' : 'msg err';
            umsg.textContent = j.ok ? ('已将「' + name + '」踢下线') : ('操作失败：' + XYL.message(j, '未知'));
            loadUsers();
        });
    }

    function loadUsers() {
        XYL.adminGet('/api/v1/admin/users').then(function (j) {
            if (!j || j.status === 401) { return; }
            if (!j.ok) {
                umsg.className = 'msg err';
                umsg.textContent = '加载失败：' + XYL.message(j, '未知');
                return;
            }
            usersEl.textContent = '';
            var list = j.data || [];
            for (var i = 0; i < list.length; i++) {
                var u = list[i];
                var tr = document.createElement('tr');
                /* 用户名/uuid 一律用 textContent 写入，杜绝存储型 XSS */
                cell(tr, u.username, 'mono');
                cell(tr, u.uuid, 'mono muted');
                cell(tr, XYL.fmtTime(u.createdAt), 'muted');
                var st = document.createElement('td');
                var dot = document.createElement('span');
                dot.className = 'dot' + (u.iconline ? ' on' : '');
                st.appendChild(dot);
                st.appendChild(document.createTextNode(u.iconline ? '在线' : '离线'));
                tr.appendChild(st);
                var op = document.createElement('td');
                var b1 = document.createElement('button');
                b1.textContent = '重置密码';
                (function (name) {
                    b1.addEventListener('click', function () { resetPwd(name); });
                })(u.username);
                var b2 = document.createElement('button');
                b2.textContent = '踢下线';
                b2.className = 'danger';
                b2.style.marginLeft = '6px';
                (function (name) {
                    b2.addEventListener('click', function () { kick(name); });
                })(u.username);
                op.appendChild(b1);
                op.appendChild(b2);
                tr.appendChild(op);
                usersEl.appendChild(tr);
            }
            if (list.length === 0) {
                umsg.className = 'msg';
                umsg.textContent = '暂无用户';
            } else {
                umsg.textContent = '';
            }
        });
    }

    function loadAll() {
        loadStats();
        loadUsers();
    }

    var af = document.getElementById('af');
    if (af) {
        af.addEventListener('submit', function (e) {
            e.preventDefault();
            amsg.className = 'msg';
            amsg.textContent = '登录中…';
            XYL.post('/api/v1/admin/login', { password: document.getElementById('ap').value }).then(function (j) {
                if (j && j.ok && j.data) {
                    XYL.setAdminToken(j.data.token);
                    amsg.textContent = '';
                    showPanel();
                    loadAll();
                } else {
                    amsg.className = 'msg err';
                    amsg.textContent = XYL.message(j, '登录失败');
                }
            });
        });
    }

    document.getElementById('refresh').addEventListener('click', loadAll);
    document.getElementById('exit').addEventListener('click', function () {
        XYL.clearAdminToken();
        showLogin();
    });

    if (XYL.adminToken()) {
        showPanel();
        loadAll();
    } else {
        showLogin();
    }
})();
