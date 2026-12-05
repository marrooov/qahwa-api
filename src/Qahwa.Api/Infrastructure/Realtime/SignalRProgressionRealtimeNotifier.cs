using Microsoft.AspNetCore.SignalR;
using Qahwa.Modules.Progression;

namespace Qahwa.Api.Infrastructure.Realtime;

/// <summary>
/// Dispatches post-commit Progression real-time events to personal user groups (<c>user:{userId:D}</c>).
/// Transport errors are logged and never fail the originating settlement transaction's caller
/// (mirrors <see cref="SignalRGamingRealtimeNotifier"/>).
/// </summary>
public sealed class SignalRProgressionRealtimeNotifier(
    IHubContext<QahwaHub> hubContext,
    ILogger<SignalRProgressionRealtimeNotifier> logger) : IProgressionRealtimeNotifier
{
    public async Task NotifyUserAsync(
        Guid userId,
        string eventName,
        object payload,
        CancellationToken cancellationToken = default)
    {
        var group = $"user:{userId:D}";
        try
        {
            await hubContext.Clients.Group(group).SendAsync(eventName, payload, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to dispatch Progression event {Event} to group {Group}.", eventName, group);
        }
    }
}
