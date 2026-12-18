/* QwenMicroHarness UI: чат (SSE-стрим), console (PTY), настройки, туннель. */
"use strict";

const $ = (id) => document.getElementById(id);

let harnessKey = sessionStorage.getItem("harnessKey") || "";
let running = false;
let streamBubble = null;   // текущий стримящийся assistant-баббл
let streamReasoning = null;
const toolCards = new Map(); // id вызова → DOM-карточка
let pendingAttachments = []; // загруженные, но ещё не отправленные вложения

// ── Уведомления и подтверждения (свои, вместо нативных alert/confirm/prompt) ──────────

function toast(message, kind = "info") {
    let box = $("toasts");
    if (!box) {
        box = document.createElement("div");
        box.id = "toasts";
        document.body.appendChild(box);
    }
    const el = document.createElement("div");
    el.className = "toast " + kind;
    el.textContent = message;
    box.appendChild(el);
    setTimeout(() => {
        el.classList.add("fade");
        setTimeout(() => el.remove(), 350);
    }, 4500);
}

/**
 * Стилизованное подтверждение/ввод вместо confirm/prompt.
 * Без поля ввода → Promise<boolean>; с полем → Promise<string|null> (null = отмена).
 */
function ask({ message, input = false, placeholder = "", okLabel = "OK", cancelLabel = "Отмена", danger = false }) {
    return new Promise((resolve) => {
        const overlay = document.createElement("div");
        overlay.className = "overlay";

        const box = document.createElement("div");
        box.className = "modal-box";

        const msg = document.createElement("p");
        msg.className = "modal-msg";
        msg.textContent = message;
        box.appendChild(msg);

        let field = null;
        if (input) {
            field = document.createElement("input");
            field.type = "password";
            field.placeholder = placeholder;
            box.appendChild(field);
        }

        const row = document.createElement("div");
        row.className = "row buttons";

        const cancel = document.createElement("button");
        cancel.textContent = cancelLabel;
        cancel.onclick = () => { overlay.remove(); resolve(input ? null : false); };

        const ok = document.createElement("button");
        ok.textContent = okLabel;
        ok.className = danger ? "danger" : "primary";
        ok.onclick = () => { overlay.remove(); resolve(input ? field.value : true); };

        row.append(cancel, ok);
        box.appendChild(row);
        overlay.appendChild(box);
        document.body.appendChild(overlay);

        if (field) {
            field.focus();
            field.addEventListener("keydown", (e) => { if (e.key === "Enter") ok.onclick(); });
        } else {
            ok.focus();
        }
    });
}

// ── API helper ───────────────────────────────────────────────────────────────────────

async function api(path, options = {}) {
    const headers = { ...(options.headers || {}) };
    if (options.json !== undefined) {
        headers["Content-Type"] = "application/json";
        options.body = JSON.stringify(options.json);
        delete options.json;
    }
    if (harnessKey) headers["X-Harness-Key"] = harnessKey;

    const response = await fetch(path, { ...options, headers });
    if (response.status === 401) {
        const password = await ask({ message: "Пароль доступа к харнессу:", input: true, placeholder: "пароль", okLabel: "Войти" });
        if (password === null) throw new Error("нужен пароль");
        harnessKey = password;
        sessionStorage.setItem("harnessKey", password);
        return api(path, options); // один повтор
    }
    if (!response.ok) {
        let message = `HTTP ${response.status}`;
        try {
            const data = await response.json();
            message = data.error || message;
        } catch { /* не-JSON */ }
        throw new Error(message);
    }
    return response.status === 204 ? null : response.json();
}

// ── SSE-шина событий ─────────────────────────────────────────────────────────────────

function connectEvents() {
    const url = "/api/events" + (harnessKey ? "?key=" + encodeURIComponent(harnessKey) : "");
    const source = new EventSource(url);
    source.onmessage = (event) => {
        let payload;
        try { payload = JSON.parse(event.data); } catch { return; }
        handleEvent(payload.type, payload.data);
    };
    source.onerror = () => {
        // EventSource переподключится сам; если 401 — переспросим пароль.
        if (source.readyState === EventSource.CLOSED) {
            setTimeout(connectEvents, 3000);
        }
    };
}

