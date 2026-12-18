using System.Diagnostics;
using System.Text.RegularExpressions;
using QwenMicroHarness.Core;

namespace QwenMicroHarness.Core.Tunnel;

public enum TunnelState
{
    Stopped,
    Starting,
    Downloading,
    Running,
    Failed,
}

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
public sealed partial class CloudflareTunnel : IDisposable
{
    private const string CloudflaredDownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";

    private readonly EventHub _hub;
    private readonly string _eventType;
    private readonly string _dataDir;
    private readonly object _gate = new();
    private Process? _process;
    private TunnelState _state = TunnelState.Stopped;
    private string? _url;
    private string? _error;

    public CloudflareTunnel(EventHub hub, string eventType, string dataDir)
    {
        _hub = hub;
        _eventType = eventType;
        _dataDir = dataDir;
    }

    public TunnelState State
    {
        get { lock (_gate) return _state; }
    }

    public string? Url
    {
        get { lock (_gate) return _url; }
    }

    public string? Error
    {
        get { lock (_gate) return _error; }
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

    [GeneratedRegex(@"https://[a-zA-Z0-9-]+\.trycloudflare\.com")]
    private static partial Regex UrlRegex();

    public async Task StartAsync(string? configuredPath, int port, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_state is TunnelState.Starting or TunnelState.Downloading or TunnelState.Running)
            {
                return; // уже работает
            }

            _error = null;
            _url = null;
        }

        var exe = FindCloudflared(configuredPath);
        if (exe is null)
        {
            SetState(TunnelState.Downloading);
            exe = await DownloadCloudflaredAsync(cancellationToken);
        }

        lock (_gate)
        {
            _state = TunnelState.Starting;
            Publish();
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"tunnel --url http://127.0.0.1:{port} --no-autoupdate",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            var process = Process.Start(psi)
                            ?? throw new InvalidOperationException("Process.Start вернул null");
            lock (_gate)
            {
                _process = process;
            }
        }
        catch (Exception ex)
        {
            SetState(TunnelState.Failed, $"не удалось запустить cloudflared: {ex.Message}");
            throw;
        }

        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) OnLine(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) OnLine(e.Data); };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => OnExited();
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

    public void Stop()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
            _state = TunnelState.Stopped;
            _url = null;
            _error = null;
            Publish();
        }

        if (process is not null)
        {
            TryKill(process);
        }
    }

    private void OnLine(string line)
    {
        string? url = null;
        lock (_gate)
        {
            if (_state != TunnelState.Starting && _state != TunnelState.Running)
            {
                return;
            }

            var match = UrlRegex().Match(line);
            if (match.Success && _url != match.Value)
            {
                _url = match.Value;
                _state = TunnelState.Running;
                url = _url;
            }
        }

        if (url is not null)
        {
            Publish();
        }
    }

    private void OnExited()
    {
        lock (_gate)
        {
            // Ручная остановка уже сняла состояние — не трогаем.
            if (_state is TunnelState.Stopped)
            {
                return;
            }

            _state = TunnelState.Failed;
            _error ??= "cloudflared неожиданно завершился (смотри консоль харнесса)";
            _process = null;
            Publish();
        }
    }

    private void SetState(TunnelState state, string? error = null)
    {
        lock (_gate)
        {
            _state = state;
            if (error is not null)
            {
                _error = error;
            }

            Publish();
        }
    }

    private void Publish()
    {
        _hub.Publish(_eventType, new { state = _state.ToString(), url = _url, error = _error });
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // уже мёртв
        }
    }

    public void Dispose() => Stop();
}