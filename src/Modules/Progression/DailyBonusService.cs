using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Progression;

/// <summary>UTC-day helpers kept pure for unit tests.</summary>
public static class DailyBonusClock
{
    /// <summary>Next UTC midnight strictly after <paramref name="now"/>.</summary>
    public static DateTime NextUtcMidnight(DateTimeOffset now) => now.UtcDateTime.Date.AddDays(1);

    public static bool IsSameUtcDay(DateTime first, DateTime second) =>
        first.Date == second.Date;
}

/// <summary>
/// Phase 9 WS4: one daily award. A per-user transaction-scoped advisory lock serializes
/// concurrent claims; the immutable <c>xp_transactions</c> ledger (source_type = 4) is the
/// claim marker, checked against the UTC day boundary in SQL so the database owns the clock.
/// </summary>
internal sealed class DailyBonusService(
    QahwaDbContext db,
    IClock clock,
    IProgressionRealtimeNotifier notifier,
    IOptions<ProgressionOptions> options)
{
    public async Task<ProgressionOutcome<DailyBonusDto>> ClaimAsync(Guid userId, CancellationToken ct)
    {
        var award = Math.Clamp(options.Value.DailyBonusXp, 0, 1000);
        var now = clock.UtcNow;
        var nowUtc = now.UtcDateTime;
        var nextAvailableAt = DailyBonusClock.NextUtcMidnight(now);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT pg_advisory_xact_lock(hashtextextended('qahwa:daily:' || CAST({userId} AS text), 0))
            """, ct);

        var statistics = await db.PlayerStatistics.SingleOrDefaultAsync(s => s.UserId == userId, ct);
        if (statistics is null)
        {
            await tx.RollbackAsync(ct);
            return ProgressionOutcome<DailyBonusDto>.Fail(
                404, "STATS_NOT_FOUND", "Not Found", "No statistics exist for this user.");
        }

        var alreadyClaimed = await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(
                SELECT 1 FROM qahwa.xp_transactions
                WHERE user_id = {userId}
                  AND source_type = 4
                  AND created_at >= date_trunc('day', now() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC'
            ) AS "Value"
            """).SingleAsync(ct);

        if (alreadyClaimed)
        {
            await tx.RollbackAsync(ct);
            return new ProgressionOutcome<DailyBonusDto>(
                409,
                new DailyBonusDto(0, statistics.TotalXp, statistics.PlayerLevel, nextAvailableAt),
                "ALREADY_CLAIMED",
                "Conflict",
                "The daily bonus has already been claimed today.");
        }

        var newTotal = statistics.TotalXp + award;
        var levels = await db.LevelDefinitions.AsNoTracking().OrderBy(l => l.Level).ToListAsync(ct);
        var newLevel = SettlementMath.DeriveLevel(newTotal, levels);

        db.XpTransactions.Add(new XpTransaction
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            MatchId = null,
            SourceType = XpSourceType.DailyBonus,
            XpDelta = award,
            XpAfter = newTotal,
            CreatedAt = nowUtc,
        });

        statistics.TotalXp = newTotal;
        statistics.PlayerLevel = newLevel;
        statistics.UpdatedAt = nowUtc;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await notifier.NotifyUserAsync(
            userId, "dailyBonusClaimed", new DailyBonusClaimedEvent(award, newTotal, newLevel), ct);

        return new ProgressionOutcome<DailyBonusDto>(
            200, new DailyBonusDto(award, newTotal, newLevel, nextAvailableAt));
    }
}
