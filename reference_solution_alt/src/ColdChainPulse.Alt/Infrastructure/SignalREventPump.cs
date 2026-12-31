using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;

namespace ColdChainPulse.Alt.Infrastructure;

public sealed record EventEnvelope(
    string EventType,
    int? BatchId,
    string? BatchCode,
    int? ZoneId,
    string? ZoneCode,
    int? RowVersion,
    string Severity,
    string Summary,
    DateTime TimestampUtc
);

public sealed class AltColdChainHub : Hub
{
    public Task JoinZone(int zoneId) => Groups.AddToGroupAsync(Context.ConnectionId, $"zone-{zoneId}");
    public Task LeaveZone(int zoneId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, $"zone-{zoneId}");
}

public sealed class EventBusChannel
{
    private readonly Channel<EventEnvelope> _channel = Channel.CreateBounded<EventEnvelope>(new BoundedChannelOptions(1024)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });

    public ChannelReader<EventEnvelope> Reader => _channel.Reader;

    public ValueTask PublishAsync(EventEnvelope evt, CancellationToken ct = default)
        => _channel.Writer.WriteAsync(evt, ct);
}

public sealed class SignalREventPumpService : BackgroundService
{
    private readonly EventBusChannel _bus;
    private readonly IHubContext<AltColdChainHub> _hub;

    public SignalREventPumpService(EventBusChannel bus, IHubContext<AltColdChainHub> hub)
    {
        _bus = bus;
        _hub = hub;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var evt in _bus.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await _hub.Clients.All.SendAsync("ColdChainEvent", evt, stoppingToken);
                if (evt.ZoneId.HasValue)
                {
                    await _hub.Clients.Group($"zone-{evt.ZoneId.Value}").SendAsync("ZoneEvent", evt, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Keep event pump alive if a transient client/hub send error occurs.
            }
        }
    }
}
