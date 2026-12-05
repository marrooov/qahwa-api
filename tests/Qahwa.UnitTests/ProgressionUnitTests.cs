using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.Modules.Progression;
using Xunit;

namespace Qahwa.UnitTests;

/// <summary>
/// Phase 7 settlement arithmetic: XP table, fixed-K zero-sum Elo (MidpointRounding.AwayFromZero),
/// anti-abuse thresholds, level derivation from the seeded curve, invariant #8 outcome validation
/// and the durable outcome-bridge parser. Pure functions — no I/O.
/// </summary>
public class ProgressionUnitTests
{
    private static readonly IReadOnlyList<LevelDefinition> SeededLevels =
    [
        new() { Level = 1, RequiredTotalXp = 0, Title = "Newcomer" },
        new() { Level = 2, RequiredTotalXp = 100, Title = "Visitor" },
        new() { Level = 3, RequiredTotalXp = 250, Title = "Regular" },
        new() { Level = 4, RequiredTotalXp = 500, Title = "Tea Sipper" },
        new() { Level = 5, RequiredTotalXp = 850, Title = "Table Host" },
        new() { Level = 6, RequiredTotalXp = 1300, Title = "Strategist" },
        new() { Level = 7, RequiredTotalXp = 1850, Title = "Tactician" },
        new() { Level = 8, RequiredTotalXp = 2500, Title = "Veteran" },
        new() { Level = 9, RequiredTotalXp = 3300, Title = "Challenger" },
        new() { Level = 10, RequiredTotalXp = 4250, Title = "Café Master" },
        new() { Level = 11, RequiredTotalXp = 5350, Title = "Grand Regular" },
        new() { Level = 12, RequiredTotalXp = 6600, Title = "Virtuoso" },
        new() { Level = 13, RequiredTotalXp = 8000, Title = "Elite" },
        new() { Level = 14, RequiredTotalXp = 9600, Title = "Champion" },
        new() { Level = 15, RequiredTotalXp = 11400, Title = "Legend" },
        new() { Level = 16, RequiredTotalXp = 13400, Title = "Mythic" },
        new() { Level = 17, RequiredTotalXp = 15600, Title = "Sovereign" },
        new() { Level = 18, RequiredTotalXp = 18000, Title = "Immortal" },
        new() { Level = 19, RequiredTotalXp = 20600, Title = "Grandmaster" },
        new() { Level = 20, RequiredTotalXp = 23500, Title = "Sultan of Qahwa" },
    ];