function handleEvent(type, data) {
    switch (type) {
        case "chat_token":
            appendToken(data.text);
            break;
        case "chat_reasoning":
            appendReasoning(data.text);
            break;
        case "tool_start":
            addToolCard(data.id, data.name, data.arguments);
            break;
        case "tool_end":
            finishToolCard(data.id, data.result);
            break;
        case "run_error":
            addMessage("error", "⚠ " + data.message);
            break;
        case "run_end":
            setRunning(false);
            if (data.status === "cancelled") addNote("Агент остановлен.");
            reloadHistory();
            break;
        case "tunnel":
            renderTunnel(data);
            break;
        case "share":
            refreshShare().catch(() => { });
            break;
        case "history_cleared":
            $("messages").innerHTML = "";
            addNote("История очищена.");
            updateComposerState();
            break;
    }
}

// ── Чат: рендер ──────────────────────────────────────────────────────────────────────

function addMessage(kind, text) {
    const div = document.createElement("div");
    div.className = "msg " + kind;
    div.textContent = text;
    $("messages").appendChild(div);
    scrollChat();
    return div;
}

function addNote(text) {
    addMessage("system-note", text);
}

function ensureStreamBubble() {
    if (!streamBubble) {
        streamBubble = addMessage("assistant", "");
    }
    return streamBubble;
}

function appendToken(text) {
    ensureStreamBubble().textContent += text;
    scrollChat();
}

function appendReasoning(text) {
    if (!streamReasoning) {
        const details = document.createElement("details");
        details.className = "reasoning";
        details.open = true;
        const summary = document.createElement("summary");
        summary.textContent = "💭 размышления";
        const pre = document.createElement("pre");
        details.append(summary, pre);
        $("messages").appendChild(details);
        streamReasoning = pre;
    }
    streamReasoning.textContent += text;
    scrollChat();
}

function resetStream() {
    streamBubble = null;
    streamReasoning = null;
}

function addToolCard(id, name, args) {
    const details = document.createElement("details");
    details.className = "tool-card running";
    details.open = true;
    const summary = document.createElement("summary");
    summary.innerHTML = `<span class="status-dot">⏳</span>`;
    summary.append(document.createTextNode(` ${name} `));
    const argsEl = document.createElement("div");
    argsEl.className = "args";
    argsEl.textContent = args || "";
    const resultEl = document.createElement("div");
    resultEl.className = "args";
    resultEl.hidden = true;
    details.append(summary, argsEl, resultEl);
    $("messages").appendChild(details);
    toolCards.set(id, { details, summary, resultEl });
    scrollChat();
}

function finishToolCard(id, result) {
    const card = toolCards.get(id);
    if (!card) return;
    card.details.classList.remove("running");
    card.details.classList.add("done");
    card.details.open = false;
    card.summary.querySelector(".status-dot").textContent = "✅";
    card.resultEl.textContent = result || "";
    card.resultEl.hidden = false;
}

function scrollChat() {
    const el = $("messages");
    el.scrollTop = el.scrollHeight;
}

function setRunning(value) {
    running = value;
    updateComposerState();
}

function updateComposerState() {
    const hasUserMsg = !!document.querySelector("#messages .msg.user");
    $("btnSend").disabled = running;
    $("btnStop").hidden = !running;
    $("btnContinue").disabled = running || !hasUserMsg;
}

// ── История ──────────────────────────────────────────────────────────────────────────

async function reloadHistory() {
    const messages = await api("/api/history");
    const container = $("messages");
    container.innerHTML = "";
    resetStream();
    toolCards.clear();

    for (const message of messages) {
        if (message.role === "user") {
            addMessage("user", message.content);
        } else if (message.role === "assistant") {
            if (message.reasoning) {
                const details = document.createElement("details");
                details.className = "reasoning";
                const summary = document.createElement("summary");
                summary.textContent = "💭 размышления";
                const pre = document.createElement("pre");
                pre.textContent = message.reasoning;
                details.append(summary, pre);
                $("messages").appendChild(details);
            }
            if (message.content) addMessage("assistant", message.content);
            for (const call of message.toolCalls || []) {
                addToolCard(call.id, call.name, call.arguments);
                finishToolCard(call.id, "(результат в журнале сессии)");
            }
        } else if (message.role === "tool") {
            const card = toolCards.get(message.toolCallId);
            if (card) {
                card.resultEl.textContent = message.content;
                card.resultEl.hidden = false;
            }
        }
    }
    scrollChat();
    updateComposerState();
}

