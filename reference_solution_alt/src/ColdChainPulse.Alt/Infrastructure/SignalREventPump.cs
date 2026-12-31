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
    public Task JoinZone(int zoneId)
    {
        if (zoneId <= 0) throw new HubException("zoneId must be positive.");
        return Groups.AddToGroupAsync(Context.ConnectionId, $"zone-{zoneId}");
    }

    public Task LeaveZone(int zoneId)
    {
        if (zoneId <= 0) throw new HubException("zoneId must be positive.");
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, $"zone-{zoneId}");
    }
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
    private readonly ILogger<SignalREventPumpService> _logger;

    public SignalREventPumpService(EventBusChannel bus, IHubContext<AltColdChainHub> hub, ILogger<SignalREventPumpService> logger)
    {
        _bus = bus;
        _hub = hub;
        _logger = logger;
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
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to dispatch SignalR event {EventType} for zone {ZoneId}", evt.EventType, evt.ZoneId);
            }
        }
    }
}
