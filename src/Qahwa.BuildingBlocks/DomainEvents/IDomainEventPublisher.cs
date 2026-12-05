namespace Qahwa.BuildingBlocks.DomainEvents;

/// <summary>
/// In-process event dispatch. Modules publish domain events after their transaction commits;
/// any module may register handlers. This is the sanctioned cross-module communication path
/// (spec rule #2) and keeps Gaming from referencing Progression directly.
/// </summary>
public interface IDomainEventPublisher
{
    Task PublishAsync<TEvent>(TEvent domainEvent, CancellationToken cancellationToken = default)
        where TEvent : IDomainEvent;
}

/// <summary>A handler for one domain-event type. Handlers must be idempotent.</summary>
public interface IDomainEventHandler<in TEvent> where TEvent : IDomainEvent
{
    Task HandleAsync(TEvent domainEvent, CancellationToken cancellationToken = default);
}
