using Microsoft.AspNetCore.SignalR;
using Qahwa.Modules.Messaging;

namespace Qahwa.Api.Infrastructure.Realtime;

/// <summary>
/// Dispatches post-commit Messaging real-time events to personal user groups (<c>user:{userId:D}</c>).
/// Transport errors are logged and never fail the originating HTTP request.
/// </summary>
public sealed class SignalRMessagingRealtimeNotifier(
    IHubContext<QahwaHub> hubContext,
    ILogger<SignalRMessagingRealtimeNotifier> logger) : IMessagingRealtimeNotifier
{
    public async Task NotifyUsersAsync(
        IEnumerable<Guid> userIds,
        string eventName,
        object payload,
        CancellationToken cancellationToken = default)
    {
        foreach (var userId in userIds.Distinct())
        {
            var group = $"user:{userId:D}";
            try
            {
                await hubContext.Clients.Group(group).SendAsync(eventName, payload, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Failed to dispatch SignalR event {EventName} to group {Group}", eventName, group);
            }
        }
    }
}
