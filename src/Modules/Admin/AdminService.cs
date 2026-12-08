using Microsoft.EntityFrameworkCore;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Admin;

internal sealed class AdminService(
    QahwaDbContext db,
    IClock clock,
    IAdminAuditSink audit)
{
    public async Task<AdminStatsDto> GetStatsAsync(CancellationToken ct)
    {
        var users = await db.Users.AsNoTracking().CountAsync(ct);
        var activeMatches = await db.GameMatches.AsNoTracking().CountAsync(m => m.Status == MatchStatus.Active, ct);
        var unsettledMatches = await db.GameMatches.AsNoTracking()
            .CountAsync(m => m.Status == MatchStatus.Completed && !m.IsSettled, ct);
        var notificationsUnread = await db.Notifications.AsNoTracking().CountAsync(n => !n.IsRead, ct);
        var matchesToday = await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*)::int AS "Value" FROM qahwa.game_matches
            WHERE started_at >= date_trunc('day', now() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC'
            """).SingleAsync(ct);
        var otpCodesLive = await db.VerificationCodes.AsNoTracking()
            .CountAsync(c => c.ConsumedAt == null && c.RevokedAt == null && c.ExpiresAt > clock.UtcNow.UtcDateTime, ct);

        return new AdminStatsDto(users, activeMatches, unsettledMatches, notificationsUnread, matchesToday, otpCodesLive);
    }

    public async Task<AdminUserPageDto> SearchUsersAsync(string? query, int? limit, int? offset, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 20, 1, 100);
        var skip = Math.Max(0, offset ?? 0);
        var term = query?.Trim().ToLowerInvariant() ?? string.Empty;

        var users = db.Users.AsNoTracking();
        if (term.Length > 0)
        {
            users = users.Where(u => u.NormalizedUsername.Contains(term)
                                  || u.DisplayName.ToLower().Contains(term));
        }

        var total = await users.CountAsync(ct);
        var rows = await users.OrderBy(u => u.NormalizedUsername).Skip(skip).Take(take).ToListAsync(ct);
        if (rows.Count == 0) return new AdminUserPageDto([], total);

        var ids = rows.Select(r => r.Id).ToList();
        var stats = await db.PlayerStatistics.AsNoTracking()
            .Where(s => ids.Contains(s.UserId))
            .ToDictionaryAsync(s => s.UserId, ct);
        var ratings = await db.GameRatings.AsNoTracking()
            .Where(r => ids.Contains(r.UserId))
            .OrderBy(r => r.GameType)
            .ToListAsync(ct);

        var items = rows.Select(u =>
        {
            stats.TryGetValue(u.Id, out var stat);
            return new AdminUserDto(
                u.Id,
                u.Username,
                u.Email,
                u.EmailVerified,
                u.CreatedAt,
                stat?.PlayerLevel ?? 1,
                stat?.TotalXp ?? 0,
                ratings.Where(r => r.UserId == u.Id)
                    .Select(r => new AdminRatingDto(r.GameType, r.Rating, r.PeakRating))
                    .ToList());
        }).ToList();

        return new AdminUserPageDto(items, total);
    }

    public async Task<AdminOutcome> VerifyEmailAsync(Guid targetUserId, string actor, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == targetUserId, ct);
        if (user is null) return new AdminOutcome(404, "USER_NOT_FOUND");

        user.EmailVerified = true;
        user.UpdatedAt = clock.UtcNow.UtcDateTime;
        await db.SaveChangesAsync(ct);

        audit.Record("admin.verify-email", targetUserId, actor, new { user.Username });
        return new AdminOutcome(204);
    }

    public async Task<AdminOutcome> AdjustXpAsync(
        Guid targetUserId,
        int delta,
        string reason,
        string actor,
        CancellationToken ct)
    {
        if (delta == 0 || delta is < -AdminXpAdjustRequestValidator.MaxAbsoluteDelta or > AdminXpAdjustRequestValidator.MaxAbsoluteDelta)
            return new AdminOutcome(400, "XP_DELTA_INVALID");

        if (string.IsNullOrWhiteSpace(reason))
            return new AdminOutcome(400, "XP_REASON_REQUIRED");

        var now = clock.UtcNow.UtcDateTime;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT pg_advisory_xact_lock(hashtextextended('qahwa:xp:' || CAST({targetUserId} AS text), 0))
            """, ct);

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == targetUserId)
            .Select(u => new { u.Username })
            .SingleOrDefaultAsync(ct);
        if (user is null)
        {
            await tx.RollbackAsync(ct);
            return new AdminOutcome(404, "USER_NOT_FOUND");
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO qahwa.player_statistics (user_id) VALUES ({targetUserId})
            ON CONFLICT (user_id) DO NOTHING
            """, ct);

        var statistics = await db.PlayerStatistics
            .FromSqlInterpolated($"""
                SELECT * FROM qahwa.player_statistics WHERE user_id = {targetUserId} FOR UPDATE
                """)
            .SingleAsync(ct);

        var newTotal = statistics.TotalXp + delta;
        if (newTotal < 0)
        {
            await tx.RollbackAsync(ct);
            return new AdminOutcome(400, "INSUFFICIENT_XP");
        }

        db.XpTransactions.Add(new XpTransaction
        {
            Id = Guid.CreateVersion7(),
            UserId = targetUserId,
            MatchId = null,
            SourceType = XpSourceType.AdminAdjustment,
            XpDelta = delta,
            XpAfter = newTotal,
            CreatedAt = now,
        });

        statistics.TotalXp = newTotal;
        statistics.PlayerLevel = await DeriveLevelAsync(newTotal, ct);
        statistics.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        audit.Record("admin.adjust-xp", targetUserId, actor, new
        {
            user.Username,
            delta,
            reason,
            totalXp = newTotal,
            playerLevel = statistics.PlayerLevel,
        });

        return new AdminOutcome(200, Value: new AdminXpAdjustResponse(newTotal, statistics.PlayerLevel, delta));
    }

    private async Task<int> DeriveLevelAsync(long totalXp, CancellationToken ct)
    {
        var level = await db.LevelDefinitions.AsNoTracking()
            .Where(l => l.RequiredTotalXp <= totalXp)
            .OrderByDescending(l => l.Level)
            .Select(l => (int?)l.Level)
            .FirstOrDefaultAsync(ct);
        return level ?? 1;
    }
}
