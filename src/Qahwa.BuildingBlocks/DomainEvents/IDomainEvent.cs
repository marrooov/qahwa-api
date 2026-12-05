namespace Qahwa.BuildingBlocks.DomainEvents;

/// <summary>
/// In-process domain event. Raised by one module, dispatched to handlers registered
/// by any module — the sanctioned cross-module communication path alongside explicit
/// application-level interfaces (spec rule #2).
/// </summary>
public interface IDomainEvent
{
    Guid EventId { get; }
    DateTimeOffset OccurredAt { get; }
}