// ── Отправка ─────────────────────────────────────────────────────────────────────────

async function send() {
    const input = $("input");
    const text = input.value.trim();
    if ((!text && pendingAttachments.length === 0) || running) return;
    $("welcomeCard")?.remove();
    input.value = "";

    // Вложения анонсим в тексте — агент читает файлы через read_file.
    let fullText = text;
    if (pendingAttachments.length > 0) {
        const paths = pendingAttachments.map((a) => a.path).join(", ");
        fullText = (text ? text + "\n\n" : "") + "[Приложены файлы (читай через read_file): " + paths + "]";
    }
    pendingAttachments = [];
    renderAttachChips();

    addMessage("user", fullText);
    resetStream();
    setRunning(true);
    try {
        await api("/api/chat", { method: "POST", json: { text: fullText } });
    } catch (error) {
        setRunning(false);
        addMessage("error", "⚠ " + error.message);
    }
}

// ── Console (PTY) ────────────────────────────────────────────────────────────────────

let selectedSession = null;
let consoleCursor = 0;
let consoleTimer = null;

function startConsolePolling() {
    if (consoleTimer) return;
    consoleTimer = setInterval(pollConsole, 1200);
    pollConsole();
}

async function pollConsole() {
    try {
        const sessions = await api("/api/console/sessions");
        renderSessionList(sessions);
        if (selectedSession === null && sessions.length > 0) {
            // Автовыбор самой свежей сессии, чтобы консоль не была пустой.
            selectedSession = sessions[sessions.length - 1].id;
            consoleCursor = 0;
            $("consoleOutput").textContent = "";
        }
        if (selectedSession !== null && !sessions.some((s) => s.id === selectedSession)) {
            selectedSession = null; // сессию снесли
        }
        if (selectedSession !== null) {
            const output = await api(`/api/console/sessions/${selectedSession}/output?from=${consoleCursor}`);
            if (output.text) {
                const pre = $("consoleOutput");
                const nearBottom = pre.scrollTop + pre.clientHeight >= pre.scrollHeight - 40;
                pre.textContent += output.text;
                consoleCursor = output.nextFrom;
                if (nearBottom) pre.scrollTop = pre.scrollHeight;
            }
        }
    } catch { /* сервер недоступен — повторим в следующий тик */ }
}

function renderSessionList(sessions) {
    const list = $("sessionList");
    $("sessionCount").textContent = sessions.length ? `${sessions.length} сессий` : "";
    const signature = sessions.map((s) => `${s.id}:${s.running}:${s.exitCode}`).join("|");
    if (list.dataset.signature === signature) return;
    list.dataset.signature = signature;
    list.innerHTML = "";
    for (const session of sessions) {
        const pill = document.createElement("span");
        pill.className = "session-pill" + (session.id === selectedSession ? " active" : "");
        const dot = document.createElement("span");
        dot.className = "dot" + (session.running ? " live" : "");
        const cmd = document.createElement("span");
        cmd.className = "cmd";
        cmd.textContent = `#${session.id} ${session.command}`;
        cmd.title = session.command;
        pill.append(dot, cmd);
        if (!session.running) {
            const code = document.createElement("span");
            code.className = "muted";
            code.textContent = ` (exit ${session.exitCode})`;
            pill.append(code);
        }
        const kill = document.createElement("button");
        kill.className = "kill";
        kill.textContent = "✕";
        kill.title = "Убить процесс";
        kill.onclick = async (event) => {
            event.stopPropagation();
            await api(`/api/console/sessions/${session.id}/kill`, { method: "POST" });
        };
        pill.append(kill);
        pill.onclick = () => selectSession(session.id);
        list.appendChild(pill);
    }
}

function selectSession(id) {
    selectedSession = id;
    consoleCursor = 0;
    $("consoleOutput").textContent = "";
    $("sessionList").dataset.signature = ""; // принудительная перерисовка пилюль
    pollConsole();
}

// ── Настройки ────────────────────────────────────────────────────────────────────────

