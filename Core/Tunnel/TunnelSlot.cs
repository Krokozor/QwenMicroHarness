using QwenMicroHarness.Core;

namespace QwenMicroHarness.Core.Tunnel;

/// <summary>
/// «Слот» туннеля: держит текущий туннель любого провайдера и умеет перезапускать
/// его с другим провайдером. При рестарте старый туннель гасится (любой провайдер) —
/// поэтому нажатие на кнопку другого провайдера отключает прошлый туннель и поднимает новый.
/// </summary>
public sealed class TunnelSlot
{
    private readonly EventHub _hub;
    private readonly string _eventType;
    private readonly string _dataDir;
    private ITunnel? _current;

    /// <summary>Провайдер текущего (или последнего) туннеля: cloudflare | serveo | …</summary>
    public string Provider { get; private set; } = "cloudflare";

    public TunnelState State => _current?.State ?? TunnelState.Stopped;
    public string? Url => _current?.Url;
    public string? Error => _current?.Error;

    public TunnelSlot(EventHub hub, string eventType, string dataDir)
    {
        _hub = hub;
        _eventType = eventType;
        _dataDir = dataDir;
    }

    public async Task StartAsync(
        string provider,
        int port,
        string? cloudflaredPath,
        CancellationToken cancellationToken = default)
    {
        Stop(); // гасим прошлый туннель (какого бы провайдера он ни был)

        _current = provider switch
        {
            "serveo" => new SshTunnel(_hub, _eventType, "serveo.net"),
            _ => new CloudflareTunnel(_hub, _eventType, _dataDir),
        };
        Provider = provider;

        if (_current is CloudflareTunnel cf)
        {
            await cf.StartAsync(cloudflaredPath, port, cancellationToken);
        }
        else if (_current is SshTunnel ssh)
        {
            await ssh.StartAsync(port, cancellationToken);
        }
    }

    public void Stop() => _current?.Stop();

    public void Dispose() => _current?.Dispose();
}