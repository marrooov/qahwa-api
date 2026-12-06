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
        var match = await db.GameMatches.AsNoTracking()
            .SingleOrDefaultAsync(m => m.Id == matchId, ct);

        if (match is null) return null;

        if (match.GameType == GameType.Domino)
        {
            return new MatchDto(
                match.Id,
                match.RoomId,
                (short)match.GameType,
                (short)match.Status,
                match.PlayerOneId,
                match.PlayerTwoId,
                match.CurrentTurnUserId,
                match.MoveCount,
                match.IsSettled,
                match.StartedAt,
                match.EndedAt,
                CurrentFen: string.Empty,
                IsCheck: false,
                DrawOfferedByUserId: null,
                Clock: null);
        }

        var state = await db.ChessGameStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.MatchId == matchId, ct);

        if (state is null) return null;

        var now = clock.UtcNow.UtcDateTime;
        var elapsed = ChessClock.ElapsedMs(state.LastMoveAt, now);
        var whiteTurn = match.CurrentTurnUserId == match.PlayerOneId;
        var blackTurn = match.CurrentTurnUserId == match.PlayerTwoId;
        var active = match.Status == MatchStatus.Active;

        var clockDto = new MatchClockDto(
            state.WhiteTimeRemainingMs,
            state.BlackTimeRemainingMs,
            state.LastMoveAt,
            now,
            ChessClock.LiveRemainingMs(active && whiteTurn, state.WhiteTimeRemainingMs, elapsed),
            ChessClock.LiveRemainingMs(active && blackTurn, state.BlackTimeRemainingMs, elapsed));

        return new MatchDto(
            match.Id,
            match.RoomId,
            (short)match.GameType,
            (short)match.Status,
            match.PlayerOneId,
            match.PlayerTwoId,
            match.CurrentTurnUserId,
            match.MoveCount,
            match.IsSettled,
            match.StartedAt,
            match.EndedAt,
            state.CurrentFen,
            state.IsCheck,
            state.DrawOfferedByUserId,
            clockDto);
    }

    public static ChessTimeControl TimeControlFor(GameRoom room) =>
        ChessTimeControl.Parse(room.Settings);
}