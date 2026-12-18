/* QwenMicroHarness UI: чат (SSE-стрим), console (PTY), «Обмен» (где ЛЛМ + конфиг в обе стороны + туннель), настройки. */
"use strict";

const $ = (id) => document.getElementById(id);

let harnessKey = sessionStorage.getItem("harnessKey") || "";
let running = false;
let streamBubble = null;   // текущий стримящийся assistant-баббл
let streamReasoning = null;
const toolCards = new Map(); // id вызова → DOM-карточка
let pendingAttachments = []; // загруженные, но ещё не отправленные вложения
let lastState = null;
let shareInfo = null;
let detecting = false;
let shareReadyNotified = false; // чтобы «Конфиг готов» не задвоился

// ── Уведомления и подтверждения (свои, вместо нативных alert/confirm/prompt) ──────────

const _toastSeen = new Map();
function toast(message, kind = "info") {
    // Дедуп: одинаковые сообщения не спамим стопкой (иначе flood при ошибках туннеля).
    const now = Date.now();
    const last = _toastSeen.get(message);
    if (last && now - last < 5000) return;
    _toastSeen.set(message, now);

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
            // Текущий текстовый отрезок хода закончился (модель перешла к тулзе).
            // Сбрасываем стрим — следующий контент/размышления нового хода встанут
            // в НОВЫЙ баббл под карточкой, а не допишутся в старый сверху.
            resetStream();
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
        case "share":
            // Статусы туннелей — обновляем чипы и открытое окно «Обмен».
            refreshState().catch(() => { });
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
let lastSeenNewestId = null; // id самой свежей сессии на прошлом опросе (для авто-следования)

function startConsolePolling() {
    if (consoleTimer) return;
    consoleTimer = setInterval(pollConsole, 1200);
    pollConsole();
}

async function pollConsole() {
    try {
        const sessions = await api("/api/console/sessions");
        const newest = sessions.length > 0 ? sessions[sessions.length - 1].id : null;

        // Авто-следование: как только появилась новая сессия — прыгаем на неё,
        // чтобы консоль показывала «последнюю которая была вызвана». Ручной выбор
        // (клик по пилюле) держим, пока не приедет новая сессия.
        if (newest !== null && newest !== lastSeenNewestId) {
            lastSeenNewestId = newest;
            selectedSession = newest;
            consoleCursor = 0;
            $("consoleOutput").textContent = "";
        }

        if (selectedSession !== null && !sessions.some((s) => s.id === selectedSession)) {
            selectedSession = null; // сессию снесли
        }
        if (selectedSession === null && newest !== null) {
            selectedSession = newest;
            consoleCursor = 0;
            $("consoleOutput").textContent = "";
        }

        renderSessionList(sessions);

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
    // selectedSession в signature: когда авто-следование переключает активную сессию,
    // пилюли должны перерисоваться (иначе signature не меняется и класс active устаревает).
    const signature = selectedSession + ":" + sessions.map((s) => `${s.id}:${s.running}:${s.exitCode}`).join("|");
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

// ── «Обмен»: где ЛЛМ + конфиг (в обе стороны через одно поле) + туннель ───────────────

function openExchange() {
    $("exchangeOverlay").hidden = false;
    refreshState().catch((error) => toast(error.message, "error"));
}

function closeExchange() {
    $("exchangeOverlay").hidden = true;
}

function renderExchange(state) {
    // Где ЛЛМ.
    const llmStatus = $("exLlmStatus");
    if (state.llm.baseUrl) {
        let host = state.llm.baseUrl;
        try { host = new URL(state.llm.baseUrl).host; } catch { /* как есть */ }
        llmStatus.textContent = `LLM: ${host}` + (state.llm.model ? ` · ${state.llm.model}` : "");
        llmStatus.className = "ex-status";
    } else {
        llmStatus.textContent = "LLM не подключён — вставь конфиг от друга или сделай свой.";
        llmStatus.className = "ex-status muted";
    }

    // «Дать модель другу»: состояние модель-туннеля + готовый конфиг в своём поле.
    const share = state.share;
    const shareState = $("exShareState");
    const providerName = share?.provider ? ` · ${providerLabel(share.provider)}` : "";
    switch (share?.state) {
        case "Running": shareState.textContent = `модель-туннель: вкл${providerName} (порт ${share.port})`; break;
        case "Starting": case "Downloading": shareState.textContent = "модель-туннель: запускается…"; break;
        case "Failed": shareState.textContent = "модель-туннель: ошибка"; break;
        default: shareState.textContent = "модель-туннель: выкл";
    }

    // Кнопки провайдеров: зелёным горит тот, чей туннель сейчас поднят.
    document.querySelectorAll(".provider-btn").forEach((btn) => {
        btn.classList.toggle("active", share?.state === "Running" && share.provider === btn.dataset.provider);
    });

    $("exShareStop").hidden = share?.state !== "Running";
    // Копировать можно только когда мост реально поднят, а не «в процессе».
    $("btnExCopy").disabled = share?.state !== "Running";
    if (share?.state === "Running" && share.bundle) {
        $("exShareBundle").value = share.bundle;
        if (!shareReadyNotified) {
            shareReadyNotified = true;
            toast("Конфиг готов — копируй и отправляй другу.", "ok");
        }
    } else {
        // Мост не активен — не оставляем протухший конфиг в поле.
        $("exShareBundle").value = "";
        shareReadyNotified = false;
    }
}

// ── Статус-бар ───────────────────────────────────────────────────────────────────────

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

    const uiTunnel = $("btnUiTunnel");
    const tunnelLink = $("tunnelLink");
    switch (state.tunnel.state) {
        case "Running":
            uiTunnel.textContent = "🌐 туннель: вкл";
            uiTunnel.className = "chip ok";
            tunnelLink.hidden = false;
            tunnelLink.textContent = "🔗 " + state.tunnel.url;
            tunnelLink.href = state.tunnel.url;
            break;
        case "Starting":
        case "Downloading":
            uiTunnel.textContent = "🌐 туннель: …";
            uiTunnel.className = "chip warn";
            tunnelLink.hidden = true;
            break;
        case "Failed":
            uiTunnel.textContent = "🌐 туннель: ошибка";
            uiTunnel.className = "chip err";
            tunnelLink.hidden = true;
            break;
        default:
            uiTunnel.textContent = "🌐 туннель: выкл";
            uiTunnel.className = "chip";
            tunnelLink.hidden = true;
    }

    shareInfo = state.share;
    if ($("effortSelect") && state.llm.reasoningEffort) {
        $("effortSelect").value = state.llm.reasoningEffort;
    }
    setRunning(state.agentRunning);

    if (!$("exchangeOverlay").hidden) renderExchange(state);
}

// ── «Обмен»: конфиг в обе стороны ────────────────────────────────────────────────────

// «Вот тебе конфиг» — читаем то, что в поле, и подключаемся.
async function connectPasted() {
    const text = $("exBundle").value.trim();
    if (!text) {
        toast("Вставь конфиг от друга — или нажми «Сделать конфиг».", "warn");
        return;
    }

    const button = $("btnExConnect");
    button.disabled = true;
    try {
        const result = await api("/api/connect", { method: "POST", json: { text } });
        if (result.ok) {
            closeExchange();
            toast("✓ Квен подключён" + (result.model ? ": " + result.model : "") + ". Пиши, что нужно сделать.", "ok");
            await refreshState();
        } else {
            toast(result.error || "Не получилось подключиться", "error");
        }
    } catch (error) {
        toast(error.message, "error");
    } finally {
        button.disabled = false;
    }
}

// ── «Дать модель другу»: кнопки провайдеров туннеля ──────────────────────────────────
// Нажатие на провайдера поднимает туннель к указанному порту (гася прошлый, любой).
// Пока идёт попытка — интерфейс заблокирован; туннель поднялся — конфиг в поле,
// кнопка провайдера зеленеет.

let providerAttempt = false;      // защита от двойного клика
let lastDetectedPort = null;      // порт последней найденной модели (фолбэк, если поле пустое)
let lastDetectedModel = null;

const PROVIDER_LABELS = { cloudflare: "Cloudflare", serveo: "Serveo" };
function providerLabel(provider) { return PROVIDER_LABELS[provider] || provider; }

function setProvidersBlocked(blocked) {
    document.querySelectorAll(".provider-btn").forEach((btn) => { btn.disabled = blocked; });
    $("btnDetectGive").disabled = blocked;
    $("exSharePort").disabled = blocked;
}

// Ждём, пока туннель поднимется (Running) или упадёт (Failed); опрашиваем state,
// чтобы не зависеть от того, дойдёт ли SSE-событие.
async function waitForShareState(maxSeconds) {
    for (let i = 0; i < maxSeconds; i++) {
        await new Promise((resolve) => setTimeout(resolve, 1000));
        const st = await api("/api/state");
        lastState = st;
        renderState(st);
        if (st.share?.state === "Running") return "Running";
        if (st.share?.state === "Failed") return "Failed";
    }
    return "Timeout";
}

async function startProvider(provider) {
    if (providerAttempt) return;

    // Порт: из поля, иначе — порт последней найденной модели.
    let port = parsePort($("exSharePort").value.trim());
    if (!port && lastDetectedPort) port = lastDetectedPort;
    if (!port || port < 1 || port > 65535) {
        toast("Сначала укажи порт (или найди локальную модель).", "warn");
        return;
    }
    const model = lastDetectedModel;

    providerAttempt = true;
    setProvidersBlocked(true);
    $("exProviderStatus").textContent = `Подключаюсь через ${providerLabel(provider)}…`;

    try {
        await api("/api/share/start", { method: "POST", json: { port, model: model || null, provider } });
        const result = await waitForShareState(45);
        if (result === "Running") {
            $("exProviderStatus").textContent = "";
            toast("✓ Туннель поднят — конфиг готов, копируй и отправляй другу.", "ok");
        } else if (result === "Failed") {
            const err = lastState?.share?.error;
            $("exProviderStatus").textContent = "Ошибка — попробуй другого провайдера.";
            toast("Туннель не поднялся: " + (err || "неизвестная ошибка"), "error");
        } else {
            $("exProviderStatus").textContent = "Не дождались ответа — попробуй ещё раз.";
            toast("Туннель не поднялся за отведённое время.", "warn");
        }
    } catch (error) {
        $("exProviderStatus").textContent = "Ошибка.";
        toast("Не удалось поднять туннель: " + error.message, "error");
    } finally {
        providerAttempt = false;
        setProvidersBlocked(false);
        await refreshState();
    }
}

// «Скопировать» — забираем то, что в поле (свой конфиг или чужой).
async function copyBundle() {
    const textarea = $("exShareBundle");
    if (!textarea.value.trim()) {
        toast("Пока нечего копировать — сначала «Сделать конфиг».", "warn");
        return;
    }
    textarea.select();
    try {
        await navigator.clipboard.writeText(textarea.value);
    } catch {
        document.execCommand("copy"); // старый браузер — через выделение
    }
    const button = $("btnExCopy");
    button.textContent = "✓ Скопировано";
    setTimeout(() => { button.textContent = "Скопировать конфиг"; }, 2000);
}

async function connectLocal(port, model) {
    try {
        const result = await api("/api/connect/local", { method: "POST", json: { port, model: model || null } });
        if (result.ok) {
            closeExchange();
            toast("✓ Подключился к локальной модели" + (result.model ? ": " + result.model : "") + ".", "ok");
            await refreshState();
        } else {
            toast(result.error || "Не получилось подключиться", "error");
        }
    } catch (error) {
        toast(error.message, "error");
    }
}

async function runDetect() {
    detecting = true;
    $("exDetectingLocal").hidden = false;
    $("exDetectingLocal").textContent = "Ищем локальные модели…";
    $("exLocalList").innerHTML = "";
    $("exGiveList").innerHTML = "";
    try {
        const result = await api("/api/share/detect", { method: "POST" });
        renderCandidates(result.candidates || []);
    } catch (error) {
        $("exDetectingLocal").textContent = "Не получилось проверить порты: " + error.message;
    } finally {
        detecting = false;
    }
}

function renderCandidates(candidates) {
    const local = $("exLocalList");
    const give = $("exGiveList");
    local.innerHTML = "";
    give.innerHTML = "";
    if (candidates.length === 0) {
        const note = document.createElement("p");
        note.className = "muted";
        note.textContent = "Локальных моделей не нашли — укажи порт вручную.";
        local.appendChild(note);
        return;
    }
    // Фолбэк для кнопок провайдеров: порт/модель первой найденной модели.
    lastDetectedPort = candidates[0].port;
    lastDetectedModel = candidates[0].model;
    for (const candidate of candidates) {
        const label = `Порт ${candidate.port} · ${candidate.flavor}` +
            (candidate.model ? ` · ${candidate.model}` : "");

        // Вкладка «Локальная модель»: подключиться (ничего не туннелируется).
        const localRow = document.createElement("div");
        localRow.className = "candidate found";
        const lLabel = document.createElement("span");
        lLabel.textContent = label;
        const lBtn = document.createElement("button");
        lBtn.textContent = "Подключиться";
        lBtn.onclick = () => connectLocal(candidate.port, candidate.model);
        localRow.append(lLabel, lBtn);
        local.appendChild(localRow);

        // Вкладка «Дать модель другу»: выбрать порт — туннель поднимет кнопка провайдера.
        const giveRow = document.createElement("div");
        giveRow.className = "candidate found";
        const gLabel = document.createElement("span");
        gLabel.textContent = label;
        const gBtn = document.createElement("button");
        gBtn.textContent = "Использовать порт";
        gBtn.onclick = () => {
            $("exSharePort").value = candidate.port;
            lastDetectedPort = candidate.port;
            lastDetectedModel = candidate.model;
        };
        giveRow.append(gLabel, gBtn);
        give.appendChild(giveRow);
    }
}

// ── «Обмен»: туннель на интерфейс ────────────────────────────────────────────────────

async function toggleUiTunnel() {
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

// ── Настройки ────────────────────────────────────────────────────────────────────────

async function openSettings() {
    const state = await api("/api/state");
    $("setApiKey").value = state.llm.apiKey || "";
    $("setModel").value = state.llm.model || "";
    $("setTemp").value = state.llm.temperature;
    $("setTokens").value = state.llm.maxTokens;
    $("setWorkDir").value = state.workDir || "";
    $("setPassword").value = "";
    $("setCloudflared").value = state.tunnel.cloudflaredPath || "";
    $("setSystemPrompt").value = state.systemPrompt || "";
    $("portLabel").textContent = `${state.server.bind}:${state.server.port}`;
    $("settingsOverlay").hidden = false;
}

async function saveSettings() {
    const server = lastState?.server || { port: 5077, bind: "localhost" };
    const body = {
        llm: {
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
        systemPrompt: $("setSystemPrompt").value, // пусто = вернуться к встроенному промпту
    };
    const password = $("setPassword").value;
    if (password) body.server.password = password; // пусто = не менять
    await api("/api/settings", { method: "POST", json: body });
    $("settingsOverlay").hidden = true;
    await refreshState();
}

// ── Инициализация ────────────────────────────────────────────────────────────────────

$("btnExchange").onclick = openExchange;
$("llmChip").onclick = openExchange;
$("btnUiTunnel").onclick = toggleUiTunnel;
$("btnExClose").onclick = closeExchange;
$("btnExConnect").onclick = connectPasted;
$("btnExCopy").onclick = copyBundle;
$("btnDetectLocal").onclick = () => runDetect().catch((error) => toast(error.message, "error"));
$("btnDetectGive").onclick = () => runDetect().catch((error) => toast(error.message, "error"));

// Кнопки провайдеров туннеля: нажатие поднимает туннель этим провайдером
// (гася прошлый) и блокирует интерфейс до результата.
document.querySelectorAll(".provider-btn").forEach((btn) => {
    btn.onclick = () => startProvider(btn.dataset.provider).catch((error) => toast(error.message, "error"));
});

// Три вкладки: локальная / модель друга / дать модель другу.
document.querySelectorAll(".ex-tab").forEach((tab) => {
    tab.onclick = () => {
        document.querySelectorAll(".ex-tab").forEach((t) => t.classList.toggle("active", t === tab));
        $("exPaneLocal").hidden = tab.dataset.tab !== "local";
        $("exPaneFriend").hidden = tab.dataset.tab !== "friend";
        $("exPaneGive").hidden = tab.dataset.tab !== "give";
    };
});
$("exShareStop").onclick = async () => {
    try {
        await api("/api/share/stop", { method: "POST" });
        await refreshState();
    } catch (error) {
        toast("Туннель: " + error.message, "error");
    }
};

// Esc — закрыть верхнее окно (обмен, настройки).
document.addEventListener("keydown", (event) => {
    if (event.key !== "Escape") return;
    if (!$("exchangeOverlay").hidden) closeExchange();
    else if (!$("settingsOverlay").hidden) $("settingsOverlay").hidden = true;
});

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
    resetStream(); // новый ход — новый баббл, а не дописьма в старый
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

(async function init() {
    try {
        await refreshState();
        await reloadHistory();
        if (!lastState?.llm?.baseUrl) openExchange(); // первый запуск: сразу показываем «Обмен»
        connectEvents();
        startConsolePolling();
        // Периодически обновляем статус (туннель мог упасть).
        setInterval(() => refreshState().catch(() => {}), 15000);
    } catch (error) {
        addMessage("error", "⚠ " + error.message);
    }
})();