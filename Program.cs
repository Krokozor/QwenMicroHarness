using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QwenMicroHarness.Core;
using QwenMicroHarness.Core.Tools;
using QwenMicroHarness.Core.Tunnel;

var builder = WebApplication.CreateBuilder(args);

// Перечисления в JSON — строками в camelCase ("user", а не "User"): UI и внешние
// клиенты ждут нижний регистр (reloadHistory сверяет role === "user" и т.п.).
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
});

// ── Композиция ────────────────────────────────────────────────────────────────────────
var dataDir = ResolveDataDir();
var settingsStore = new SettingsStore(dataDir);
var chatStore = new ChatStore(dataDir);

// Один экземпляр: data/settings.json и chat.json не любят двух писателей
// (двойной клик по exe дважды — частый сценарий «качай-тыкай»).
using var instanceMutex = new Mutex(true, @"Local\QwenMicroHarness", out bool isNewInstance);
if (!isNewInstance)
{
    Console.WriteLine("QwenMicroHarness уже запущен — адрес в его консольном окне.");
    try
    {
        Process.Start(new ProcessStartInfo($"http://localhost:{settingsStore.Current.Server.Port}")
        {
            UseShellExecute = true,
        });
    }
    catch
    {
        // нет браузера по умолчанию — не страшно
    }

    return;
}

var hub = new EventHub();
var shell = new ShellTool(dataDir, settingsStore.ResolveWorkDir);
var llm = new LlmClient();
var agent = new AgentLoop(chatStore, llm, settingsStore, hub, shell);
var tunnel = new CloudflareTunnel(hub, "tunnel", dataDir);
var shareTunnel = new TunnelSlot(hub, "share", dataDir);
var share = new ShareInfo();

// Свободный порт: если занят (второй экземпляр) — берём следующий, а не падаем.
var port = FindFreePort(settingsStore.Current.Server.Port, settingsStore.Current.Server.BindAddress);
var bind = settingsStore.Current.Server.BindAddress;
builder.WebHost.UseUrls($"http://{bind}:{port}");

var app = builder.Build();

app.Lifetime.ApplicationStopping.Register(() =>
{
    tunnel.Dispose();
    shareTunnel.Dispose();
    shell.DisposeAll();
});

