using System.Text.Json;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Notifications;

/// <summary>One notification as served to its owner.</summary>
public sealed record NotificationItemDto(
    Guid Id,
    short Type,
    Guid? ActorId,
    string? ActorUsername,
    string? ActorAvatarKey,
    JsonElement Payload,
    bool IsRead,
    DateTime? ReadAt,
    DateTime CreatedAt);

/// <summary>Keyset page over <c>notifications</c>: <c>id &lt; before</c>, ordered newest first.</summary>
public sealed record NotificationPageDto(
    IReadOnlyList<NotificationItemDto> Items,
    int UnreadCount,
    bool HasMore);

public sealed record NotificationUnreadCountDto(int Count);

public sealed record NotificationReadAllDto(int Updated);

/// <summary>
/// Post-commit real-time dispatch implemented by the composition root. Transport failures are
/// logged there and never fail the originating request.
/// </summary>
public interface INotificationRealtimeNotifier
{
    Task NotificationCreatedAsync(Guid userId, object payload, CancellationToken cancellationToken = default);
    Task NotificationReadAsync(Guid userId, object payload, CancellationToken cancellationToken = default);
    Task NotificationReadAllAsync(Guid userId, object payload, CancellationToken cancellationToken = default);
}

/// <summary>Pure notification rules shared by handlers and unit tests.</summary>
public static class NotificationPolicy
{
    /// <summary>Never notify a user about their own action.</summary>
    public static bool ShouldNotify(Guid userId, Guid? actorId) => actorId != userId;

    /// <summary>Maps the Phase 8 event outcome to the type 4 payload shape.</summary>
    public static bool TryReadOutcome(string? settingsJson, out Guid? winnerUserId, out short terminationReason)
    {
        winnerUserId = null;
        terminationReason = 0;
        if (string.IsNullOrWhiteSpace(settingsJson)) return false;

        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("outcome", out var outcome) ||
                outcome.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!outcome.TryGetProperty("terminationReason", out var reason) ||
                reason.ValueKind != JsonValueKind.Number ||
                !reason.TryGetInt16(out terminationReason))
            {
                return false;
            }

            if (outcome.TryGetProperty("winnerUserId", out var winner) &&
                winner.ValueKind == JsonValueKind.String)
            {
                if (!Guid.TryParse(winner.GetString(), out var parsed)) return false;
                winnerUserId = parsed;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>Payloads persisted in <c>notifications.payload</c> (always JSON objects).</summary>
internal static class NotificationPayloads
{
    public static string FriendRequest(Guid requestId) =>
        JsonSerializer.Serialize(new { requestId });

    public static string RoomInvite(Guid roomId, string roomCode, short gameType) =>
        JsonSerializer.Serialize(new { roomId, roomCode, gameType });

    public static string LevelUp(int oldLevel, int newLevel, string? title) =>
        JsonSerializer.Serialize(new { oldLevel, newLevel, title });

    public static string MatchResult(Guid matchId, Guid? winnerUserId, bool isDraw, short terminationReason) =>
        JsonSerializer.Serialize(new { matchId, winnerUserId, isDraw, terminationReason });

    public static string ForType(NotificationType type) => type switch
    {
        NotificationType.FriendRequest or NotificationType.FriendAccepted => "{}",
        _ => "{}",
    };
}
