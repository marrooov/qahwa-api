using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Notifications;

/// <summary>
/// Single write path for notification rows: enforces self-skip, persists the row, computes the
/// owner's unread count and dispatches <c>notificationCreated</c> after the insert commits.
/// </summary>
internal sealed class NotificationWriter(
    QahwaDbContext db,
    IClock clock,
    INotificationRealtimeNotifier notifier)
{
    public async Task CreateAsync(
        Guid userId,
        NotificationType type,
        Guid? actorId,
        string payloadJson,
        CancellationToken ct)
    {
        if (!NotificationPolicy.ShouldNotify(userId, actorId)) return;

        var notification = new Notification
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            Type = type,
            ActorId = actorId,
            Payload = payloadJson,
            IsRead = false,
            CreatedAt = clock.UtcNow.UtcDateTime,
        };

        db.Notifications.Add(notification);
        await db.SaveChangesAsync(ct);

        var unreadCount = await db.Notifications.AsNoTracking()
            .CountAsync(n => n.UserId == userId && !n.IsRead, ct);

        string? actorUsername = null;
        if (actorId is not null)
        {
            actorUsername = await db.Users.AsNoTracking()
                .Where(u => u.Id == actorId)
                .Select(u => u.Username)
                .SingleOrDefaultAsync(ct);
        }

        await notifier.NotificationCreatedAsync(userId, new
        {
            id = notification.Id,
            type = (short)type,
            actorId,
            actorUsername,
            payload = JsonDocument.Parse(payloadJson).RootElement.Clone(),
            createdAt = notification.CreatedAt,
            unreadCount,
        }, ct);
    }
}
