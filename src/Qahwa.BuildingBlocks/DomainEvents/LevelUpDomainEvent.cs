namespace Qahwa.BuildingBlocks.DomainEvents;

/// <summary>
/// Raised by Progression post-commit whenever settlement lifts a player to a higher level.
/// Notifications (Phase 9) inserts a type 5 <c>LevelUp</c> row for <see cref="UserId"/>.
/// </summary>
public sealed record LevelUpDomainEvent(
    Guid UserId,
    int OldLevel,
    int NewLevel,
    string? Title,
    DateTimeOffset OccurredAt) : IDomainEvent
{
    public Guid EventId { get; } = Guid.CreateVersion7();
}