    // ---------------------------------------------------------------------
    // XP table
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(false, true, false, 50)]  // decisive win
    [InlineData(false, false, false, 10)]  // decisive loss
    [InlineData(true, false, false, 20)]   // draw (winner flag irrelevant)
    [InlineData(false, true, true, 0)]    // anti-abuse win -> 0
    [InlineData(false, false, true, 0)]    // anti-abuse loss -> 0
    [InlineData(true, false, true, 0)]     // anti-abuse draw -> 0
    public void Xp_for_matches_the_fixed_phase7_table(bool isDraw, bool isWinner, bool antiAbuse, int expected) =>
        Assert.Equal(expected, SettlementMath.XpFor(isDraw, isWinner, antiAbuse));

    // ---------------------------------------------------------------------
    // Anti-abuse thresholds (strictly below either threshold)
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(14, 10, true)]   // sub-15 seconds
    [InlineData(0, 0, true)]     // both below
    [InlineData(5, 3, true)]     // both below
    [InlineData(15, 4, false)]  // exactly at both thresholds
    [InlineData(14, 3, true)]
    [InlineData(60, 3, true)]    // only moves below
    [InlineData(14, 100, true)]  // only duration below
    [InlineData(60, 4, false)]  // fully legitimate
    public void Anti_abuse_triggers_strictly_below_either_threshold(int seconds, int moves, bool expected) =>
        Assert.Equal(expected, SettlementMath.IsAntiAbuse(seconds, moves));

    // ---------------------------------------------------------------------
    // Elo: fixed K = 32, exact zero-sum, AwayFromZero, no floor
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(1200, 1200, 1.0)]
    [InlineData(1200, 1200, 0.0)]
    [InlineData(1200, 1200, 0.5)]
    [InlineData(1000, 1400, 1.0)]
    [InlineData(1400, 1000, 0.0)]
    [InlineData(1650, 1200, 0.5)]
    [InlineData(800, 2400, 1.0)]
    [InlineData(2400, 800, 0.0)]
    public void Elo_deltas_are_exactly_zero_sum(int r1, int r2, double score1)
    {
        var (delta1, delta2) = SettlementMath.EloDeltas(r1, r2, score1, antiAbuse: false);
        Assert.Equal(0, delta1 + delta2);
    }

    [Fact]
    public void Elo_equal_ratings_and_draw_produces_no_change()
    {
        var (delta1, delta2) = SettlementMath.EloDeltas(1300, 1300, 0.5, antiAbuse: false);
        Assert.Equal(0, delta1);
        Assert.Equal(0, delta2);
    }

    [Fact]
    public void Elo_equal_ratings_win_is_worth_half_the_K_factor()
    {
        // K = 32, expected 0.5, score 1.0 -> 32 * 0.5 = 16 (AwayFromZero never fires on .0).
        var (delta1, delta2) = SettlementMath.EloDeltas(1200, 1200, 1.0, antiAbuse: false);
        Assert.Equal(16, delta1);
        Assert.Equal(-16, delta2);
    }

    [Fact]
    public void Elo_uses_away_from_zero_rounding()
    {
        // 1000 vs 1200 win: 32 * (1 - 0.24025...) = 24.312... -> 24.
        var (delta1, delta2) = SettlementMath.EloDeltas(1000, 1200, 1.0, antiAbuse: false);
        Assert.Equal(24, delta1);
        Assert.Equal(-24, delta2);
    }

    [Fact]
    public void Elo_has_no_rating_floor()
    {
        // The full K-scaled loss is subtracted no matter how low the rating already is —
        // there is no clamp in the Phase 7 policy (a theoretical rating can go negative).
        var (delta1, delta2) = SettlementMath.EloDeltas(5, 30, 0.0, antiAbuse: false);
        Assert.Equal(0, delta1 + delta2);
        Assert.Equal(-15, delta1); // 5 - 15 = -10: below zero, still applied
        Assert.Equal(15, delta2);

        var (upsetWin, upsetLoss) = SettlementMath.EloDeltas(800, 2400, 1.0, false);
        Assert.Equal(0, upsetWin + upsetLoss);
        Assert.True(upsetWin > 0 && upsetLoss < 0);
    }

    [Fact]
    public void Elo_anti_abuse_leaves_both_ratings_unchanged() =>
        Assert.Equal((0, 0), SettlementMath.EloDeltas(1200, 1200, 1.0, antiAbuse: true));

    [Fact]
    public void Expected_score_is_symmetric()
    {
        var a = SettlementMath.ExpectedScore(1150, 1450);
        var b = SettlementMath.ExpectedScore(1450, 1150);
        Assert.Equal(1.0, a + b, precision: 10);
    }

    // ---------------------------------------------------------------------
    // Level derivation (seeded curve 1..20)
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(-1, 1)]   // defensive: never below 1
    [InlineData(0, 1)]
    [InlineData(99, 1)]
    [InlineData(100, 2)]  // exact boundary -> new level
    [InlineData(101, 2)]
    [InlineData(249, 2)]
    [InlineData(250, 3)]  // exact boundary
    [InlineData(849, 4)]
    [InlineData(850, 5)]
    [InlineData(20_599, 18)]
    [InlineData(20_600, 19)]
    [InlineData(23_499, 19)]
    [InlineData(23_500, 20)]  // max level
    [InlineData(1_000_000, 20)]  // beyond the curve clamps at max defined level
    public void Level_derives_from_total_xp_against_the_curve(long totalXp, int expectedLevel) =>
        Assert.Equal(expectedLevel, SettlementMath.DeriveLevel(totalXp, SeededLevels));

    // ---------------------------------------------------------------------
    // Invariant #8 outcome validation
    // ---------------------------------------------------------------------

    private static readonly Guid P1 = Guid.NewGuid();
    private static readonly Guid P2 = Guid.NewGuid();
    private static readonly Guid Outsider = Guid.NewGuid();

    [Theory]
    [InlineData((short)1, true)]   // Checkmate
    [InlineData((short)4, true)]   // Resignation
    [InlineData((short)5, true)]   // Timeout
    [InlineData((short)6, true)]   // DisconnectForfeit
    [InlineData((short)7, false)]  // DrawAgreement is not decisive
    [InlineData((short)8, false)]  // Stalemate is not decisive
    [InlineData((short)0, false)]  // out of range
    [InlineData((short)9, false)] // out of range
    public void Decisive_reasons_are_exactly_1_to_6(short reason, bool expected) =>
        Assert.Equal(expected, SettlementMath.IsDecisiveReason(reason));

    [Fact]
    public void Valid_decisive_outcome_passes()
    {
        Assert.True(SettlementMath.ValidateOutcome(P1, P2, P1, isDraw: false, terminationReason: 4));
        Assert.True(SettlementMath.ValidateOutcome(P1, P2, P2, isDraw: false, terminationReason: 1));
    }

    [Fact]
    public void Valid_draw_outcome_passes() =>
        Assert.True(SettlementMath.ValidateOutcome(P1, P2, null, isDraw: true, terminationReason: 7));

    [Fact]
    public void Winner_must_be_a_participant() =>
        Assert.False(SettlementMath.ValidateOutcome(P1, P2, Outsider, isDraw: false, terminationReason: 4));

    [Fact]
    public void Draw_must_not_carry_a_winner() =>
        Assert.False(SettlementMath.ValidateOutcome(P1, P2, P1, isDraw: true, terminationReason: 7));

    [Fact]
    public void Draw_termination_reason_must_be_draw_shaped() =>
        Assert.False(SettlementMath.ValidateOutcome(P1, P2, null, isDraw: true, terminationReason: 4));

    [Fact]
    public void Decisive_outcome_must_not_carry_draw_termination() =>
        Assert.False(SettlementMath.ValidateOutcome(P1, P2, P1, isDraw: false, terminationReason: 7));

    [Fact]
    public void Same_player_on_both_seats_is_invalid() =>
        Assert.False(SettlementMath.ValidateOutcome(P1, P1, P1, isDraw: false, terminationReason: 4));

    // ---------------------------------------------------------------------
    // Durable outcome bridge parser (Gaming writes it into game_rooms.settings)
    // ---------------------------------------------------------------------

    [Fact]
    public void Outcome_bridge_parses_a_decisive_result()
    {
        var winner = Guid.NewGuid();
        var json =
            "{\"timeControl\":{\"initialMs\":300000},\"outcome\":{\"winnerUserId\":\"" + winner +
            "\",\"terminationReason\":5,\"endedAt\":\"2026-01-01T00:00:00Z\"}}";

        Assert.True(SettlementService.TryReadOutcome(json, out var parsedWinner, out var reason));
        Assert.Equal(winner, parsedWinner);
        Assert.Equal(5, reason);
    }

    [Fact]
    public void Outcome_bridge_parses_a_draw_with_null_winner()
    {
        var json = """{"outcome":{"winnerUserId":null,"terminationReason":8,"endedAt":"2026-01-01T00:00:00Z"}}""";

        Assert.True(SettlementService.TryReadOutcome(json, out var winner, out var reason));
        Assert.Null(winner);
        Assert.Equal(8, reason);
    }

    [Fact]
    public void Outcome_bridge_rejects_missing_malformed_or_incomplete_documents()
    {
        Assert.False(SettlementService.TryReadOutcome(null, out _, out _));
        Assert.False(SettlementService.TryReadOutcome("", out _, out _));
        Assert.False(SettlementService.TryReadOutcome("not json", out _, out _));
        Assert.False(SettlementService.TryReadOutcome("[]", out _, out _));
        Assert.False(SettlementService.TryReadOutcome("""{"settings":{"a":1}}""", out _, out _));
        Assert.False(SettlementService.TryReadOutcome("""{"outcome":{"winnerUserId":"123"}}""", out _, out _));
        Assert.False(SettlementService.TryReadOutcome(
            """{"outcome":{"winnerUserId":"not-a-guid","terminationReason":4}}""", out _, out _));
    }

    // ---------------------------------------------------------------------
    // Duration rounding
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(1.4, 1)]
    [InlineData(1.5, 2)]   // AwayFromZero on the seconds boundary
    [InlineData(60, 60)]
    public void Duration_rounds_to_nearest_seconds(double seconds, int expected)
    {
        var started = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, SettlementMath.DurationSeconds(started, started.AddSeconds(seconds)));
    }
}
