// ==== Payflow — панель «Друзья» (фаза 2+5).
// Зависимости от app.js: api(path, options) — промис, бросает Error с русским
// сообщением сервера; renderFriendsCount(n); window.pfCurrentEventId().
// Разметка (index.html): #friends-panel, #friend-search, #friend-search-results,
// #friends-list, #friends-incoming, #friends-outgoing, #invite-panel (окно
// «Пригласить на мероприятие»: #invite-event-select, #invite-role-select).
// Роли мероприятия на сервере: viewer | editor (нижний регистр, нормализуется).
// Подключается после app.js; кнопка «Друзья» видна только вошедшим.

(function () {
    "use strict";

    var searchTimer = null;
    var invitesTimer = null;

    function $(id) { return document.getElementById(id); }

    function esc(s) {
        return String(s == null ? "" : s).replace(/[&<>"']/g, function (c) {
            return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c];
        });
    }

    function toast(message, isError) {
        var box = $("pfToast");
        if (!box) {
            box = document.createElement("div");
            box.id = "pfToast";
            box.style.cssText = "position:fixed;left:50%;bottom:18px;transform:translateX(-50%);z-index:300;" +
                "padding:8px 14px;border-radius:8px;max-width:80vw;font-size:14px;color:#fff;" +
                "box-shadow:0 2px 8px rgba(0,0,0,.3);";
            document.body.appendChild(box);
        }
        box.textContent = message || "";
        box.style.background = isError ? "#b3261e" : "#1b5e20";
        box.hidden = false;
        clearTimeout(box._hideTimer);
        box._hideTimer = setTimeout(function () { box.hidden = true; }, 3500);
    }

    function authed() {
        return typeof sessionInfo !== "undefined" && sessionInfo && sessionInfo.authenticated;
    }

    function roleLabel(role) { return role === "editor" ? "редактор" : "зритель"; }

    // Ждём, пока app.js получит /api/session (иначе запросы уйдут без кук).
    function whenAuthed(cb) {
        if (authed()) { cb(); return; }
        var tries = 0;
        var timer = setInterval(function () {
            tries += 1;
            if (authed()) { clearInterval(timer); cb(); }
            else if (tries > 20) { clearInterval(timer); }
        }, 500);
    }

    // ---------- Окно «Пригласить на мероприятие» ----------

    function invitePanel() { return $("invite-panel"); }

    function inviteError(text) {
        var err = $("invite-error");
        if (!err) return;
        err.textContent = text || "";
        err.hidden = !text;
    }

    function openInvite(id, name) {
        var panel = invitePanel();
        if (!panel || !id) return;

        panel.dataset.friendId = id;
        panel.dataset.friendName = name || "";

        var friend = $("invite-friend");
        if (friend) friend.textContent = name ? ("Друг: " + name) : "";

        var sel = $("invite-event-select");
        if (sel) {
            sel.innerHTML = '<option value="">--- загрузка мероприятий ---</option>';
            sel.disabled = true;
        }
        inviteError("");

        var backdrop = $("invite-backdrop");
        if (backdrop) backdrop.hidden = false;

        panel.hidden = false;
        requestAnimationFrame(function () { panel.classList.add("is-open"); });

        // Только мероприятия, где у меня есть право редактирования и у друга
        // ещё нет строки участника (иначе добавление дало бы 400 «уже добавлен»).
        api("/api/events/invitable?userId=" + encodeURIComponent(id))
            .then(function (list) {
                var items = Array.isArray(list) ? list : [];
                var html = '<option value="">--- выбор мероприятия ---</option>';
                items.forEach(function (e) {
                    if (!e || !e.id) return;
                    html += '<option value="' + esc(e.id) + '">' + esc(e.name || "Мероприятие") + '</option>';
                });
                if (sel) {
                    sel.innerHTML = html;
                    sel.disabled = items.length === 0;
                }
                if (!items.length) {
                    inviteError("Нет мероприятий, куда можно пригласить: у друга уже есть строка во всех доступных мероприятиях.");
                }
            })
            .catch(function (e) {
                if (sel) {
                    sel.innerHTML = '<option value="">--- мероприятия недоступны ---</option>';
                    sel.disabled = true;
                }
                inviteError(e.message || "Не удалось загрузить мероприятия.");
            });
    }

    function closeInvite() {
        var panel = invitePanel();
        if (!panel) return;
        var backdrop = $("invite-backdrop");
        if (backdrop) backdrop.hidden = true;
        panel.classList.remove("is-open");
        panel.hidden = true;
        delete panel.dataset.friendId;
        delete panel.dataset.friendName;
    }
    // app.js закрывает это окно по Escape и при закрытии панели «Друзья».
    window.pfCloseInvitePanel = closeInvite;

    function submitInvite() {
        var panel = invitePanel();
        if (!panel) return;
        var id = panel.dataset.friendId;
        if (!id) { closeInvite(); return; }

        var sel = $("invite-event-select");
        var evId = sel ? sel.value : "";
        if (!evId) {
            inviteError("Выберите мероприятие.");
            return;
        }

        var roleSel = $("invite-role-select");
        var role = roleSel ? roleSel.value : "viewer";
        var name = panel.dataset.friendName || "";

        // Привязка к аккаунту: друг появляется в списке участников у нас, ему
        // уходит приглашение (viewer|editor). Отклонит — доступ не получит,
        // но в нашем мероприятии останется.
        api("/api/events/" + evId + "/participants", {
            method: "POST",
            body: JSON.stringify({
                name: name,
                paidAmount: 0,
                noShare: false,
                role: "participant",
                userId: id,
                inviteRole: role
            })
        })
            .then(function (res) {
                toast(res && res.invited === false
                    ? "Добавлен в участники (доступ уже есть)"
                    : "Добавлен в участники; приглашение отправлено (" + roleLabel(role) + ")");
                closeInvite();
                loadInvites();
                loadAll();
                if (typeof window.pfReloadParticipants === "function") window.pfReloadParticipants();
            })
            .catch(function (e) {
                inviteError(e.message || "Не удалось добавить участника");
            });
    }

    // ---------- Поиск пользователей (все зарегистрированные; друзья первыми) ----------

    // Все подстановки в innerHTML проходят через esc() (HTML-экранирование),
    // поэтому пользовательские строки не могут внедрить разметку.
    function renderSearch(list) {
        var box = $("friend-search-results");
        if (!box) return;
        var all = Array.isArray(list) ? list : [];

        // Уже добавленные друзья в результатах не нужны: они и так в списке
        // «Друзья» ниже, а кнопка «Запрос» им не нужна.
        var friendIds = {};
        (window.__pfFriendIds || []).forEach(function (id) { friendIds[id] = true; });
        var visible = all.filter(function (u) { return u && !friendIds[u.userId]; });

        if (!visible.length) {
            box.innerHTML = '<div class="friends-empty">' + (all.length
                ? 'Все найденные уже в друзьях.'
                : 'Никого не найдено. Введите имя зарегистрированного пользователя.') + '</div>';
            return;
        }

        box.innerHTML = visible.map(function (u) {
            return '<div class="friends-row"><span class="name">' + esc(u.displayName || u.userId) + '</span>' +
                (u.email ? '<span class="badge">' + esc(u.email) + '</span>' : '') +
                '<button type="button" class="btn small" data-action="request" data-id="' + esc(u.userId) + '">Запрос</button>' +
                '</div>';
        }).join("");
    }

    function doSearch(q) {
        var box = $("friend-search-results");
        if (!box) return;
        if (!q || !q.trim()) { box.innerHTML = ""; return; }
        api("/api/users?q=" + encodeURIComponent(q.trim()))
            .then(function (list) { renderSearch(Array.isArray(list) ? list : []); })
            .catch(function (e) { toast(e.message || "Поиск не удался", true); });
    }

    // ---------- Списки ----------

    function renderFriends(data) {
        data = data || {};
        var friends = data.friends || [];
        window.__pfFriendIds = friends.map(function (f) { return f.otherUserId; });
        // Кэш подсказок имён в поле «Имя» (app.js) устарел — сбросим.
        if (typeof window.pfInvalidateFriendCache === "function") window.pfInvalidateFriendCache();

        var list = $("friends-list");
        if (list) {
            list.innerHTML = friends.map(function (f) {
                var name = f.displayName || f.otherUserId;
                return '<div class="friends-row" data-friend="' + esc(f.otherUserId) + '">' +
                    '<span class="name">' + esc(name) + '</span>' +
                    '<button type="button" class="btn small" data-action="invite-event" data-id="' + esc(f.otherUserId) +
                        '" data-name="' + esc(name) + '">Пригласить на мероприятие</button>' +
                    '<button type="button" class="btn small danger" data-action="remove-friend" data-id="' + esc(f.otherUserId) + '">Удалить</button>' +
                    '</div>';
            }).join("") || '<div class="friends-empty">Пока нет друзей. Найдите человека в поиске выше и отправьте запрос.</div>';
        }

        var incoming = $("friends-incoming");
        if (incoming) {
            incoming.innerHTML = (data.incoming || []).map(function (r) {
                return '<div class="friends-row"><span class="name">' + esc(r.fromDisplayName || r.fromUserId) + '</span>' +
                    '<button type="button" class="btn small" data-action="accept-friend" data-id="' + esc(r.fromUserId) + '">Принять</button>' +
                    '<button type="button" class="btn small" data-action="decline-friend" data-id="' + esc(r.fromUserId) + '">Отклонить</button></div>';
            }).join("") || '<div class="friends-empty">Нет входящих запросов.</div>';
        }

        var outgoing = $("friends-outgoing");
        if (outgoing) {
            outgoing.innerHTML = (data.outgoing || []).map(function (r) {
                return '<div class="friends-row"><span class="name">' + esc(r.toDisplayName || r.toUserId) + '</span>' +
                    '<span class="badge">' + esc(r.status === "pending" ? "ожидает" : r.status) + '</span>' +
                    '<button type="button" class="btn small" data-action="cancel-friend" data-id="' + esc(r.toUserId) + '">Отменить</button></div>';
            }).join("") || '<div class="friends-empty">Нет исходящих запросов.</div>';
        }

        var n = friends.length;
        var count = $("friends-panel-count");
        if (count) count.textContent = n + "/200";
        if (typeof window.renderFriendsCount === "function") window.renderFriendsCount(n);
    }

    function loadAll() {
        return api("/api/friends")
            .then(function (data) { renderFriends(data); })
            .catch(function (e) { toast(e.message || "Не удалось загрузить список друзей", true); });
    }

    // ---------- Приглашения в мероприятия (pending) ----------

    function invitesBox() {
        var panel = $("friends-panel");
        if (!panel) return null;
        var box = $("friends-invites");
        if (!box) {
            box = document.createElement("div");
            box.id = "friends-invites";
            box.className = "friends-section";
            box.innerHTML = '<b>Приглашения в мероприятия</b><div id="friends-invites-list"></div>';
            panel.appendChild(box);
        }
        return $("friends-invites-list");
    }

    function loadInvites() {
        var listEl = invitesBox();
        if (!listEl) return;
        api("/api/events/mine/pending")
            .then(function (inv) {
                var items = Array.isArray(inv) ? inv : (inv && Array.isArray(inv.items) ? inv.items : []);
                if (!items.length) {
                    listEl.innerHTML = '<div class="friends-empty">Нет приглашений.</div>';
                    return;
                }
                listEl.innerHTML = items.map(function (i) {
                    return '<div class="friends-row"><span class="name">' + esc(i.name || "Мероприятие") + '</span>' +
                        '<span class="badge">' + esc(roleLabel(i.role)) + '</span>' +
                        '<button type="button" class="btn small" data-action="invite-accept" data-event-id="' + esc(i.id) + '">Принять</button>' +
                        '<button type="button" class="btn small" data-action="invite-decline" data-event-id="' + esc(i.id) + '">Отклонить</button></div>';
                }).join("");
            })
            .catch(function (e) {
                listEl.innerHTML = '<div class="friends-empty">' + esc(e.message || "Не удалось загрузить приглашения.") + '</div>';
            });
    }

    // ---------- Действия (делегирование на панель) ----------

    function actionHandler(e) {
        var btn = e.target && e.target.closest ? e.target.closest("[data-action]") : null;
        if (!btn) return;
        var action = btn.getAttribute("data-action");
        var id = btn.getAttribute("data-id");
        var eventId = btn.getAttribute("data-event-id");
        var row = btn.closest(".friends-row");

        if (action === "request") {
            if (!id) return;
            api("/api/friends/request", { method: "POST", body: JSON.stringify({ toUserId: id }) })
                .then(function () { toast("Запрос отправлен"); loadAll(); })
                .catch(function (e) { toast(e.message || "Не удалось отправить запрос", true); });
            return;
        }

        if (action === "accept-friend" || action === "decline-friend") {
            if (!id) return;
            var path = "/api/friends/" + id + "/" + (action === "accept-friend" ? "accept" : "decline");
            api(path, { method: "POST" })
                .then(function () { toast(action === "accept-friend" ? "Дружба принята" : "Запрос отклонён"); loadAll(); })
                .catch(function (e) { toast(e.message || "Не удалось обработать запрос", true); });
            return;
        }

        if (action === "cancel-friend") {
            if (!id) return;
            if (!window.confirm("Отменить запрос дружбы?")) return;
            api("/api/friends/request/" + id, { method: "DELETE" })
                .then(function () { toast("Запрос отменён"); loadAll(); })
                .catch(function (e) { toast(e.message || "Не удалось отменить запрос", true); });
            return;
        }

        if (action === "remove-friend") {
            if (!id) return;
            if (!window.confirm("Удалить из друзей?")) return;
            api("/api/friends/" + id, { method: "DELETE" })
                .then(function () { toast("Удалено"); loadAll(); })
                .catch(function (e) { toast(e.message || "Не удалось удалить", true); });
            return;
        }

        if (action === "invite-event") {
            if (!id) return;
            var nameAttr = btn.getAttribute("data-name");
            var nameEl = row ? row.querySelector(".name") : null;
            var name = (nameAttr || (nameEl ? nameEl.textContent : "") || "").trim();
            openInvite(id, name);
            return;
        }

        if (action === "invite-accept" || action === "invite-decline") {
            if (!eventId) return;
            var sharePath = "/api/events/" + eventId + "/share/" + (action === "invite-accept" ? "accept" : "decline");
            api(sharePath, { method: "POST" })
                .then(function () {
                    toast(action === "invite-accept" ? "Приглашение принято" : "Приглашение отклонено");
                    loadInvites();
                    loadAll();
                })
                .catch(function (e) { toast(e.message || "Не удалось обработать приглашение", true); });
        }
    }

    // ---------- Инициализация ----------

    function init() {
        var input = $("friend-search");
        if (input) {
            input.addEventListener("input", function () {
                clearTimeout(searchTimer);
                var q = input.value;
                searchTimer = setTimeout(function () { doSearch(q); }, 300);
            });
        }
        var panel = $("friends-panel");
        if (panel) panel.addEventListener("click", actionHandler);

        var invite = invitePanel();
        if (invite) {
            var inviteBackdrop = $("invite-backdrop");
            if (inviteBackdrop) inviteBackdrop.addEventListener("click", closeInvite);
            $("invite-close").addEventListener("click", closeInvite);
            $("invite-cancel").addEventListener("click", closeInvite);
            $("invite-submit").addEventListener("click", submitInvite);
        }

        whenAuthed(function () {
            loadAll();
            loadInvites();
            if (!invitesTimer) invitesTimer = setInterval(loadInvites, 30000);
        });
    }

    window.PayflowFriends = {
        open: function () {
            whenAuthed(function () {
                loadAll();
                loadInvites();
            });
        },
        close: function () {
            var box = $("friend-search-results");
            if (box) box.innerHTML = "";
            closeInvite();
        },
        init: init
    };

    if (document.readyState === "loading") {
        document.addEventListener("DOMContentLoaded", init);
    } else {
        init();
    }
})();