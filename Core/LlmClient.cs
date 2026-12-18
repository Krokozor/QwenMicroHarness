using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QwenMicroHarness.Core.Tools;

namespace QwenMicroHarness.Core;

public enum LlmDeltaKind
{
    /// <summary>Кусок текстового ответа.</summary>
    Text,

    /// <summary>Кусок reasoning (Qwen thinking и т.п.).</summary>
    Reasoning,

    /// <summary>Начало tool-вызова (индекс + id + имя).</summary>
    ToolCallStart,

    /// <summary>Кусок JSON-аргументов tool-вызова.</summary>
    ToolCallArgs,
}

public sealed record LlmDelta(
    LlmDeltaKind Kind,
    string Text = "",
    int ToolIndex = 0,
    string? ToolId = null,
    string? ToolName = null);

/// <summary>Ошибка LLM-сервера/сети с внятным текстом для чата.</summary>
public sealed class LlmException(string message) : Exception(message);

/// <summary>
/// Клиент v1/chat/completions (OpenAI-compatible) с SSE-стримингом и tool calls.
/// Паттерн — Shoggoth.OpenAiLlmClient, урезано до нужного харнессу: content,
/// reasoning_content, tool_calls (дельты по индексу), finish_reason.
/// Фолбэк: сервер без SSE (обычный application/json) тоже обрабатывается.
/// </summary>
public sealed class LlmClient
{
    private static readonly JsonSerializerOptions JsonOpts = new();

    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(15),
    };

    public async IAsyncEnumerable<LlmDelta> StreamAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var llm = settings.Llm;
        if (string.IsNullOrWhiteSpace(llm.BaseUrl))
        {
            throw new LlmException(
                "LLM endpoint не настроен. Открой настройки (⚙) и укажи Base URL " +
                "(например http://127.0.0.1:8001/v1 — адрес сервера друга или локальный llama-server).");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUri(llm.BaseUrl))
        {
            Content = new StringContent(
                JsonSerializer.Serialize(BuildPayload(messages, tools, llm), JsonOpts),
                Encoding.UTF8,
                "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(llm.ApiKey))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + llm.ApiKey);
        }

        using var response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var snippet = body.Length > 500 ? body[..500] : body;
            throw new LlmException(
                $"LLM-сервер вернул HTTP {(int)response.StatusCode}: {snippet}");
        }

        // Не-SSE сервер (plain JSON) — разбираем как обычный completion.
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (!contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            foreach (var delta in ParsePlainCompletion(json))
            {
                yield return delta;
            }

            yield break;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }

            if (line is null)
            {
                break; // EOF
            }

            // Строгий SSE допускает "data:{...}" без пробела — принимаем оба варианта.
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line[5..].TrimStart(' ');
            if (data == "[DONE]")
            {
                break;
            }

            foreach (var delta in ParseChunk(data))
            {
                yield return delta;
            }
        }
    }

    /// <summary>
    /// Нормализация base URL: «host:port» → «host:port/v1», «host:port/v1» → как есть,
    /// полный «…/chat/completions» — не трогаем. Прочие пути (например /api) сохраняем.
    /// </summary>
    private static Uri BuildUri(string baseUrl)
    {
        var trimmed = baseUrl.Trim();
        while (trimmed.EndsWith("/", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^1];
        }

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return new Uri(trimmed);
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            throw new LlmException($"Некорректный Base URL: {baseUrl}");
        }

        var path = parsed.AbsolutePath.TrimEnd('/');
        if (path is "" or "/")
        {
            trimmed += "/v1";
        }

        return new Uri(trimmed + "/chat/completions");
    }

    private JsonObject BuildPayload(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        LlmSettings llm)
    {
        var payload = new JsonObject
        {
            ["stream"] = true,
            ["temperature"] = llm.Temperature,
            ["max_tokens"] = llm.MaxTokens,
        };

        if (!string.IsNullOrWhiteSpace(llm.Model))
        {
            payload["model"] = llm.Model;
        }

        // thinking: preserve_thinking всегда включён (шаблон qwen4); effort — из настроек.
        // Оба — внутри chat_template_kwargs: llama.cpp игнорирует top-level
        // enable_thinking/preserve_thinking, а шаблон читает переменные отсюда.
        var effort = string.IsNullOrWhiteSpace(llm.ReasoningEffort)
            ? "high"
            : llm.ReasoningEffort.Trim().ToLowerInvariant();
        payload["chat_template_kwargs"] = new JsonObject
        {
            ["preserve_thinking"] = true,
            ["reasoning_effort"] = effort,
        };

        var messagesNode = new JsonArray();
        foreach (var message in messages)
        {
            messagesNode.Add(BuildMessage(message));
        }

        payload["messages"] = messagesNode;

        if (tools.Count > 0)
        {
            var toolsNode = new JsonArray();
            foreach (var tool in tools)
            {
                toolsNode.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = JsonNode.Parse(tool.ParametersJson),
                    },
                });
            }

            payload["tools"] = toolsNode;
        }

        return payload;
    }

    private static JsonObject BuildMessage(ChatMessage message)
    {
        var obj = new JsonObject { ["role"] = RoleName(message.Role) };

        switch (message.Role)
        {
            case ChatRole.Tool:
                obj["tool_call_id"] = message.ToolCallId;
                obj["content"] = message.Content;
                break;

            case ChatRole.Assistant:
                if (!string.IsNullOrEmpty(message.Content))
                {
                    obj["content"] = message.Content;
                }

                // preserve thinking: шлём reasoning обратно, чтобы шаблон видел прошлые размышления
                if (!string.IsNullOrEmpty(message.Reasoning))
                {
                    obj["reasoning_content"] = message.Reasoning;
                }

                if (message.ToolCalls is { Count: > 0 })
                {
                    var calls = new JsonArray();
                    foreach (var call in message.ToolCalls)
                    {
                        calls.Add(new JsonObject
                        {
                            ["id"] = call.Id,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = call.Name,
                                ["arguments"] = call.Arguments,
                            },
                        });
                    }

                    obj["tool_calls"] = calls;
                }
                break;

            default:
                obj["content"] = message.Content;
                break;
        }

        return obj;
    }

    private static string RoleName(ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        ChatRole.Tool => "tool",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
    };

    /// <summary>Один SSE-кадр → дельты (контент, reasoning, tool calls по индексам).</summary>
    private static IEnumerable<LlmDelta> ParseChunk(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            yield break; // не-JSON в стриме — пропускаем
        }

        if (node is not JsonObject obj)
        {
            yield break;
        }

        if (obj["error"] is { } errorNode)
        {
            throw new LlmException("LLM-сервер вернул ошибку в стриме: " + errorNode.ToJsonString());
        }

        if (obj["choices"] is not JsonArray choices || choices.Count == 0)
        {
            yield break; // usage-only чанк
        }

        if (choices[0] is not JsonObject choice)
        {
            yield break;
        }

        var delta = choice["delta"] as JsonObject;
        if (delta is null)
        {
            yield break;
        }

        if (delta["content"] is JsonValue contentValue && contentValue.TryGetValue<string>(out var content))
        {
            if (!string.IsNullOrEmpty(content))
            {
                yield return new LlmDelta(LlmDeltaKind.Text, content);
            }
        }

        // reasoning: llama.cpp/vLLM шлют reasoning_content, некоторые — reasoning.
        var reasoning = delta["reasoning_content"]?.GetValue<string>()
                        ?? delta["reasoning"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(reasoning))
        {
            yield return new LlmDelta(LlmDeltaKind.Reasoning, reasoning);
        }

        if (delta["tool_calls"] is JsonArray toolCalls)
        {
            foreach (var item in toolCalls.OfType<JsonObject>())
            {
                var index = item["index"]?.GetValue<int>() ?? 0;
                var id = item["id"]?.GetValue<string>();
                var name = item["function"]?["name"]?.GetValue<string>();
                var arguments = item["function"]?["arguments"]?.GetValue<string>();

                if (id is not null || name is not null)
                {
                    yield return new LlmDelta(LlmDeltaKind.ToolCallStart, ToolIndex: index, ToolId: id, ToolName: name);
                }

                if (!string.IsNullOrEmpty(arguments))
                {
                    yield return new LlmDelta(LlmDeltaKind.ToolCallArgs, arguments, ToolIndex: index);
                }
            }
        }
    }

    /// <summary>Фолбэк: сервер ответил одним JSON (без SSE).</summary>
    private static IEnumerable<LlmDelta> ParsePlainCompletion(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new LlmException("LLM-сервер вернул не-JSON и не SSE: " +
                                   (json.Length > 300 ? json[..300] : json));
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new LlmException("Неожиданный формат ответа LLM-сервера");
            }

            if (!document.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                throw new LlmException("В ответе LLM-сервера нет choices: " +
                                       (json.Length > 300 ? json[..300] : json));
            }

            var message = choices[0];
            if (message.TryGetProperty("message", out var msg))
            {
                if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    var text = content.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        yield return new LlmDelta(LlmDeltaKind.Text, text);
                    }
                }

                if (msg.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                {
                    var index = 0;
                    foreach (var call in toolCalls.EnumerateArray())
                    {
                        var id = call.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                        string? name = null;
                        string? args = null;
                        if (call.TryGetProperty("function", out var fn))
                        {
                            if (fn.TryGetProperty("name", out var nameProp))
                            {
                                name = nameProp.GetString();
                            }

                            if (fn.TryGetProperty("arguments", out var argsProp))
                            {
                                args = argsProp.GetString();
                            }
                        }

                        yield return new LlmDelta(LlmDeltaKind.ToolCallStart, ToolIndex: index, ToolId: id, ToolName: name);
                        if (!string.IsNullOrEmpty(args))
                        {
                            yield return new LlmDelta(LlmDeltaKind.ToolCallArgs, args, ToolIndex: index);
                        }

                        index++;
                    }
                }
            }
        }
    }
}