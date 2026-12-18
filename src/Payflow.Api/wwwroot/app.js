"use strict";

// ---------- Вспомогательные ----------

const $ = (sel) => document.querySelector(sel);

function fmtRub(n) {
    return Number(n).toLocaleString("ru-RU") + " ₽";
}

function show(el, text) {
    el.hidden = !text;
    // Пустой текст очищаем: иначе в DOM остаётся старая подсказка
    // (элемент скрыт, но текст «висит» и всплывает при следующей показе).
    el.textContent = text || "";
}

// Обёртка над fetch: разбирает JSON, при ошибке сервера — бросает
// с его русским сообщением. Сервер отдаёт текст ошибки то в поле "error"
// (глобальный обработчик исключений), то в "message" (инлайн-ответы
// эндпоинтов) — читаем оба, иначе пользователь видит «Ошибка 400».
async function api(path, options = {}) {
    const resp = await fetch(path, {
        headers: { "Content-Type": "application/json" },
        ...options,
    });

    let body = null;
    const text = await resp.text();
    if (text) {
        try { body = JSON.parse(text); } catch { body = { error: text }; }
    }

    if (!resp.ok) {
        const msg = (body && (body.error || body.message)) || `Ошибка ${resp.status}`;
        throw new Error(msg);
    }
    return body;
}

// Клиентская валидация — зеркало серверной. Сервер в любом случае перепроверяет.
const MAX_AMOUNT = 999_999_999;
const MAX_NAME = 100;

function validateName(name) {
    const n = (name || "").trim();
    if (n.length < 1 || n.length > MAX_NAME) {
        return `Введите имя (от 1 до ${MAX_NAME} символов).`;
    }
    return null;
}

function validateAmount(raw) {
    if (raw === "" || raw === null || raw === undefined) {
        return "Введите сумму.";
    }
    const n = Number(raw);
    if (!Number.isInteger(n)) return "Сумма должна быть целым числом рублей.";
    if (n < 0) return "Сумма не может быть отрицательной.";
    if (n > MAX_AMOUNT) return `Сумма не может превышать ${fmtRub(MAX_AMOUNT)}.`;
    return null;
}

function validateEventName(name) {
    const n = (name || "").trim();
    if (n.length > MAX_NAME) {
        return `Название слишком длинное: максимум ${MAX_NAME} символов.`;
    }
    return null; // пустое название допустимо: сервер поставит «Мероприятие»
}

function newLocalId() {
    if (window.crypto && typeof crypto.randomUUID === "function") {
        return crypto.randomUUID();
    }
    return "id-" + Date.now().toString(36) + "-" + Math.random().toString(36).slice(2);
}

// ---------- Режим хранения данных и мероприятия ----------
//
// "local"  — пользователь НЕ авторизован: все мероприятия (участники и
//            настройки каждого) хранятся в localStorage браузера. Сервер
//            используется как расчётный движок: POST /api/split принимает
//            явный список участников и ничего не сохраняет.
//
// "server" — пользователь авторизован: мероприятия живут в базе на сервере,
//            CRUD идёт через /api/events/.... При авторизации локальный
//            снапшот переносится: POST /api/sync (сервер ДОБАВЛЯЕТ
//            мероприятия снапшота в профиль; существующие не удаляются).
//
// У пользователя может быть несколько мероприятий; активное выбирается
// в панели «Мероприятие». Все данные активного мероприятия (участники,
// настройки, расчёт) относятся только к нему.

let dataMode = "local";
let sessionInfo = { authenticated: false, mode: "local", userId: null, userName: null, authConfigured: false };

const LS_KEY = "payflow.local.v2";
const LS_KEY_LEGACY = "payflow.local.v1";

// Состояние (оба режима):
let events = [];            // мероприятия (локальные или серверные, без участников)
let currentEventId = null;  // id активного мероприятия
let participants = [];      // участники активного мероприятия
let maxParticipants = 100;
// Кто есть кто в списке участников: id автора мероприятия и мой id.
// Приходят с ответом /participants — поэтому «вы» видит свою строку любой ролью.
let eventOwnerUserId = null;
let myUserIdFromServer = null;
// Можно ли менять состав: false у зрителя (сервер отдаёт canEdit в /api/events/{id}).
let eventCanEdit = true;

function defaultLocalEvent(name) {
    const now = new Date().toISOString();
    return {
        id: newLocalId(),
        name: name || "Совместные расходы",
        createdAt: now,
        updatedAt: now,
        participants: [],
        settings: { roundingMode: "up1" },
    };
}

// Чтение локального состояния из localStorage.
// Поддерживается миграция из схемы v1 (одна коллекция участников) в v2
// (список мероприятий): v1-данные превращаются в одно мероприятие.
function readLocalState() {
    const fresh = defaultLocalState();

    try {
        const raw = localStorage.getItem(LS_KEY);
        if (raw) {
            const data = JSON.parse(raw);
            if (data && Array.isArray(data.events)) {
                const out = [];
                for (const ev of data.events) {
                    if (!ev || typeof ev !== "object") continue;
                    const parts = Array.isArray(ev.participants)
                        ? ev.participants
                            .filter(p => p && typeof p === "object")
                            .map(p => ({
                                id: (typeof p.id === "string" && p.id) || newLocalId(),
                                name: String(p.name ?? ""),
                                paidAmount: Number.isFinite(p.paidAmount) ? Number(p.paidAmount) : 0,
                                noShare: Boolean(p.noShare),
                            }))
                        : [];
                    out.push({
                        id: (typeof ev.id === "string" && ev.id) || newLocalId(),
                        name: String(ev.name ?? "Мероприятие"),
                        createdAt: typeof ev.createdAt === "string" ? ev.createdAt : new Date().toISOString(),
                        updatedAt: typeof ev.updatedAt === "string" ? ev.updatedAt : new Date().toISOString(),
                        participants: parts,
                        settings: {
                            roundingMode: (ev.settings && typeof ev.settings.roundingMode === "string")
                                ? ev.settings.roundingMode : "up1",
                        },
                        defaultParticipantRole: (typeof ev.defaultParticipantRole === "string" && ev.defaultParticipantRole)
                            ? ev.defaultParticipantRole : "participant",
                    });
                }
                if (out.length > 0) {
                    const current = (typeof data.currentEventId === "string" && out.find(e => e.id === data.currentEventId))
                        ? data.currentEventId : out[0].id;
                    return { events: out, currentEventId: current };
                }
            }
        }

        // Миграция из схемы v1 (до введения нескольких мероприятий).
        const legacy = localStorage.getItem(LS_KEY_LEGACY);
        if (legacy) {
            const data = JSON.parse(legacy);
            const ev = defaultLocalEvent("Совместные расходы");
            if (Array.isArray(data.participants)) {
                ev.participants = data.participants
                    .filter(p => p && typeof p === "object")
                    .map(p => ({
                        id: (typeof p.id === "string" && p.id) || newLocalId(),
                        name: String(p.name ?? ""),
                        paidAmount: Number.isFinite(p.paidAmount) ? Number(p.paidAmount) : 0,
                        noShare: Boolean(p.noShare),
                    }));
            }
            if (data.settings && typeof data.settings.roundingMode === "string") {
                ev.settings.roundingMode = data.settings.roundingMode;
            }
            return { events: [ev], currentEventId: ev.id };
        }
    } catch {
        // повреждённый JSON — начинаем с чистого состояния
    }

    return fresh;
}

