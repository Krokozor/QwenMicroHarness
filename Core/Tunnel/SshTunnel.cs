using System.Diagnostics;
using System.Text.RegularExpressions;
using QwenMicroHarness.Core;

namespace QwenMicroHarness.Core.Tunnel;

/// <summary>
/// SSH-туннель без аккаунта (serveo.net и подобные): <c>ssh -R 80:localhost:&lt;port&gt; &lt;host&gt;</c>.
/// Публичный URL парсится из вывода ssh. ssh встроен в Windows (OpenSSH client) и лежит в PATH —
/// ничего докачивать не надо.
///
/// Ключи:
///   -n                        — stdin из /dev/null (ssh не читает консоль);
///   StrictHostKeyChecking=accept-new — не спрашивать ключ хоста;
///   ConnectTimeout=15         — не висеть вечно на подключении;
///   ServerAliveInterval/CountMax — keepalive и раннее обнаружение мёртвого соединения
///                                  (важно, когда провайдер рвёт сессию по таймауту).
/// </summary>
public sealed partial class SshTunnel : ProcessTunnel
{
    private readonly string _host;
    private readonly string _extraArgs;

    public SshTunnel(EventHub hub, string eventType, string host, string extraArgs = "")
        : base(hub, eventType)
    {
        _host = host;
        _extraArgs = string.IsNullOrWhiteSpace(extraArgs) ? "" : extraArgs.Trim() + " ";
    }

    protected override string Describe() => "ssh";

    protected override Task<string> ResolveExecutableAsync(CancellationToken cancellationToken)
        => Task.FromResult("ssh"); // OpenSSH client встроен в Windows и в PATH

    protected override ProcessStartInfo BuildStartInfo(string executable, int port) => new()
    {
        FileName = executable,
        Arguments = $"-n -o StrictHostKeyChecking=accept-new -o ConnectTimeout=15 " +
                    $"-o ServerAliveInterval=30 -o ServerAliveCountMax=3 " +
                    $"-R 80:localhost:{port} {_extraArgs}{_host}",
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
    };

    // Hostname-URL (без пути/порта): https://xxx.serveousercontent.com и т.п.
    [GeneratedRegex(@"https://[a-zA-Z0-9.\-]+")]
    private static partial Regex UrlRegex();

    protected override string? ExtractUrl(string line)
    {
        var match = UrlRegex().Match(line);
        return match.Success ? match.Value : null;
    }
}