namespace Qahwa.BuildingBlocks.DomainEvents;

/// <summary>
/// Raised once when an authoritative match leaves <c>status = 1</c> (Active) for
/// <c>status = 2</c> (Completed). Phase 6 (Gaming) only records the outcome on
/// <c>game_matches</c>; Progression (Phase 7) owns <c>match_results</c>, XP and ratings.
/// Handlers must be idempotent: the Phase 7 settlement sweeper re-derives the same facts
/// from <c>WHERE status = 2 AND is_settled = false</c>, so an event may be replayed.
/// </summary>
public sealed record MatchEndedDomainEvent(
    Guid MatchId,
    Guid RoomId,
    Guid? WinnerUserId,
    short TerminationReason,
    DateTimeOffset OccurredAt) : IDomainEvent
{
    public Guid EventId { get; } = Guid.CreateVersion7();
}
