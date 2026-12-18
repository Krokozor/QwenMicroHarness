using QwenMicroHarness.Core.Tools;

namespace QwenMicroHarness.Core;

/// <summary>
/// Агентный цикл: user-сообщение → LLM (стрим) → tool calls → результаты → LLM → …
/// до текстового ответа. События (токены, reasoning, старт/финиш тулзов) уходят в UI
/// через EventHub. История персистится в ChatStore. Один активный прогон за раз.
/// </summary>
public sealed class AgentLoop
{
    private const int MaxIterations = 32;

    private readonly ChatStore _store;
    private readonly LlmClient _llm;
    private readonly SettingsStore _settings;
    private readonly EventHub _hub;
    private readonly ShellTool _shell;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private CancellationTokenSource? _runCts;

    public AgentLoop(ChatStore store, LlmClient llm, SettingsStore settings, EventHub hub, ShellTool shell)
    {
        _store = store;
        _llm = llm;
        _settings = settings;
        _hub = hub;
        _shell = shell;
    }

    public bool IsRunning => _runCts is not null;

    /// <summary>Запустить прогон в фоне (UI получает события через EventHub).</summary>
    public void Start(string userText)
    {
        if (!_runLock.Wait(0))
        {
            throw new InvalidOperationException("Агент уже работает — дождись ответа или нажми Stop.");
        }

        _store.RepairDanglingToolCalls();
        _store.Add(new ChatMessage { Role = ChatRole.User, Content = userText });

        var cts = new CancellationTokenSource();
        _runCts = cts;
        _ = Task.Run(() => RunAsync(cts.Token));
    }

    /// <summary>
    /// «Продолжить» (▶): прогон по существующей истории без нового user-сообщения.
    /// Нужно после Stop или упора в лимит итераций — агент продолжает с места остановки.
    /// </summary>
    public void Continue()
    {
        if (_store.Messages.Count == 0)
        {
            throw new InvalidOperationException("История пуста — нечего продолжать.");
        }

        if (!_runLock.Wait(0))
        {
            throw new InvalidOperationException("Агент уже работает — дождись ответа или нажми Stop.");
        }

        _store.RepairDanglingToolCalls();

        var cts = new CancellationTokenSource();
        _runCts = cts;
        _ = Task.Run(() => RunAsync(cts.Token));
    }

    /// <summary>Отменить текущий прогон.</summary>
    public void Stop()
    {
        _runCts?.Cancel();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            for (var iteration = 0; iteration < MaxIterations; iteration++)
            {
                ct.ThrowIfCancellationRequested();

                var messages = BuildRequestMessages();
                var turn = new TurnBuilder();

                await foreach (var delta in _llm.StreamAsync(messages, ToolSet.All, _settings.Current, ct))
                {
                    turn.Apply(delta);
                    switch (delta.Kind)
                    {
                        case LlmDeltaKind.Text:
                            _hub.Publish("chat_token", new { text = delta.Text });
                            break;
                        case LlmDeltaKind.Reasoning:
                            _hub.Publish("chat_reasoning", new { text = delta.Text });
                            break;
                    }
                }

                var (content, toolCalls, reasoning) = turn.Build();
                _store.Add(new ChatMessage
                {
                    Role = ChatRole.Assistant,
                    Content = content,
                    Reasoning = string.IsNullOrWhiteSpace(reasoning) ? null : reasoning,
                    ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
                });

                if (toolCalls.Count == 0)
                {
                    break; // финальный текстовый ответ
                }

                foreach (var call in toolCalls)
                {
                    ct.ThrowIfCancellationRequested();
                    _hub.Publish("tool_start", new { id = call.Id, name = call.Name, arguments = call.Arguments });

                    string result;
                    try
                    {
                        result = await ToolSet.ExecuteAsync(
                            call.Name, call.Arguments, _settings.ResolveWorkDir(), _shell, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        result = $"Error: {ex.Message}";
                    }

                    _hub.Publish("tool_end", new { id = call.Id, name = call.Name, result });
                    _store.Add(new ChatMessage { Role = ChatRole.Tool, ToolCallId = call.Id, Content = result });
                }
            }

            _hub.Publish("run_end", new { status = "done" });
        }
        catch (OperationCanceledException)
        {
            _store.RepairDanglingToolCalls();
            _hub.Publish("run_end", new { status = "cancelled" });
        }
        catch (Exception ex)
        {
            _store.RepairDanglingToolCalls();
            _hub.Publish("run_error", new { message = ex is LlmException ? ex.Message : ex.ToString() });
            _hub.Publish("run_end", new { status = "error" });
        }
        finally
        {
            _runCts?.Dispose();
            _runCts = null;
            _runLock.Release();
        }
    }

