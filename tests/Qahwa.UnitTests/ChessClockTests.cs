using Qahwa.Modules.Gaming.Chess;
using Xunit;

namespace Qahwa.UnitTests;

public class ChessClockTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Elapsed_is_derived_from_last_move_and_clamped_at_zero()
    {
        Assert.Equal(1_500, ChessClock.ElapsedMs(Now.AddMilliseconds(-1_500), Now));
        Assert.Equal(0, ChessClock.ElapsedMs(Now.AddSeconds(5), Now));
    }

    [Fact]
    public void Remaining_deduction_clamps_at_zero()
    {
        Assert.Equal(8_500, ChessClock.RemainingAfterElapsed(10_000, 1_500));
        Assert.Equal(0, ChessClock.RemainingAfterElapsed(1_000, 5_000));
    }

    [Fact]
    public void Timeout_boundary_is_inclusive()
    {
        Assert.False(ChessClock.IsTimedOut(1_000, 999));
        Assert.True(ChessClock.IsTimedOut(1_000, 1_000));
        Assert.True(ChessClock.IsTimedOut(1_000, 1_001));
    }

    [Fact]
    public void Increment_is_applied_after_deduction_and_never_negative()
    {
        Assert.Equal(10_500, ChessClock.ApplyIncrement(8_500, 2_000));
        Assert.Equal(2_000, ChessClock.ApplyIncrement(0, 2_000));
        Assert.Equal(0, ChessClock.ApplyIncrement(-50, 0));
    }

    [Fact]
    public void Live_clock_only_deducts_for_the_player_on_turn()
    {
        Assert.Equal(9_000, ChessClock.LiveRemainingMs(isTurn: true, remainingMs: 10_000, elapsedMs: 1_000));
        Assert.Equal(10_000, ChessClock.LiveRemainingMs(isTurn: false, remainingMs: 10_000, elapsedMs: 1_000));
        Assert.Equal(0, ChessClock.LiveRemainingMs(isTurn: true, remainingMs: 10_000, elapsedMs: 60_000));
    }
}
