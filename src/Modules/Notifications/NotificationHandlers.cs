using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Qahwa.BuildingBlocks.DomainEvents;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Notifications;

/// <summary>
/// Domain-event handlers for the five notification types. Each handler is idempotency-tolerant
/// only in the sense that it is triggered by an already-committed primary operation; if a handler
/// throws, the in-process publisher logs and swallows so notifications can never fail that
/// operation (spec rule #2).
/// </summary>
internal sealed class FriendRequestSentNotificationHandler(
    NotificationWriter writer,
    ILogger<FriendRequestSentNotificationHandler> logger) : IDomainEventHandler<FriendRequestSentDomainEvent>
{
    public async Task HandleAsync(FriendRequestSentDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        try
        {
            await writer.CreateAsync(
                domainEvent.AddresseeId,
                NotificationType.FriendRequest,
                domainEvent.RequesterId,
                NotificationPayloads.FriendRequest(domainEvent.RequestId),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to create friend-request notification for {AddresseeId}.", domainEvent.AddresseeId);
        }
    }
}

internal sealed class FriendRequestAcceptedNotificationHandler(
    NotificationWriter writer,
    ILogger<FriendRequestAcceptedNotificationHandler> logger) : IDomainEventHandler<FriendRequestAcceptedDomainEvent>
{
    public async Task HandleAsync(FriendRequestAcceptedDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        try
        {
            await writer.CreateAsync(
                domainEvent.RequesterId,
                NotificationType.FriendAccepted,
                domainEvent.AddresseeId,
                NotificationPayloads.FriendRequest(domainEvent.RequestId),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to create friend-accepted notification for {RequesterId}.", domainEvent.RequesterId);
        }
    }
}

internal sealed class RoomInvitedNotificationHandler(
    NotificationWriter writer,
    ILogger<RoomInvitedNotificationHandler> logger) : IDomainEventHandler<RoomInvitedDomainEvent>
{
    public async Task HandleAsync(RoomInvitedDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        try
        {
            await writer.CreateAsync(
                domainEvent.InviteeId,
                NotificationType.GameInvite,
                domainEvent.InviterId,
                NotificationPayloads.RoomInvite(domainEvent.RoomId, domainEvent.RoomCode, domainEvent.GameType),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to create room-invite notification for {InviteeId}.", domainEvent.InviteeId);
        }
    }
}

internal sealed class LevelUpNotificationHandler(
    NotificationWriter writer,
    ILogger<LevelUpNotificationHandler> logger) : IDomainEventHandler<LevelUpDomainEvent>
{
    public async Task HandleAsync(LevelUpDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        try
        {
            await writer.CreateAsync(
                domainEvent.UserId,
                NotificationType.LevelUp,
                actorId: null,
                NotificationPayloads.LevelUp(domainEvent.OldLevel, domainEvent.NewLevel, domainEvent.Title),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to create level-up notification for {UserId}.", domainEvent.UserId);
        }
    }
}

/// <summary>
/// Derives the match outcome from the durable <c>game_rooms.settings.outcome</c> bridge Gaming
/// writes in the match-end transaction, then notifies both participants (type 4). Settlement is
/// irrelevant here: the notification describes the match result, not the XP award.
/// </summary>
internal sealed class MatchEndedNotificationHandler(
    QahwaDbContext db,
    NotificationWriter writer,
    ILogger<MatchEndedNotificationHandler> logger) : IDomainEventHandler<MatchEndedDomainEvent>
{
    public async Task HandleAsync(MatchEndedDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        try
        {
            var match = await db.GameMatches.AsNoTracking()
                .SingleOrDefaultAsync(m => m.Id == domainEvent.MatchId, cancellationToken);
            if (match is null) return;

            var settingsJson = await db.GameRooms.AsNoTracking()
                .Where(r => r.Id == match.RoomId)
                .Select(r => r.Settings)
                .SingleOrDefaultAsync(cancellationToken);

            var winnerUserId = domainEvent.WinnerUserId;
            var terminationReason = domainEvent.TerminationReason;
            if (NotificationPolicy.TryReadOutcome(settingsJson, out var bridgedWinner, out var bridgedReason))
            {
                winnerUserId = bridgedWinner;
                terminationReason = bridgedReason;
            }

            var isDraw = winnerUserId is null;
            var payload = NotificationPayloads.MatchResult(
                domainEvent.MatchId, winnerUserId, isDraw, terminationReason);

            await writer.CreateAsync(match.PlayerOneId, NotificationType.MatchResult, actorId: null, payload, cancellationToken);
            await writer.CreateAsync(match.PlayerTwoId, NotificationType.MatchResult, actorId: null, payload, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to create match-result notifications for match {MatchId}.", domainEvent.MatchId);
        }
    }
}