function defaultLocalState() {
    const ev = defaultLocalEvent("Совместные расходы");
    return { events: [ev], currentEventId: ev.id };
}

function hasLocalState() {
    return localStorage.getItem(LS_KEY) !== null || localStorage.getItem(LS_KEY_LEGACY) !== null;
}

// Запись локального состояния. Клиентские id участников намеренно НЕ
// участвуют в снапшоте синхронизации: идентификатор на сервере
// присваивается при переносе.
function writeLocalState() {
    const state = {
        version: 2,
        events: events.map(ev => ({
            id: ev.id,
            name: ev.name,
            createdAt: ev.createdAt,
            updatedAt: ev.updatedAt,
            participants: ev.participants.map(p => ({
                name: p.name,
                paidAmount: p.paidAmount,
                noShare: p.noShare,
            })),
            settings: { roundingMode: ev.settings.roundingMode },
        })),
        currentEventId,
    };
    localStorage.setItem(LS_KEY, JSON.stringify(state));
    // старая схема больше не нужна
    localStorage.removeItem(LS_KEY_LEGACY);
}

function touchEvent(ev) {
    ev.updatedAt = new Date().toISOString();
}

function getEvent(id) {
    return events.find(e => e.id === id) || null;
}

function getCurrentEvent() {
    return getEvent(currentEventId) || events[0] || null;
}

// ---------- Мероприятия: создание/переименование/удаление ----------

function renderEventSelect() {
    const sel = $("#event-select");
    sel.innerHTML = "";
    for (const ev of events) {
        const opt = document.createElement("option");
        opt.value = ev.id;
        // Различие: я автор мероприятия или приглашённый участник.
        const role = ev.myRole || null;
        opt.textContent = role === "owner" ? `${ev.name} — автор`
            : (role ? `${ev.name} — участник` : ev.name);
        sel.appendChild(opt);
    }
    if (currentEventId && getEvent(currentEventId)) {
        sel.value = currentEventId;
    }
    updateEventActions();
}

// Кнопки имени/удаления имеют смысл только для автора: у мероприятия,
// где я приглашённый участник, сервер ответит 404, поэтому кнопки скрываем
// и объясняем, что доступно вместо них.
// В локальном режиме аккаунта нет — все мероприятия «мои».
function updateEventActions() {
    const ev = getCurrentEvent();
    const role = ev ? (ev.myRole || null) : null;
    const isOwner = role === null || role === "owner";

    $("#event-rename-btn").hidden = !isOwner;
    $("#event-delete-btn").hidden = !isOwner;

    if (isOwner) {
        show($("#event-role-hint"), "");
        return;
    }
    // Редактор меняет состав, зритель — только смотрит: текст разный.
    show($("#event-role-hint"), eventCanEdit
        ? "Вы участник мероприятия: состав можно менять, переименование и удаление — только автору."
        : "Мероприятие, где вы участник: только просмотр. Переименование и удаление доступны автору.");
}

async function listEventsServer() {
    events = await api("/api/events");
    if (!Array.isArray(events)) events = [];
    if (events.length === 0) {
        // у нового пользователя мероприятие создаётся при входе; если его
        // нет (например, данные пришли до создания) — создаём явно
        const created = await api("/api/events", {
            method: "POST",
            body: JSON.stringify({ name: "Совместные расходы" }),
        });
        events = [created];
    }
    if (!getEvent(currentEventId)) {
        currentEventId = events[0].id;
    }
}

async function createEvent(name) {
    const trimmed = (name || "").trim();
    if (dataMode === "local") {
        const ev = defaultLocalEvent(trimmed || "Мероприятие");
        if (!trimmed) ev.name = "Мероприятие";
        ev.createdAt = ev.updatedAt = new Date().toISOString();
        events.push(ev);
        currentEventId = ev.id;
        writeLocalState();
        return;
    }
    const created = await api("/api/events", {
        method: "POST",
        body: JSON.stringify({ name: trimmed || null }),
    });
    events.push(created);
    currentEventId = created.id;
}

async function renameEvent(id, name) {
    const trimmed = (name || "").trim();
    if (dataMode === "local") {
        const ev = getEvent(id);
        if (!ev) return;
        ev.name = trimmed || "Мероприятие";
        touchEvent(ev);
        writeLocalState();
        return;
    }
    const updated = await api(`/api/events/${id}`, {
        method: "PATCH",
        body: JSON.stringify({ name: trimmed || null }),
    });
    const idx = events.findIndex(e => e.id === id);
    if (idx !== -1) events[idx] = updated;
}

async function deleteEvent(id) {
    const ev = getEvent(id);
    if (!ev) return;
    if (!window.confirm(`Удалить мероприятие «${ev.name}» вместе с его участниками?` +
        (events.length === 1 ? " Будет создано новое пустое мероприятие." : ""))) {
        return;
    }
    if (dataMode === "local") {
        events = events.filter(e => e.id !== id);
        if (events.length === 0) {
            events.push(defaultLocalEvent("Мероприятие"));
        }
        if (currentEventId === id) {
            currentEventId = events[0].id;
        }
        writeLocalState();
        return;
    }
    await api(`/api/events/${id}`, { method: "DELETE" });
    events = events.filter(e => e.id !== id);
    if (events.length === 0) {
        const created = await api("/api/events", {
            method: "POST",
            body: JSON.stringify({ name: "Мероприятие" }),
        });
        events.push(created);
    }
    if (currentEventId === id) {
        currentEventId = events[0].id;
    }
}