async function openSettings() {
    const state = await api("/api/state");
    $("setBaseUrl").value = state.llm.baseUrl || "";
    $("setApiKey").value = state.llm.apiKey || "";
    $("setModel").value = state.llm.model || "";
    $("setTemp").value = state.llm.temperature;
    $("setTokens").value = state.llm.maxTokens;
    $("setWorkDir").value = state.workDir || "";
    $("setPassword").value = "";
    $("setCloudflared").value = state.tunnel.cloudflaredPath || "";
    $("portLabel").textContent = `${state.server.bind}:${state.server.port}`;
    $("settingsOverlay").hidden = false;
}

async function saveSettings() {
    const server = lastState?.server || { port: 5077, bind: "localhost" };
    const body = {
        llm: {
            baseUrl: $("setBaseUrl").value.trim(),
            apiKey: $("setApiKey").value,
            model: $("setModel").value.trim(),
            temperature: parseFloat($("setTemp").value) || 0.6,
            maxTokens: parseInt($("setTokens").value, 10) || 4096,
        },
        server: {
            port: server.port,
            bindAddress: server.bind,
        },
        tunnel: { cloudflaredPath: $("setCloudflared").value.trim() },
        workDir: $("setWorkDir").value.trim(),
    };
    const password = $("setPassword").value;
    if (password) body.server.password = password; // пусто = не менять
    await api("/api/settings", { method: "POST", json: body });
    $("settingsOverlay").hidden = true;
    await refreshState();
    if (lastState?.llm?.baseUrl) {
        $("welcomeCard")?.remove(); // ручная настройка закрыла первый запуск
    }
}

// ── Статус-бар ───────────────────────────────────────────────────────────────────────

let lastState = null;

async function refreshState() {
    lastState = await api("/api/state");
    renderState(lastState);
}

function renderState(state) {
    const llmChip = $("llmChip");
    if (state.llm.baseUrl) {
        let host = state.llm.baseUrl;
        try { host = new URL(state.llm.baseUrl).host; } catch { /* как есть */ }
        llmChip.textContent = `LLM: ${host}`;
        llmChip.className = "chip ok";
    } else {
        llmChip.textContent = "LLM: не настроен";
        llmChip.className = "chip warn";
    }
    renderTunnel(state.tunnel);
    shareInfo = state.share;
    renderShareChip(state.share);
    if ($("effortSelect") && state.llm.reasoningEffort) {
        $("effortSelect").value = state.llm.reasoningEffort;
    }
    setRunning(state.agentRunning);
}

function renderTunnel(tunnel) {
    const chip = $("tunnelChip");
    const link = $("tunnelLink");
    const button = $("btnTunnel");
    switch (tunnel.state) {
        case "Running":
            chip.textContent = "туннель: вкл";
            chip.className = "chip ok";
            link.hidden = false;
            link.textContent = "🔗 " + tunnel.url;
            link.href = tunnel.url;
            button.textContent = "■ стоп";
            break;
        case "Starting":
            chip.textContent = "туннель: запускается…";
            chip.className = "chip warn";
            link.hidden = true;
            button.textContent = "…";
            break;
        case "Downloading":
            chip.textContent = "туннель: качаю cloudflared…";
            chip.className = "chip warn";
            link.hidden = true;
            button.textContent = "…";
            break;
        case "Failed":
            chip.textContent = "туннель: ошибка";
            chip.className = "chip err";
            chip.title = tunnel.error || "";
            link.hidden = true;
            button.textContent = "▶ туннель";
            break;
        default:
            chip.textContent = "туннель: выкл";
            chip.className = "chip";
            chip.title = "";
            link.hidden = true;
            button.textContent = "▶ туннель";
    }
}

// ── Welcome-карточка (гость при первом запуске: вставь бандл или найди локальную модель) ──

