using ColdChainPulse.Web.Domain;
using Microsoft.AspNetCore.SignalR;

namespace ColdChainPulse.Web.Hubs;

public sealed class ColdChainHub : Hub
{
    public async Task JoinZone(int zoneId)
    {
        if (zoneId <= 0)
            throw new HubException("zoneId must be positive.");
        await Groups.AddToGroupAsync(Context.ConnectionId, $"zone-{zoneId}");
    }

    public async Task LeaveZone(int zoneId)
    {
        if (zoneId <= 0)
            throw new HubException("zoneId must be positive.");
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"zone-{zoneId}");
    }
}

public interface IColdChainEventBroadcaster
{
    Task BroadcastAsync(ColdChainEventDto evt, CancellationToken ct = default);
}

public sealed class SignalRColdChainBroadcaster : IColdChainEventBroadcaster
{
    private readonly IHubContext<ColdChainHub> _hubContext;
    private readonly ILogger<SignalRColdChainBroadcaster> _logger;

    public SignalRColdChainBroadcaster(
        IHubContext<ColdChainHub> hubContext,
        ILogger<SignalRColdChainBroadcaster> logger)
    {
        _hubContext = hubContext;
        _logger = logger;
    }

    public async Task BroadcastAsync(ColdChainEventDto evt, CancellationToken ct = default)
    {
        try
        {
            await _hubContext.Clients.All.SendAsync("ColdChainEvent", evt, ct);
            if (evt.ZoneId.HasValue)
            {
                await _hubContext.Clients.Group($"zone-{evt.ZoneId.Value}").SendAsync("ZoneEvent", evt, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SignalR broadcast failed for {EventType}", evt.EventType);
        }
    }
}