// Название мероприятия задаётся в модальном окне: оно открывается только
// по «Новое»/«Переименовать», поэтому поле имени не выглядит доступным,
// когда действия нет (инлайн-строка убрана совсем).
let eventNameAction = null; // "create" | "rename" | null
let eventNameTargetId = null;

function openEventNameModal(action, targetId, preset) {
    eventNameAction = action;
    eventNameTargetId = targetId || null;
    const input = $("#event-modal-input");
    input.value = preset || "";
    $("#event-modal-title").textContent = action === "rename"
        ? "Переименовать мероприятие"
        : "Новое мероприятие";
    $("#event-modal-submit").textContent = action === "rename" ? "Сохранить" : "Создать";
    show($("#event-modal-error"), "");
    $("#event-modal-backdrop").hidden = false;
    $("#event-modal").hidden = false;
    input.focus();
    // При переименовании старое название выбрано целиком: новый текст
    // просто заменяет его, не смешиваясь со старым.
    input.select();
}

function closeEventNameModal() {
    eventNameAction = null;
    eventNameTargetId = null;
    $("#event-modal").hidden = true;
    $("#event-modal-backdrop").hidden = true;
    // Поле чистим: чтобы при следующем открытии не оставался текст
    // от прошлой операции (заводило в заблуждение).
    $("#event-modal-input").value = "";
    show($("#event-modal-error"), "");
}

// ---------- Помощь (текст приходит с сервера) ----------

// Текст помощи не зашит в JS: GET /api/help. Правка текста на сервере
// (help.txt рядом с базой) видна сразу — без разворота фронта и ?v=.
function openHelpModal() {
    const modal = $("#help-modal");
    const backdrop = $("#help-modal-backdrop");
    const text = $("#help-text");
    if (!modal || !backdrop) return;

    if (text) text.textContent = "Загрузка…";
    backdrop.hidden = false;
    modal.hidden = false;

    api("/api/help")
        .then((data) => {
            if (text) text.textContent = (data && data.text) ? data.text : "Текст помощи пуст.";
        })
        .catch(() => {
            if (text) text.textContent = "Не удалось загрузить помощь.";
        });
}

function closeHelpModal() {
    const modal = $("#help-modal");
    const backdrop = $("#help-modal-backdrop");
    if (modal) modal.hidden = true;
    if (backdrop) backdrop.hidden = true;
}

const helpBtn = $("#help-btn");
if (helpBtn) helpBtn.addEventListener("click", openHelpModal);
const helpClose = $("#help-close");
if (helpClose) helpClose.addEventListener("click", closeHelpModal);
const helpBackdrop = $("#help-modal-backdrop");
if (helpBackdrop) helpBackdrop.addEventListener("click", closeHelpModal);

// ---------- Предупреждение о cookie ----------

// Показывается один раз: отметка в localStorage. В приватном режиме
// localStorage может быть недоступен — тогда показываем при каждом открытии.
const COOKIE_BAR_KEY = "***";

function initCookieBar() {
    const bar = $("#cookie-bar");
    if (!bar) return;

    let seen = false;
    try { seen = localStorage.getItem(COOKIE_BAR_KEY) === "1"; } catch { seen = false; }
    if (seen) return;

    bar.hidden = false;

    const ok = $("#cookie-ok");
    if (ok) ok.addEventListener("click", () => {
        bar.hidden = true;
        try { localStorage.setItem(COOKIE_BAR_KEY, "1"); } catch { /* приватный режим */ }
    });

    const more = $("#cookie-more");
    if (more) more.addEventListener("click", openHelpModal);
}

initCookieBar();

async function switchEvent(id) {
    if (id === currentEventId) return;
    // окно названия закрываем: оно привязано к предыдущему мероприятию,
    // иначе «Переименовать» выглядит доступным, хотя цель уже другая.
    closeEventNameModal();
    currentEventId = id;
    if (dataMode === "local") writeLocalState();
    await loadCurrentEventData();
    // Результат пересчитываем сразу, чтобы форма не оставалась
    // от предыдущего мероприятия.
    await refreshCalculation();
}

// ---------- Участники активного мероприятия ----------

function setCounter() {
    $("#counter").textContent = `${participants.length} / ${maxParticipants}`;
    const atLimit = participants.length >= maxParticipants;
    $("#add-btn").disabled = atLimit;
    $("#add-name").disabled = atLimit;
    $("#add-amount").disabled = atLimit;
    $("#add-noshare").disabled = atLimit;
    const selfBtn = $("#add-self-btn");
    if (selfBtn) selfBtn.disabled = atLimit;
    show($("#limit-hint"), atLimit ? `Достигнут лимит: ${maxParticipants} участников.` : "");
}

// «Добавить себя» нужна только если меня ещё нет в списке: после добавления
// (а автор теперь добавляется автоматически при создании мероприятия)
// кнопка бессмысленна — своя строку можно изменить или удалить.
function updateSelfButton() {
    const selfBtn = $("#add-self-btn");
    if (!selfBtn) return;
    const me = sessionInfo && sessionInfo.authenticated ? sessionInfo.userId : null;
    if (!me) {
        selfBtn.hidden = true;
        return;
    }
    const alreadyIn = participants.some(p => p.userId && p.userId.toLowerCase() === me.toLowerCase());
    selfBtn.hidden = alreadyIn;
}

