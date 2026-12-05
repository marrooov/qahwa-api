using Microsoft.Extensions.Logging;
using Qahwa.BuildingBlocks.DomainEvents;

namespace Qahwa.Modules.Progression;

/// <summary>
/// Consumes <see cref="MatchEndedDomainEvent"/> raised by Gaming post-commit.
///
/// The event is a pure trigger hint: only <c>MatchId</c> is used — <see cref="ISettlementService"/>
/// re-derives every settlement fact (participants, duration, outcome, ratings, XP) from
/// PostgreSQL under lock. Handler failures are logged and swallowed by the publisher, so the
/// settlement sweeper (spec §5.8) remains the durability safety net; settlement itself is
/// idempotent via the <c>match_results</c> gate.
/// </summary>
internal sealed class MatchEndedSettlementHandler(
    ISettlementService settlement,
    ILogger<MatchEndedSettlementHandler> logger) : IDomainEventHandler<MatchEndedDomainEvent>
{
    public async Task HandleAsync(MatchEndedDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        var result = await settlement.SettleMatchAsync(domainEvent.MatchId, cancellationToken);

        switch (result.Status)
        {
            case SettlementStatus.Settled:
                logger.LogInformation("Settled match {MatchId} from MatchEnded event {EventId}.",
                    domainEvent.MatchId, domainEvent.EventId);
                break;
            case SettlementStatus.AlreadySettled:
                logger.LogDebug("Match {MatchId} was already settled when its MatchEnded event arrived.",
                    domainEvent.MatchId);
                break;
            case SettlementStatus.OutcomeUnavailable:
            case SettlementStatus.Invalid:
                // ERROR-level: the sweeper will retry; a persistent log line makes it visible.
                logger.LogError("Match {MatchId} could not be settled from its MatchEnded event: {Status}.",
                    domainEvent.MatchId, result.Status);
                break;
            default:
                logger.LogWarning("Match {MatchId} was not eligible for settlement: {Status}.",
                    domainEvent.MatchId, result.Status);
                break;
        }
    }
}
