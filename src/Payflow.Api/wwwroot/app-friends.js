// ==== Payflow — экран «Друзья» (фаза 2+). Зависит от app.js: $, api(),
// currentUserId, renderFriendsCount (если объявлена). Самодостаточный: панель,
// поиск пользователей, запросы, принятие/отклонение/удаление, лимит 200.
// Подключается ПОСЛЕ app.js только вошедшим (data-auth) — см. index.html.

(function () {
    "use strict";

    var FRIENDS_LIMIT = 200;
    var searchTimer = null;

    function el(id) { return document.getElementById(id); }

    function fmtDate(iso) {
        if (!iso) return "";
        var d = new Date(iso);
        return d.toLocaleDateString("ru-RU", { day: "2-digit", month: "short" });
    }

    function escapeHtml(s) {
        return String(s ?? "").replace(/[&<>"']/g, function (c) {
            return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c];
        });
    }

    // ---------- Поиск пользователей (только друзья + члены своих мероприятий) ----------

    function searchUsers(q, cb) {
        if (!q || !q.trim()) { cb([]); return; }
        api("/api/users?q=" + encodeURIComponent(q.trim()), function (ok, data) {
            cb(ok && Array.isArray(data) ? data : []);
        });
    }

    function renderSearchResults(list) {
        var box = el("pfFriendSearchResults");
        if (!box) return;
        if (!list || !list.length) { box.innerHTML = '<div class="pf-empty">Никого не найдено — только друзья и члены ваших мероприятий.</div>'; return; }
        box.innerHTML = list.map(function (u) {
            return '<div class="pf-friend-row"><span class="pf-friend-name">' + escapeHtml(u.displayName || u.userId) + '</span>' +
                '<button class="pf-btn pf-btn-small" data-action="request" data-id="' + u.userId + '">Запрос</button></div>';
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

    // ---------- Списки ----------

    function loadAll(cb) {
        api("/api/friends", function (ok, data) {
            cb(ok ? data : { friends: [], incoming: [], outgoing: [] });
        });
    }

    function renderLists(data) {
        var friends = el("pfFriendsList"), incoming = el("pfIncomingList"), outgoing = el("pfOutgoingList");
        if (friends) friends.innerHTML = (data.friends || []).map(function (f) {
            return '<div class="pf-friend-row"><span class="pf-friend-name">' + escapeHtml(f.displayName || f.userId) + '</span>' +
                '<button class="pf-btn pf-btn-small pf-btn-danger" data-action="remove" data-id="' + f.userId + '">Удалить</button></div>';
        }).join("") || '<div class="pf-empty">Пока нет друзей.</div>';
        if (incoming) incoming.innerHTML = (data.incoming || []).map(function (r) {
            return '<div class="pf-friend-row"><span class="pf-friend-name">' + escapeHtml(r.displayName || r.fromUserId) + '</span>' +
                '<button class="pf-btn pf-btn-small" data-action="accept" data-id="' + r.fromUserId + '">Принять</button>' +
                '<button class="pf-btn pf-btn-small pf-btn-ghost" data-action="decline" data-id="' + r.fromUserId + '">Отклонить</button></div>';
        }).join("") || '<div class="pf-empty">Нет входящих запросов.</div>';
        if (outgoing) outgoing.innerHTML = (data.outgoing || []).map(function (r) {
            return '<div class="pf-friend-row"><span class="pf-friend-name">' + escapeHtml(r.displayName || r.toUserId) + '</span>' +
                '<span class="pf-friend-status">' + (r.status === "pending" ? "ожидает" : r.status) + "</span></div>";
        }).join("") || '<div class="pf-empty">Нет исходящих запросов.</div>';
        updateCount(data);
    }

    function updateCount(data) {
        var n = (data.friends || []).length;
        var c = el("pfFriendsCount");
        if (c) c.textContent = n + "/" + FRIENDS_LIMIT;
        if (typeof renderFriendsCount === "function") renderFriendsCount(n);
    }

    // ---------- Действия ----------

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
            api("/api/friends/" + target + "/" + action, { method: "POST" }, function (ok) {
                if (ok) loadAll(renderLists);
            });
        } else if (action === "remove") {
            if (!window.confirm("Удалить дружбу?")) return;
            api("/api/friends/" + target, { method: "DELETE" }, function (ok) {
                if (ok) loadAll(renderLists);
            });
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