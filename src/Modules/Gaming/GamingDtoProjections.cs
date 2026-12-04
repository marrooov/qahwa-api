using Microsoft.EntityFrameworkCore;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.Modules.Gaming.Chess;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Read-only projections shared by <see cref="RoomService"/> and <see cref="MatchService"/>.
/// Live clock values are computed from server time so reconnecting clients render an
/// accurate countdown immediately (no client-side clock arithmetic required).
/// </summary>
internal static class GamingDtoProjections
{
    public static async Task<MatchDto?> LoadMatchDtoAsync(
        QahwaDbContext db,
        IClock clock,
        Guid matchId,
        CancellationToken ct)
    {
        var row = await (
            from m in db.GameMatches.AsNoTracking()
            join s in db.ChessGameStates.AsNoTracking() on m.Id equals s.MatchId
            where m.Id == matchId
            select new { m, s }).SingleOrDefaultAsync(ct);

        if (row is null) return null;

        var now = clock.UtcNow.UtcDateTime;
        var elapsed = ChessClock.ElapsedMs(row.s.LastMoveAt, now);
        var whiteTurn = row.m.CurrentTurnUserId == row.m.PlayerOneId;
        var blackTurn = row.m.CurrentTurnUserId == row.m.PlayerTwoId;
        var active = row.m.Status == MatchStatus.Active;

        var clockDto = new MatchClockDto(
            row.s.WhiteTimeRemainingMs,
            row.s.BlackTimeRemainingMs,
            row.s.LastMoveAt,
            now,
            ChessClock.LiveRemainingMs(active && whiteTurn, row.s.WhiteTimeRemainingMs, elapsed),
            ChessClock.LiveRemainingMs(active && blackTurn, row.s.BlackTimeRemainingMs, elapsed));

        return new MatchDto(
            row.m.Id,
            row.m.RoomId,
            (short)row.m.GameType,
            (short)row.m.Status,
            row.m.PlayerOneId,
            row.m.PlayerTwoId,
            row.m.CurrentTurnUserId,
            row.m.MoveCount,
            row.m.IsSettled,
            row.m.StartedAt,
            row.m.EndedAt,
            row.s.CurrentFen,
            row.s.IsCheck,
            row.s.DrawOfferedByUserId,
            clockDto);
    }

    public static ChessTimeControl TimeControlFor(GameRoom room) =>
        ChessTimeControl.Parse(room.Settings);
}
