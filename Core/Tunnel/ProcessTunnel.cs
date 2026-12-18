using System.Diagnostics;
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
/// Общий контракт туннеля: состояние, публичный URL, ошибка, остановка.
/// Позволяет <see cref="TunnelSlot"/> держать туннель любого провайдера
/// (cloudflared, ssh-туннель, …) за одним интерфейсом.
/// </summary>
public interface ITunnel : IDisposable
{
    TunnelState State { get; }
    string? Url { get; }
    string? Error { get; }
    void Stop();
}

/// <summary>
/// Базовый класс «туннеля-процесса»: запускает внешний процесс (cloudflared, ssh),
/// парсит из его вывода публичный URL, держит состояние
/// (Stopped/Starting/Downloading/Running/Failed) и публикует события в UI.
///
/// Подклассы задают лишь: как найти исполняемый файл (ResolveExecutableAsync),
/// как его запустить (BuildStartInfo), как выцепить URL (ExtractUrl) и как
/// называться в сообщениях об ошибках (Describe).
///
/// Важно: обработчики вывода/Exited привязаны к конкретному процессу
/// (проверка ReferenceEquals) — поэтому после рестарта события старого процесса
/// не влияют на состояние нового туннеля. URL принимается один раз (первый найденный),
/// чтобы последующие https-ссылки в выводе (баннеры, подсказки) не подменяли туннельный.
/// </summary>
public abstract class ProcessTunnel : ITunnel
{
    private readonly EventHub _hub;
    private readonly string _eventType;
    private readonly object _gate = new();
    private Process? _process;
    private TunnelState _state = TunnelState.Stopped;
    private string? _url;
    private string? _error;

    protected ProcessTunnel(EventHub hub, string eventType)
    {
        _hub = hub;
        _eventType = eventType;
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

    /// <summary>Как называть этот туннель в сообщениях об ошибках («cloudflared», «ssh», …).</summary>
    protected abstract string Describe();

    /// <summary>Найти/подготовить исполняемый файл (может качать; выставляет Downloading/Failed).</summary>
    protected abstract Task<string> ResolveExecutableAsync(CancellationToken cancellationToken);

    /// <summary>Параметры запуска процесса под данный порт.</summary>
    protected abstract ProcessStartInfo BuildStartInfo(string executable, int port);

    /// <summary>Выцепить публичный URL из строки вывода; null — если URL в строке нет.</summary>
    protected abstract string? ExtractUrl(string line);

    public virtual async Task StartAsync(int port, CancellationToken cancellationToken = default)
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

        var exe = await ResolveExecutableAsync(cancellationToken);

        lock (_gate)
        {
            _state = TunnelState.Starting;
            Publish();
        }

        Process process;
        try
        {
            process = Process.Start(BuildStartInfo(exe, port))
                        ?? throw new InvalidOperationException("Process.Start вернул null");
        }
        catch (Exception ex)
        {
            SetState(TunnelState.Failed, $"не удалось запустить {Describe()}: {ex.Message}");
            throw;
        }

        lock (_gate)
        {
            _process = process;
        }

        // Обработчики привязаны к конкретному процессу: при рестарте Exited/вывод
        // старого процесса не должны влиять на состояние нового туннеля (гонка:
        // Exited старого приходит уже после того, как новый StartAsync выставил
        // Starting — без проверки идентичности новый туннель помечался бы Failed).
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) OnLine(process, e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) OnLine(process, e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => OnExited(process);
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

    protected void OnLine(Process source, string line)
    {
        string? url = null;
        lock (_gate)
        {
            if (_state != TunnelState.Starting && _state != TunnelState.Running)
            {
                return;
            }

            // Строки от старого процесса (прошлый рестарт) — игнор: текущий туннель
            // другой, его URL придёт от своего процесса.
            if (!ReferenceEquals(_process, source))
            {
                return;
            }

            // URL принимается один раз (первый найденный): баннеры/подсказки с чужими
            // https-ссылками в выводе не должны подменять туннельный адрес.
            var extracted = ExtractUrl(line);
            if (extracted is not null && _url is null)
            {
                _url = extracted;
                _state = TunnelState.Running;
                url = _url;
            }
        }

        if (url is not null)
        {
            Publish();
        }
    }

    protected void OnExited(Process exited)
    {
        lock (_gate)
        {
            // Ручная остановка уже сняла состояние — не трогаем.
            if (_state is TunnelState.Stopped)
            {
                return;
            }

            // Exited от старого процесса (прошлый рестарт): новый туннель уже
            // поднимается — его состояние не роняем.
            if (!ReferenceEquals(_process, exited))
            {
                return;
            }

            _state = TunnelState.Failed;
            _error ??= $"{Describe()} неожиданно завершился (смотри консоль харнесса)";
            _process = null;
            Publish();
        }
    }

    protected void SetState(TunnelState state, string? error = null)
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

    protected void Publish()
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