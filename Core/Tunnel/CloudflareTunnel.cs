using System.Diagnostics;
using System.Text.RegularExpressions;
using QwenMicroHarness.Core;

namespace QwenMicroHarness.Core.Tunnel;

/// <summary>
/// Встроенный Cloudflare quick tunnel: cloudflared tunnel --url http://127.0.0.1:&lt;port&gt;.
/// Даёт публичную ссылку вида https://xxx.trycloudflare.com на любой локальный порт:
/// на web-интерфейс харнесса («дал ссылку — заходи из браузера») или на локальную модель
/// («поделиться моделью» — друг пользуется Квеном на своей машине, думает твоя модель).
///
/// cloudflared ищется: настройка → папкаexe → ./cloudflared → PATH. Не найден —
/// скачивается с GitHub releases (latest) в папкуexe (или data/, если она не пишется),
/// так что разданная папка «работает из коробки» даже без cloudflared внутри.
/// URL парсится из stderr cloudflared (там он появляется через ~2-5 секунд).
/// </summary>
public sealed partial class CloudflareTunnel : ProcessTunnel
{
    private const string CloudflaredDownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";

    private readonly string _dataDir;
    private string? _configuredPath;

    public CloudflareTunnel(EventHub hub, string eventType, string dataDir)
        : base(hub, eventType)
    {
        _dataDir = dataDir;
    }

    /// <summary>Совместимая точка входа: путь к cloudflared + порт.</summary>
    public Task StartAsync(string? configuredPath, int port, CancellationToken cancellationToken = default)
    {
        _configuredPath = configuredPath;
        return StartAsync(port, cancellationToken);
    }

    protected override string Describe() => "cloudflared";

    protected override async Task<string> ResolveExecutableAsync(CancellationToken cancellationToken)
    {
        var exe = FindCloudflared(_configuredPath);
        if (exe is null)
        {
            SetState(TunnelState.Downloading);
            exe = await DownloadCloudflaredAsync(cancellationToken);
        }

        return exe;
    }

    protected override ProcessStartInfo BuildStartInfo(string executable, int port) => new()
    {
        FileName = executable,
        Arguments = $"tunnel --url http://127.0.0.1:{port} --no-autoupdate",
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
    };

    [GeneratedRegex(@"https://[a-zA-Z0-9-]+\.trycloudflare\.com")]
    private static partial Regex UrlRegex();

    protected override string? ExtractUrl(string line)
    {
        var match = UrlRegex().Match(line);
        return match.Success ? match.Value : null;
    }

    /// <summary>Найти cloudflared: настройка → папка exe → ./cloudflared → PATH.</summary>
    public static string? FindCloudflared(string? configuredPath)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            candidates.Add(configuredPath);
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "cloudflared.exe"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "cloudflared.exe"));
        candidates.Add(@"V:\Tunnel\CF\cloudflared.exe");

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch
            {
                // битый путь — пропускаем
            }
        }

        try
        {
            var where = Process.Start(new ProcessStartInfo("where.exe", "cloudflared")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (where is not null)
            {
                var line = where.StandardOutput.ReadLine();
                where.WaitForExit(3000);
                if (!string.IsNullOrWhiteSpace(line) && File.Exists(line.Trim()))
                {
                    return line.Trim();
                }
            }
        }
        catch
        {
            // нет where.exe / PATH-поиск не удался
        }

        return null;
    }

    /// <summary>Скачать cloudflared.exe рядом с харнессом (папкаexe → data/).</summary>
    private async Task<string> DownloadCloudflaredAsync(CancellationToken cancellationToken)
    {
        var targetDir = ResolveWritableDir();
        var target = Path.Combine(targetDir, "cloudflared.exe");
        var tmp = target + ".download";
        Console.WriteLine($"[tunnel] cloudflared не найден — качаю {CloudflaredDownloadUrl} в {target}");

        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            await using var input = await http.GetStreamAsync(CloudflaredDownloadUrl, cancellationToken);
            await using var output = File.Create(tmp);
            var buffer = new byte[81920];
            long total = 0;
            var lastLog = DateTime.UtcNow;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                total += read;
                if ((DateTime.UtcNow - lastLog).TotalSeconds >= 2)
                {
                    lastLog = DateTime.UtcNow;
                    Console.WriteLine($"[tunnel] … {total / 1024 / 1024} МБ");
                }
            }

            File.Move(tmp, target, overwrite: true);
            Console.WriteLine($"[tunnel] cloudflared скачан ({total / 1024 / 1024} МБ)");
            return target;
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { /* нет временника */ }
            SetState(TunnelState.Failed,
                $"cloudflared не найден и не скачался: {ex.Message}. " +
                "Скачай вручную: https://github.com/cloudflare/cloudflared/releases");
            throw new InvalidOperationException(
                "cloudflared.exe не найден и авто-скачивание не удалось: " + ex.Message, ex);
        }
    }

    private string ResolveWritableDir()
    {
        foreach (var dir in new[] { AppContext.BaseDirectory, _dataDir })
        {
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".write-probe");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return dir;
            }
            catch
            {
                // не пишется — пробуем следующую
            }
        }

        return _dataDir;
    }
}