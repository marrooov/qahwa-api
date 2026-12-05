using Qahwa.BuildingBlocks.DomainEvents;
using Xunit;

namespace Qahwa.UnitTests;

public class MatchEndedDomainEventTests
{
    [Fact]
    public void Payload_carries_settlement_facts_and_identity()
    {
        var matchId = Guid.CreateVersion7();
        var roomId = Guid.CreateVersion7();
        var winnerId = Guid.CreateVersion7();
        var occurredAt = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

        var domainEvent = new MatchEndedDomainEvent(matchId, roomId, winnerId, 1, occurredAt);

        Assert.IsAssignableFrom<IDomainEvent>(domainEvent);
        Assert.Equal(matchId, domainEvent.MatchId);
        Assert.Equal(roomId, domainEvent.RoomId);
        Assert.Equal(winnerId, domainEvent.WinnerUserId);
        Assert.Equal((short)1, domainEvent.TerminationReason);
        Assert.Equal(occurredAt, domainEvent.OccurredAt);
        Assert.NotEqual(Guid.Empty, domainEvent.EventId);
    }

    [Fact]
    public void Draw_events_have_no_winner()
    {
        var domainEvent = new MatchEndedDomainEvent(
            Guid.CreateVersion7(), Guid.CreateVersion7(), null, 7, DateTimeOffset.UtcNow);

        Assert.Null(domainEvent.WinnerUserId);
        Assert.Equal((short)7, domainEvent.TerminationReason);
    }
}
