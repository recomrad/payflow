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
      flag.textContent = "не скидывается";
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
  const data = await api("/api/participants");
  participants = data.participants;
  maxParticipants = data.maxParticipants;
  renderList();
}

async function addParticipant(name, amount, noShare) {
  const created = await api("/api/participants", {
    method: "POST",
    body: JSON.stringify({
      name: name.trim(),
      paidAmount: Number(amount),
      noShare,
    }),
  });
  await loadParticipants();
  return created;
}

async function removeParticipant(id) {
  if (!window.confirm("Удалить участника?")) return;
  await api(`/api/participants/${id}`, { method: "DELETE" });
  await loadParticipants();
}

// ---------- Расчёт ----------

async function loadSettings() {
  const s = await api("/api/settings");
  if (s.roundingMode) {
    $("#mode").value = s.roundingMode;
  }
}

async function saveSettings() {
  await api("/api/settings", {
    method: "PUT",
    body: JSON.stringify({ roundingMode: $("#mode").value }),
  });
}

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
    const data = await api("/api/split", {
      method: "POST",
      body: JSON.stringify({ roundingMode: $("#mode").value }),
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
    await addParticipant(name, amount, $("#add-noshare").checked);
    $("#add-form").reset();
    show($("#form-error"), "");
    $("#add-name").focus();
  } catch (err) {
    show($("#form-error"), err.message);
  }
});

$("#split-btn").addEventListener("click", doSplit);

// ---------- Старт ----------

(async function init() {
  try {
    await loadParticipants();
    await loadSettings();
  } catch (e) {
    show($("#form-error"), "Не удалось загрузить данные: " + e.message);
  }
})();
