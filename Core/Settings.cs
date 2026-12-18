using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenMicroHarness.Core;

/// <summary>
/// Настройки харнесса (data/settings.json). Редактируются из UI (POST /api/settings)
/// и переживают рестарты. Порт сервера — только через файл + рестарт.
/// </summary>
public sealed class AppSettings
{
    public LlmSettings Llm { get; set; } = new();
    public ServerSettings Server { get; set; } = new();
    public TunnelSettings Tunnel { get; set; } = new();

    /// <summary>Рабочая папка агента (cwd для shell и база относительных путей). Пусто — папка запуска.</summary>
    public string WorkDir { get; set; } = "";

    /// <summary>
    /// Системный промпт агента. null — поле не присылали (сохраняем текущий);
    /// "" — используется встроенный промпт (AgentLoop.DefaultSystemPrompt);
    /// иначе — кастомный промпт из настройки.
    /// </summary>
    public string? SystemPrompt { get; set; }
}

public sealed class LlmSettings
{
    /// <summary>Base URL OpenAI-совместимого API. Допустимо с /v1 и без — клиент сам нормализует.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Bearer-токен (пусто — локальный сервер без авторизации).</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Имя модели (пусто — дефолт сервера).</summary>
    public string Model { get; set; } = "";

    public double Temperature { get; set; } = 0.6;
    public int MaxTokens { get; set; } = 4096;

    /// <summary>Reasoning effort модели (шаблон qwen4): off / low / high / xhigh.</summary>
    public string ReasoningEffort { get; set; } = "high";
}

public sealed class ServerSettings
{
    /// <summary>Порт web-интерфейса (требует рестарта при смене).</summary>
    public int Port { get; set; } = 5077;

    /// <summary>Адрес привязки: localhost (только эта машина) или 0.0.0.0 (LAN).</summary>
    public string BindAddress { get; set; } = "localhost";

    /// <summary>Открывать браузер с UI при старте (сценарий «качай, тыкай»).</summary>
    public bool OpenBrowser { get; set; } = true;

    /// <summary>
    /// Пароль доступа к UI/API. null — поле не присылали (сохраняем текущий),
    /// "" — пароль снят, иначе — требуется (X-Harness-Key / ?key=).
    /// </summary>
    public string? Password { get; set; } = "";
}

public sealed class TunnelSettings
{
    /// <summary>Путь к cloudflared.exe. Пусто — автопоиск (V:\Tunnel\CF, папка приложения, PATH).</summary>
    public string CloudflaredPath { get; set; } = "";
}

public sealed class SettingsStore
{
    /// <summary>Маска вместо реального API-ключа в GET /api/state.</summary>
    public const string MaskedKey = "********";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly string _path;
    private readonly string _startupDir;
    private readonly object _gate = new();
    private AppSettings _current;

    public SettingsStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _path = Path.Combine(dataDir, "settings.json");
        _startupDir = Directory.GetCurrentDirectory();
        _current = Load();
    }

    public AppSettings Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>Рабочая папка агента: настройка или папка, из которой приложение запущено.</summary>
    public string ResolveWorkDir()
    {
        var configured = Current.WorkDir;
        return string.IsNullOrWhiteSpace(configured)
            ? _startupDir
            : Path.GetFullPath(configured);
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            _current = settings;
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var parsed = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), JsonOpts);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Console.Error.WriteLine($"[settings] не прочитал {_path}: {ex.Message} — стартую с дефолтов");
        }

        return new AppSettings();
    }
}