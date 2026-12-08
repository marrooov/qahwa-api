using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Notifications;

internal sealed class NotificationService(
    QahwaDbContext db,
    IClock clock,
    INotificationRealtimeNotifier notifier)
{
    public async Task<NotificationPageDto> ListAsync(Guid userId, Guid? before, int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 20, 1, 50);

        // Keyset by notification id (`id < before`). Guid v7 ids are time-ordered, so the
        // id order and created_at order agree; both are pinned for stable paging.
        var rows = before is null
            ? await db.Notifications.AsNoTracking()
                .Where(n => n.UserId == userId)
                .OrderByDescending(n => n.Id)
                .Take(take + 1)
                .ToListAsync(ct)
            : await db.Notifications
                .FromSqlInterpolated($"""
                    SELECT * FROM qahwa.notifications
                    WHERE user_id = {userId} AND id < {before}
                    ORDER BY created_at DESC, id DESC
                    LIMIT {take + 1}
                    """)
                .AsNoTracking()
                .ToListAsync(ct);

        var hasMore = rows.Count > take;
        if (hasMore) rows.RemoveRange(take, rows.Count - take);

        var unreadCount = await db.Notifications.AsNoTracking()
            .CountAsync(n => n.UserId == userId && !n.IsRead, ct);

        var actorIds = rows.Where(r => r.ActorId is not null).Select(r => r.ActorId!.Value).Distinct().ToList();
        var actors = actorIds.Count == 0
            ? new Dictionary<Guid, (string Username, string? AvatarKey)>()
            : await db.Users.AsNoTracking()
                .Where(u => actorIds.Contains(u.Id))
                .Select(u => new { u.Id, u.Username, u.AvatarKey })
                .ToDictionaryAsync(u => u.Id, u => (u.Username, u.AvatarKey), ct);

        var items = rows.Select(row =>
        {
            string? actorUsername = null;
            string? actorAvatarKey = null;
            if (row.ActorId is { } actorId && actors.TryGetValue(actorId, out var actor))
            {
                actorUsername = actor.Username;
                actorAvatarKey = actor.AvatarKey;
            }

            return new NotificationItemDto(
                row.Id,
                (short)row.Type,
                row.ActorId,
                actorUsername,
                actorAvatarKey,
                ParsePayload(row.Payload),
                row.IsRead,
                row.ReadAt,
                row.CreatedAt);
        }).ToList();

        return new NotificationPageDto(items, unreadCount, hasMore);
    }

    public Task<int> UnreadCountAsync(Guid userId, CancellationToken ct) =>
        db.Notifications.AsNoTracking().CountAsync(n => n.UserId == userId && !n.IsRead, ct);

    /// <summary>Marks one notification read. Returns false when it does not exist or belongs to another user.</summary>
    public async Task<bool> MarkReadAsync(Guid userId, Guid notificationId, CancellationToken ct)
    {
        var notification = await db.Notifications
            .SingleOrDefaultAsync(n => n.Id == notificationId && n.UserId == userId, ct);
        if (notification is null) return false;

        if (notification.IsRead) return true; // idempotent: no second write, no second event

        var now = clock.UtcNow.UtcDateTime;
        notification.IsRead = true;
        notification.ReadAt = now;
        await db.SaveChangesAsync(ct);

        var unreadCount = await UnreadCountAsync(userId, ct);
        await notifier.NotificationReadAsync(userId, new
        {
            id = notification.Id,
            readAt = now,
            unreadCount,
        }, ct);

        return true;
    }

    public async Task<int> MarkAllReadAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.UtcNow.UtcDateTime;
        var updated = await db.Notifications
            .Where(n => n.UserId == userId && !n.IsRead)
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.IsRead, true)
                .SetProperty(n => n.ReadAt, now), ct);

        await notifier.NotificationReadAllAsync(userId, new { updated, unreadCount = 0 }, ct);
        return updated;
    }

    private static JsonElement ParsePayload(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
    }
}
