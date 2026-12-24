/* login.js —— /auth/login 玩家登录脚本（ES5；POST /api/v1/auth/login → localStorage[xyl_token] → /user） */
(function () {
    'use strict';
    var XYL = window.XYL;
    var f = document.getElementById('f');
    var msg = document.getElementById('msg');
    if (!f || !msg) { return; }

    f.addEventListener('submit', function (e) {
        e.preventDefault();
        msg.className = 'msg';
        msg.textContent = '登录中…';
        var username = document.getElementById('u').value;
        var password = document.getElementById('p').value;
        XYL.post('/api/v1/auth/login', { username: username, password: password }).then(function (j) {
            if (j && j.ok && j.data) {
                XYL.setUserToken(j.data.token);
                try { localStorage.setItem('xyl_user', j.data.username); } catch (err) { /* 忽略 */ }
                window.location.href = '/user';
            } else {
                msg.className = 'msg err';
                msg.textContent = XYL.message(j, '登录失败');
            }
        });
    });
})();
