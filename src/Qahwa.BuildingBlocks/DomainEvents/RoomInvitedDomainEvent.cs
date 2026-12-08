namespace Qahwa.BuildingBlocks.DomainEvents;

/// <summary>
/// Raised by Gaming post-commit when a room participant invites another user. Notifications
/// (Phase 9) inserts a type 3 <c>GameInvite</c> row for <see cref="InviteeId"/>.
/// </summary>
public sealed record RoomInvitedDomainEvent(
    Guid RoomId,
    Guid InviterId,
    Guid InviteeId,
    string RoomCode,
    short GameType,
    DateTimeOffset OccurredAt) : IDomainEvent
{
    public Guid EventId { get; } = Guid.CreateVersion7();
}