    private List<ChatMessage> BuildRequestMessages()
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = ChatRole.System, Content = SystemPrompt },
        };
        foreach (var message in _store.Messages)
        {
            if (message.Role != ChatRole.System)
            {
                messages.Add(message);
            }
        }

        return messages;
    }

    /// <summary>Накапливает дельты стрима в ход ассистента.</summary>
    private sealed class TurnBuilder
    {
        private readonly System.Text.StringBuilder _content = new();
        private readonly System.Text.StringBuilder _reasoning = new();
        private readonly Dictionary<int, ToolCall> _calls = [];

        public void Apply(LlmDelta delta)
        {
            switch (delta.Kind)
            {
                case LlmDeltaKind.Text:
                    _content.Append(delta.Text);
                    break;
                case LlmDeltaKind.Reasoning:
                    _reasoning.Append(delta.Text); // preserve thinking: копим в историю хода
                    break;
                case LlmDeltaKind.ToolCallStart:
                    if (!_calls.TryGetValue(delta.ToolIndex, out var call))
                    {
                        call = new ToolCall();
                        _calls[delta.ToolIndex] = call;
                    }

                    if (!string.IsNullOrEmpty(delta.ToolId))
                    {
                        call.Id = delta.ToolId;
                    }

                    if (!string.IsNullOrEmpty(delta.ToolName))
                    {
                        call.Name = delta.ToolName;
                    }

                    break;
                case LlmDeltaKind.ToolCallArgs:
                    if (_calls.TryGetValue(delta.ToolIndex, out var existing))
                    {
                        existing.Arguments += delta.Text;
                    }

                    break;
            }
        }

        public (string Content, List<ToolCall> Calls, string Reasoning) Build()
        {
            var calls = _calls.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToList();
            foreach (var call in calls)
            {
                if (string.IsNullOrEmpty(call.Id))
                {
                    call.Id = "call_" + Guid.NewGuid().ToString("N")[..12];
                }

                if (string.IsNullOrWhiteSpace(call.Arguments))
                {
                    call.Arguments = "{}";
                }
            }

            return (_content.ToString(), calls, _reasoning.ToString());
        }
    }

    private const string SystemPrompt =
        """
        Ты — QwenMicroHarness: минимальный агент-помощник на Windows-машине пользователя. \
        Людей зовут на помощь, когда нужно быстро что-то настроить: llama.cpp, LLM-сервер, \
        туннель, софт. Владелец машины может быть не технически подкован — объясняй простыми \
        словами, что делаешь и зачем.

        У тебя ровно три инструмента:
        - shell — команды в настоящем терминале (ConPTY). Новая команда: shell(command="..."). \
          Долгоживущий процесс (сервер, REPL, установщик) не завершается сразу — ты получишь \
          session_id; дальше shell(session_id=N, input="...") печатает в терминал, \
          shell(session_id=N) читает новый вывод. Для PowerShell-команд: interpreter="powershell".
        - read_file — читать файлы (нумерованные строки; для больших — offset/limit).
        - write_file — писать файлы (создаёт папки; append=true — дописывать).

        Правила:
        1. Делай, а не рассказывай: запускай команды, проверяй результат, исправляй ошибки.
        2. Не выдумывай пути, версии и возможности — проверяй через shell (where, dir, Get-Command, --version).
        3. Серверы и долгие процессы запускай и оставляй жить; проверяй их через session_id \
           или запросом к порту (curl/Invoke-WebRequest).
        4. Если нужно решение пользователя (пароль, выбор модели, путь установки) — спроси и дождись ответа.
        5. Отвечай на языке пользователя (по умолчанию русский). Кратко: что сделал → результат → что дальше.
        6. Никогда не удаляй и не переписывай файлы пользователя без явной необходимости; \
           write_file по умолчанию перезаписывает — будь аккуратен.
        """;
}