function renderList() {
    const ul = $("#list");
    ul.innerHTML = "";
    updateEditAvailability();
    updateSelfButton();

    for (const p of participants) {
        const li = document.createElement("li");
        li.className = "participant";
        li.dataset.id = p.id;

        const name = document.createElement("span");
        name.className = "name";
        name.textContent = p.name;

        const amount = document.createElement("span");
        amount.className = "amount";
        amount.textContent = fmtRub(p.paidAmount);

        if (p.noShare) {
            const flag = document.createElement("span");
            flag.className = "flag";
            flag.textContent = "!";
            flag.title = "Не скидывается";
            li.appendChild(flag);
        }

        // Кто в списке: «вы» — своя строка (видна каждому зрителю/гостю),
        // «автор» — создатель мероприятия, «друг» — привязанный участник.
        const isMe = !!p.userId && !!myUserIdFromServer && p.userId === myUserIdFromServer;
        const isOwner = !!p.userId && !!eventOwnerUserId && p.userId === eventOwnerUserId;

        if (isMe) {
            li.classList.add("is-me");
            const me = document.createElement("span");
            me.className = "badge me";
            me.textContent = "вы";
            me.title = "Это вы в списке участников";
            li.appendChild(me);
        }
        if (isOwner) {
            const owner = document.createElement("span");
            owner.className = "badge owner";
            owner.textContent = "автор";
            owner.title = "Автор мероприятия (создал его)";
            li.appendChild(owner);
        }
        if (p.userId && !isMe && !isOwner) {
            const link = document.createElement("span");
            link.className = "badge linked";
            link.textContent = "друг";
            link.title = "Привязан к аккаунту: это ваш друг в списке участников";
            li.appendChild(link);
        }

        const actions = document.createElement("span");
        actions.className = "actions";

        if (eventCanEdit) {
            const editBtn = document.createElement("button");
            editBtn.className = "btn small";
            editBtn.textContent = "Изменить";
            editBtn.addEventListener("click", () => renderEditForm(li, p));

            const delBtn = document.createElement("button");
            delBtn.className = "btn small danger";
            delBtn.textContent = "Удалить";
            delBtn.addEventListener("click", () => removeParticipant(p.id));

            actions.append(editBtn, delBtn);
        }
        li.append(name, amount, actions);
        ul.appendChild(li);
    }

    setCounter();
}

function renderEditForm(li, p) {
    li.innerHTML = "";
    li.classList.add("editing");

    const nameInput = document.createElement("input");
    nameInput.type = "text";
    nameInput.maxLength = MAX_NAME;
    nameInput.value = p.name;
    nameInput.className = "edit-input edit-name";
    nameInput.setAttribute("aria-label", "Имя участника");

    const amountInput = document.createElement("input");
    amountInput.type = "number";
    amountInput.min = "0";
    amountInput.max = String(MAX_AMOUNT);
    amountInput.step = "1";
    amountInput.value = String(p.paidAmount);
    amountInput.className = "edit-input edit-amount";
    amountInput.setAttribute("aria-label", "Внёс, ₽");

    // Чекбокс и подпись — один <label> на отдельной строке: раньше галочка
    // и текст были соседями в flex-строке и при переносе разъезжались.
    const noshareLabel = document.createElement("label");
    noshareLabel.className = "edit-noshare";
    const noshare = document.createElement("input");
    noshare.type = "checkbox";
    noshare.checked = p.noShare;
    const noshareText = document.createElement("span");
    noshareText.textContent = "Не скидывается";
    noshareLabel.append(noshare, noshareText);

    const err = document.createElement("p");
    err.className = "error edit-error";
    err.hidden = true;

    const save = document.createElement("button");
    save.className = "btn small primary";
    save.textContent = "Сохранить";

    const cancel = document.createElement("button");
    cancel.className = "btn small";
    cancel.textContent = "Отмена";

    const actions = document.createElement("span");
    actions.className = "edit-actions";
    actions.append(save, cancel);

    save.addEventListener("click", async () => {
        const nameErr = validateName(nameInput.value);
        const amountErr = nameErr ? null : validateAmount(amountInput.value);
        show(err, nameErr || amountErr);
        if (nameErr || amountErr) return;

        const payload = {
            name: nameInput.value.trim(),
            paidAmount: Number(amountInput.value),
            noShare: noshare.checked,
        };

        try {
            if (dataMode === "local") {
                const ev = getCurrentEvent();
                const target = ev && ev.participants.find(x => x.id === p.id);
                if (!target) return;
                target.name = payload.name;
                target.paidAmount = payload.paidAmount;
                target.noShare = payload.noShare;
                touchEvent(ev);
                writeLocalState();
                renderList();
            } else {
                await api(`/api/events/${currentEventId}/participants/${p.id}`, {
                    method: "PATCH",
                    body: JSON.stringify(payload),
                });
                await loadParticipants();
            }
            await recalc(); // участник изменился — результат пересчитываем сразу
        } catch (e) {
            show(err, e.message);
        }
    });

    cancel.addEventListener("click", () => renderList());

    li.append(nameInput, amountInput, noshareLabel, err, actions);
    nameInput.focus();
}

async function loadParticipants() {
    const ev = getCurrentEvent();
    if (!ev) {
        participants = [];
        renderList();
        return;
    }

    if (dataMode === "local") {
        participants = ev.participants;
        eventOwnerUserId = null;
        myUserIdFromServer = null;
        applyRoundingMode(ev.settings.roundingMode);
        renderList();
        return;
    }

    const data = await api(`/api/events/${currentEventId}/participants`);
    participants = data.participants || [];
    maxParticipants = data.maxParticipants || 100;
    eventOwnerUserId = (data.event && data.event.ownerUserId) || null;
    myUserIdFromServer = data.myUserId || (sessionInfo && sessionInfo.userId) || null;
    renderList();
}

async function addParticipant(name, amount, noShare, userId) {
    if (dataMode === "local") {
        const ev = getCurrentEvent();
        if (!ev) return;
        ev.participants.push({ id: newLocalId(), name, paidAmount: amount, noShare, role: "participant" });
        touchEvent(ev);
        writeLocalState();
        renderList();
        return;
    }
    // userId — привязка к аккаунту друга: строка видна сразу, пользователю уходит приглашение.
    await api(`/api/events/${currentEventId}/participants`, {
        method: "POST",
        body: JSON.stringify({
            name: name.trim(),
            paidAmount: Number(amount),
            noShare,
            role: "participant",
            userId: userId || null,
        }),
    });
    await loadParticipants();
}

