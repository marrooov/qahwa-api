using Qahwa.Modules.Gaming;
using Xunit;

namespace Qahwa.UnitTests;

/// <summary>
/// Matchmaking Elo window: FIFO pairing is bounded by a rating gap that widens with queue time
/// and is capped, and compatibility is decided by the wider of the two windows.
/// </summary>
public class MatchmakingEloWindowTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private const int BaseWindow = 100;
    private const int Step = 50;
    private const int StepSeconds = 15;
    private const int MaxWindow = 1_000;

    [Fact]
    public void Window_starts_at_base_and_expands_per_elapsed_step()
    {
        Assert.Equal(100, MatchmakingEloWindow.For(Now, Now, BaseWindow, Step, StepSeconds, MaxWindow));
        Assert.Equal(100, MatchmakingEloWindow.For(Now.AddSeconds(-14.9), Now, BaseWindow, Step, StepSeconds, MaxWindow));
        Assert.Equal(150, MatchmakingEloWindow.For(Now.AddSeconds(-15), Now, BaseWindow, Step, StepSeconds, MaxWindow));
        Assert.Equal(250, MatchmakingEloWindow.For(Now.AddSeconds(-45), Now, BaseWindow, Step, StepSeconds, MaxWindow));
    }

    [Fact]
    public void Window_is_capped_and_never_negative()
    {
        Assert.Equal(MaxWindow, MatchmakingEloWindow.For(Now.AddHours(-1), Now, BaseWindow, Step, StepSeconds, MaxWindow));
        Assert.Equal(0, MatchmakingEloWindow.For(Now, Now, -50, -10, StepSeconds, -20));
    }

    [Fact]
    public void Non_positive_interval_degrades_to_the_cap()
    {
        Assert.Equal(MaxWindow, MatchmakingEloWindow.For(Now, Now, BaseWindow, Step, 0, MaxWindow));
    }

    [Fact]
    public void Future_join_timestamps_do_not_shrink_the_window_below_base()
    {
        Assert.Equal(BaseWindow, MatchmakingEloWindow.For(Now.AddMinutes(5), Now, BaseWindow, Step, StepSeconds, MaxWindow));
    }

    [Fact]
    public void Compatibility_uses_the_wider_window_and_includes_the_boundary()
    {
        Assert.True(MatchmakingEloWindow.IsCompatible(1200, 1300, 100, 100));
        Assert.False(MatchmakingEloWindow.IsCompatible(1200, 1301, 100, 100));

        // A long waiter's expanded window widens the pair even for a fresh opponent.
        Assert.True(MatchmakingEloWindow.IsCompatible(1200, 1450, 100, 350));
        Assert.False(MatchmakingEloWindow.IsCompatible(1200, 1551, 100, 350));

        // Symmetric in both arguments.
        Assert.Equal(
            MatchmakingEloWindow.IsCompatible(1200, 1450, 100, 350),
            MatchmakingEloWindow.IsCompatible(1450, 1200, 350, 100));

        // The gap is evaluated symmetrically, never as a signed difference.
        Assert.True(MatchmakingEloWindow.IsCompatible(1551, 1200, 100, 400));
    }
}
