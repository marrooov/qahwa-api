using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Progression;

/// <summary>
/// Pure settlement arithmetic and outcome validation (spec invariants #6/#8). No I/O —
/// everything here is unit-tested in isolation and written into the immutable ledgers
/// exactly once by <see cref="SettlementService"/>.
///
/// Fixed Phase 7 policy decisions (documented in spec §6):
///   XP: win 50 / draw 20 / loss 10; anti-abuse matches award 0.
///   Elo: fixed K = 32, zero-sum via delta2 = -delta1 (exact under rounding), no rating floor.
///   Anti-abuse: duration < 15s OR move count < 4 settles with 0 XP and rating unchanged.
/// </summary>
public static class SettlementMath
{
    public const int XpWin = 50;
    public const int XpDraw = 20;
    public const int XpLoss = 10;

    public const int KFactor = 32;

    public const int AntiAbuseMinDurationSeconds = 15;
    public const int AntiAbuseMinMoves = 4;

    /// <summary>Invariant #6: strictly below either threshold zeroes XP and rating change.</summary>
    public static bool IsAntiAbuse(int durationSeconds, int moveCount) =>
        durationSeconds < AntiAbuseMinDurationSeconds || moveCount < AntiAbuseMinMoves;

    /// <summary>Rounds to nearest seconds (AwayFromZero, matching the Elo policy), clamped at 0 for any negative epoch.</summary>
    public static int DurationSeconds(DateTime startedAt, DateTime endedAt) =>
        (int)Math.Max(0, Math.Round((endedAt - startedAt).TotalSeconds, MidpointRounding.AwayFromZero));

    /// <summary>XP for one player. Anti-abuse always wins over the outcome.</summary>
    public static int XpFor(bool isDraw, bool isWinner, bool antiAbuse) =>
        antiAbuse ? 0 : isDraw ? XpDraw : isWinner ? XpWin : XpLoss;

    /// <summary>Wikipedia Elo with fixed K; returns (deltaSeat1, deltaSeat2) as an exact zero-sum pair.</summary>
    public static (int Delta1, int Delta2) EloDeltas(int ratingSeat1, int ratingSeat2, double scoreSeat1, bool antiAbuse)
    {
        if (antiAbuse) return (0, 0);

        var delta1 = (int)Math.Round(
            KFactor * (scoreSeat1 - ExpectedScore(ratingSeat1, ratingSeat2)),
            MidpointRounding.AwayFromZero);

        // Negation keeps the pair exactly zero-sum regardless of rounding direction.
        return (delta1, -delta1);
    }

    public static double ExpectedScore(int ratingSeat1, int ratingSeat2) =>
        1.0 / (1.0 + Math.Pow(10.0, (ratingSeat2 - ratingSeat1) / 400.0));

    /// <summary>Draw termination codes: 7 = DrawAgreement, 8 = Stalemate.</summary>
    public static bool IsDrawReason(short terminationReason) => terminationReason is 7 or 8;

    /// <summary>Decisive termination codes: 1 Checkmate, 2 DominoOut, 3 BlockedPips, 4 Resignation, 5 Timeout, 6 DisconnectForfeit.</summary>
    public static bool IsDecisiveReason(short terminationReason) => terminationReason is >= 1 and <= 6;

    /// <summary>
    /// Invariant #8 outcome validation: draw XOR decisive, winner must be a match participant,
    /// and the termination code must agree with the outcome shape. A failure is a programming bug.
    /// </summary>
    public static bool ValidateOutcome(
        Guid playerOneId,
        Guid playerTwoId,
        Guid? winnerId,
        bool isDraw,
        short terminationReason)
    {
        if (playerOneId == playerTwoId) return false;

        if (isDraw)
            return winnerId is null && IsDrawReason(terminationReason);

        return winnerId is not null
            && (winnerId == playerOneId || winnerId == playerTwoId)
            && IsDecisiveReason(terminationReason);
    }

    /// <summary>Derives the level from the seeded curve: greatest level whose requirement is met (default 1).</summary>
    public static int DeriveLevel(long totalXp, IReadOnlyList<LevelDefinition> levels)
    {
        var level = 1;
        foreach (var definition in levels)
        {
            if (definition.RequiredTotalXp <= totalXp && definition.Level > level)
                level = definition.Level;
        }

        return level;
    }
}