async function removeParticipant(id) {
    if (!window.confirm("Удалить участника?")) return;
    if (dataMode === "local") {
        const ev = getCurrentEvent();
        if (!ev) return;
        ev.participants = ev.participants.filter(p => p.id !== id);
        // Глобальный список — ссылка на старый массив (loadParticipants
        // присваивал ev.participants). Синхронизируем ссылку: иначе
        // renderList/счётчик рисуют уже удалённого участника.
        participants = ev.participants;
        touchEvent(ev);
        writeLocalState();
        renderList();
    } else {
        await api(`/api/events/${currentEventId}/participants/${id}`, { method: "DELETE" });
        await loadParticipants();
    }
    await recalc(); // список изменился — результат пересчитываем сразу
}

// ---------- Настройки активного мероприятия ----------

function applyRoundingMode(mode) {
    const sel = $("#mode");
    if (!sel) return;

    // Снятый режим (например, «вверх до 1000 ₽») мог остаться в сохранённых
    // данных: ставим режим по умолчанию, а не пустой селект — иначе расчёт
    // падает на «Неизвестный режим округления».
    const known = Array.from(sel.options).some((o) => o.value === mode);
    const value = known ? mode : "up1";
    if (sel.value !== value) sel.value = value;

    const ev = getCurrentEvent();
    if (ev && ev.settings && ev.settings.roundingMode !== value) {
        ev.settings.roundingMode = value;
        if (dataMode === "local") writeLocalState();
    }
}

async function loadSettings() {
    const ev = getCurrentEvent();
    if (dataMode === "local") {
        applyRoundingMode(ev ? ev.settings.roundingMode : "up1");
        return;
    }
    const s = await api(`/api/events/${currentEventId}/settings`);
    if (s.roundingMode) {
        applyRoundingMode(s.roundingMode);
        if (ev && ev.settings) ev.settings.roundingMode = s.roundingMode;
    }
}

async function saveSettings() {
    const mode = $("#mode").value;
    if (dataMode === "local") {
        const ev = getCurrentEvent();
        if (ev) {
            ev.settings.roundingMode = mode;
            writeLocalState();
        }
        return;
    }
    await api(`/api/events/${currentEventId}/settings`, {
        method: "PUT",
        body: JSON.stringify({ roundingMode: mode }),
    });
}

// ---------- Синхронизация при авторизации ----------

// Перенос локальных мероприятий в профиль. Сервер ДОБАВЛЯЕТ мероприятия
// снапшота (merge), существующие мероприятия не удаляются; ответ —
// созданные мероприятия с серверными Id в том же порядке.
async function syncLocalData() {
    const state = readLocalState();
    if (!state || state.events.length === 0) {
        return null;
    }

    // Снапшот без реальных данных (нет ни одного участника) переносить
    // незачем: это защита от «призрачного» пустого мероприятия, которое
    // страница могла автоматически записать в localStorage.
    const hasContent = state.events.some(ev => ev.participants && ev.participants.length > 0);
    if (!hasContent) {
        localStorage.removeItem(LS_KEY);
        localStorage.removeItem(LS_KEY_LEGACY);
        return null;
    }

    const currentIndex = state.events.findIndex(e => e.id === state.currentEventId);
    const payload = {
        events: state.events.map(ev => ({
            name: ev.name,
            participants: ev.participants.map(p => ({
                name: p.name,
                paidAmount: p.paidAmount,
                noShare: p.noShare,
            })),
            settings: { roundingMode: ev.settings.roundingMode },
        })),
    };

    const resp = await api("/api/sync", { method: "POST", body: JSON.stringify(payload) });
    const created = (resp && resp.events) || [];

    // Порядок сохранён: активное мероприятие клиента — под тем же
    // индексом в списке созданных (сервер добавляет снапшот целиком).
    const active = (currentIndex >= 0 && created[currentIndex]) || created[0];
    if (active && active.id) {
        currentEventId = active.id;
    }
    return created;
}

// ---------- Расчёт ----------

function renderSplitResult(data) {
    const root = data;
    $("#result").hidden = !root.splitPossible;

    if (!root.splitPossible) {
        show($("#split-error"), root.error || "Нельзя выполнить расчёт.");
        return;
    }
    show($("#split-error"), "");

    const tbody = $("#balances tbody");
    tbody.innerHTML = "";
    for (const p of root.participants) {
        const tr = document.createElement("tr");

        const tdName = document.createElement("td");
        tdName.textContent = p.name;
        if (p.noShare) tdName.title = "Не участвует в распределении";

        const tdPaid = document.createElement("td");
        tdPaid.textContent = fmtRub(p.paidAmount);

        const tdShare = document.createElement("td");
        tdShare.textContent = p.noShare ? "—" : fmtRub(p.fairShareRub);

        const tdBal = document.createElement("td");
        const bal = p.balanceRub;
        tdBal.textContent = (bal > 0 ? "+" : "") + fmtRub(bal);
        tdBal.className = bal > 0 ? "pos" : bal < 0 ? "neg" : "zero";

        tr.append(tdName, tdPaid, tdShare, tdBal);
        tbody.appendChild(tr);
    }

    const ul = $("#transfers");
    ul.innerHTML = "";
    if (!root.transfers.length) {
        const li = document.createElement("li");
        li.className = "hint";
        li.textContent = "Переводы не нужны: все балансы устроены.";
        ul.appendChild(li);
    }
    for (const t of root.transfers) {
        const li = document.createElement("li");
        li.className = "transfer";
        li.innerHTML = `<span class="who"></span>`;
        const who = li.querySelector(".who");
        who.textContent = `${t.fromName} → ${t.toName}`;
        const sum = document.createElement("span");
        sum.className = "sum";
        sum.textContent = fmtRub(t.amountRub);
        li.append(sum);
        ul.appendChild(li);
    }

    const opt = root.optimality;
    show(
        $("#optimality"),
        opt === "proven"
            ? "Число переводов минимально — это гарантировано (полный поиск исчерпан)."
            : "Найдено эвристическое решение; минимальность числа переводов не гарантирована."
    );

    show($("#split-info"), `Всего вложено: ${fmtRub(root.totalPaid)}; ` +
        `участников в распределении: ${root.shareableCount}; ` +
        `режим округления: ${$("#mode").selectedOptions[0].textContent}.`);
}

// Токен расчёта: при быстрых изменениях (добавил/удалил/поправил)
// запросы могут пересекаться — в панель попадает только результат
// САМОГО ПОСЛЕДНЕГО, более ранние отбрасываются.
let calcToken = 0;

