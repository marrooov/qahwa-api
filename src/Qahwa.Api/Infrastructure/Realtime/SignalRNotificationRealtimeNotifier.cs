using Microsoft.AspNetCore.SignalR;
using Qahwa.Modules.Notifications;

namespace Qahwa.Api.Infrastructure.Realtime;

/// <summary>
/// Delivers notification events to <c>user:{id}</c> groups. Membership is established by the hub
/// on connect; transport failures are logged and never fail the originating request.
/// </summary>
public sealed class SignalRNotificationRealtimeNotifier(
    IHubContext<QahwaHub> hubContext,
    ILogger<SignalRNotificationRealtimeNotifier> logger) : INotificationRealtimeNotifier
{
    public Task NotificationCreatedAsync(Guid userId, object payload, CancellationToken cancellationToken = default) =>
        SendAsync(userId, "notificationCreated", payload, cancellationToken);

    public Task NotificationReadAsync(Guid userId, object payload, CancellationToken cancellationToken = default) =>
        SendAsync(userId, "notificationRead", payload, cancellationToken);

    public Task NotificationReadAllAsync(Guid userId, object payload, CancellationToken cancellationToken = default) =>
        SendAsync(userId, "notificationReadAll", payload, cancellationToken);

    private async Task SendAsync(Guid userId, string eventName, object payload, CancellationToken cancellationToken)
    {
        try
        {
            await hubContext.Clients.Group($"user:{userId:D}")
                .SendAsync(eventName, payload, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to dispatch SignalR event {EventName} to user {UserId}", eventName, userId);
        }
    }
}