function renderWelcomeCard() {
    if ($("welcomeCard")) return;

    const card = document.createElement("div");
    card.className = "welcome-card";
    card.id = "welcomeCard";

    const title = document.createElement("div");
    title.className = "welcome-title";
    title.textContent = "Позови Квена на помощь";

    const sub = document.createElement("div");
    sub.className = "welcome-sub";
    sub.textContent = "Вставь настройки от друга — ссылку или конфиг, который он прислал:";

    const input = document.createElement("textarea");
    input.id = "welcomeInput";
    input.rows = 3;
    input.placeholder = "https://xxx.trycloudflare.com/v1";

    const buttons = document.createElement("div");
    buttons.className = "welcome-buttons";

    const connectButton = document.createElement("button");
    connectButton.id = "btnWelcomeConnect";
    connectButton.className = "primary";
    connectButton.textContent = "Подключиться";
    connectButton.onclick = connectPasted;

    const localButton = document.createElement("button");
    localButton.id = "btnWelcomeLocal";
    localButton.textContent = "Найти локальную модель";
    localButton.onclick = findLocalModel;

    buttons.append(connectButton, localButton);

    const status = document.createElement("div");
    status.id = "welcomeStatus";
    status.className = "muted";

    const localList = document.createElement("div");
    localList.id = "welcomeLocalList";

    const foot = document.createElement("div");
    foot.className = "welcome-foot";
    foot.textContent = "Ручная настройка — ⚙ в шапке.";

    card.append(title, sub, input, buttons, status, localList, foot);
    $("messages").appendChild(card);

    input.addEventListener("keydown", (event) => {
        if (event.key === "Enter" && !event.shiftKey) {
            event.preventDefault();
            connectPasted();
        }
    });
    scrollChat();
}

async function connectPasted() {
    const input = $("welcomeInput");
    const text = input.value.trim();
    if (!text) return;

    const status = $("welcomeStatus");
    const button = $("btnWelcomeConnect");
    status.textContent = "Подключаемся…";
    button.disabled = true;
    try {
        const result = await api("/api/connect", { method: "POST", json: { text } });
        if (result.ok) {
            $("welcomeCard")?.remove();
            addNote("✓ Квен подключён" + (result.model ? ": " + result.model : "") + ". Пиши, что нужно сделать.");
            await refreshState();
        } else {
            status.textContent = "⚠ " + (result.error || "Не получилось подключиться");
        }
    } catch (error) {
        status.textContent = "⚠ " + error.message;
    } finally {
        button.disabled = false;
    }
}

async function findLocalModel() {
    const status = $("welcomeStatus");
    const list = $("welcomeLocalList");
    status.textContent = "Ищем локальные модели…";
    list.innerHTML = "";
    try {
        const result = await api("/api/share/detect", { method: "POST" });
        const candidates = result.candidates || [];
        if (candidates.length === 0) {
            status.textContent = "Локальных моделей не нашли — вставь настройки от друга или укажи порт вручную в ⚙.";
            return;
        }

        status.textContent = "";
        for (const candidate of candidates) {
            const button = document.createElement("button");
            button.className = "candidate";
            button.textContent = `Порт ${candidate.port} · ${candidate.flavor}` +
                (candidate.model ? ` · ${candidate.model}` : "");
            button.onclick = () => connectLocal(candidate.port, candidate.model);
            list.appendChild(button);
        }
    } catch (error) {
        status.textContent = "⚠ " + error.message;
    }
}

async function connectLocal(port, model) {
    const status = $("welcomeStatus");
    status.textContent = "Подключаемся…";
    try {
        const result = await api("/api/connect/local", { method: "POST", json: { port, model: model || null } });
        if (result.ok) {
            $("welcomeCard")?.remove();
            addNote("✓ Подключился к локальной модели" + (result.model ? ": " + result.model : "") + ".");
            await refreshState();
        } else {
            status.textContent = "⚠ " + (result.error || "Не получилось подключиться");
        }
    } catch (error) {
        status.textContent = "⚠ " + error.message;
    }
}

// ── Поделиться моделью (хост: детект → туннель на порт → бандл конфига) ────────────────

let shareInfo = null;
let detecting = false;

function renderShareChip(share) {
    const chip = $("shareChip");
    if (!chip) return;
    switch (share?.state) {
        case "Running":
            chip.textContent = "модель: вкл";
            chip.className = "chip ok";
            chip.title = share.url || "";
            break;
        case "Starting":
            chip.textContent = "модель: запускается…";
            chip.className = "chip warn";
            chip.title = "";
            break;
        case "Downloading":
            chip.textContent = "модель: качаю cloudflared…";
            chip.className = "chip warn";
            chip.title = "";
            break;
        case "Failed":
            chip.textContent = "модель: ошибка";
            chip.className = "chip err";
            chip.title = share.error || "";
            break;
        default:
            chip.textContent = "модель: выкл";
            chip.className = "chip";
            chip.title = "";
    }
}

