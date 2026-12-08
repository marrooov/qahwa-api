namespace Qahwa.BuildingBlocks.DomainEvents;

/// <summary>
/// Raised by Social after a pending friend request commits. Notifications (Phase 9) consumes
/// this to insert a <c>notifications</c> row (type 1) for <see cref="AddresseeId"/>.
/// </summary>
public sealed record FriendRequestSentDomainEvent(
    Guid RequesterId,
    Guid AddresseeId,
    Guid RequestId,
    DateTimeOffset OccurredAt) : IDomainEvent
{
    public Guid EventId { get; } = Guid.CreateVersion7();
}

/// <summary>
/// Raised by Social after an addressee accepts a friend request. Notifications (Phase 9) inserts
/// type 2 for the original requester, with the addressee as actor.
/// </summary>
public sealed record FriendRequestAcceptedDomainEvent(
    Guid RequesterId,
    Guid AddresseeId,
    Guid RequestId,
    DateTimeOffset OccurredAt) : IDomainEvent
{
    public Guid EventId { get; } = Guid.CreateVersion7();
}
