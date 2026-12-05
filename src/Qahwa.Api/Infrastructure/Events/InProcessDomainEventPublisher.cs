using Qahwa.BuildingBlocks.DomainEvents;

namespace Qahwa.Api.Infrastructure.Events;

/// <summary>
/// Resolves <see cref="IDomainEventHandler{TEvent}"/> registrations per published event.
/// Handler failures are logged and swallowed: the originating transaction has already
/// committed, and Phase 7 settlement is idempotent via <c>is_settled = false</c>.
/// </summary>
public sealed class InProcessDomainEventPublisher(
    IServiceProvider serviceProvider,
    ILogger<InProcessDomainEventPublisher> logger) : IDomainEventPublisher
{
    public async Task PublishAsync<TEvent>(TEvent domainEvent, CancellationToken cancellationToken = default)
        where TEvent : IDomainEvent
    {
        using var scope = serviceProvider.CreateScope();
        var handlers = scope.ServiceProvider.GetServices<IDomainEventHandler<TEvent>>();

        foreach (var handler in handlers)
        {
            try
            {
                await handler.HandleAsync(domainEvent, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Domain event handler {Handler} failed for {EventType} {EventId}",
                    handler!.GetType().Name, typeof(TEvent).Name, domainEvent.EventId);
            }
        }
    }
}