async function refreshShare() {
    const state = await api("/api/state");
    shareInfo = state.share;
    renderShareChip(shareInfo);
    if (!$("shareOverlay").hidden) renderShareDialog(shareInfo);
}

async function openShare() {
    $("shareOverlay").hidden = false;
    await refreshShare();
    const state = shareInfo?.state || "Stopped";
    if (state === "Stopped" || state === "Failed") {
        await runDetect();
    }
}

async function runDetect() {
    detecting = true;
    $("shareDetecting").hidden = false;
    $("shareDetecting").textContent = "Ищем локальные модели…";
    $("shareCandidates").innerHTML = "";
    try {
        const result = await api("/api/share/detect", { method: "POST" });
        renderCandidates(result.candidates || []);
    } catch (error) {
        $("shareDetecting").textContent = "Не получилось проверить порты: " + error.message;
    } finally {
        detecting = false;
        renderShareDialog(shareInfo);
    }
}

function renderCandidates(candidates) {
    const box = $("shareCandidates");
    box.innerHTML = "";
    if (candidates.length === 0) {
        const note = document.createElement("p");
        note.className = "muted";
        note.textContent = "Локальных моделей не нашли — укажи порт вручную ниже.";
        box.appendChild(note);
        return;
    }
    for (const candidate of candidates) {
        const button = document.createElement("button");
        button.className = "candidate";
        button.textContent = `Порт ${candidate.port} · ${candidate.flavor}` +
            (candidate.model ? ` · ${candidate.model}` : "");
        button.onclick = () => startShare(candidate.port, candidate.model);
        box.appendChild(button);
    }
}

function renderShareDialog(share) {
    const state = share?.state || "Stopped";
    const running = state === "Running";
    const starting = state === "Starting" || state === "Downloading";

    $("shareRunning").hidden = !running;
    $("shareManual").hidden = running || starting;
    $("shareDetecting").hidden = !(starting || detecting);
    $("shareCandidates").hidden = running || starting;

    if (starting) {
        $("shareDetecting").textContent = state === "Downloading"
            ? "Скачиваем cloudflared…"
            : "Запускаем туннель…";
    }
    if (running) {
        $("shareUrlLink").textContent = "🔗 " + share.url;
        $("shareUrlLink").href = share.url;
        $("shareBundle").value = share.bundle || "";
    }
}

async function startShare(port, model) {
    try {
        shareInfo = await api("/api/share/start", { method: "POST", json: { port, model: model || null } });
        renderShareChip(shareInfo);
        renderShareDialog(shareInfo);
    } catch (error) {
        toast("Не удалось поделиться моделью: " + error.message, "error");
    }
}

/// «8001» → 8001; «http://127.0.0.1:8001/v1» → 8001; мусор → null.
function parsePort(raw) {
    if (/^\d+$/.test(raw)) return parseInt(raw, 10);
    try {
        const url = new URL(raw.includes("://") ? raw : "http://" + raw);
        if (url.port) return parseInt(url.port, 10);
        return url.protocol === "https:" ? 443 : 80;
    } catch {
        return null;
    }
}

$("btnShare").onclick = () => openShare().catch((error) => toast(error.message, "error"));
$("btnShareClose").onclick = () => { $("shareOverlay").hidden = true; };

$("btnShareStart").onclick = async () => {
    const port = parsePort($("sharePortInput").value.trim());
    if (!port || port < 1 || port > 65535) {
        toast("Укажи порт числом (например 8001) или полный URL сервера.", "warn");
        return;
    }

    // Мягкая проверка: если на порту никто не ответил — спросим, туннелировать ли всё равно.
    let model = null;
    try {
        const probe = await api("/api/share/probe", { method: "POST", json: { port } });
        model = probe.model;
        if (!probe.found &&
            !(await ask({ message: `На порту ${port} никто не ответил. Всё равно туннелировать?`, okLabel: "Туннелировать" }))) {
            return;
        }
    } catch { /* не проверили — даём туннелировать */ }

    await startShare(port, model);
};

