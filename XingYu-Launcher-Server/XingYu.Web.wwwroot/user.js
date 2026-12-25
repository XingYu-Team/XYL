/* user.js —— /user 玩家个人中心（ES5，零 HTML 注入；令牌 = localStorage[xyl_token]）
 * 身份卡（/api/v1/auth/me + 皮肤头像 /api/v1/user/skin）、我的消息（/api/v1/messages）、我的皮肤、
 * 公告（/api/v1/notice）、服务状态（/api/v1/status）、账号安全（改密/登出/刷新）。
 * 各摘要卡并行加载、各自降级（失败只影响本卡）；401 由 panel.js 统一清 token 并跳 /auth/login。
 */
(function () {
    'use strict';
    var XYL = window.XYL;
    var token = XYL.userToken();
    if (!token) { window.location.replace('/auth/login'); return; }

    var info = document.getElementById('info');
    var pmsg = document.getElementById('pmsg');
    if (!info) { return; }

    var avatarBox = document.getElementById('userAvatar');
    var copyBtn = document.getElementById('copyUuid');
    var copyHint = document.getElementById('copyHint');
    var messagesSummary = document.getElementById('messagesSummary');
    var messagesList = document.getElementById('messagesList');
    var messagesHint = document.getElementById('messagesHint');
    var markAllBtn = document.getElementById('markAllRead');
    var skinPreview = document.getElementById('skinPreview');
    var skinSummary = document.getElementById('skinSummary');
    var skinHint = document.getElementById('skinHint');
    var noticeList = document.getElementById('noticeList');
    var statusSummary = document.getElementById('statusSummary');

    var me = null;
    var currentUuid = '';
    var avatarSkinUrl = '';
    var messagesData = null;

    function clear(node) {
        if (!node) { return; }
        while (node.firstChild) { node.removeChild(node.firstChild); }
    }

    function el(tag, cls, text) {
        var e = document.createElement(tag);
        if (cls) { e.className = cls; }
        if (text !== undefined && text !== null) { e.textContent = String(text); }
        return e;
    }

    function setHint(node, text, kind) {
        if (!node) { return; }
        node.textContent = text || '';
        node.className = 'hint' + (kind ? ' ' + kind : '');
    }

    function setMsg(node, text, kind) {
        if (!node) { return; }
        node.textContent = text || '';
        node.className = 'msg' + (kind ? ' ' + kind : '');
    }

    // 追加 .kv 行（k 标签 + mono 值）；值只用 textContent 写入
    function appendKv(node, rows) {
        if (!node) { return; }
        for (var i = 0; i < rows.length; i++) {
            var k = document.createElement('div');
            k.className = 'k';
            k.textContent = rows[i][0];
            var v = document.createElement('div');
            v.className = 'mono';
            var val = rows[i][1];
            v.textContent = val === undefined || val === null ? '-' : String(val);
            node.appendChild(k);
            node.appendChild(v);
        }
    }

    function fmtUptime(sec) {
        var n = Number(sec);
        if (!isFinite(n) || n < 0) { n = 0; }
        n = Math.floor(n);
        var d = Math.floor(n / 86400);
        var h = Math.floor((n % 86400) / 3600);
        var m = Math.floor((n % 3600) / 60);
        var s = n % 60;
        if (d > 0) { return d + '天' + h + '小时' + m + '分'; }
        if (h > 0) { return h + '小时' + m + '分' + s + '秒'; }
        if (m > 0) { return m + '分' + s + '秒'; }
        return s + '秒';
    }

    // 只接受同源 /skins/ 路径；追加 ?t=updatedAt 防缓存
    function skinUrlWithCache(url, updatedAt) {
        var u = String(url == null ? '' : url);
        if (!/^\/skins\//.test(u)) { return ''; }
        if (!updatedAt) { return u; }
        return u + (u.indexOf('?') >= 0 ? '&' : '?') + 't=' + encodeURIComponent(String(updatedAt));
    }

    function renderAvatar() {
        if (!avatarBox) { return; }
        clear(avatarBox);
        avatarBox.className = 'user-avatar';
        if (avatarSkinUrl) {
            var img = document.createElement('img');
            img.className = 'user-avatar-img';
            img.alt = '我的皮肤头像';
            img.onerror = function () { avatarSkinUrl = ''; renderAvatar(); };
            img.src = avatarSkinUrl;
            avatarBox.appendChild(img);
            return;
        }
        avatarBox.textContent = me && me.username ? String(me.username).charAt(0).toUpperCase() : '?';
    }

    // ---------------- 身份卡 ----------------
    function renderMe() {
        if (!me) { return; }
        info.className = 'kv';
        clear(info);
        appendKv(info, [
            ['用户名', me.username],
            ['UUID', me.uuid],
            ['令牌签发时间', XYL.fmtTime(me.issuedAt)]
        ]);
        currentUuid = me.uuid ? String(me.uuid) : '';
        if (copyBtn) { copyBtn.disabled = !currentUuid; }
        renderAvatar();
    }

    function loadMe() {
        info.className = 'muted';
        info.textContent = '加载中…';
        if (copyBtn) { copyBtn.disabled = true; }
        return XYL.userGet('/api/v1/auth/me').then(function (j) {
            if (!j || j.status === 401) { return; }
            if (!j.ok) {
                info.className = '';
                info.textContent = '加载失败：' + XYL.message(j, '未知');
                return;
            }
            me = j.data || {};
            renderMe();
        }).catch(function (e) {
            info.className = '';
            info.textContent = '加载失败：' + (e && e.message ? e.message : '未知');
        });
    }

    // ---------------- 复制 UUID（clipboard + textarea/execCommand 回退） ----------------
    function fallbackCopy(text) {
        try {
            var ta = document.createElement('textarea');
            ta.value = text;
            ta.setAttribute('readonly', '');
            ta.style.position = 'fixed';
            ta.style.left = '-9999px';
            ta.style.top = '0';
            document.body.appendChild(ta);
            if (ta.focus) { ta.focus(); }
            if (ta.select) { ta.select(); }
            var ok = false;
            try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
            document.body.removeChild(ta);
            return !!ok;
        } catch (e) {
            return false;
        }
    }

    function copyText(text, done) {
        var nav = window.navigator;
        if (nav && nav.clipboard && nav.clipboard.writeText) {
            try {
                nav.clipboard.writeText(text).then(
                    function () { done(true); },
                    function () { done(fallbackCopy(text)); }
                );
                return;
            } catch (e) { /* 回退 */ }
        }
        done(fallbackCopy(text));
    }

    if (copyBtn) {
        copyBtn.addEventListener('click', function () {
            if (!currentUuid) {
                if (copyHint) {
                    copyHint.className = 'hint copy-hint err';
                    copyHint.textContent = '暂无可复制的 UUID';
                }
                return;
            }
            copyText(currentUuid, function (ok) {
                if (!copyHint) { return; }
                copyHint.className = 'hint copy-hint ' + (ok ? 'ok' : 'err');
                copyHint.textContent = ok ? '已复制' : '复制失败';
            });
        });
    }

    // ---------------- 我的消息 ----------------
    function sortByTimeDesc(items) {
        return items.slice().sort(function (a, b) {
            return (Number(b && b.createdAt) || 0) - (Number(a && a.createdAt) || 0);
        });
    }

    function renderMessages() {
        if (!messagesSummary || !messagesList) { return; }
        var d = messagesData || {};
        var items = Array.isArray(d.items) ? d.items : [];
        var unread = Number(d.unread) || 0;
        var total = Number(d.total) || 0;
        messagesSummary.textContent = '未读 ' + unread + ' 条 · 共 ' + total + ' 条';
        clear(messagesList);
        var latest = sortByTimeDesc(items).slice(0, 3);
        if (!latest.length) {
            messagesList.appendChild(el('div', 'empty-line', '暂无消息'));
        } else {
            for (var i = 0; i < latest.length; i++) {
                var m = latest[i] || {};
                var row = el('div', 'msg-item');
                var main = el('div', 'msg-item-main');
                main.appendChild(el('span', 'msg-item-title', m.title || '（无标题）'));
                if (!m.readAt || Number(m.readAt) <= 0) {
                    main.appendChild(el('span', 'badge info', '未读'));
                }
                row.appendChild(main);
                row.appendChild(el('span', 'msg-item-time', XYL.fmtTime(m.createdAt)));
                messagesList.appendChild(row);
            }
        }
        if (markAllBtn) { markAllBtn.disabled = unread <= 0; }
    }

    function loadMessages() {
        if (!messagesSummary) { return Promise.resolve(); }
        messagesSummary.textContent = '加载中…';
        clear(messagesList);
        if (markAllBtn) { markAllBtn.disabled = true; }
        setHint(messagesHint, '', '');
        return XYL.userGet('/api/v1/messages').then(function (j) {
            if (!j || j.status === 401) { return; }
            if (!j.ok) {
                messagesSummary.textContent = '消息加载失败：' + XYL.message(j, '未知');
                return;
            }
            messagesData = j.data || {};
            renderMessages();
        }).catch(function (e) {
            messagesSummary.textContent = '消息加载失败：' + (e && e.message ? e.message : '未知');
        });
    }

    if (markAllBtn) {
        markAllBtn.addEventListener('click', function () {
            markAllBtn.disabled = true;
            setHint(messagesHint, '正在标记已读…', '');
            XYL.userPost('/api/v1/messages/read', { all: true }).then(function (j) {
                if (!j || j.status === 401) { return; }
                if (j.ok) {
                    loadMessages();
                    setHint(messagesHint, '已全部标为已读', 'ok');
                } else {
                    setHint(messagesHint, '标记失败：' + XYL.message(j, '未知'), 'err');
                    markAllBtn.disabled = !(messagesData && Number(messagesData.unread) > 0);
                }
            }).catch(function (e) {
                setHint(messagesHint, '标记失败：' + (e && e.message ? e.message : '未知'), 'err');
                markAllBtn.disabled = !(messagesData && Number(messagesData.unread) > 0);
            });
        });
    }

    // ---------------- 我的皮肤 ----------------
    function skinModelText(model) {
        if (model === 'slim') { return '纤细（slim）'; }
        if (model === 'classic') { return '经典（classic）'; }
        return '未设置';
    }

    function renderSkin() {
        var d = (skinState.data) || {};
        if (skinPreview) {
            clear(skinPreview);
            var url = skinUrlWithCache(d.url, d.updatedAt);
            if (url) {
                var img = document.createElement('img');
                img.className = 'skin-preview-img';
                img.alt = '我的皮肤预览';
                img.onerror = function () {
                    clear(skinPreview);
                    skinPreview.appendChild(el('div', 'skin-empty', '皮肤图片加载失败'));
                };
                img.src = url;
                skinPreview.appendChild(img);
            } else {
                skinPreview.appendChild(el('div', 'skin-empty', '未设置皮肤'));
            }
        }
        if (skinSummary) {
            clear(skinSummary);
            var enabledText = d.enabled === false ? '未启用' : (d.enabled === true ? '已启用' : '未知');
            var uploadText = (d.uploadedToday !== undefined && d.maxPerDay !== undefined)
                ? (Number(d.uploadedToday) || 0) + ' / ' + (Number(d.maxPerDay) || 0)
                : '-';
            appendKv(skinSummary, [
                ['模型', skinModelText(d.model)],
                ['皮肤自助上传', enabledText],
                ['今日上传', uploadText]
            ]);
        }
        if (skinHint) {
            if (d.enabled === false) {
                setHint(skinHint, '服务端未开启皮肤自助上传', 'warn');
            } else {
                setHint(skinHint, '', '');
            }
        }
    }

    var skinState = { data: null };

    function loadSkin() {
        if (!skinPreview && !skinSummary) { return Promise.resolve(); }
        if (skinPreview) { skinPreview.className = 'skin-preview'; skinPreview.textContent = '加载中…'; }
        if (skinSummary) { clear(skinSummary); }
        setHint(skinHint, '', '');
        return XYL.userGet('/api/v1/user/skin').then(function (j) {
            if (!j || j.status === 401) { return; }
            if (!j.ok) {
                skinState.data = null;
                avatarSkinUrl = '';
                if (skinPreview) { skinPreview.textContent = '皮肤信息加载失败'; }
                setHint(skinHint, '皮肤信息加载失败：' + XYL.message(j, '未知'), 'err');
                renderAvatar();
                return;
            }
            skinState.data = j.data || {};
            avatarSkinUrl = skinUrlWithCache(skinState.data.url, skinState.data.updatedAt);
            renderSkin();
            renderAvatar();
        }).catch(function (e) {
            skinState.data = null;
            avatarSkinUrl = '';
            if (skinPreview) { skinPreview.textContent = '皮肤信息加载失败'; }
            setHint(skinHint, '皮肤信息加载失败：' + (e && e.message ? e.message : '未知'), 'err');
            renderAvatar();
        });
    }

    // ---------------- 公告 ----------------
    function noticeLevel(level) {
        var l = String(level || '').toLowerCase();
        if (l === 'warn') { return { cls: 'warn', label: '警告' }; }
        if (l === 'maintenance') { return { cls: 'err', label: '维护' }; }
        if (l === 'info') { return { cls: 'info', label: '提示' }; }
        return { cls: 'info', label: level ? String(level) : '公告' };
    }

    function renderNotices(data) {
        if (!noticeList) { return; }
        clear(noticeList);
        var items = (data && Array.isArray(data.items)) ? data.items : [];
        if (!items.length) {
            noticeList.appendChild(el('div', 'empty-line', '暂无公告'));
            return;
        }
        var latest = items.slice().sort(function (a, b) {
            return (Number(b && b.createdAt) || 0) - (Number(a && a.createdAt) || 0);
        }).slice(0, 3);
        for (var i = 0; i < latest.length; i++) {
            var n = latest[i] || {};
            var lv = noticeLevel(n.level);
            var row = el('div', 'notice-item');
            var head = el('div', 'notice-head');
            head.appendChild(el('span', 'notice-title', n.title || '（无标题）'));
            head.appendChild(el('span', 'badge ' + lv.cls, lv.label));
            row.appendChild(head);
            row.appendChild(el('span', 'notice-time', XYL.fmtTime(n.createdAt)));
            noticeList.appendChild(row);
        }
    }

    function loadNotices() {
        if (!noticeList) { return Promise.resolve(); }
        noticeList.textContent = '加载中…';
        return XYL.get('/api/v1/notice').then(function (j) {
            if (!j) { return; }
            if (!j.ok) {
                noticeList.textContent = '公告加载失败：' + XYL.message(j, '未知');
                return;
            }
            renderNotices(j.data || {});
        }).catch(function (e) {
            noticeList.textContent = '公告加载失败：' + (e && e.message ? e.message : '未知');
        });
    }

    // ---------------- 服务状态 ----------------
    function renderStatus(d) {
        if (!statusSummary) { return; }
        statusSummary.className = 'kv user-summary';
        clear(statusSummary);
        var data = d || {};
        appendKv(statusSummary, [
            ['服务名称', data.name || 'XYL'],
            ['版本', data.version || '-'],
            ['在线玩家', data.online === undefined ? '-' : data.online],
            ['账号总数', data.users === undefined ? '-' : data.users],
            ['运行时长', fmtUptime(data.uptimeSec)]
        ]);
    }

    function loadStatus() {
        if (!statusSummary) { return Promise.resolve(); }
        statusSummary.className = 'kv user-summary';
        statusSummary.textContent = '加载中…';
        return XYL.get('/api/v1/status').then(function (j) {
            if (!j) { return; }
            if (!j.ok) {
                statusSummary.className = 'user-summary';
                statusSummary.textContent = '状态信息暂时不可用';
                return;
            }
            renderStatus(j.data || {});
        }).catch(function () {
            statusSummary.className = 'user-summary';
            statusSummary.textContent = '状态信息暂时不可用';
        });
    }

    // ---------------- 刷新 / 登出 / 改密（保留既有行为） ----------------
    function loadAll() {
        if (copyHint) { copyHint.className = 'hint copy-hint'; copyHint.textContent = ''; }
        loadMe();
        loadMessages();
        loadSkin();
        loadNotices();
        loadStatus();
    }

    var reloadBtn = document.getElementById('reload');
    if (reloadBtn) { reloadBtn.addEventListener('click', loadAll); }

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
                setMsg(pmsg, '两次输入的新密码不一致', 'err');
                return;
            }
            setMsg(pmsg, '提交中…', '');
            XYL.userPost('/api/v1/user/password', { oldPassword: op, newPassword: np }).then(function (j) {
                if (j && j.ok) {
                    setMsg(pmsg, '密码已修改，请用新密码重新登录…', 'ok');
                    XYL.clearUserToken();
                    window.location.replace('/auth/login');
                } else if (j && j.status !== 401) {
                    setMsg(pmsg, XYL.message(j, '修改失败'), 'err');
                }
            });
        });
    }

    loadAll();
})();
