using ColdChainPulse.Web.Domain;
using Microsoft.AspNetCore.SignalR;

namespace ColdChainPulse.Web.Hubs;

public sealed class ColdChainHub : Hub
{
    public async Task JoinZone(int zoneId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, $"zone-{zoneId}");
    }

    public async Task LeaveZone(int zoneId)
    {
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

    public SignalRColdChainBroadcaster(IHubContext<ColdChainHub> hubContext)
    {
        _hubContext = hubContext;
    }

    public async Task BroadcastAsync(ColdChainEventDto evt, CancellationToken ct = default)
    {
        await _hubContext.Clients.All.SendAsync("ColdChainEvent", evt, ct);
        if (evt.ZoneId.HasValue)
        {
            await _hubContext.Clients.Group($"zone-{evt.ZoneId.Value}").SendAsync("ZoneEvent", evt, ct);
        }
    }
}