$("btnShareStop").onclick = async () => {
    try {
        await api("/api/share/stop", { method: "POST" });
        await refreshShare();
        await runDetect();
    } catch (error) {
        toast("Туннель: " + error.message, "error");
    }
};

$("btnCopyBundle").onclick = async () => {
    const textarea = $("shareBundle");
    textarea.select();
    try {
        await navigator.clipboard.writeText(textarea.value);
    } catch {
        document.execCommand("copy"); // старый браузер — через выделение
    }
    const button = $("btnCopyBundle");
    button.textContent = "✓ Скопировано";
    setTimeout(() => { button.textContent = "Скопировать конфиг"; }, 2000);
};

// ── Инициализация ────────────────────────────────────────────────────────────────────

$("btnSend").onclick = send;
$("btnStop").onclick = () => api("/api/stop", { method: "POST" });
$("effortSelect").onchange = async () => {
    const effort = $("effortSelect").value;
    try {
        await api("/api/effort", { method: "POST", json: { effort } });
    } catch (error) {
        toast("Effort: " + error.message, "error");
    }
};

// Вложения: 📎 → загрузка в workdir/attachments → чипы над полем ввода.
$("fileInput").onchange = async (event) => {
    const files = event.target.files;
    if (!files || files.length === 0) return;
    for (const file of files) {
        try {
            const result = await api("/api/attach?name=" + encodeURIComponent(file.name), {
                method: "POST",
                body: file,
            });
            pendingAttachments.push(result);
        } catch (error) {
            toast("Не удалось загрузить " + file.name + ": " + error.message, "error");
        }
    }
    event.target.value = ""; // чтобы тот же файл можно было выбрать снова
    renderAttachChips();
};

function renderAttachChips() {
    const box = $("attachChips");
    box.innerHTML = "";
    if (pendingAttachments.length === 0) {
        box.hidden = true;
        return;
    }
    box.hidden = false;
    for (const att of pendingAttachments) {
        const chip = document.createElement("span");
        chip.className = "attach-chip";
        const label = document.createElement("span");
        label.textContent = att.name;
        label.title = att.path;
        const remove = document.createElement("button");
        remove.textContent = "✕";
        remove.title = "Убрать вложение";
        remove.onclick = () => {
            pendingAttachments = pendingAttachments.filter((a) => a !== att);
            renderAttachChips();
        };
        chip.append(label, remove);
        box.appendChild(chip);
    }
}

// «Продолжить» (▶): ход по текущей истории без нового сообщения.
$("btnContinue").onclick = async () => {
    setRunning(true);
    try {
        await api("/api/continue", { method: "POST" });
    } catch (error) {
        setRunning(false);
        toast("Продолжить: " + error.message, "error");
    }
};
$("input").addEventListener("keydown", (event) => {
    if (event.key === "Enter" && !event.shiftKey) {
        event.preventDefault();
        send();
    }
});
$("btnSettings").onclick = openSettings;
$("btnSaveSettings").onclick = () => saveSettings().catch((e) => toast(e.message, "error"));
$("btnCloseSettings").onclick = () => { $("settingsOverlay").hidden = true; };
async function clearChat() {
    if (!(await ask({ message: "Сбросить историю чата?", okLabel: "Сбросить", danger: true }))) return;
    await api("/api/reset", { method: "POST" });
    $("settingsOverlay").hidden = true;
}
$("btnResetChat").onclick = clearChat;
$("btnClearChat").onclick = clearChat;
$("btnTunnel").onclick = async () => {
    try {
        if (lastState && lastState.tunnel.state === "Running") {
            await api("/api/tunnel/stop", { method: "POST" });
        } else {
            await api("/api/tunnel/start", { method: "POST" });
        }
        await refreshState();
    } catch (error) {
        toast("Туннель: " + error.message, "error");
    }
};

(async function init() {
    try {
        await refreshState();
        await reloadHistory();
        if (!lastState?.llm?.baseUrl) {
            renderWelcomeCard();
        }
        connectEvents();
        startConsolePolling();
        // Периодически обновляем статус (туннель мог упасть).
        setInterval(() => refreshState().catch(() => {}), 15000);
    } catch (error) {
        addMessage("error", "⚠ " + error.message);
    }
})();