using Microsoft.AspNetCore.SignalR;
using Qahwa.Modules.Gaming;

namespace Qahwa.Api.Infrastructure.Realtime;

/// <summary>
/// Dispatches post-commit Gaming events to <c>room:{id}</c> / <c>match:{id}</c> groups.
/// Membership of those groups is validated by <see cref="QahwaHub"/> at join time;
/// transport failures are logged and never fail the originating HTTP request.
/// </summary>
public sealed class SignalRGamingRealtimeNotifier(
    IHubContext<QahwaHub> hubContext,
    ILogger<SignalRGamingRealtimeNotifier> logger) : IGamingRealtimeNotifier
{
    public Task NotifyRoomAsync(Guid roomId, string eventName, object payload, CancellationToken cancellationToken = default) =>
        SendAsync($"room:{roomId:D}", eventName, payload, cancellationToken);

    public Task NotifyMatchAsync(Guid matchId, string eventName, object payload, CancellationToken cancellationToken = default) =>
        SendAsync($"match:{matchId:D}", eventName, payload, cancellationToken);

    private async Task SendAsync(string group, string eventName, object payload, CancellationToken cancellationToken)
    {
        try
        {
            await hubContext.Clients.Group(group).SendAsync(eventName, payload, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to dispatch SignalR event {EventName} to group {Group}", eventName, group);
        }
    }
    public async Task NotifyUserAsync(
    Guid userId,
    string eventName,
    object payload,
    CancellationToken cancellationToken = default)
    {
        try
        {
            await hubContext.Clients.Group($"user:{userId:D}")
                .SendAsync(eventName, payload, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to dispatch SignalR event {EventName} to user {UserId}", eventName, userId);
        }
    }
}