async function doSplit() {
    show($("#split-error"), "");
    const token = ++calcToken;
    try {
        await saveSettings();
        const body = { roundingMode: $("#mode").value };
        if (dataMode === "local") {
            // Локальный режим: список активного мероприятия передаётся в
            // запросе, сервер только считает — без записи в базу.
            const ev = getCurrentEvent();
            body.participants = (ev ? ev.participants : []).map(p => ({
                name: p.name,
                paidAmount: p.paidAmount,
                noShare: p.noShare,
            }));
        } else {
            body.eventId = currentEventId;
        }
        const data = await api("/api/split", {
            method: "POST",
            body: JSON.stringify(body),
        });
        if (token !== calcToken) return; // новое изменение уже пересчитало
        renderSplitResult(data);
    } catch (e) {
        if (token !== calcToken) return;
        show($("#split-error"), e.message);
    }
}

// ---------- События: участники ----------

// Подсказки имён: при вводе в поле «Имя» показываем совпадения среди друзей,
// выбор сразу добавляет участника (с текущей суммой из формы).
let friendSuggestCache = null;   // [{ id, name }]
let friendSuggestAt = 0;
let suggestTimer = null;
let suggestItems = [];
let suggestIndex = -1;

window.pfInvalidateFriendCache = function () { friendSuggestAt = 0; };

// Панель «Друзья» может добавить участника в открытое мероприятие — обновим список.
window.pfReloadParticipants = async function () {
    try {
        await loadParticipants();
        await recalc();
    } catch { /* список не обязан обновляться, если мероприятия закрыто */ }
};

function suggestBox() { return $("#add-name-suggest"); }

function hideSuggest() {
    const box = suggestBox();
    if (!box) return;
    box.hidden = true;
    box.innerHTML = "";
    suggestItems = [];
    suggestIndex = -1;
}

async function friendsForSuggest() {
    if (!sessionInfo || !sessionInfo.authenticated) return [];
    if (friendSuggestCache && Date.now() - friendSuggestAt < 60000) return friendSuggestCache;
    try {
        const data = await api("/api/friends");
        friendSuggestCache = (data.friends || []).map(f => ({
            id: f.otherUserId,
            name: (f.displayName || "").trim(),
        })).filter(f => f.name);
        friendSuggestAt = Date.now();
    } catch {
        // без доступа к списку друзей подсказок просто не будет
    }
    return friendSuggestCache || [];
}

function highlightSuggest() {
    const box = suggestBox();
    if (!box) return;
    [...box.children].forEach((el, i) => el.classList.toggle("is-active", i === suggestIndex));
}

async function updateSuggest() {
    const input = $("#add-name");
    const box = suggestBox();
    if (!input || !box) return;

    const q = input.value.trim().toLowerCase();
    if (q.length < 1) { hideSuggest(); return; }

    const friends = await friendsForSuggest();
    const takenNames = new Set(participants.map(p => String(p.name || "").trim().toLowerCase()));
    const takenIds = new Set(participants.map(p => p.userId).filter(Boolean));
    const matches = friends.filter(f =>
        f.name.toLowerCase().includes(q) &&
        !takenIds.has(f.id) &&                 // уже добавлен привязкой — не дублируем
        !takenNames.has(f.name.toLowerCase()));

    if (!matches.length) { hideSuggest(); return; }

    suggestItems = matches.slice(0, 8);
    suggestIndex = -1;
    box.innerHTML = "";

    suggestItems.forEach((f, i) => {
        const row = document.createElement("button");
        row.type = "button";
        row.className = "pf-suggest-item";
        row.setAttribute("role", "option");
        const name = document.createElement("span");
        name.className = "pf-suggest-name";
        name.textContent = f.name;   // textContent — имя из БД не внедряет разметку
        row.appendChild(name);
        // mousedown + preventDefault: не теряем фокус до обработчика клика
        row.addEventListener("mousedown", (e) => { e.preventDefault(); pickSuggest(i); });
        box.appendChild(row);
    });
    box.hidden = false;
}

function pickSuggest(i) {
    const f = suggestItems[i];
    if (!f) return;
    $("#add-name").value = f.name;
    hideSuggest();
    // Привязка к аккаунту: participant.userId = id друга, приглашение уходит ему.
    submitAddForm(f.id);
}

async function submitAddForm(linkedUserId) {
    const name = $("#add-name").value;
    // Выбор имени из подсказок — осознанное действие: пустая сумма означает 0 ₽,
    // а не «Введите сумму» (иначе выбор из списка выглядит «ничего не происходит»).
    const rawAmount = $("#add-amount").value;
    const amount = linkedUserId && String(rawAmount).trim() === "" ? "0" : rawAmount;

    const nameErr = validateName(name);
    const amountErr = nameErr ? null : validateAmount(amount);
    show($("#form-error"), nameErr || amountErr);
    if (nameErr || amountErr) return;

    if (participants.length >= maxParticipants) {
        show($("#form-error"), `Достигнут лимит: ${maxParticipants} участников.`);
        return;
    }

    try {
        await addParticipant(name, Number(amount), $("#add-noshare").checked, linkedUserId);
        $("#add-form").reset();
        show($("#form-error"), "");
        $("#add-name").focus();
        await recalc(); // результат обновляется сразу, без отдельной кнопки
    } catch (err) {
        show($("#form-error"), err.message);
    }
}

$("#add-form").addEventListener("submit", (e) => {
    e.preventDefault();
    hideSuggest();
    submitAddForm();
});

// «Добавить себя»: привязанная строка с моим id; сумма — из поля «Внёс, ₽»
// (пусто → 0), имя берёт сервер снимком из профиля.
$("#add-self-btn").addEventListener("click", async () => {
    const userId = sessionInfo && sessionInfo.userId;
    if (!userId) return;
    hideSuggest();
    const raw = $("#add-amount").value;
    const amount = String(raw).trim() === "" ? "0" : raw;
    const err = validateAmount(amount);
    if (err) {
        show($("#form-error"), err);
        return;
    }
    show($("#form-error"), "");
    try {
        await addParticipant(sessionInfo.userName || "Я", amount, $("#add-noshare").checked, userId);
    } catch (e2) {
        show($("#form-error"), e2.message);
    }
});

