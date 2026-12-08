using Microsoft.EntityFrameworkCore;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Progression;

/// <summary>
/// Read side for the Progression surface (WS3). All queries are plain PostgreSQL reads
/// against the canonical schema — no business mutations ever happen here.
/// </summary>
internal sealed class ProgressionReadService(QahwaDbContext db)
{
    public async Task<ProgressionOutcome<ProgressionMeDto>> GetMeAsync(Guid userId, CancellationToken ct)
    {
        var statistics = await db.PlayerStatistics.AsNoTracking()
            .SingleOrDefaultAsync(s => s.UserId == userId, ct);
        if (statistics is null)
            return ProgressionOutcome<ProgressionMeDto>.Fail(
                404, "STATS_NOT_FOUND", "Not Found", "No statistics exist for this user.");

        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, ct);
        var levels = await db.LevelDefinitions.AsNoTracking().OrderBy(l => l.Level).ToListAsync(ct);

        var current = levels.LastOrDefault(l => l.Level <= statistics.PlayerLevel)
                       ?? levels.First();
        var next = levels.FirstOrDefault(l => l.Level > statistics.PlayerLevel);

        var ratings = await db.GameRatings.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderBy(r => r.GameType)
            .ToListAsync(ct);

        var dto = new ProgressionMeDto(
            userId,
            user.Username,
            statistics.PlayerLevel,
            current.Title,
            statistics.TotalXp,
            statistics.TotalXp - current.RequiredTotalXp,
            next?.RequiredTotalXp,
            next is null ? 0 : Math.Max(0, next.RequiredTotalXp - statistics.TotalXp),
            next is null,
            statistics.TotalWins,
            statistics.TotalLosses,
            statistics.TotalDraws,
            statistics.TotalGamesPlayed,
            statistics.UpdatedAt,
            ratings.Select(r => new RatingSummaryDto(
                (GameType)r.GameType,
                r.Rating,
                r.PeakRating,
                r.Wins,
                r.Losses,
                r.Draws,
                r.GamesPlayed)).ToList());

