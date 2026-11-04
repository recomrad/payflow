"use strict";

// ---------- Вспомогательные ----------

const $ = (sel) => document.querySelector(sel);

function fmtRub(n) {
    return Number(n).toLocaleString("ru-RU") + " ₽";
}

function show(el, text) {
    el.hidden = !text;
    if (text) el.textContent = text;
}

// Обёртка над fetch: разбирает JSON, при ошибке сервера — бросает
// с его русским сообщением (поле "error").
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
        const msg = (body && body.error) || `Ошибка ${resp.status}`;
        throw new Error(msg);
    }
    return body;
}

// Клиентская валидация — зеркало серверной (лимит 100, имя 1..100,
// целые рубли 0..999 999 999). Сервер в любом случае перепроверяет.
const MAX_AMOUNT = 999_999_999;

function validateName(name) {
    const n = (name || "").trim();
    if (n.length < 1 || n.length > 100) {
        return "Введите имя (от 1 до 100 символов).";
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

// ---------- Режим хранения данных ----------
//
// "local"  — пользователь НЕ авторизован: данные (участники, настройки)
//            хранятся в localStorage браузера в виде JSON. Сервер при этом
//            используется только как расчётный движок: POST /api/split
//            принимает явный список участников и ничего не сохраняет.
//            При авторизации (OAuth 2.0, Яндекс ID) снапшот
//            переносится в базу: POST /api/sync.
//
// "server" — пользователь авторизован: данные живут в базе на сервере,
//            CRUD идёт через /api/participants, /api/settings.
//
// Режим определяется при старте по ответу GET /api/session.

let dataMode = "local";
let sessionInfo = { authenticated: false, mode: "local", userId: null, userName: null };

const LS_KEY = "payflow.local.v1";

function newLocalId() {
    if (window.crypto && typeof crypto.randomUUID === "function") {
        return crypto.randomUUID();
    }
    return "id-" + Date.now().toString(36) + "-" + Math.random().toString(36).slice(2);
}

function defaultLocalData() {
    return { version: 1, participants: [], settings: { roundingMode: "up1" } };
}

// Чтение снапшота из localStorage с защитой от повреждённого JSON
// и неизвестной формы: битые записи отбрасываются, а не ломают приложение.
function readLocal() {
    try {
        const raw = localStorage.getItem(LS_KEY);
        if (!raw) return defaultLocalData();
        const data = JSON.parse(raw);
        const out = defaultLocalData();
        if (Array.isArray(data.participants)) {
            out.participants = data.participants
                .filter(p => p && typeof p === "object")
                .map(p => ({
                    id: (typeof p.id === "string" && p.id) || newLocalId(),
                    name: String(p.name ?? ""),
                    paidAmount: Number.isFinite(p.paidAmount) ? Number(p.paidAmount) : 0,
                    noShare: Boolean(p.noShare),
                }));
        }
        if (data.settings && typeof data.settings.roundingMode === "string") {
            out.settings.roundingMode = data.settings.roundingMode;
        }
        return out;
    } catch {
        return defaultLocalData();
    }
}

// Запись снапшота в localStorage. Клиентские id намеренно НЕ сохраняются —
// в снапшоте участвуют только бизнес-поля (имя, сумма, флаг); идентификатор
// на сервере присваивается при синхронизации.
function writeLocal() {
    const payload = {
        version: 1,
        participants: participants.map(p => ({
            name: p.name,
            paidAmount: p.paidAmount,
            noShare: p.noShare,
        })),
        settings: { roundingMode: $("#mode").value },
    };
    localStorage.setItem(LS_KEY, JSON.stringify(payload));
}

// Перенос снапшота localStorage → база при авторизации.
// Сервер ЗАМЕНЯЕТ сохранённых участников снапшотом и применяет настройки.
async function syncLocalData() {
    const data = readLocal();
    const payload = {
        participants: data.participants.map(p => ({
            name: p.name,
            paidAmount: p.paidAmount,
            noShare: p.noShare,
        })),
        settings: data.settings,
    };
    await api("/api/sync", { method: "POST", body: JSON.stringify(payload) });
}

// ---------- Состояние ----------

let participants = [];
let maxParticipants = 100;

function setCounter() {
    $("#counter").textContent = `${participants.length} / ${maxParticipants}`;
    const atLimit = participants.length >= maxParticipants;
    $("#add-btn").disabled = atLimit;
    $("#add-name").disabled = atLimit;
    $("#add-amount").disabled = atLimit;
    $("#add-noshare").disabled = atLimit;
    show($("#limit-hint"), atLimit ? "Достигнут лимит: 100 участников." : "");
}

function renderList() {
    const ul = $("#list");
    ul.innerHTML = "";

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

        const actions = document.createElement("span");
        actions.className = "actions";

        const editBtn = document.createElement("button");
        editBtn.className = "btn small";
        editBtn.textContent = "Изменить";
        editBtn.addEventListener("click", () => renderEditForm(li, p));

        const delBtn = document.createElement("button");
        delBtn.className = "btn small danger";
        delBtn.textContent = "Удалить";
        delBtn.addEventListener("click", () => removeParticipant(p.id));

        actions.append(editBtn, delBtn);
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
    nameInput.maxLength = 100;
    nameInput.value = p.name;
    nameInput.className = "edit-input";
    nameInput.style.flex = "1 1 120px";

    const amountInput = document.createElement("input");
    amountInput.type = "number";
    amountInput.min = "0";
    amountInput.max = String(MAX_AMOUNT);
    amountInput.step = "1";
    amountInput.value = String(p.paidAmount);
    amountInput.style.flex = "0 1 130px";

    const noshare = document.createElement("input");
    noshare.type = "checkbox";
    noshare.checked = p.noShare;

    const label = document.createElement("span");
    label.textContent = "не скидывается";

    const err = document.createElement("p");
    err.className = "error";
    err.hidden = true;

    const save = document.createElement("button");
    save.className = "btn small primary";
    save.textContent = "Сохранить";

    const cancel = document.createElement("button");
    cancel.className = "btn small";
    cancel.textContent = "Отмена";

    save.addEventListener("click", async () => {
        const nameErr = validateName(nameInput.value);
        const amountErr = nameErr ? null : validateAmount(amountInput.value);
        show(err, nameErr || amountErr);
        if (nameErr || amountErr) return;

        try {
            if (dataMode === "local") {
                const target = participants.find(x => x.id === p.id);
                if (!target) return;
                target.name = nameInput.value.trim();
                target.paidAmount = Number(amountInput.value);
                target.noShare = noshare.checked;
                writeLocal();
                renderList();
                return;
            }

            await api(`/api/participants/${p.id}`, {
                method: "PATCH",
                body: JSON.stringify({
                    name: nameInput.value.trim(),
                    paidAmount: Number(amountInput.value),
                    noShare: noshare.checked,
                }),
            });
            await loadParticipants();
        } catch (e) {
            show(err, e.message);
        }
    });

    cancel.addEventListener("click", () => renderList());

    li.append(nameInput, amountInput, noshare, label, save, cancel, err);
    nameInput.focus();
}

async function loadParticipants() {
    if (dataMode === "local") {
        const data = readLocal();
        participants = data.participants;
        if (data.settings.roundingMode && $("#mode").value !== data.settings.roundingMode) {
            $("#mode").value = data.settings.roundingMode;
        }
        renderList();
        return;
    }

    const data = await api("/api/participants");
    participants = data.participants;
    maxParticipants = data.maxParticipants;
    renderList();
}

function addParticipant(name, amount, noShare) {
    if (dataMode === "local") {
        participants.push({ id: newLocalId(), name, paidAmount: amount, noShare });
        writeLocal();
        renderList();
        return;
    }
    return (async () => {
        await api("/api/participants", {
            method: "POST",
            body: JSON.stringify({
                name: name.trim(),
                paidAmount: Number(amount),
                noShare,
            }),
        });
        await loadParticipants();
    })();
}

async function removeParticipant(id) {
    if (!window.confirm("Удалить участника?")) return;
    if (dataMode === "local") {
        participants = participants.filter(p => p.id !== id);
        writeLocal();
        renderList();
        return;
    }
    await api(`/api/participants/${id}`, { method: "DELETE" });
    await loadParticipants();
}

// ---------- Настройки ----------

async function loadSettings() {
    if (dataMode === "local") {
        return; // режим округления уже подставлен в loadParticipants()
    }
    const s = await api("/api/settings");
    if (s.roundingMode) {
        $("#mode").value = s.roundingMode;
    }
}

function saveSettings() {
    if (dataMode === "local") {
        writeLocal(); // актуальный режим округления попадает в снапшот
        return;
    }
    return api("/api/settings", {
        method: "PUT",
        body: JSON.stringify({ roundingMode: $("#mode").value }),
    });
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

async function doSplit() {
    show($("#split-error"), "");
    $("#split-btn").disabled = true;
    try {
        await saveSettings();
        const body = { roundingMode: $("#mode").value };
        if (dataMode === "local") {
            // Локальный режим: список передаётся в запросе, сервер только
            // считает и ответ возвращает тем же списком — без записи в базу.
            body.participants = participants.map(p => ({
                name: p.name,
                paidAmount: p.paidAmount,
                noShare: p.noShare,
            }));
        }
        const data = await api("/api/split", {
            method: "POST",
            body: JSON.stringify(body),
        });
        renderSplitResult(data);
    } catch (e) {
        show($("#split-error"), e.message);
    } finally {
        $("#split-btn").disabled = false;
    }
}

// ---------- События ----------

$("#add-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const name = $("#add-name").value;
    const amount = $("#add-amount").value;

    const nameErr = validateName(name);
    const amountErr = nameErr ? null : validateAmount(amount);
    show($("#form-error"), nameErr || amountErr);
    if (nameErr || amountErr) return;

    if (participants.length >= maxParticipants) {
        show($("#form-error"), "Достигнут лимит: 100 участников.");
        return;
    }

    try {
        await addParticipant(name, Number(amount), $("#add-noshare").checked);
        $("#add-form").reset();
        show($("#form-error"), "");
        $("#add-name").focus();
    } catch (err) {
        show($("#form-error"), err.message);
    }
});

$("#split-btn").addEventListener("click", doSplit);

$("#mode").addEventListener("change", () => {
    if (dataMode === "local") writeLocal();
});

// ---------- Авторизация (Яндекс ID, OAuth 2.0) ----------
//
// Весь поток — на сервере: /api/auth/login → редирект к провайдеру →
// /api/auth/callback. В браузере только HttpOnly-cookie (state, сессия);
// JS их не читает. Кнопка «Войти» показывается, только если сервер
// имеет настроенный OAuth (authConfigured=true); «Выйти» — при сессии.

function updateAuthUi() {
    const loginBtn = $("#login-btn");
    const logoutBtn = $("#logout-btn");
    if (sessionInfo.authenticated) {
        loginBtn.hidden = true;
        logoutBtn.hidden = false;
        $("#auth-user").textContent = sessionInfo.userName || "";
    } else {
        logoutBtn.hidden = true;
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
        // После выхода — локальный режим; снапшот в localStorage (если не
        // переносился) снова доступен, а уже перенесённые данные остаются в базе.
        window.location.href = "/";
    }
});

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
        : "Данные хранятся на сервере.");
}

(async function init() {
    showAuthErrorFromUrl();
    try {
        sessionInfo = await api("/api/session");
        dataMode = sessionInfo.authenticated ? "server" : "local";
    } catch (e) {
        // Сервер недоступен: расчёты невозможны (движок на сервере).
        show($("#form-error"), "Не удалось подключиться к серверу: " + e.message);
        return;
    }

    updateAuthUi();

    if (dataMode === "server" && localStorage.getItem(LS_KEY)) {
        // Авторизация: переносим локальный снапшот в базу и очищаем его.
        try {
            await syncLocalData();
        } catch (e) {
            show($("#form-error"), "Не удалось синхронизировать данные: " + e.message);
            return;
        }
        localStorage.removeItem(LS_KEY);
    }

    updateStorageHint();

    try {
        await loadParticipants();
        await loadSettings();
    } catch (e) {
        show($("#form-error"), "Не удалось загрузить данные: " + e.message);
    }
})();
