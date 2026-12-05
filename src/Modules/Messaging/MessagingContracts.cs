using FluentValidation;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Messaging;

public sealed record CreateDirectConversationRequest(string Username);

public sealed class CreateDirectConversationRequestValidator : AbstractValidator<CreateDirectConversationRequest>
{
    public CreateDirectConversationRequestValidator()
    {
        RuleFor(x => x.Username)
            .NotEmpty()
            .Must(x => !string.IsNullOrWhiteSpace(x))
            .WithMessage("Username is required.")
            .MaximumLength(24);
    }
}

public sealed record SendMessageRequest(Guid IdempotencyKey, string Content, int MessageType = 0);

public sealed class SendMessageRequestValidator : AbstractValidator<SendMessageRequest>
{
    public SendMessageRequestValidator()
    {
        RuleFor(x => x.IdempotencyKey)
            .NotEqual(Guid.Empty)
            .WithMessage("IdempotencyKey must not be empty.");

        RuleFor(x => x.MessageType)
            .Must(t => t is 0 or 1 or 2)
            .WithMessage("MessageType must be 0 (Text), 1 (GameInviteCard), or 2 (SystemNotice).");

        RuleFor(x => x.Content)
            .NotNull()
            .MinimumLength(1)
            .MaximumLength(4000);
    }
}

public sealed record MarkReadRequest(Guid LastReadMessageId);

public sealed class MarkReadRequestValidator : AbstractValidator<MarkReadRequest>
{
    public MarkReadRequestValidator()
    {
        RuleFor(x => x.LastReadMessageId)
            .NotEqual(Guid.Empty)
            .WithMessage("LastReadMessageId must not be empty.");
    }
}

public sealed record PeerSummaryDto(
    Guid Id,
    string Username,
    string DisplayName,
    string? AvatarKey,
    int AvatarVersion,
    PresenceStatus PresenceStatus);

public sealed record ConversationInboxItemDto(
    Guid Id,
    ConversationType ConversationType,
    Guid? LastMessageId,
    DateTime LastMessageAt,
    DateTime CreatedAt,
    int UnreadCount,
    PeerSummaryDto Peer,
    string? LastMessagePreview);

public sealed record ConversationParticipantDto(
    Guid UserId,
    string Username,
    string DisplayName,
    string? AvatarKey,
    int AvatarVersion,
    PresenceStatus PresenceStatus,
    Guid? LastReadMessageId,
    DateTime? LastReadAt,
    int UnreadCount,
    DateTime JoinedAt);

public sealed record ConversationDetailDto(
    Guid Id,
    ConversationType ConversationType,
    Guid? LastMessageId,
    DateTime LastMessageAt,
    DateTime CreatedAt,
    IReadOnlyList<ConversationParticipantDto> Participants);

public sealed record MessageDto(
    Guid Id,
    Guid ConversationId,
    Guid SenderId,
    Guid IdempotencyKey,
    MessageType MessageType,
    string Content,
    string? Metadata,
    DateTime? DeliveredAt,
    DateTime? ReadAt,
    DateTime? DeletedForEveryoneAt,
    DateTime CreatedAt);

public sealed record ReadReceiptResponse(
    Guid ConversationId,
    Guid LastReadMessageId,
    DateTime LastReadAt,
    int UnreadCount);

public interface IMessagingRealtimeNotifier
{
    Task NotifyUsersAsync(
        IEnumerable<Guid> userIds,
        string eventName,
        object payload,
        CancellationToken cancellationToken = default);
}

public sealed record MessageCreatedEvent(Guid ConversationId, MessageDto Message, int UnreadCount);

public sealed record MessageDeletedEvent(Guid ConversationId, Guid MessageId, DateTime DeletedAt);

public sealed record MessageReadEvent(
    Guid ConversationId,
    Guid ReaderUserId,
    Guid LastReadMessageId,
    DateTime ReadAt,
    int UnreadCount);