        return new ProgressionOutcome<ProgressionMeDto>(200, dto);
    }

    /// <summary>
    /// Public statistics for another player. An unknown username and a block in either direction
    /// both answer <c>404 USER_NOT_FOUND</c>, so the endpoint is not an account-existence oracle.
    /// </summary>
    public async Task<ProgressionOutcome<ProgressionUserDto>> GetUserAsync(
        Guid callerId, string username, CancellationToken ct)
    {
        var normalized = username.Trim().ToLowerInvariant();
        var user = await db.Users.AsNoTracking()
            .SingleOrDefaultAsync(u => u.NormalizedUsername == normalized, ct);

        if (user is null || await IsBlockedAsync(callerId, user.Id, ct))
            return ProgressionOutcome<ProgressionUserDto>.Fail(
                404, "USER_NOT_FOUND", "Not Found", "The user does not exist or is not visible to you.");

        var statistics = await db.PlayerStatistics.AsNoTracking()
            .SingleOrDefaultAsync(s => s.UserId == user.Id, ct);

        var playerLevel = statistics?.PlayerLevel ?? 1;

        var title = await db.LevelDefinitions.AsNoTracking()
            .Where(l => l.Level <= playerLevel)
            .OrderByDescending(l => l.Level)
            .Select(l => l.Title)
            .FirstOrDefaultAsync(ct);

        var ratings = await db.GameRatings.AsNoTracking()
            .Where(r => r.UserId == user.Id)
            .OrderBy(r => r.GameType)
            .ToListAsync(ct);

        return new ProgressionOutcome<ProgressionUserDto>(200, new ProgressionUserDto(
            user.Id,
            user.Username,
            user.DisplayName,
            user.AvatarKey,
            user.AvatarVersion,
            playerLevel,
            title,
            statistics?.TotalXp ?? 0,
            statistics?.TotalWins ?? 0,
            statistics?.TotalLosses ?? 0,
            statistics?.TotalDraws ?? 0,
            statistics?.TotalGamesPlayed ?? 0,
            ratings.Select(r => new RatingSummaryDto(
                (GameType)r.GameType,
                r.Rating,
                r.PeakRating,
                r.Wins,
                r.Losses,
                r.Draws,
                r.GamesPlayed)).ToList()));
    }

    private Task<bool> IsBlockedAsync(Guid a, Guid b, CancellationToken ct) =>
        db.BlockedUsers.AsNoTracking().AnyAsync(
            x => (x.BlockerId == a && x.BlockedId == b) || (x.BlockerId == b && x.BlockedId == a),
            ct);

    public async Task<IReadOnlyList<LevelDto>> GetLevelsAsync(CancellationToken ct)
    {
        var levels = await db.LevelDefinitions.AsNoTracking()
            .OrderBy(l => l.Level)
            .Select(l => new LevelDto(l.Level, l.RequiredTotalXp, l.Title))
            .ToListAsync(ct);

        return levels;
    }

    public async Task<IReadOnlyList<LeaderboardEntryDto>> GetLeaderboardAsync(
        GameType gameType, int limit, int offset, CancellationToken ct)
    {
        var ratings = await (
            from r in db.GameRatings.AsNoTracking()
            where r.GameType == gameType
            orderby r.Rating descending, r.PeakRating descending, r.GamesPlayed descending
            select r)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct);

        if (ratings.Count == 0) return [];

        var userIds = ratings.Select(r => r.UserId).ToList();
        var users = await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, ct);

        var entries = new List<LeaderboardEntryDto>(ratings.Count);
        for (var i = 0; i < ratings.Count; i++)
        {
            var r = ratings[i];
            if (!users.TryGetValue(r.UserId, out var user)) continue;

            entries.Add(new LeaderboardEntryDto(
                offset + i + 1,
                r.UserId,
                user.Username,
                user.DisplayName,
                user.AvatarKey,
                user.AvatarVersion,
                r.Rating,
                r.PeakRating,
                r.Wins,
                r.Losses,
                r.Draws,
                r.GamesPlayed));
        }

        return entries;
    }

    public async Task<ProgressionOutcome<IReadOnlyList<XpTransactionDto>>> GetTransactionsAsync(
        Guid userId, int limit, int offset, CancellationToken ct)
    {
        var exists = await db.PlayerStatistics.AsNoTracking()
            .AnyAsync(s => s.UserId == userId, ct);
        if (!exists)
            return ProgressionOutcome<IReadOnlyList<XpTransactionDto>>.Fail(
                404, "STATS_NOT_FOUND", "Not Found", "No statistics exist for this user.");

        var items = await db.XpTransactions.AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id)
            .Skip(offset)
            .Take(limit)
            .Select(t => new XpTransactionDto(
                t.Id, t.MatchId, (XpSourceType)t.SourceType, t.XpDelta, t.XpAfter, t.CreatedAt))
            .ToListAsync(ct);

        return new ProgressionOutcome<IReadOnlyList<XpTransactionDto>>(200, items);
    }

    /// <summary>
    /// Spec §5.8 read contract: only participants may fetch a result (404 otherwise, so match
    /// ids cannot be probed), and an unsettled finished match answers 409 MATCH_NOT_SETTLED.
    /// </summary>
    public async Task<ProgressionOutcome<MatchResultDto>> GetMatchResultAsync(
        Guid callerId, Guid matchId, CancellationToken ct)
    {
        var match = await db.GameMatches.AsNoTracking().SingleOrDefaultAsync(m => m.Id == matchId, ct);
        if (match is null ||
            (match.PlayerOneId != callerId && match.PlayerTwoId != callerId))
        {
            return ProgressionOutcome<MatchResultDto>.Fail(
                404, "MATCH_NOT_FOUND", "Not Found", "The match does not exist or you are not a participant.");
        }

        if (!match.IsSettled)
        {
            return ProgressionOutcome<MatchResultDto>.Fail(
                409, "MATCH_NOT_SETTLED", "Conflict", "The match has not been settled yet.");
        }

        var result = await db.MatchResults.AsNoTracking()
            .SingleOrDefaultAsync(r => r.MatchId == matchId, ct);
        if (result is null)
        {
            // is_settled is a convenience flag; match_results is the authority — a mismatch is
            // a transient gap between gate insert and flag flip (impossible post-commit, defensive).
            return ProgressionOutcome<MatchResultDto>.Fail(
                409, "MATCH_NOT_SETTLED", "Conflict", "The match has not been settled yet.");
        }

        return new ProgressionOutcome<MatchResultDto>(200, new MatchResultDto(
            result.MatchId,
            result.WinnerId,
            result.LoserId,
            result.IsDraw,
            (short)result.TerminationReason,
            result.DurationSeconds,
            match.MoveCount,
            // match_results has no abuse flag; Phase 7 policy guarantees a settled non-abuse
            // match always awards XP to both players, so zero XP on both sides + unchanged
            // ratings uniquely identifies an anti-abuse settlement.
            result.P1XpAwarded == 0 && result.P2XpAwarded == 0 &&
                result.P1RatingBefore == result.P1RatingAfter &&
                result.P2RatingBefore == result.P2RatingAfter,
            result.P1RatingBefore,
            result.P1RatingAfter,
            result.P2RatingBefore,
            result.P2RatingAfter,
            result.P1XpAwarded,
            result.P2XpAwarded,
            result.RecordedAt));
    }
}