$("#add-name").addEventListener("input", () => {
    clearTimeout(suggestTimer);
    suggestTimer = setTimeout(updateSuggest, 150);
});

$("#add-name").addEventListener("keydown", (e) => {
    const box = suggestBox();
    if (!box || box.hidden || !suggestItems.length) return;

    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
        e.preventDefault();
        const step = e.key === "ArrowDown" ? 1 : -1;
        suggestIndex = (suggestIndex + step + suggestItems.length) % suggestItems.length;
        highlightSuggest();
    } else if (e.key === "Enter" && suggestIndex >= 0) {
        e.preventDefault();
        pickSuggest(suggestIndex);
    } else if (e.key === "Escape") {
        hideSuggest();
    }
});

$("#add-name").addEventListener("blur", () => setTimeout(hideSuggest, 120));

$("#mode").addEventListener("change", () => {
    if (dataMode === "local") {
        const ev = getCurrentEvent();
        if (ev) {
            ev.settings.roundingMode = $("#mode").value;
            writeLocalState();
        }
    }
    recalc(); // режим округления — параметр расчёта, результат пересчитываем
});

// ---------- События: панель мероприятий ----------

$("#event-select").addEventListener("change", async (e) => {
    const id = e.target.value;
    try {
        await switchEvent(id);
    } catch (err) {
        show($("#form-error"), err.message);
    }
});

$("#event-new-btn").addEventListener("click", () => openEventNameModal("create", null, ""));

$("#event-rename-btn").addEventListener("click", () => {
    const ev = getCurrentEvent();
    if (!ev) return;
    // Кнопка скрыта у мероприятия, где я участник, но проверку дублируем:
    // сервер всё равно ответит 404, лучше не открывать окно.
    if (ev.myRole && ev.myRole !== "owner") return;
    openEventNameModal("rename", ev.id, ev.name);
});

$("#event-delete-btn").addEventListener("click", async () => {
    const ev = getCurrentEvent();
    if (!ev) return;
    if (ev.myRole && ev.myRole !== "owner") return;
    try {
        await deleteEvent(ev.id);
        await afterEventListChanged();
    } catch (err) {
        show($("#event-error"), err.message);
    }
});

$("#event-modal-cancel").addEventListener("click", closeEventNameModal);
$("#event-modal-backdrop").addEventListener("click", closeEventNameModal);

$("#event-modal-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const name = $("#event-modal-input").value.trim();
    // Переименование в пустое имя запрещено: раньше пустое поле
    // молча превращалось в «Мероприятие» и выглядело как
    // «название не сохранилось».
    if (eventNameAction === "rename" && name.length === 0) {
        show($("#event-modal-error"), "Введите название: переименование в пустое имя запрещено.");
        return;
    }
    const err = validateEventName(name);
    show($("#event-modal-error"), err);
    if (err) return;

    try {
        if (eventNameAction === "create") {
            await createEvent(name);
        } else if (eventNameAction === "rename") {
            await renameEvent(eventNameTargetId, name);
        }
        closeEventNameModal();
        await afterEventListChanged();
    } catch (e2) {
        show($("#event-modal-error"), e2.message);
    }
});

// Перерисовка после создания/переименования/удаления мероприятия.
async function afterEventListChanged() {
    renderEventSelect();
    await loadCurrentEventData();
    await refreshCalculation();
}

// Загрузка данных активного мероприятия (участники + настройки).
// Права загружаем ПЕРВЫМИ: renderList() решает, показывать ли кнопки
// изменения, и должен видеть актуальный canEdit, а не прошлое значение.
async function loadCurrentEventData() {
    await loadEventAccess();
    await loadParticipants();
    await loadSettings();
    renderEventSelect();
}

// Права на изменение состава: /api/events/{id} отдаёт canEdit (владелец/редактор —
// true, зритель — false). В локальном режиме состав всегда мой.
async function loadEventAccess() {
    if (dataMode === "local") {
        eventCanEdit = true;
        return;
    }
    try {
        const data = await api(`/api/events/${currentEventId}`);
        eventCanEdit = data.canEdit !== false;
    } catch {
        eventCanEdit = true; // не прячем интерфейс из-за сброса сети
    }
}

// Действия, которые сейчас недоступны, не должны выглядеть доступными:
// у зрителя скрыты форма добавления и кнопки «Изменить»/«Удалить».
function updateEditAvailability() {
    const canEdit = eventCanEdit;
    $("#add-form").hidden = !canEdit;
    show($("#view-only-hint"), canEdit
        ? ""
        : "Мероприятие только для просмотра: состав меняет автор или редактор.");
}

// Автоматический пересчёт: после каждого добавления/удаления/изменения
// участника (и смены режима округления) результат пересчитывается —
// всегда соответствует текущему списку участников. Меньше двух
// участников — считать нечего: результат очищаем без запроса к серверу.
async function recalc() {
    if (participants.length < 2) {
        $("#result").hidden = true;
        show($("#split-error"), "");
        show($("#split-info"), "");
        return;
    }
    await doSplit();
}

// Результат расчёта всегда соответствует АКТИВНОМУ мероприятию:
// при его переключении/создании/удалении форму сбрасываем, а расчёт
// пересчитываем (или очищаем, если участников нет) — чтобы на экране
// не оставался результат от другого мероприятия.
async function refreshCalculation() {
    $("#add-form").reset();
    show($("#form-error"), "");
    await recalc();
}

// ---------- Авторизация (Яндекс ID, OAuth 2.0) ----------

function updateAuthUi() {
    const loginBtn = $("#login-btn");
    const logoutBtn = $("#logout-btn");
    const friendsBtn = $("#friends-btn");
    // «Добавить себя» имеет смысл только с аккаунтом: в локальном режиме
    // participants-строки не привязаны к пользователю.
    const selfBtn = $("#add-self-btn");
    if (selfBtn) updateSelfButton();
    if (sessionInfo.authenticated) {
        loginBtn.hidden = true;
        logoutBtn.hidden = false;
        friendsBtn.hidden = false;
        $("#auth-user").textContent = sessionInfo.userName || "";
    } else {
        logoutBtn.hidden = true;
        friendsBtn.hidden = true;
        loginBtn.hidden = sessionInfo.authConfigured !== true;
    }
}

