// ==== Payflow — экран «Друзья» (фаза 2+). Зависит от app.js: $, api(),
// currentUserId, renderFriendsCount (если объявлена).
// Самодостаточный: панель, поиск пользователей, запросы, принятие/отклонение/удаление,
// «+участник» (из друга в участники мероприятия), лимит 200.
// Подключается ПОСЛЕ app.js только вошедшим (data-auth) — см. index.html.

(function () {
    "use strict";

    var FRIENDS_LIMIT = 200;
    var searchTimer = null;

    function el(id) { return document.getElementById(id); }

    function escapeHtml(s) {
        return String(s ?? "").replace(/[&<>"']/g, function (c) {
            return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c];
        });
    }

    // ---------- Поиск пользователей (все зарегистрированные; друзья первыми) ----------

    function searchUsers(q, cb) {
        if (!q || !q.trim()) { cb([]); return; }
        api("/api/users?q=" + encodeURIComponent(q.trim()), function (ok, data) {
            cb(ok && Array.isArray(data) ? data : []);
        });
    }

    function friendIdsOf(data) {
        var set = {};
        (data.friends || []).forEach(function (f) { if (f && f.userId) set[f.userId] = true; });
        return set;
    }

    function renderSearchResults(list) {
        var box = el("pfFriendSearchResults");
        if (!box) return;
        if (!list || !list.length) { box.innerHTML = '<div class="pf-empty">Никого не найдено — все зарегистрированные пользователи, друзья выше в панели.</div>'; return; }
        box.innerHTML = list.map(function (u) {
            return '<div class="pf-friend-row" data-user-id="' + escapeHtml(u.userId) + '"><span class="pf-friend-name">' +
                escapeHtml(u.displayName || u.userId) + '</span>' +
                '<button class="pf-btn pf-btn-small" data-action="request" data-id="' + escapeHtml(u.userId) + '">Запрос</button></div>';
        }).join("");
    }

    function attachSearch() {
        var input = el("pfFriendSearchInput");
        if (!input) return;
        input.addEventListener("input", function () {
            clearTimeout(searchTimer);
            var q = input.value;
            searchTimer = setTimeout(function () { searchUsers(q, renderSearchResults); }, 300);
        });
    }

    // ---------- Мероприятия владельца (кэш для «+участник») ----------

    function loadOwnEventsOnce(cb) {
        if (!window.__pfOwnEventsLoaded) {
            window.__pfOwnEventsLoaded = true;
            api("/api/events", function (ok, evData) {
                var items = (ok && evData && Array.isArray(evData.items)) ? evData.items : (Array.isArray(evData) ? evData : []);
                window.__pfOwnEvents = items;
                if (cb) cb(items);
            });
        } else { if (cb) cb(window.__pfOwnEvents || []); }
    }

    function currentEventId() {
        return (typeof window.pfCurrentEventId === "function") ? window.pfCurrentEventId() : null;
    }

    // ---------- Списки ----------

    function loadAll(cb) {
        loadOwnEventsOnce(function () {
            api("/api/friends", function (ok, data) {
                cb(ok ? data : { friends: [], incoming: [], outgoing: [] });
            });
        });
    }

    function friendPickerHtml(userId) {
        return '<select class="pf-ev-select"><option value="">— мероприятие —</option></select>' +
            '<select class="pf-ev-role" data-fid="' + escapeHtml(userId) + '">' +
            '<option value="Viewer">зритель</option><option value="Editor">редактор</option><option value="Owner">владелец</option></select>' +
            '<button class="pf-btn pf-btn-small" data-action="add-ev" data-id="' + escapeHtml(userId) + '">+участник</button>';
    }

    function renderLists(data) {
        var friends = el("pfFriendsList"), incoming = el("pfIncomingList"), outgoing = el("pfOutgoingList");
        if (friends) {
            var ids = friendIdsOf(data);
            friends.innerHTML = (data.friends || []).map(function (f) {
                return '<div class="pf-friend-row" data-fid="' + escapeHtml(f.userId) + '"><span class="pf-friend-name">' +
                    escapeHtml(f.displayName || f.userId) + '</span>' +
                    friendPickerHtml(f.userId) +
                    '<button class="pf-btn pf-btn-small pf-btn-danger" data-action="remove" data-id="' + escapeHtml(f.userId) + '">Удалить</button></div>';
            }).join("") || '<div class="pf-empty">Пока нет друзей. Ищите по имени или email — друзья первыми в результатах.</div>';
        }
        if (incoming) incoming.innerHTML = (data.incoming || []).map(function (r) {
            return '<div class="pf-friend-row"><span class="pf-friend-name">' + escapeHtml(r.displayName || r.fromUserId) + '</span>' +
                '<button class="pf-btn pf-btn-small" data-action="accept" data-id="' + escapeHtml(r.fromUserId) + '">Принять</button>' +
                '<button class="pf-btn pf-btn-small pf-btn-ghost" data-action="decline" data-id="' + escapeHtml(r.fromUserId) + '">Отклонить</button></div>';
        }).join("") || '<div class="pf-empty">Нет входящих запросов.</div>';
        if (outgoing) outgoing.innerHTML = (data.outgoing || []).map(function (r) {
            return '<div class="pf-friend-row"><span class="pf-friend-name">' + escapeHtml(r.displayName || r.toUserId) + '</span>' +
                '<span class="pf-friend-status">' + (r.status === "pending" ? "ожидает" : r.status) + "</span></div>";
        }).join("") || '<div class="pf-empty">Нет исходящих запросов.</div>';
        updateCount(data);
        wirePickers();
    }

    function updateCount(data) {
        var n = (data.friends || []).length;
        var c = el("pfFriendsCount");
        if (c) c.textContent = n + "/" + FRIENDS_LIMIT;
        if (typeof renderFriendsCount === "function") renderFriendsCount(n);
    }

    function wirePickers() {
        var evs = window.__pfOwnEvents || [];
        var cur = currentEventId();
        document.querySelectorAll(".pf-ev-select").forEach(function (sel) {
            sel.innerHTML = '<option value="">— мероприятие —</option>';
            evs.forEach(function (e) { if (e && e.id) { sel.add(new Option(e.name || "Мероприятие", e.id)); } });
            if (cur) { var hit = Array.prototype.slice.call(sel.options).some(function (o) { return o.value === cur; }); if (hit) sel.value = cur; }
        });
    }

    function addEvParticipant(userId) {
        var row = document.querySelector('.pf-friend-row[data-fid="' + userId + '"]');
        var sel = row ? row.querySelector(".pf-ev-select") : null;
        var evId = sel ? sel.value : "";
        if (!evId) { toast("Сначала выберите мероприятие в списке рядом с другом", true); return; }
        var role = (row && row.querySelector(".pf-ev-role")) ? row.querySelector(".pf-ev-role").value : "Viewer";
        api("/api/events/" + evId + "/members", { method: "POST", body: JSON.stringify({ userId: userId, role: role }) }, function (ok, body) {
            if (ok) { toast((body && body.displayName ? body.displayName : "Друг") + " — участник мероприятия (" + role + ")"); }
            else { toast("Не удалось: " + (body && body.message ? body.message : "нет прав"), true); }
        }, "POST", JSON.stringify({ userId: userId }));
    }

    // ---------- Действия (делегирование) ----------

    function actionHandler(e) {
        var btn = e.target.closest("[data-action]");
        if (!btn || !currentUserId) return;
        var action = btn.getAttribute("data-action"), id = btn.getAttribute("data-id");
        if (!id) return;
        var target = id;
        if (action === "request") {
            api("/api/friends/request", { method: "POST", body: JSON.stringify({ toUserId: target }) }, function (ok) {
                if (ok) { btn.textContent = "Отправлен"; btn.disabled = true; loadAll(renderLists); }
            });
        } else if (action === "accept" || action === "decline") {
            api("/api/friends/" + target + "/" + action, { method: "POST" }, function (ok) { if (ok) loadAll(renderLists); });
        } else if (action === "add-ev") {
            addEvParticipant(target);
        } else if (action === "remove") {
            if (!window.confirm("Удалить дружбу?")) return;
            api("/api/friends/" + target, { method: "DELETE" }, function (ok) { if (ok) loadAll(renderLists); });
        }
    }

    function bindPanel() {
        var root = el("pfFriendsPanel");
        if (root) root.addEventListener("click", actionHandler);
    }

    // ---------- Публичный API ----------

    window.PayflowFriends = {
        open: function () {
            var panel = el("pfFriendsPanel");
            if (panel) panel.classList.remove("pf-hidden");
            loadAll(renderLists);
        },
        close: function () {
            var panel = el("pfFriendsPanel");
            if (panel) panel.classList.add("pf-hidden");
        },
        init: function () {
            attachSearch();
            bindPanel();
            loadAll(renderLists);
        }
    };

    if (document.readyState === "loading") {
        document.addEventListener("DOMContentLoaded", function () { window.PayflowFriends.init(); });
    } else {
        window.PayflowFriends.init();
    }
})();

