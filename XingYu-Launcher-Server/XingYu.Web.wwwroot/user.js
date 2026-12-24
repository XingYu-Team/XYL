/* user.js —— /user 用户自助页脚本（ES5，零 HTML 注入；令牌 = localStorage[xyl_token]） */
(function () {
    'use strict';
    var XYL = window.XYL;
    var token = XYL.userToken();
    if (!token) { window.location.replace('/auth/login'); return; }

    var info = document.getElementById('info');
    var pmsg = document.getElementById('pmsg');
    if (!info) { return; }

    function load() {
        info.className = 'muted';
        info.textContent = '加载中…';
        XYL.userGet('/api/v1/auth/me').then(function (j) {
            if (!j || j.status === 401) { return; }
            if (!j.ok) {
                info.className = '';
                info.textContent = '加载失败：' + XYL.message(j, '未知');
                return;
            }
            var d = j.data || {};
            info.className = 'kv';
            info.textContent = '';
            var rows = [
                ['用户名', d.username],
                ['UUID', d.uuid],
                ['令牌签发时间', XYL.fmtTime(d.issuedAt)]
            ];
            for (var i = 0; i < rows.length; i++) {
                var k = document.createElement('div');
                k.className = 'k';
                k.textContent = rows[i][0];
                var v = document.createElement('div');
                v.className = 'mono';
                v.textContent = rows[i][1] === undefined || rows[i][1] === null ? '-' : String(rows[i][1]);
                info.appendChild(k);
                info.appendChild(v);
            }
        });
    }

    var reloadBtn = document.getElementById('reload');
    if (reloadBtn) { reloadBtn.addEventListener('click', load); }

    var logoutBtn = document.getElementById('logout');
    if (logoutBtn) {
        logoutBtn.addEventListener('click', function () {
            XYL.userPost('/api/v1/auth/logout', {}).then(function () {
                XYL.clearUserToken();
                window.location.replace('/auth/login');
            });
        });
    }

    var pf = document.getElementById('pf');
    if (pf) {
        pf.addEventListener('submit', function (e) {
            e.preventDefault();
            var op = document.getElementById('op').value;
            var np = document.getElementById('np').value;
            var np2 = document.getElementById('np2').value;
            if (np !== np2) {
                pmsg.className = 'msg err';
                pmsg.textContent = '两次输入的新密码不一致';
                return;
            }
            pmsg.className = 'msg';
            pmsg.textContent = '提交中…';
            XYL.userPost('/api/v1/user/password', { oldPassword: op, newPassword: np }).then(function (j) {
                if (j && j.ok) {
                    pmsg.className = 'msg ok';
                    pmsg.textContent = '密码已修改，请用新密码重新登录…';
                    XYL.clearUserToken();
                    window.location.replace('/auth/login');
                } else if (j && j.status !== 401) {
                    pmsg.className = 'msg err';
                    pmsg.textContent = XYL.message(j, '修改失败');
                }
            });
        });
    }

    load();
})();
