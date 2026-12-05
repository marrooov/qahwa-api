using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Messaging;

public sealed record MessagingOutcome<T>(int StatusCode, T? Value = default, string? ErrorTitle = null, string? ErrorDetail = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

public sealed class MessagingService(
    QahwaDbContext db,
    IClock clock,
    IMessagingRealtimeNotifier notifier)
{
    public static Guid SelectEffectiveReadCursor(Guid? current, Guid requested) =>
        current is null || string.CompareOrdinal(requested.ToString("D"), current.Value.ToString("D")) > 0
            ? requested
            : current.Value;

    public async Task<MessagingOutcome<ConversationDetailDto>> CreateOrGetDirectConversationAsync(
        Guid callerId,
        string username,
        CancellationToken ct)
    {
        var normalized = username.Trim().ToLowerInvariant();
        var target = await db.Users.AsNoTracking()
            .Where(u => u.NormalizedUsername == normalized)
            .Select(u => new { u.Id })
            .SingleOrDefaultAsync(ct);

        if (target is null)
            return Fail<ConversationDetailDto>(StatusCodes.Status404NotFound, "Not Found", "Target user was not found.");

        if (target.Id == callerId)
            return Fail<ConversationDetailDto>(StatusCodes.Status400BadRequest, "Bad Request", "Cannot start a conversation with yourself.");

        var isBlocked = await db.BlockedUsers.AsNoTracking().AnyAsync(
            b => (b.BlockerId == callerId && b.BlockedId == target.Id)
              || (b.BlockerId == target.Id && b.BlockedId == callerId),
            ct);

        if (isBlocked)
            return Fail<ConversationDetailDto>(StatusCodes.Status403Forbidden, "Forbidden", "Cannot start a conversation with a blocked user.");

        var (low, high) = DirectPairKey.Order(callerId, target.Id);
        var areFriends = await db.Friendships.AsNoTracking()
            .AnyAsync(f => f.UserLowId == low && f.UserHighId == high, ct);

        if (!areFriends)
            return Fail<ConversationDetailDto>(StatusCodes.Status403Forbidden, "Forbidden", "Direct conversations require an active friendship.");

        var pairKey = DirectPairKey.Format(callerId, target.Id);
        var existingId = await db.Conversations.AsNoTracking()
            .Where(c => c.DirectPairKey == pairKey)
            .Select(c => (Guid?)c.Id)
            .SingleOrDefaultAsync(ct);

        if (existingId.HasValue)
        {
            var existingDetail = await LoadConversationDetailAsync(existingId.Value, ct);
            return new MessagingOutcome<ConversationDetailDto>(StatusCodes.Status200OK, existingDetail);
        }

        var now = clock.UtcNow.UtcDateTime;
        var conversation = new Conversation
        {
            Id = Guid.CreateVersion7(),
            ConversationType = ConversationType.Direct,
            DirectPairKey = pairKey,
            LastMessageAt = now,
            CreatedAt = now,
        };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Conversations.Add(conversation);
        db.ConversationParticipants.AddRange(
            new ConversationParticipant
            {
                ConversationId = conversation.Id,
                UserId = callerId,
                UnreadCount = 0,
                JoinedAt = now,
            },
            new ConversationParticipant
            {
                ConversationId = conversation.Id,
                UserId = target.Id,
                UnreadCount = 0,
                JoinedAt = now,
            });

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();

            var winnerId = await db.Conversations.AsNoTracking()
                .Where(c => c.DirectPairKey == pairKey)
                .Select(c => c.Id)
                .SingleAsync(ct);

            var winnerDetail = await LoadConversationDetailAsync(winnerId, ct);
            return new MessagingOutcome<ConversationDetailDto>(StatusCodes.Status200OK, winnerDetail);
        }

        var createdDetail = await LoadConversationDetailAsync(conversation.Id, ct);
        return new MessagingOutcome<ConversationDetailDto>(StatusCodes.Status201Created, createdDetail);
    }

    public async Task<IReadOnlyList<ConversationInboxItemDto>> GetInboxAsync(Guid callerId, CancellationToken ct)
    {
        var items = await (
            from myPart in db.ConversationParticipants.AsNoTracking()
            join conv in db.Conversations.AsNoTracking() on myPart.ConversationId equals conv.Id
            join peerPart in db.ConversationParticipants.AsNoTracking() on conv.Id equals peerPart.ConversationId
            join peerUser in db.Users.AsNoTracking() on peerPart.UserId equals peerUser.Id
            join peerPresence in db.UserPresence.AsNoTracking() on peerUser.Id equals peerPresence.UserId
            where myPart.UserId == callerId && peerPart.UserId != callerId
            orderby conv.LastMessageAt descending
            select new
            {
                conv.Id,
                conv.ConversationType,
                conv.LastMessageId,
                conv.LastMessageAt,
                conv.CreatedAt,
                myPart.UnreadCount,
                Peer = new PeerSummaryDto(
                    peerUser.Id,
                    peerUser.Username,
                    peerUser.DisplayName,
                    peerUser.AvatarKey,
                    peerUser.AvatarVersion,
                    peerPresence.PresenceStatus),
                LastMessageContent = conv.LastMessageId == null
                    ? null
                    : db.Messages.AsNoTracking()
                        .Where(m => m.Id == conv.LastMessageId
                                 && m.DeletedForEveryoneAt == null
                                 && !db.MessageHiddenFor.Any(h => h.MessageId == m.Id && h.UserId == callerId))
                        .Select(m => m.Content)
                        .FirstOrDefault(),
            })
            .ToListAsync(ct);

        return items.Select(x => new ConversationInboxItemDto(
            x.Id,
            x.ConversationType,
            x.LastMessageId,
            x.LastMessageAt,
            x.CreatedAt,
            x.UnreadCount,
            x.Peer,
            x.LastMessageContent)).ToList();
    }

    public async Task<ConversationDetailDto?> GetConversationDetailAsync(
        Guid callerId,
        Guid conversationId,
        CancellationToken ct)
    {
        if (!await IsParticipantAsync(callerId, conversationId, ct))
            return null;

        return await LoadConversationDetailAsync(conversationId, ct);
    }

    public async Task<MessagingOutcome<MessageDto>> SendMessageAsync(
        Guid callerId,
        Guid conversationId,
        SendMessageRequest request,
        CancellationToken ct)
    {
        var participantIds = await db.ConversationParticipants.AsNoTracking()
            .Where(p => p.ConversationId == conversationId)
            .Select(p => p.UserId)
            .ToListAsync(ct);

        if (!participantIds.Contains(callerId))
            return Fail<MessageDto>(StatusCodes.Status404NotFound, "Not Found", "Conversation was not found.");

        var isBlocked = await db.BlockedUsers.AsNoTracking().AnyAsync(
            b => participantIds.Contains(b.BlockerId) && participantIds.Contains(b.BlockedId),
            ct);

        if (isBlocked)
            return Fail<MessageDto>(StatusCodes.Status409Conflict, "Conflict", "Cannot send messages when a participant is blocked.");

        var existing = await db.Messages.AsNoTracking()
            .SingleOrDefaultAsync(m => m.SenderId == callerId && m.IdempotencyKey == request.IdempotencyKey, ct);

        if (existing is not null)
        {
            if (existing.ConversationId != conversationId)
                return Fail<MessageDto>(StatusCodes.Status409Conflict, "Conflict", "IdempotencyKey was already used in another conversation.");

            return new MessagingOutcome<MessageDto>(StatusCodes.Status200OK, ToDto(existing));
        }

        var now = clock.UtcNow.UtcDateTime;
        var message = new Message
        {
            Id = Guid.CreateVersion7(),
            ConversationId = conversationId,
            SenderId = callerId,
            IdempotencyKey = request.IdempotencyKey,
            MessageType = (MessageType)request.MessageType,
            Content = request.Content,
            CreatedAt = now,
        };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Messages.Add(message);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();

            var winner = await db.Messages.AsNoTracking()
                .SingleOrDefaultAsync(m => m.SenderId == callerId && m.IdempotencyKey == request.IdempotencyKey, ct);

            if (winner is null) throw;
            if (winner.ConversationId != conversationId)
                return Fail<MessageDto>(StatusCodes.Status409Conflict, "Conflict", "IdempotencyKey was already used in another conversation.");

            return new MessagingOutcome<MessageDto>(StatusCodes.Status200OK, ToDto(winner));
        }

        await db.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.LastMessageId, message.Id)
                .SetProperty(c => c.LastMessageAt, message.CreatedAt), ct);

        await db.ConversationParticipants
            .Where(p => p.ConversationId == conversationId && p.UserId != callerId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.UnreadCount, p => p.UnreadCount + 1), ct);

        var recipients = await db.ConversationParticipants.AsNoTracking()
            .Where(p => p.ConversationId == conversationId && p.UserId != callerId)
            .Select(p => new { p.UserId, p.UnreadCount })
            .ToListAsync(ct);

        await tx.CommitAsync(ct);

        var dto = ToDto(message);
        foreach (var recipient in recipients)
        {
            await notifier.NotifyUsersAsync(
                [recipient.UserId],
                "messageCreated",
                new MessageCreatedEvent(conversationId, dto, recipient.UnreadCount),
                ct);
        }

        return new MessagingOutcome<MessageDto>(StatusCodes.Status201Created, dto);
    }

    public async Task<MessagingOutcome<IReadOnlyList<MessageDto>>> GetMessagesAsync(
        Guid callerId,
        Guid conversationId,
        Guid? before,
        int? limit,
        CancellationToken ct)
    {
        if (!await IsParticipantAsync(callerId, conversationId, ct))
            return Fail<IReadOnlyList<MessageDto>>(StatusCodes.Status404NotFound, "Not Found", "Conversation was not found.");

        var pageSize = Math.Clamp(limit ?? 30, 1, 50);

        var query = db.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId
                     && m.DeletedForEveryoneAt == null
                     && !db.MessageHiddenFor.Any(h => h.MessageId == m.Id && h.UserId == callerId));

        if (before.HasValue)
            query = query.Where(m => m.Id < before.Value);

        var messages = await query
            .OrderByDescending(m => m.Id)
            .Take(pageSize)
            .Select(m => new MessageDto(
                m.Id,
                m.ConversationId,
                m.SenderId,
                m.IdempotencyKey,
                m.MessageType,
                m.Content,
                m.Metadata,
                m.DeliveredAt,
                m.ReadAt,
                m.DeletedForEveryoneAt,
                m.CreatedAt))
            .ToListAsync(ct);

        return new MessagingOutcome<IReadOnlyList<MessageDto>>(StatusCodes.Status200OK, messages);
    }

    public async Task<MessagingOutcome<bool>> DeleteForEveryoneAsync(
        Guid callerId,
        Guid conversationId,
        Guid messageId,
        CancellationToken ct)
    {
        if (!await IsParticipantAsync(callerId, conversationId, ct))
            return Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Conversation was not found.");

        var message = await db.Messages
            .SingleOrDefaultAsync(m => m.Id == messageId && m.ConversationId == conversationId, ct);

        if (message is null)
            return Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Message was not found.");

        if (message.SenderId != callerId)
            return Fail<bool>(StatusCodes.Status403Forbidden, "Forbidden", "Only the sender can delete a message for everyone.");

        if (message.DeletedForEveryoneAt.HasValue)
            return new MessagingOutcome<bool>(StatusCodes.Status204NoContent, true);

        var now = clock.UtcNow.UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        message.DeletedForEveryoneAt = now;
        await db.SaveChangesAsync(ct);

        var participantIds = await db.ConversationParticipants.AsNoTracking()
            .Where(p => p.ConversationId == conversationId)
            .Select(p => p.UserId)
            .ToListAsync(ct);

        await tx.CommitAsync(ct);

        await notifier.NotifyUsersAsync(
            participantIds,
            "messageDeleted",
            new MessageDeletedEvent(conversationId, messageId, now),
            ct);

        return new MessagingOutcome<bool>(StatusCodes.Status204NoContent, true);
    }

    public async Task<MessagingOutcome<bool>> HideMessageAsync(
        Guid callerId,
        Guid conversationId,
        Guid messageId,
        CancellationToken ct)
    {
        if (!await IsParticipantAsync(callerId, conversationId, ct))
            return Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Conversation was not found.");

        var existsInConversation = await db.Messages.AsNoTracking()
            .AnyAsync(m => m.Id == messageId && m.ConversationId == conversationId, ct);

        if (!existsInConversation)
            return Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Message was not found.");

        var alreadyHidden = await db.MessageHiddenFor.AsNoTracking()
            .AnyAsync(h => h.MessageId == messageId && h.UserId == callerId, ct);

        if (!alreadyHidden)
        {
            db.MessageHiddenFor.Add(new MessageHiddenFor { MessageId = messageId, UserId = callerId });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                db.ChangeTracker.Clear();
            }
        }

        return new MessagingOutcome<bool>(StatusCodes.Status204NoContent, true);
    }

    public async Task<MessagingOutcome<bool>> UnhideMessageAsync(
        Guid callerId,
        Guid conversationId,
        Guid messageId,
        CancellationToken ct)
    {
        if (!await IsParticipantAsync(callerId, conversationId, ct))
            return Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Conversation was not found.");

        var existsInConversation = await db.Messages.AsNoTracking()
            .AnyAsync(m => m.Id == messageId && m.ConversationId == conversationId, ct);

        if (!existsInConversation)
            return Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Message was not found.");

        await db.MessageHiddenFor
            .Where(h => h.MessageId == messageId && h.UserId == callerId)
            .ExecuteDeleteAsync(ct);

        return new MessagingOutcome<bool>(StatusCodes.Status204NoContent, true);
    }

    public async Task<MessagingOutcome<ReadReceiptResponse>> MarkReadAsync(
        Guid callerId,
        Guid conversationId,
        Guid lastReadMessageId,
        CancellationToken ct)
    {
        if (!await IsParticipantAsync(callerId, conversationId, ct))
            return Fail<ReadReceiptResponse>(StatusCodes.Status404NotFound, "Not Found", "Conversation was not found.");

        var messageExists = await db.Messages.AsNoTracking()
            .AnyAsync(m => m.Id == lastReadMessageId && m.ConversationId == conversationId, ct);

        if (!messageExists)
            return Fail<ReadReceiptResponse>(StatusCodes.Status400BadRequest, "Bad Request", "LastReadMessageId does not belong to this conversation.");

        var now = clock.UtcNow.UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var participant = await db.ConversationParticipants
            .SingleAsync(p => p.ConversationId == conversationId && p.UserId == callerId, ct);

        var effectiveLastReadId = SelectEffectiveReadCursor(participant.LastReadMessageId, lastReadMessageId);
        participant.LastReadMessageId = effectiveLastReadId;
        participant.LastReadAt = now;
        participant.UnreadCount = 0;

        await db.SaveChangesAsync(ct);

        await db.Messages
            .Where(m => m.ConversationId == conversationId
                     && m.SenderId != callerId
                     && m.Id <= effectiveLastReadId
                     && m.DeliveredAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DeliveredAt, now), ct);

        await db.Messages
            .Where(m => m.ConversationId == conversationId
                     && m.SenderId != callerId
                     && m.Id <= effectiveLastReadId
                     && m.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ReadAt, now), ct);

        var participantIds = await db.ConversationParticipants.AsNoTracking()
            .Where(p => p.ConversationId == conversationId)
            .Select(p => p.UserId)
            .ToListAsync(ct);

        await tx.CommitAsync(ct);

        await notifier.NotifyUsersAsync(
            participantIds,
            "messageRead",
            new MessageReadEvent(conversationId, callerId, effectiveLastReadId, now, 0),
            ct);

        return new MessagingOutcome<ReadReceiptResponse>(
            StatusCodes.Status200OK,
            new ReadReceiptResponse(conversationId, effectiveLastReadId, now, 0));
    }

    private Task<bool> IsParticipantAsync(Guid userId, Guid conversationId, CancellationToken ct) =>
        db.ConversationParticipants.AsNoTracking()
            .AnyAsync(p => p.ConversationId == conversationId && p.UserId == userId, ct);

    private async Task<ConversationDetailDto> LoadConversationDetailAsync(Guid conversationId, CancellationToken ct)
    {
        var conv = await db.Conversations.AsNoTracking()
            .SingleAsync(c => c.Id == conversationId, ct);

        var participants = await (
            from p in db.ConversationParticipants.AsNoTracking()
            join u in db.Users.AsNoTracking() on p.UserId equals u.Id
            join x in db.UserPresence.AsNoTracking() on u.Id equals x.UserId
            where p.ConversationId == conversationId
            orderby p.JoinedAt
            select new ConversationParticipantDto(
                u.Id,
                u.Username,
                u.DisplayName,
                u.AvatarKey,
                u.AvatarVersion,
                x.PresenceStatus,
                p.LastReadMessageId,
                p.LastReadAt,
                p.UnreadCount,
                p.JoinedAt))
            .ToListAsync(ct);

        return new ConversationDetailDto(
            conv.Id,
            conv.ConversationType,
            conv.LastMessageId,
            conv.LastMessageAt,
            conv.CreatedAt,
            participants);
    }

    private static MessageDto ToDto(Message m) => new(
        m.Id,
        m.ConversationId,
        m.SenderId,
        m.IdempotencyKey,
        m.MessageType,
        m.Content,
        m.Metadata,
        m.DeliveredAt,
        m.ReadAt,
        m.DeletedForEveryoneAt,
        m.CreatedAt);

    private static MessagingOutcome<T> Fail<T>(int status, string title, string detail) =>
        new(status, default, title, detail);

    private static bool IsUniqueViolation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.GetType().GetProperty("SqlState")?.GetValue(current) as string == "23505")
                return true;
        }
        return false;
    }
}