// ---- Приглашения в мероприятия (фаза 5 pending) — самодостаточный блок поверх панели «Друзья» ----
(function () {
    "use strict";
    function el(id) { return document.getElementById(id); }
    function esc(s) { return String(s || "").replace(/[&<>"']/g, function (c) { return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]; }); }
    function toast(msg, err) { if (window.toast) window.toast(msg, err); }
    function loadInvites() {
        var panel = el("pfFriendsPanel");
        if (!panel) return;
        window.api("/api/events/mine/pending", function (ok, inv) {
            var items = [];
            if (ok && inv) { if (Array.isArray(inv)) items = inv; else if (inv.items) items = inv.items; }
            if (!items || !items.length) { var oldBox = el("pfInvitesList"); if (oldBox) oldBox.remove(); return; }
            var box = el("pfInvitesList");
            if (!box) {
                box = document.createElement("div");
                box.id = "pfInvitesList";
                box.className = "pf-panel pf-invites";
                var h = document.createElement("div"); h.className = "pf-panel-title"; h.textContent = "Приглашения в мероприятия";
                box.appendChild(h);
                var body = document.createElement("div"); body.className = "pf-invites-body"; body.id = "pfInvitesBody";
                box.appendChild(body);
                panel.appendChild(box);
            }
            var body = el("pfInvitesBody");
            body.innerHTML = (items || []).map(function (i) {
                var id = i && i.id ? i.id : "";
                return '<div class="pf-invite-row" data-event-id="' + esc(id) + '">' +
                    '<span class="pf-invite-name">' + (i && i.name ? esc(i.name) : "Мероприятие") + '</span>' +
                    '<span class="pf-invite-role">' + (i && i.role ? esc(i.role) : "") + '</span>' +
                    '<button class="pf-btn pf-btn-small" data-action="invite-accept" data-event-id="' + esc(id) + '">Принять</button>' +
                    '<button class="pf-btn pf-btn-small pf-btn-ghost" data-action="invite-decline" data-event-id="' + esc(id) + '">Отклонить</button></div>';
            }).join("") || '<div class="pf-empty">Нет приглашений в мероприятия.</div>';
        });
    }
    function inviteAction(action, eventId) {
        if (!eventId) { toast("Приглашение без события", true); return; }
        window.api("/api/events/" + eventId + "/share/" + action, { method: "POST" }, function (ok, body) {
            if (ok) { toast(action === "accept" ? "Приглашение принято" : "Приглашение отклонено"); loadInvites(); window.PayflowFriends && window.PayflowFriends.open && window.PayflowFriends.open(); }
            else { toast("Не удалось: " + (body && body.message ? body.message : "ошибка"), true); }
        });
    }
    document.addEventListener("click", function (e) {
        var btn = e.target && e.target.closest ? e.target.closest("[data-action]") : null;
        if (!btn) return;
        var action = btn.getAttribute("data-action");
        if (action === "invite-accept" || action === "invite-decline") {
            inviteAction(action, btn.getAttribute("data-event-id"));
        }
    });
    function init() {
        loadInvites();
        setInterval(loadInvites, 30000);
    }
    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", init); else init();
})();
