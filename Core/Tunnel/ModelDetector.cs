using System.Text.Json.Nodes;

namespace QwenMicroHarness.Core.Tunnel;

/// <summary>Кандидат на «локальную модель»: порт, имя первой модели и чем занят порт.</summary>
/// <param name="Model">Имя модели из /v1/models или null, если сервер ответил, но формат незнаком.</param>
/// <param name="Flavor">Человекочитаемая подпись: «LM Studio», «llama.cpp», «вручную»…</param>
public sealed record ModelCandidate(int Port, string? Model, string Flavor);

/// <summary>
/// «Угадай, где модель»: параллельный проход по типичным портам OpenAI-совместимых
/// серверов (LM Studio, llama.cpp, Ollama, vLLM). Живой сервер отвечает на
/// GET /v1/models — этого достаточно, чтобы считать порт кандидатом.
/// Проба одного порта (<see cref="ProbeAsync"/>) используется для ручного ввода.
/// </summary>
public static class ModelDetector
{
    private static readonly (int Port, string Flavor)[] KnownPorts =
    [
        (1234, "LM Studio"),
        (8001, "llama.cpp"),
        (8080, "llama.cpp / PolyStrata / basalt"),
        (9931, "llama.cpp"),   // дефолтный порт llama-server
        (8003, "seppia"),
        (8000, "vLLM"),
        (11434, "Ollama"),
    ];

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Пройти по всем известным портам и вернуть всех, кто ответил.</summary>
    public static async Task<IReadOnlyList<ModelCandidate>> DetectAsync(CancellationToken cancellationToken = default)
    {
        var probes = KnownPorts.Select(async known =>
        {
            var candidate = await ProbeAsync(known.Port, known.Flavor, cancellationToken);
            return candidate;
        });

        var results = await Task.WhenAll(probes);
        return [.. results.Where(candidate => candidate is not null).Select(candidate => candidate!)];
    }

    /// <summary>
    /// Проба одного порта: 200 OK на /v1/models → кандидат (имя модели, если удалось достать).
    /// Не ответили / не тот ответ / таймаут → null. Никогда не бросает.
    /// </summary>
    public static async Task<ModelCandidate?> ProbeAsync(int port, string flavor, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535)
        {
            return null;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ProbeTimeout);

            var response = await Http.GetAsync($"http://127.0.0.1:{port}/v1/models", cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cts.Token);
            return new ModelCandidate(port, TryReadModelName(body), flavor);
        }
        catch
        {
            // не OpenAI-сервер / таймаут / недоступен — не кандидат
            return null;
        }
    }

    /// <summary>
    /// Проба произвольного OpenAI-совместимого base URL (туннель друга, локальный сервер):
    /// GET {base}/models. Возвращает (ок, имя модели, человекочитаемая ошибка). Никогда не бросает.
    /// </summary>
    public static async Task<(bool Ok, string? Model, string? Error)> ProbeUrlAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            var trimmed = baseUrl.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^"/chat/completions".Length];
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            var response = await Http.GetAsync(trimmed + "/models", cts.Token);
            var body = await response.Content.ReadAsStringAsync(cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                var snippet = body.Length > 200 ? body[..200] : body;
                return (false, null, $"Сервер ответил HTTP {(int)response.StatusCode}: {snippet}");
            }

            return (true, TryReadModelName(body), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, null, "Сервер не ответил за 8 секунд — проверь, что у друга запущены харнесс и туннель.");
        }
        catch (Exception ex)
        {
            return (false, null, $"Не достучаться до сервера: {ex.Message}");
        }
    }

    /// <summary>Достать имя первой модели из {"data":[{"id":…}]}. Не-JSON → null (сервер всё равно жив).</summary>
    private static string? TryReadModelName(string body)
    {
        try
        {
            var json = JsonNode.Parse(body);
            if (json?["data"] is JsonArray data && data.Count > 0
                && data[0]?["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var id))
            {
                return id;
            }
        }
        catch
        {
            // не разобрали — не страшно, главное что сервер ответил
        }

        return null;
    }
}
