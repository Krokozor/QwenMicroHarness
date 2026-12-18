using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenMicroHarness.Core;

public enum ChatRole
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>Вызов инструмента из assistant-сообщения (OpenAI tool_calls).</summary>
public sealed class ToolCall
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>JSON-аргументы строкой (как в wire-формате). Пусто — накопится из дельт.</summary>
    public string Arguments { get; set; } = "";
}

public sealed class ChatMessage
{
    public ChatRole Role { get; set; }
    public string Content { get; set; } = "";

    /// <summary>Только у assistant с вызовами инструментов.</summary>
    public List<ToolCall>? ToolCalls { get; set; }

    /// <summary>Только у tool-сообщения: id вызова, на которое это ответ.</summary>
    public string? ToolCallId { get; set; }

    /// <summary>
    /// Reasoning (thinking) ассистента. Сохраняется в истории и отправляется обратно
    /// модели (preserve_thinking), чтобы шаблон видел прошлые размышления.
    /// </summary>
    public string? Reasoning { get; set; }
}

/// <summary>
/// История чата в data/chat.json. Переживает рестарты. Тримминг режет целые
/// ходы (user → … → tool), чтобы никогда не рвать связку assistant.tool_calls ⇔ tool-ответы.
/// </summary>
public sealed class ChatStore
{
    private const int MaxMessages = 160;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<ChatMessage> _messages = [];

    public ChatStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _path = Path.Combine(dataDir, "chat.json");
        Load();
    }

    public IReadOnlyList<ChatMessage> Messages
    {
        get { lock (_gate) return _messages.ToList(); }
    }

    public void Add(ChatMessage message)
    {
        lock (_gate)
        {
            _messages.Add(message);
            Trim();
            Save();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _messages.Clear();
            Save();
        }
    }

    /// <summary>
    /// Починить историю после отмены/ошибки: если последний message — assistant
    /// с tool_calls, у которых нет ответов, дописать tool-заглушки (иначе сервер
    /// отвергнет следующий запрос).
    /// </summary>
    public void RepairDanglingToolCalls()
    {
        lock (_gate)
        {
            // Смотрим на последнее assistant-сообщение: если у него есть tool_calls,
            // у каждого должен быть tool-ответ. Иначе дописываем заглушки в конец.
            for (var i = _messages.Count - 1; i >= 0; i--)
            {
                if (_messages[i].Role != ChatRole.Assistant)
                {
                    continue;
                }

                if (_messages[i].ToolCalls is not { Count: > 0 })
                {
                    return; // последний assistant без вызовов — история цела
                }

                var answered = _messages
                    .Skip(i + 1)
                    .Where(m => m.Role == ChatRole.Tool)
                    .Select(m => m.ToolCallId)
                    .ToHashSet();

                foreach (var call in _messages[i].ToolCalls!)
                {
                    if (!answered.Contains(call.Id))
                    {
                        _messages.Add(new ChatMessage
                        {
                            Role = ChatRole.Tool,
                            ToolCallId = call.Id,
                            Content = "(отменено)",
                        });
                    }
                }

                Save();
                return;
            }
        }
    }

    private void Trim()
    {
        while (_messages.Count > MaxMessages)
        {
            // Резать по границе user-сообщения: весь ход (user → assistant → tools) остаётся целым.
            var cut = -1;
            for (var i = 1; i < _messages.Count; i++)
            {
                if (_messages[i].Role == ChatRole.User)
                {
                    cut = i;
                    break;
                }
            }

            if (cut <= 0)
            {
                break; // нечего резать безопасно
            }

            _messages.RemoveRange(0, cut);
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<List<ChatMessage>>(File.ReadAllText(_path), JsonOpts);
                if (loaded is not null)
                {
                    _messages.AddRange(loaded);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Console.Error.WriteLine($"[chat] не прочитал {_path}: {ex.Message} — начинаю с чистой истории");
        }
    }

    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_messages, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"[chat] не сохранил историю: {ex.Message}");
        }
    }
}