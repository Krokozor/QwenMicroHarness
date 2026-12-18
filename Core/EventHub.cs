using System.Text.Json;
using System.Threading.Channels;

namespace QwenMicroHarness.Core;

/// <summary>Событие для UI: тип + произвольные данные (сериализуются в JSON).</summary>
public sealed record HubEvent(string Type, object? Data = null);

/// <summary>
/// Шина событий UI (чат-стриминг, статусы тулзов, туннель). Подписчики — SSE-соединения
/// (/api/events). Каналы ограничены: медленный клиент теряет события (DropWrite),
/// а не съедает память — для домашнего харнесса это честный компромисс.
/// </summary>
public sealed class EventHub
{
    private const int Capacity = 4096;

    // camelCase — UI читает payload.type / payload.data. Внутренние данные (state/url/…)
    // и так в нижнем регистре, поэтому политика меняет только конверт HubEvent (Type/Data).
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly List<Channel<string>> _subscribers = [];
    private readonly object _gate = new();

    public ChannelReader<string> Subscribe()
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(Capacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        lock (_gate)
        {
            _subscribers.Add(channel);
        }

        return channel.Reader;
    }

    public void Unsubscribe(ChannelReader<string> reader)
    {
        lock (_gate)
        {
            _subscribers.RemoveAll(c => c.Reader == reader);
        }
    }

    public void Publish(string type, object? data = null)
    {
        var json = JsonSerializer.Serialize(new HubEvent(type, data), JsonOpts);
        List<Channel<string>> snapshot;
        lock (_gate)
        {
            snapshot = [.. _subscribers];
        }

        foreach (var channel in snapshot)
        {
            channel.Writer.TryWrite(json);
        }
    }
}