$("#login-btn").addEventListener("click", () => {
    window.location.href = "/api/auth/login";
});

$("#logout-btn").addEventListener("click", async () => {
    try {
        await fetch("/api/auth/logout", { method: "POST", credentials: "same-origin" });
    } finally {
        // После выхода — локальный режим: локальный снапшот (если не
        // переносился) снова доступен; перенесённые данные остаются в базе.
        window.location.href = "/";
    }
});
// Панель «Друзья»: выезжающая панель поверх контента + затемнение (тап мимо закрывает).
function setFriendsPanelVisible(visible) {
    const panel = $("#friends-panel");
    const backdrop = $("#friends-backdrop");
    if (!panel) return;
    if (visible) {
        panel.hidden = false;
        if (backdrop) backdrop.hidden = false;
        requestAnimationFrame(() => panel.classList.add("is-open"));
        if (window.PayflowFriends) window.PayflowFriends.open();
    } else {
        panel.classList.remove("is-open");
        panel.hidden = true;
        if (backdrop) backdrop.hidden = true;
        if (typeof window.pfCloseInvitePanel === "function") window.pfCloseInvitePanel();
        if (window.PayflowFriends) window.PayflowFriends.close();
    }
}
window.pfSetFriendsPanel = setFriendsPanelVisible;

$("#friends-btn").addEventListener("click", function () {
    const panel = $("#friends-panel");
    // Кнопка «Друзья» — переключатель: закрыть панель можно и крестиком, и повторным нажатием.
    setFriendsPanelVisible(!(panel && panel.hidden === false));
});
$("#friends-close").addEventListener("click", function () {
    setFriendsPanelVisible(false);
});
const friendsBackdrop = $("#friends-backdrop");
if (friendsBackdrop) friendsBackdrop.addEventListener("click", () => setFriendsPanelVisible(false));
document.addEventListener("keydown", (e) => {
    if (e.key !== "Escape") return;
    // Помощь открывается из подвала — закрываем её первой.
    const help = $("#help-modal");
    if (help && help.hidden === false) {
        closeHelpModal();
        return;
    }
    // Модалка названия приоритетнее панели «Друзья»: закрываем ту, что сверху.
    const modal = $("#event-modal");
    if (modal && modal.hidden === false) {
        closeEventNameModal();
        return;
    }
    // Окно «Пригласить на мероприятие» поверх панели «Друзья»: сначала закрыем его.
    const invite = $("#invite-panel");
    if (invite && invite.hidden === false) {
        if (typeof window.pfCloseInvitePanel === "function") window.pfCloseInvitePanel();
        return;
    }
    const panel = $("#friends-panel");
    if (panel && panel.hidden === false) setFriendsPanelVisible(false);
});
// живой счётчик друзей в шапке (фаза 2+)
window.pfCurrentEventId = function () {
    var m = /\/event\/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/.exec(location.pathname);
    return m ? m[1] : null;
};

window.renderFriendsCount = function (n) {
    var c = $("#friends-count") || $("#friends-panel-count");
    if (c) c.textContent = (n || 0) + "/200";
};

// Баннер с ошибкой входа (callback редиректит на /?auth_error=…):
// показать и убрать параметр из URL, чтобы при F5 не всплывал снова.
function showAuthErrorFromUrl() {
    const params = new URLSearchParams(window.location.search);
    const err = params.get("auth_error");
    if (!err) return;
    show($("#auth-banner"), err);
    params.delete("auth_error");
    const qs = params.toString();
    history.replaceState(null, "", window.location.pathname + (qs ? "?" + qs : ""));
}

// ---------- Старт ----------

function updateStorageHint() {
    show($("#storage-hint"), dataMode === "local"
        ? "Данные хранятся в этом браузере (localStorage). После входа в аккаунт они будут перенесены на сервер."
        : "Данные хранятся на сервере в вашем профиле.");
}

(async function init() {
    showAuthErrorFromUrl();
    try {
        sessionInfo = await api("/api/session");
        dataMode = sessionInfo.authenticated ? "server" : "local";
    } catch (e) {
        show($("#form-error"), "Не удалось подключиться к серверу: " + e.message);
        return;
    }

    updateAuthUi();

    if (dataMode === "server") {
        // Авторизация: переносим локальные мероприятия в профиль
        // (сервер добавляет их, существующие не трогает).
        if (hasLocalState()) {
            var synced = false;
            try {
                await syncLocalData();
                synced = true;
            } catch (e) {
                show($("#form-error"), "Не удалось синхронизировать данные: " + e.message +
                    " (локальные данные сохранены в браузере)");
            }
            // Локальный снапшот удаляем только при успешном переносе —
            // иначе при сбое сети/сервера данные пользователя пропадут.
            if (synced) {
                localStorage.removeItem(LS_KEY);
                localStorage.removeItem(LS_KEY_LEGACY);
            }
        }

        // Актуальный список мероприятий с сервера (источник истины).
        try {
            await listEventsServer();
        } catch (e) {
            show($("#form-error"), "Не удалось загрузить мероприятия: " + e.message);
            return;
        }

        // Данные активного мероприятия — со сервера; расчёт пересчитываем
        // сразу, чтобы результат соответствовал именно активному
        // мероприятию (а не тому, что было в форме ранее).
        try {
            await loadCurrentEventData();
            await refreshCalculation();
        } catch (e) {
            show($("#form-error"), "Не удалось загрузить данные: " + e.message);
            return;
        }
    } else {
        // Локальный режим: состояние из localStorage (с миграцией из v1).
        // Если в браузере ничего не сохранено, снапшот НЕ создаём:
        // иначе при входе сработала бы «призрачная» синхронизация
        // пустого мероприятия (баг: вход в аккаунт убивал список).
        const state = readLocalState();
        events = state.events;
        currentEventId = state.currentEventId;
        if (hasLocalState()) {
            writeLocalState(); // нормализуем схему (v1 -> v2)
        }
        const ev = getCurrentEvent();
        participants = ev ? ev.participants : [];
        applyRoundingMode(ev ? ev.settings.roundingMode : "up1");
        renderEventSelect();
        renderList();
        await recalc(); // если список уже есть — показываем результат сразу
    }

    updateStorageHint();
})();
