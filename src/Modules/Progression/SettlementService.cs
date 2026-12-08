using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using Qahwa.BuildingBlocks.DomainEvents;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Progression;

/// <summary>
/// Atomic, idempotent match settlement (spec invariants #6/#8/#9, DATABASE_REVIEW §6.3).
///
/// Transaction contract per attempt (READ COMMITTED, single transaction, transient retry):
///   1. Fast-path read (optimization only — the gate is authoritative).
///   2. Lock <c>game_matches</c> row FOR UPDATE, re-validate status/is_settled.
///   3. Defensive upsert of missing statistics/ratings rows, then lock in ascending
///      <c>user_id</c> order: player_statistics, then game_ratings (deadlock-proof order).
///   4. Read the durable outcome bridge (room settings) and validate invariant #8 in memory.
///   5. GATE: <c>INSERT INTO match_results ... ON CONFLICT DO NOTHING RETURNING match_id</c> —
///      the first persistent write. Ordered FOR UPDATE reads precede it because match_results is
///      trigger-immutable and must be inserted once with final computed values; a failed gate
///      rolls back with zero committed writes.
///   6. XP ledger inserts (ux_xp_transactions_user_match as secondary guard).
///   7./8. SQL-side statistics and rating arithmetic (never read-modify-write).
///   9. Flip game_matches.is_settled last, commit.
///  10. Post-commit SignalR dispatch (matchSettled, and levelUp only on increase).
///
/// Never UPDATE/DELETE match_results or xp_transactions; no GUC overrides, no SET ROLE.
/// </summary>
internal sealed class SettlementService(
    QahwaDbContext db,
    IClock clock,
    IProgressionRealtimeNotifier notifier,
    IDomainEventPublisher domainEvents,
    ILogger<SettlementService> logger) : ISettlementService
{
    private const int MaxAttempts = 4; // 1 initial + up to 3 retries (spec WS1)

    public async Task<SettlementResult> SettleMatchAsync(Guid matchId, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SettleOnceAsync(matchId, cancellationToken);
            }
            catch (PostgresException ex) when (
                ex.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected
                && attempt < MaxAttempts)
            {
                logger.LogDebug(ex,
                    "Settlement attempt {Attempt}/{Max} for match {MatchId} hit transient SQLSTATE {SqlState}; retrying.",
                    attempt, MaxAttempts, matchId, ex.SqlState);
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), cancellationToken);
            }
        }
    }

    private async Task<SettlementResult> SettleOnceAsync(Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        // 1. Fast path (optimization only): cheap eligibility check without locks.
        var pre = await db.GameMatches.AsNoTracking()
            .SingleOrDefaultAsync(m => m.Id == matchId, ct);
        if (pre is null) return new SettlementResult(SettlementStatus.NotFound);
        if (pre.Status != MatchStatus.Completed) return new SettlementResult(SettlementStatus.NotEligible);
        if (pre.IsSettled) return new SettlementResult(SettlementStatus.AlreadySettled);

        // 2. Authoritative row lock: serializes concurrent settlements of the SAME match.
        var match = await db.GameMatches
            .FromSqlInterpolated($"SELECT * FROM qahwa.game_matches WHERE id = {matchId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (match is null) return new SettlementResult(SettlementStatus.NotFound);
        if (match.Status != MatchStatus.Completed || match.IsSettled)
            return new SettlementResult(SettlementStatus.AlreadySettled);

        var p1 = match.PlayerOneId;
        var p2 = match.PlayerTwoId;
        var gameType = (short)match.GameType;

        // Outcome bridge: written by Gaming's EndMatchAsync in the match-end transaction.
        var settingsJson = await db.GameRooms.AsNoTracking()
            .Where(r => r.Id == match.RoomId)
            .Select(r => r.Settings)
            .SingleOrDefaultAsync(ct);
        if (!TryReadOutcome(settingsJson, out var winnerId, out var terminationReason))
        {
            logger.LogError(
                "Match {MatchId} is completed but room {RoomId} carries no settlement outcome; cannot settle (spec §5.8).",
                matchId, match.RoomId);
            return new SettlementResult(SettlementStatus.OutcomeUnavailable);
        }

        if (match.EndedAt is null)
        {
            logger.LogError("Match {MatchId} has status = 2 but no ended_at; refusing to settle.", matchId);
            return new SettlementResult(SettlementStatus.Invalid);
        }

        // 3. Defensive row upserts (retry-safe, ON CONFLICT DO NOTHING — spec §2.9 pattern).
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO qahwa.player_statistics (user_id) VALUES ({p1}), ({p2})
            ON CONFLICT (user_id) DO NOTHING
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO qahwa.game_ratings (user_id, game_type, rating, peak_rating)
            VALUES ({p1}, {gameType}, 1200, 1200), ({p2}, {gameType}, 1200, 1200)
            ON CONFLICT (user_id, game_type) DO NOTHING
            """, ct);

        // Ordered FOR UPDATE locks: ascending user_id in SQL (PostgreSQL uuid order), so two
        // concurrent settlements can never deadlock against each other (§6.3 step 3).
        var stats = await db.PlayerStatistics
            .FromSqlInterpolated($"""
                SELECT * FROM qahwa.player_statistics
                WHERE user_id IN ({p1}, {p2})
                ORDER BY user_id
                FOR UPDATE
                """)
            .ToListAsync(ct);
        var ratings = await db.GameRatings
            .FromSqlInterpolated($"""
                SELECT * FROM qahwa.game_ratings
                WHERE user_id IN ({p1}, {p2}) AND game_type = {gameType}
                ORDER BY user_id
                FOR UPDATE
                """)
            .ToListAsync(ct);

        if (stats.Count != 2 || ratings.Count != 2)
        {
            logger.LogError("Match {MatchId}: expected 2 statistics and 2 rating rows under lock, got {Stats}/{Ratings}.",
                matchId, stats.Count, ratings.Count);
            return new SettlementResult(SettlementStatus.Invalid);
        }

        // 4. In-memory validation and deterministic computation (invariant #8 / #6).
        var isDraw = winnerId is null;
        if (!SettlementMath.ValidateOutcome(p1, p2, winnerId, isDraw, terminationReason))
        {
            logger.LogError(
                "Match {MatchId} failed settlement validation: winner {Winner}, termination {Termination}, players {P1}/{P2}.",
                matchId, winnerId, terminationReason, p1, p2);
            return new SettlementResult(SettlementStatus.Invalid);
        }

        var loserId = isDraw ? null : (Guid?)(winnerId == p1 ? p2 : p1);
        var duration = SettlementMath.DurationSeconds(match.StartedAt, match.EndedAt.Value);
        var antiAbuse = SettlementMath.IsAntiAbuse(duration, match.MoveCount);

        var stat1 = stats.Single(s => s.UserId == p1);
        var stat2 = stats.Single(s => s.UserId == p2);
        var rating1 = ratings.Single(r => r.UserId == p1);
        var rating2 = ratings.Single(r => r.UserId == p2);

        var scoreSeat1 = isDraw ? 0.5 : winnerId == p1 ? 1.0 : 0.0;
        var (delta1, delta2) = SettlementMath.EloDeltas(rating1.Rating, rating2.Rating, scoreSeat1, antiAbuse);

        var xp1 = SettlementMath.XpFor(isDraw, isWinner: winnerId == p1, antiAbuse);
        var xp2 = SettlementMath.XpFor(isDraw, isWinner: winnerId == p2, antiAbuse);
        var xpAfter1 = stat1.TotalXp + xp1;
        var xpAfter2 = stat2.TotalXp + xp2;

        var (win1, loss1, draw1) = OutcomeCounts(isDraw, winnerId == p1);
        var (win2, loss2, draw2) = OutcomeCounts(isDraw, winnerId == p2);

        var levels = await db.LevelDefinitions.AsNoTracking().ToListAsync(ct);
        var oldLevel = stat1.PlayerLevel;
        var newLevel = SettlementMath.DeriveLevel(xpAfter1, levels);
        var newLevelTitle = levels.FirstOrDefault(l => l.Level == newLevel)?.Title;

        // 5. GATE — first persistent write. No returned row => already settled => rollback.
        var inserted = await InsertGateAsync(
            matchId, winnerId, loserId, isDraw, terminationReason, duration,
            rating1.Rating, rating1.Rating + delta1, rating2.Rating, rating2.Rating + delta2,
            xp1, xp2, clock.UtcNow.UtcDateTime, ct);
        if (!inserted)
        {
            await tx.RollbackAsync(ct);
            return new SettlementResult(SettlementStatus.AlreadySettled);
        }

        // 6. Immutable XP ledger (ux_xp_transactions_user_match is the secondary guard).
        db.XpTransactions.Add(new XpTransaction
        {
            Id = Guid.CreateVersion7(),
            UserId = p1,
            MatchId = matchId,
            SourceType = SourceTypeFor(isDraw, winnerId == p1),
            XpDelta = xp1,
            XpAfter = xpAfter1,
            CreatedAt = clock.UtcNow.UtcDateTime,
        });
        db.XpTransactions.Add(new XpTransaction
        {
            Id = Guid.CreateVersion7(),
            UserId = p2,
            MatchId = matchId,
            SourceType = SourceTypeFor(isDraw, winnerId == p2),
            XpDelta = xp2,
            XpAfter = xpAfter2,
            CreatedAt = clock.UtcNow.UtcDateTime,
        });
        await db.SaveChangesAsync(ct);

        var now = clock.UtcNow.UtcDateTime;

        // 7. SQL-side statistics arithmetic (W/L/D counters increment even on anti-abuse matches).
        await ApplyStatisticsAsync(p1, win1, loss1, draw1, xp1, now, ct);
        await ApplyStatisticsAsync(p2, win2, loss2, draw2, xp2, now, ct);

        // 8. SQL-side rating arithmetic (delta 0 on anti-abuse; peak still tracks GREATEST).
        await ApplyRatingAsync(p1, gameType, delta1, win1, loss1, draw1, now, ct);
        await ApplyRatingAsync(p2, gameType, delta2, win2, loss2, draw2, now, ct);

        // 9. Gate flip last — mutable convenience flag, never the authority.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE qahwa.game_matches SET is_settled = TRUE
            WHERE id = {matchId} AND is_settled = FALSE
            """, ct);

        await tx.CommitAsync(ct);

        // 10. Post-commit realtime: transport failures are logged inside the notifier.
        var settled = new MatchSettledEvent(
            matchId, winnerId, loserId, isDraw, terminationReason, antiAbuse,
            rating1.Rating, rating1.Rating + delta1,
            rating2.Rating, rating2.Rating + delta2,
            xp1, xp2);

        await notifier.NotifyUserAsync(p1, "matchSettled", settled, ct);
        await notifier.NotifyUserAsync(p2, "matchSettled", settled, ct);

        LevelUpEvent? levelUp = null;
        if (newLevel > oldLevel)
        {
            levelUp = new LevelUpEvent(p1, oldLevel, newLevel, newLevelTitle);
            await notifier.NotifyUserAsync(p1, "levelUp", levelUp, ct);
            await domainEvents.PublishAsync(
                new LevelUpDomainEvent(p1, oldLevel, newLevel, newLevelTitle, clock.UtcNow), ct);
        }

        var oldLevel2 = stat2.PlayerLevel;
        var newLevel2 = SettlementMath.DeriveLevel(xpAfter2, levels);
        if (newLevel2 > oldLevel2)
        {
            var levelUp2 = new LevelUpEvent(
                p2, oldLevel2, newLevel2, levels.FirstOrDefault(l => l.Level == newLevel2)?.Title);
            levelUp ??= levelUp2;
            await notifier.NotifyUserAsync(p2, "levelUp", levelUp2, ct);
            await domainEvents.PublishAsync(
                new LevelUpDomainEvent(p2, oldLevel2, newLevel2, levelUp2.Title, clock.UtcNow), ct);
        }

        logger.LogInformation(
            "Settled match {MatchId}: {Outcome} termination {Termination}, anti-abuse {AntiAbuse}, XP {Xp1}/{Xp2}, rating {R1}->{R2} / {R3}->{R4}.",
            matchId, isDraw ? "draw" : "decisive", terminationReason, antiAbuse, xp1, xp2,
            rating1.Rating, rating1.Rating + delta1, rating2.Rating, rating2.Rating + delta2);

        // Primary caller notification carries player one's level change (if any).
        return new SettlementResult(SettlementStatus.Settled, settled, levelUp);
    }

    // ------------------------------------------------------------------
    // Statement helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// The invariant #8 gate. Executes literally
    /// <c>INSERT ... ON CONFLICT (match_id) DO NOTHING RETURNING match_id</c> through ADO.NET
    /// (EF would wrap the statement) and reports whether a row came back.
    /// </summary>
    private async Task<bool> InsertGateAsync(
        Guid matchId,
        Guid? winnerId,
        Guid? loserId,
        bool isDraw,
        short terminationReason,
        int durationSeconds,
        int p1RatingBefore,
        int p1RatingAfter,
        int p2RatingBefore,
        int p2RatingAfter,
        int p1Xp,
        int p2Xp,
        DateTime recordedAt,
        CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct);

        await using var command = connection.CreateCommand();
        if (db.Database.CurrentTransaction is { } current)
            command.Transaction = current.GetDbTransaction();

        command.CommandText = """
            INSERT INTO qahwa.match_results (
                match_id, winner_id, loser_id, is_draw, termination_reason, duration_seconds,
                p1_rating_before, p1_rating_after, p2_rating_before, p2_rating_after,
                p1_xp_awarded, p2_xp_awarded, recorded_at)
            VALUES (@match_id, @winner_id, @loser_id, @is_draw, @termination_reason, @duration_seconds,
                @p1_rating_before, @p1_rating_after, @p2_rating_before, @p2_rating_after,
                @p1_xp_awarded, @p2_xp_awarded, @recorded_at)
            ON CONFLICT (match_id) DO NOTHING
            RETURNING match_id
            """;

        AddParameter(command, "match_id", matchId);
        AddParameter(command, "winner_id", winnerId);
        AddParameter(command, "loser_id", loserId);
        AddParameter(command, "is_draw", isDraw);
        AddParameter(command, "termination_reason", terminationReason);
        AddParameter(command, "duration_seconds", durationSeconds);
        AddParameter(command, "p1_rating_before", p1RatingBefore);
        AddParameter(command, "p1_rating_after", p1RatingAfter);
        AddParameter(command, "p2_rating_before", p2RatingBefore);
        AddParameter(command, "p2_rating_after", p2RatingAfter);
        AddParameter(command, "p1_xp_awarded", p1Xp);
        AddParameter(command, "p2_xp_awarded", p2Xp);
        AddParameter(command, "recorded_at", recordedAt);

        var returned = await command.ExecuteScalarAsync(ct);
        return returned is not null;
    }

    private static void AddParameter(System.Data.Common.DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private Task<int> ApplyStatisticsAsync(
        Guid userId, int winInc, int lossInc, int drawInc, int xpDelta, DateTime now, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE qahwa.player_statistics
            SET total_wins         = total_wins + {winInc},
                total_losses       = total_losses + {lossInc},
                total_draws        = total_draws + {drawInc},
                total_games_played = total_games_played + 1,
                total_xp           = total_xp + {xpDelta},
                player_level       = (
                    SELECT COALESCE(MAX(level), 1)
                    FROM qahwa.level_definitions
                    WHERE required_total_xp <= total_xp + {xpDelta}
                ),
                updated_at         = {now}
            WHERE user_id = {userId}
            """, ct);

    private Task<int> ApplyRatingAsync(
        Guid userId, short gameType, int delta, int winInc, int lossInc, int drawInc, DateTime now, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE qahwa.game_ratings
            SET rating       = rating + {delta},
                peak_rating  = GREATEST(peak_rating, rating + {delta}),
                wins         = wins + {winInc},
                losses       = losses + {lossInc},
                draws        = draws + {drawInc},
                games_played = games_played + 1,
                updated_at   = {now}
            WHERE user_id = {userId} AND game_type = {gameType}
            """, ct);

    // ------------------------------------------------------------------
    // Pure helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads the durable outcome bridge Gaming writes into
    /// <c>game_rooms.settings.outcome = { winnerUserId, terminationReason, endedAt }</c>.
    /// </summary>
    internal static bool TryReadOutcome(string? settingsJson, out Guid? winnerUserId, out short terminationReason)
    {
        winnerUserId = null;
        terminationReason = 0;
        if (string.IsNullOrWhiteSpace(settingsJson)) return false;

        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!document.RootElement.TryGetProperty("outcome", out var outcome) ||
                outcome.ValueKind != JsonValueKind.Object)
                return false;

            if (!outcome.TryGetProperty("terminationReason", out var reason) ||
                reason.ValueKind != JsonValueKind.Number ||
                !reason.TryGetInt16(out terminationReason))
                return false;

            if (outcome.TryGetProperty("winnerUserId", out var winner) &&
                winner.ValueKind == JsonValueKind.String)
            {
                if (!Guid.TryParse(winner.GetString(), out var parsed)) return false;
                winnerUserId = parsed;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static XpSourceType SourceTypeFor(bool isDraw, bool isWinner) =>
        isDraw ? XpSourceType.MatchDraw : isWinner ? XpSourceType.MatchWin : XpSourceType.MatchLoss;

    private static (int Wins, int Losses, int Draws) OutcomeCounts(bool isDraw, bool isWinner) =>
        isDraw ? (0, 0, 1) : isWinner ? (1, 0, 0) : (0, 1, 0);
}