// ── Auth (пароль из настроек; пустой пароль = открытая машина) ────────────────────────
app.Use(async (context, next) =>
{
    var password = settingsStore.Current.Server.Password;
    var path = context.Request.Path;
    if (!string.IsNullOrEmpty(password)
        && path.StartsWithSegments("/api")
        && !path.Equals("/api/health"))
    {
        var key = context.Request.Headers["X-Harness-Key"].ToString();
        if (key.Length == 0)
        {
            key = context.Request.Query["key"].ToString();
        }

        var ok = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(key),
            Encoding.UTF8.GetBytes(password));
        if (!ok)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("unauthorized");
            return;
        }
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

// ── API ──────────────────────────────────────────────────────────────────────────────
var api = app.MapGroup("/api");

api.MapGet("/health", () => Results.Ok(new { ok = true }));

api.MapGet("/state", () => Results.Ok(BuildStateView()));

api.MapPost("/settings", (AppSettings update) =>
{
    var current = settingsStore.Current;
    var next = update ?? new AppSettings();

    // Частичный payload (null-секции) — дополняем дефолтами.
    next.Llm ??= new LlmSettings();
    next.Server ??= new ServerSettings();
    next.Tunnel ??= new TunnelSettings();

    // Маска ключа = «не менять»; null-пароль = «поле не присылали, не менять».
    if (next.Llm.ApiKey == SettingsStore.MaskedKey)
    {
        next.Llm.ApiKey = current.Llm.ApiKey;
    }

    if (next.Server.Password is null)
    {
        next.Server.Password = current.Server.Password;
    }

    // Системный промпт: null = поле не присылали (сохраняем текущий);
    // "" = пользователь очистил поле (вернётся встроенный промпт).
    if (next.SystemPrompt is null)
    {
        next.SystemPrompt = current.SystemPrompt;
    }

    // Base URL правится окном «Обмен» (/api/connect), reasoning effort — селектором (/api/effort);
    // окно настроек их не трогает и не присылает — сохраняем текущие, чтобы частичный
    // payload не затирал их дефолтами (иначе сохранение настроек обнуляет baseUrl).
    next.Llm.BaseUrl = current.Llm.BaseUrl;
    next.Llm.ReasoningEffort = current.Llm.ReasoningEffort;

    settingsStore.Save(next);
    return Results.Ok(BuildStateView());
});

// Reasoning effort — отдельный лёгкий endpoint (полный /api/settings затирает поля,
// если прислать частичный payload; здесь меняем только effort).
api.MapPost("/effort", (EffortRequest request) =>
{
    var effort = (request.Effort ?? "").Trim().ToLowerInvariant();
    if (effort is not ("off" or "low" or "high" or "xhigh"))
    {
        return Results.BadRequest(new { error = "Неизвестный effort. Доступно: off, low, high, xhigh." });
    }

    var current = settingsStore.Current;
    current.Llm.ReasoningEffort = effort;
    settingsStore.Save(current);
    return Results.Ok(new { effort });
});

api.MapGet("/history", () => Results.Ok(chatStore.Messages));

api.MapPost("/chat", (ChatRequest request) =>
{
    if (string.IsNullOrWhiteSpace(request.Text))
    {
        return Results.BadRequest(new { error = "пустое сообщение" });
    }

    try
    {
        agent.Start(request.Text);
        return Results.Accepted();
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
});

// «Продолжить» (▶): ход по существующей истории без нового user-сообщения.
api.MapPost("/continue", () =>
{
    try
    {
        agent.Continue();
        return Results.Accepted();
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
});

// Вложение: сохранить файл в workdir/attachments/, вернуть путь (агент читает его через read_file).
api.MapPost("/attach", async (HttpContext http) =>
{
    var name = Path.GetFileName(http.Request.Query["name"].ToString());
    if (string.IsNullOrWhiteSpace(name))
    {
        return Results.BadRequest(new { error = "Не удалось понять имя файла." });
    }

    var attachDir = Path.Combine(settingsStore.ResolveWorkDir(), "attachments");
    Directory.CreateDirectory(attachDir);

    var target = Path.Combine(attachDir, name);
    var stem = Path.GetFileNameWithoutExtension(name);
    var ext = Path.GetExtension(name);
    for (var n = 1; File.Exists(target); n++)
    {
        target = Path.Combine(attachDir, $"{stem}({n}){ext}");
    }

    await using (var fs = File.Create(target))
    {
        await http.Request.Body.CopyToAsync(fs, http.RequestAborted);
    }

    var info = new FileInfo(target);
    return Results.Ok(new { path = target, name = Path.GetFileName(target), size = info.Length });
});

api.MapPost("/stop", () =>
{
    agent.Stop();
    return Results.Ok(new { ok = true });
});

api.MapPost("/reset", () =>
{
    agent.Stop();
    chatStore.Clear();
    hub.Publish("history_cleared");
    return Results.Ok(new { ok = true });
});

// SSE-шина событий UI.
api.MapGet("/events", async (HttpContext http) =>
{
    http.Response.Headers["Content-Type"] = "text/event-stream";
    http.Response.Headers["Cache-Control"] = "no-cache";
    http.Response.Headers["Connection"] = "keep-alive";

    var reader = hub.Subscribe();
    try
    {
        await foreach (var json in reader.ReadAllAsync(http.RequestAborted))
        {
            await http.Response.WriteAsync($"data: {json}\n\n", http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
        }
    }
    catch (OperationCanceledException)
    {
        // клиент отключился
    }
    catch (IOException)
    {
        // обрыв соединения
    }
    finally
    {
        hub.Unsubscribe(reader);
    }
});

// ── Console (PTY-сессии) ─────────────────────────────────────────────────────────────
api.MapGet("/console/sessions", () => Results.Ok(shell.ListSessions()));

api.MapGet("/console/sessions/{id:int}/output", (int id, [AsParameters] OutputQuery query) =>
{
    var (text, nextFrom) = shell.ReadForUi(id, query.From);
    return Results.Ok(new { from = query.From, nextFrom, text });
});

api.MapPost("/console/sessions/{id:int}/kill", (int id) =>
{
    var killed = shell.Kill(id);
    return killed ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "сессия не найдена" });
});

// ── Туннель ──────────────────────────────────────────────────────────────────────────
api.MapPost("/tunnel/start", async () =>
{
    try
    {
        await tunnel.StartAsync(settingsStore.Current.Tunnel.CloudflaredPath, settingsStore.Current.Server.Port);
        return Results.Ok(new { state = tunnel.State.ToString(), url = tunnel.Url });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapPost("/tunnel/stop", () =>
{
    tunnel.Stop();
    return Results.Ok(new { state = tunnel.State.ToString(), url = tunnel.Url });
});

// ── Поделиться моделью (хост: туннель на локальный OpenAI-сервер + бандл конфига) ────
api.MapPost("/share/detect", async (HttpContext http) =>
{
    var candidates = await ModelDetector.DetectAsync(http.RequestAborted);
    return Results.Ok(new { candidates });
});

api.MapPost("/share/probe", async (ProbeRequest request, HttpContext http) =>
{
    var candidate = await ModelDetector.ProbeAsync(request.Port, "вручную", http.RequestAborted);
    return Results.Ok(new { found = candidate is not null, model = candidate?.Model });
});

api.MapPost("/share/start", async (ShareStartRequest request, HttpContext http) =>
{
    if (request.Port is < 1 or > 65535)
    {
        return Results.BadRequest(new { error = "Некорректный порт (нужно число от 1 до 65535)" });
    }

    if (request.Port == settingsStore.Current.Server.Port)
    {
        return Results.BadRequest(new { error = "Это порт самого интерфейса — туннелировать его не нужно" });
    }

    var provider = string.IsNullOrWhiteSpace(request.Provider)
        ? "cloudflare"
        : request.Provider.Trim().ToLowerInvariant();

    share.Port = request.Port;
    share.Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();

    try
    {
        // TunnelSlot.StartAsync внутри гасит прошлый туннель (какого бы провайдера он
        // ни был) — нажатие на кнопку другого провайдера отключает старый и поднимает новый.
        await shareTunnel.StartAsync(provider, share.Port, settingsStore.Current.Tunnel.CloudflaredPath, http.RequestAborted);
        return Results.Ok(BuildShareView());
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapPost("/share/stop", () =>
{
    shareTunnel.Stop();
    return Results.Ok(BuildShareView());
});

// ── Подключиться (гость: вставил бандл от друга или выбрал локальную модель) ──────────
api.MapPost("/connect", async (ConnectRequest request, HttpContext http) =>
{
    var bundle = ParseBundle(request.Text);
    if (bundle is null)
    {
        return Results.Ok(new
        {
            ok = false,
            model = (string?)null,
            error = "Не понял — вставь ссылку на сервер (https://…) или конфиг, который прислал друг.",
        });
    }

    return Results.Ok(await ApplyAndTestAsync(bundle.Value.Url, bundle.Value.Key, bundle.Value.Model, http.RequestAborted));
});

api.MapPost("/connect/local", async (ConnectLocalRequest request, HttpContext http) =>
{
    if (request.Port is < 1 or > 65535)
    {
        return Results.Ok(new { ok = false, model = (string?)null, error = "Некорректный порт." });
    }

    return Results.Ok(await ApplyAndTestAsync($"http://127.0.0.1:{request.Port}/v1", null, request.Model, http.RequestAborted));
});

// ── Старт ────────────────────────────────────────────────────────────────────────────
var localUrl = $"http://localhost:{port}";
app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine();
    Console.WriteLine("  QwenMicroHarness");
    Console.WriteLine($"  UI:      {localUrl}");
    Console.WriteLine($"  Данные:  {dataDir}");
    Console.WriteLine($"  WorkDir: {settingsStore.ResolveWorkDir()}");

    Console.WriteLine();

    // «Качай, тыкай»: браузер открывается сам. HARNESS_NO_BROWSER=1 — отключить.
    var noBrowser = string.Equals(
        Environment.GetEnvironmentVariable("HARNESS_NO_BROWSER"), "1", StringComparison.Ordinal);
    if (settingsStore.Current.Server.OpenBrowser && !noBrowser)
    {
        try
        {
            Process.Start(new ProcessStartInfo(localUrl) { UseShellExecute = true });
        }
        catch
        {
            // нет браузера по умолчанию — не страшно
        }
    }
});

app.Run();

// ── Вспомогательные типы/функции ─────────────────────────────────────────────────────

/// <summary>Первый свободный порт от start (до +50); если всё занято — start (Kestrel сообщит).</summary>
static int FindFreePort(int start, string bind)
{
    for (var candidate = start; candidate < start + 50; candidate++)
    {
        if (IsPortFree(bind, candidate))
        {
            return candidate;
        }
    }

    return start;
}

static bool IsPortFree(string bind, int port)
{
    var address = bind switch
    {
        "localhost" or "127.0.0.1" => IPAddress.Loopback,
        "0.0.0.0" or "*" or "+" => IPAddress.Any,
        _ => IPAddress.TryParse(bind, out var parsed) ? parsed : IPAddress.Loopback,
    };

    try
    {
        var listener = new TcpListener(address, port);
        listener.Start();
        listener.Stop();
        return true;
    }
    catch (SocketException)
    {
        return false;
    }
}

/// <summary>
/// Папка данных: рядом с exe, а если она не пишется (Program Files, флешка
/// «только чтение») — %APPDATA%\QwenMicroHarness\data. «Тык-anywhere» без падения.
/// </summary>
static string ResolveDataDir()
{
    var primary = Path.Combine(AppContext.BaseDirectory, "data");
    if (IsWritableDir(primary))
    {
        return primary;
    }

    var fallback = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "QwenMicroHarness", "data");
    Directory.CreateDirectory(fallback);
    return fallback;
}

static bool IsWritableDir(string dir)
{
    try
    {
        Directory.CreateDirectory(dir);
        var probe = Path.Combine(dir, ".write-probe");
        File.WriteAllText(probe, "x");
        File.Delete(probe);
        return true;
    }
    catch
    {
        return false;
    }
}

object BuildStateView()
{
    var settings = settingsStore.Current;
    return new
    {
        llm = new
        {
            baseUrl = settings.Llm.BaseUrl,
            // Ключ наружу не отдаём: только маска или пустая строка.
            apiKey = string.IsNullOrEmpty(settings.Llm.ApiKey) ? "" : SettingsStore.MaskedKey,
            model = settings.Llm.Model,
            temperature = settings.Llm.Temperature,
            maxTokens = settings.Llm.MaxTokens,
            reasoningEffort = settings.Llm.ReasoningEffort,
        },
        server = new
        {
            port = settings.Server.Port,
            bind = settings.Server.BindAddress,
            hasPassword = !string.IsNullOrEmpty(settings.Server.Password),
        },
        tunnel = new
        {
            cloudflaredPath = settings.Tunnel.CloudflaredPath,
            state = tunnel.State.ToString(),
            url = tunnel.Url,
            error = tunnel.Error,
        },
        share = BuildShareView(),
        workDir = settingsStore.ResolveWorkDir(),
        agentRunning = agent.IsRunning,
        cloudflaredFound = CloudflareTunnel.FindCloudflared(settings.Tunnel.CloudflaredPath) is not null,
        // Пустая строка = используется встроенный промпт (AgentLoop.DefaultSystemPrompt).
        systemPrompt = settings.SystemPrompt ?? "",
    };
}

object BuildShareView()
{
    var url = shareTunnel.Url;
    return new
    {
        state = shareTunnel.State.ToString(),
        url,
        provider = shareTunnel.Provider,
        port = share.Port,
        model = share.Model,
        error = shareTunnel.Error,
        // Бандл для окошка «копипаст конфига для друга»: гость вставляет его в своё поле.
        bundle = url is null ? null : JsonSerializer.Serialize(new { url = url + "/v1", model = share.Model }),
    };
}

/// <summary>
/// Разбор вставленного бандла: голая ссылка или JSON {url, key?, model?}.
/// Возвращает нормализованный URL (с /v1, как любит LlmClient) + key/model
/// (null = в бандле нет — сохранится текущее значение). Мусор → null.
/// </summary>
static (string Url, string? Key, string? Model)? ParseBundle(string? text)
{
    if (string.IsNullOrWhiteSpace(text))
    {
        return null;
    }

    var trimmed = text.Trim();
    string? url = trimmed;
    string? key = null;
    string? model = null;

    if (trimmed.StartsWith('{'))
    {
        try
        {
            if (JsonNode.Parse(trimmed) is not JsonObject obj)
            {
                return null;
            }

            url = obj["url"] is JsonValue uv && uv.TryGetValue<string>(out var us) ? us : null;
            key = obj["key"] is JsonValue kv && kv.TryGetValue<string>(out var ks) ? ks : null;
            model = obj["model"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    if (string.IsNullOrWhiteSpace(url)
        || !Uri.TryCreate(url, UriKind.Absolute, out var parsed)
        || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
    {
        return null;
    }

    var normalized = url.Trim();
    while (normalized.EndsWith("/", StringComparison.Ordinal))
    {
        normalized = normalized[..^1];
    }

    if (parsed.AbsolutePath.Trim('/') is "")
    {
        normalized += "/v1";
    }

    return (normalized, key, model);
}

/// <summary>
/// Проба endpoint'а; при успехе — сохранение LLM-настроек. При неудаче настройки
/// не трогаем (гость остаётся на welcome-карточке и может попробовать снова).
/// </summary>
async Task<object> ApplyAndTestAsync(string url, string? key, string? model, CancellationToken cancellationToken)
{
    var test = await ModelDetector.ProbeUrlAsync(url, cancellationToken);
    if (!test.Ok)
    {
        return new { ok = false, model = (string?)null, error = test.Error };
    }

    var current = settingsStore.Current;
    settingsStore.Save(new AppSettings
    {
        Llm = new LlmSettings
        {
            BaseUrl = url,
            ApiKey = key ?? current.Llm.ApiKey,
            Model = model ?? current.Llm.Model,
            Temperature = current.Llm.Temperature,
            MaxTokens = current.Llm.MaxTokens,
            ReasoningEffort = current.Llm.ReasoningEffort, // не затираем дефолтом
        },
        Server = current.Server,
        Tunnel = current.Tunnel,
        WorkDir = current.WorkDir,
        SystemPrompt = current.SystemPrompt, // подключение к модели не должно сбрасывать промпт
    });

    return new { ok = true, model = test.Model ?? model ?? current.Llm.Model, error = (string?)null };
}

public sealed record ChatRequest(string Text);

public sealed record EffortRequest(string? Effort);

public sealed record ProbeRequest(int Port);

public sealed record ShareStartRequest(int Port, string? Model, string? Provider);

public sealed record ConnectRequest(string? Text);

public sealed record ConnectLocalRequest(int Port, string? Model);

/// <summary>Что сейчас расшарено: порт локальной модели и её имя (для бандла конфига).</summary>
public sealed class ShareInfo
{
    public int Port { get; set; }
    public string? Model { get; set; }
}

public sealed class OutputQuery
{
    public long From { get; set; }
}