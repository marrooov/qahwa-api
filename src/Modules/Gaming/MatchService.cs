using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Qahwa.BuildingBlocks.DomainEvents;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.Modules.Gaming.Chess;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Authoritative chess match play (spec rule #3). Every mutation locks
/// <c>game_matches</c> (and its <c>chess_game_states</c> row) <c>FOR UPDATE</c> before it
/// reads status or turn ownership. Phase 6 never writes <c>match_results</c>: settlement,
/// XP and ratings belong to Progression (Phase 7), which consumes
/// <see cref="MatchEndedDomainEvent"/> and the <c>is_settled = false</c> sweeper contract.
/// </summary>
internal sealed class MatchService(
    QahwaDbContext db,
    IClock clock,
    IChessEngine chessEngine,
    IGamingRealtimeNotifier notifier,
    IDomainEventPublisher domainEvents,
    ILogger<MatchService> logger)
{
    private const int HistoryWindow = 32;

    public async Task<GamingOutcome<MatchDto>> GetMatchAsync(Guid callerId, Guid matchId, CancellationToken ct)
    {
        var participant = await db.GameMatches.AsNoTracking()
            .AnyAsync(m => m.Id == matchId && (m.PlayerOneId == callerId || m.PlayerTwoId == callerId), ct);

        if (!participant) return MatchNotFound<MatchDto>();

        // Secondary lazy timeout check: only an actual expiry writes (never a no-op read path).
        if (await TryEndTimedOutMatchAsync(matchId, ct) is { } ended)
            await DispatchMatchEndedAsync(ended, ct);

        var dto = await GamingDtoProjections.LoadMatchDtoAsync(db, clock, matchId, ct);
        return dto is null ? MatchNotFound<MatchDto>() : new GamingOutcome<MatchDto>(StatusCodes.Status200OK, dto);
    }

    public async Task<GamingOutcome<IReadOnlyList<MatchMoveDto>>> GetMovesAsync(
        Guid callerId,
        Guid matchId,
        CancellationToken ct)
    {
        var participant = await db.GameMatches.AsNoTracking()
            .AnyAsync(m => m.Id == matchId && (m.PlayerOneId == callerId || m.PlayerTwoId == callerId), ct);

        if (!participant) return MatchNotFound<IReadOnlyList<MatchMoveDto>>();

        var moves = await db.MatchMoves.AsNoTracking()
            .Where(m => m.MatchId == matchId)
            .OrderBy(m => m.MoveNumber)
            .Select(m => new MatchMoveDto(m.Id, m.MatchId, m.MoveNumber, m.PlayerId, m.MoveNotation, m.StateSnapshot, m.PlayedAt))
            .ToListAsync(ct);

        return new GamingOutcome<IReadOnlyList<MatchMoveDto>>(StatusCodes.Status200OK, moves);
    }

    public async Task<GamingOutcome<MovePlayedResponse>> PlayMoveAsync(
        Guid callerId,
        Guid matchId,
        string move,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || !IsParticipant(match, callerId))
            return MatchNotFound<MovePlayedResponse>();

        var state = await db.ChessGameStates.SingleOrDefaultAsync(s => s.MatchId == matchId, ct);
        if (state is null) return MatchNotFound<MovePlayedResponse>();

        if (match.Status != MatchStatus.Active)
            return GamingOutcome<MovePlayedResponse>.Fail(
                StatusCodes.Status409Conflict, "MATCH_NOT_ACTIVE", "Conflict", "The match is no longer active.");

        if (match.CurrentTurnUserId != callerId)
            return GamingOutcome<MovePlayedResponse>.Fail(
                StatusCodes.Status409Conflict, "WRONG_TURN", "Conflict", "It is not your turn.");

        var now = clock.UtcNow.UtcDateTime;
        var isWhite = match.PlayerOneId == callerId;
        var moverRemaining = isWhite ? state.WhiteTimeRemainingMs : state.BlackTimeRemainingMs;
        var elapsed = ChessClock.ElapsedMs(state.LastMoveAt, now);

        // Clock check first: an expired clock ends the match regardless of move legality.
        if (ChessClock.IsTimedOut(moverRemaining, elapsed))
        {
            var winner = isWhite ? match.PlayerTwoId : match.PlayerOneId;
            var ended = await EndMatchAsync(match, [match.PlayerOneId, match.PlayerTwoId], TerminationReason.Timeout, winner, now, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            await DispatchMatchEndedAsync(ended, ct);

            return GamingOutcome<MovePlayedResponse>.Fail(
                StatusCodes.Status409Conflict, "MATCH_TIMEOUT", "Conflict", "The match ended because the mover's clock expired.");
        }

        var history = await db.MatchMoves.AsNoTracking()
            .Where(m => m.MatchId == matchId && m.StateSnapshot != null)
            .OrderByDescending(m => m.MoveNumber)
            .Take(HistoryWindow)
            .Select(m => m.StateSnapshot!)
            .ToListAsync(ct);

        var applied = chessEngine.ApplyMove(state.CurrentFen, move, history);
        if (!applied.IsLegal || applied.NewFen is null || applied.San is null)
            return GamingOutcome<MovePlayedResponse>.Fail(
                StatusCodes.Status400BadRequest, "ILLEGAL_MOVE", "Bad Request", applied.Error ?? "The move is not legal.");

        var room = await db.GameRooms.AsNoTracking().SingleAsync(r => r.Id == match.RoomId, ct);
        var timeControl = GamingDtoProjections.TimeControlFor(room);

        var nextWhite = ChessClock.ApplyIncrement(
            isWhite ? ChessClock.RemainingAfterElapsed(state.WhiteTimeRemainingMs, elapsed) : state.WhiteTimeRemainingMs,
            isWhite ? timeControl.IncrementMs : 0);
        var nextBlack = ChessClock.ApplyIncrement(
            isWhite ? state.BlackTimeRemainingMs : ChessClock.RemainingAfterElapsed(state.BlackTimeRemainingMs, elapsed),
            isWhite ? 0 : timeControl.IncrementMs);

        var moveNumber = match.MoveCount + 1;
        db.MatchMoves.Add(new MatchMove
        {
            Id = Guid.CreateVersion7(),
            MatchId = matchId,
            MoveNumber = moveNumber,
            PlayerId = callerId,
            MoveNotation = applied.San,
            StateSnapshot = applied.NewFen,
            PlayedAt = now,
        });

        state.CurrentFen = applied.NewFen;
        state.WhiteTimeRemainingMs = nextWhite;
        state.BlackTimeRemainingMs = nextBlack;
        state.LastMoveAt = now;
        state.IsCheck = applied.IsCheck;
        // Stale draw offers expire on the next move.
        state.DrawOfferedByUserId = null;

        match.MoveCount = moveNumber;
        var nextTurn = isWhite ? match.PlayerTwoId : match.PlayerOneId;
        match.CurrentTurnUserId = nextTurn;

        MatchEndedInfo? endedMatch = null;
        if (applied.Termination != ChessTermination.None)
        {
            var reason = applied.Termination switch
            {
                ChessTermination.Checkmate => TerminationReason.Checkmate,
                ChessTermination.Stalemate => TerminationReason.Stalemate,
                // Insufficient material, 50-move rule and threefold repetition are draws; the
                // schema's only non-stalemate draw code is DrawAgreement (7).
                _ => TerminationReason.DrawAgreement,
            };

            Guid? winner = applied.Termination == ChessTermination.Checkmate
                ? applied.Winner == ChessSide.White ? match.PlayerOneId : match.PlayerTwoId
                : null;

            endedMatch = await EndMatchAsync(match, [match.PlayerOneId, match.PlayerTwoId], reason, winner, now, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (GamingQueries.IsUniqueViolation(ex, "uq_match_moves_number"))
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return GamingOutcome<MovePlayedResponse>.Fail(
                StatusCodes.Status409Conflict, "CONCURRENT_MOVE", "Conflict", "A concurrent move won the race; reload the match.");
        }

        await notifier.NotifyMatchAsync(matchId, "movePlayed", new MovePlayedEvent(
            matchId, moveNumber, applied.San, applied.NewFen,
            nextWhite, nextBlack, nextTurn, applied.IsCheck, now), ct);

        if (endedMatch is not null)
            await DispatchMatchEndedAsync(endedMatch, ct);

        return new GamingOutcome<MovePlayedResponse>(StatusCodes.Status200OK, new MovePlayedResponse(
            matchId, moveNumber, applied.San, applied.NewFen, nextTurn, applied.IsCheck,
            nextWhite, nextBlack, endedMatch is not null,
            endedMatch?.Event.TerminationReason,
            endedMatch?.Event.WinnerUserId, now));
    }

    public async Task<GamingOutcome<bool>> OfferDrawAsync(Guid callerId, Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || !IsParticipant(match, callerId))
            return MatchNotFound<bool>();

        var state = await db.ChessGameStates.SingleOrDefaultAsync(s => s.MatchId == matchId, ct);
        if (state is null) return MatchNotFound<bool>();

        if (match.Status != MatchStatus.Active)
            return GamingOutcome<bool>.Fail(StatusCodes.Status409Conflict, "MATCH_NOT_ACTIVE", "Conflict", "The match is no longer active.");

        if (state.DrawOfferedByUserId == callerId)
            return GamingOutcome<bool>.Fail(StatusCodes.Status409Conflict, "DRAW_ALREADY_OFFERED", "Conflict", "You already have a pending draw offer.");

        if (state.DrawOfferedByUserId is not null)
            return GamingOutcome<bool>.Fail(StatusCodes.Status409Conflict, "DRAW_OFFER_PENDING", "Conflict", "The opponent has a pending draw offer.");

        state.DrawOfferedByUserId = callerId;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await notifier.NotifyMatchAsync(matchId, "drawOffered", new DrawOfferedEvent(matchId, callerId), ct);
        return new GamingOutcome<bool>(StatusCodes.Status200OK, true);
    }

    public async Task<GamingOutcome<MatchEndedEvent>> AcceptDrawAsync(Guid callerId, Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || !IsParticipant(match, callerId))
            return MatchNotFound<MatchEndedEvent>();

        var state = await db.ChessGameStates.SingleOrDefaultAsync(s => s.MatchId == matchId, ct);
        if (state is null) return MatchNotFound<MatchEndedEvent>();

        if (match.Status != MatchStatus.Active)
            return GamingOutcome<MatchEndedEvent>.Fail(StatusCodes.Status409Conflict, "MATCH_NOT_ACTIVE", "Conflict", "The match is no longer active.");

        if (state.DrawOfferedByUserId is null || state.DrawOfferedByUserId == callerId)
            return GamingOutcome<MatchEndedEvent>.Fail(
                StatusCodes.Status400BadRequest, "NO_DRAW_OFFER", "Bad Request", "There is no draw offer from your opponent to accept.");

        var now = clock.UtcNow.UtcDateTime;
        state.DrawOfferedByUserId = null;
        var ended = await EndMatchAsync(match, [match.PlayerOneId, match.PlayerTwoId], TerminationReason.DrawAgreement, null, now, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await notifier.NotifyMatchAsync(matchId, "drawResolved", new DrawResolvedEvent(matchId, true, callerId), ct);
        await DispatchMatchEndedAsync(ended, ct);
        return new GamingOutcome<MatchEndedEvent>(StatusCodes.Status200OK, ended.Event);
    }

    public async Task<GamingOutcome<bool>> DeclineDrawAsync(Guid callerId, Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || !IsParticipant(match, callerId))
            return MatchNotFound<bool>();

        var state = await db.ChessGameStates.SingleOrDefaultAsync(s => s.MatchId == matchId, ct);
        if (state is null) return MatchNotFound<bool>();

        if (match.Status != MatchStatus.Active)
            return GamingOutcome<bool>.Fail(StatusCodes.Status409Conflict, "MATCH_NOT_ACTIVE", "Conflict", "The match is no longer active.");

        if (state.DrawOfferedByUserId is null || state.DrawOfferedByUserId == callerId)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status400BadRequest, "NO_DRAW_OFFER", "Bad Request", "There is no draw offer from your opponent to decline.");

        state.DrawOfferedByUserId = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await notifier.NotifyMatchAsync(matchId, "drawResolved", new DrawResolvedEvent(matchId, false, callerId), ct);
        return new GamingOutcome<bool>(StatusCodes.Status200OK, true);
    }

    public async Task<GamingOutcome<MatchEndedEvent>> ResignAsync(Guid callerId, Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || !IsParticipant(match, callerId))
            return MatchNotFound<MatchEndedEvent>();

        if (match.Status != MatchStatus.Active)
            return GamingOutcome<MatchEndedEvent>.Fail(StatusCodes.Status409Conflict, "MATCH_NOT_ACTIVE", "Conflict", "The match is no longer active.");

        var winner = match.PlayerOneId == callerId ? match.PlayerTwoId : match.PlayerOneId;
        var now = clock.UtcNow.UtcDateTime;
        var ended = await EndMatchAsync(match, [match.PlayerOneId, match.PlayerTwoId], TerminationReason.Resignation, winner, now, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await DispatchMatchEndedAsync(ended, ct);
        return new GamingOutcome<MatchEndedEvent>(StatusCodes.Status200OK, ended.Event);
    }

    /// <summary>
    /// Unified sweeper body: active matches whose running clock expired and waiting rooms
    /// past <c>expires_at</c>. Each row is re-locked and re-validated inside its own
    /// transaction so a concurrent move/resign always wins deterministically.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var swept = 0;

        var expiredMatchIds = await db.Database.SqlQuery<Guid>($"""
            SELECT m.id AS "Value"
            FROM qahwa.game_matches m
            JOIN qahwa.chess_game_states s ON s.match_id = m.id
            WHERE m.status = 1
              AND s.last_move_at + (
                    CASE WHEN m.current_turn_user_id = m.player_one_id
                         THEN s.white_time_remaining_ms
                         ELSE s.black_time_remaining_ms
                    END * interval '1 millisecond') <= now()
            """).ToListAsync(ct);

        foreach (var matchId in expiredMatchIds)
        {
            try
            {
                var ended = await TerminateTimedOutAsync(matchId, ct);
                if (ended is null) continue;
                swept++;
                await DispatchMatchEndedAsync(ended, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Gaming sweeper failed to terminate timed-out match {MatchId}", matchId);
            }
        }

        var expiredRoomIds = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM qahwa.game_rooms
            WHERE status IN (0, 1) AND expires_at <= now()
            """).ToListAsync(ct);

        foreach (var roomId in expiredRoomIds)
        {
            try
            {
                if (await ExpireRoomAsync(roomId, ct)) swept++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Gaming sweeper failed to expire room {RoomId}", roomId);
            }
        }

        return swept;
    }

    private async Task<MatchEndedInfo?> TryEndTimedOutMatchAsync(Guid matchId, CancellationToken ct) =>
        await TerminateTimedOutAsync(matchId, ct);

    private async Task<MatchEndedInfo?> TerminateTimedOutAsync(Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || match.Status != MatchStatus.Active)
            return null;

        var state = await db.ChessGameStates.SingleOrDefaultAsync(s => s.MatchId == matchId, ct);
        if (state is null) return null;

        var now = clock.UtcNow.UtcDateTime;
        var elapsed = ChessClock.ElapsedMs(state.LastMoveAt, now);
        var whiteTurn = match.CurrentTurnUserId == match.PlayerOneId;
        var blackTurn = match.CurrentTurnUserId == match.PlayerTwoId;

        var whiteTimedOut = whiteTurn && ChessClock.IsTimedOut(state.WhiteTimeRemainingMs, elapsed);
        var blackTimedOut = blackTurn && ChessClock.IsTimedOut(state.BlackTimeRemainingMs, elapsed);
        if (!whiteTimedOut && !blackTimedOut) return null;

        var winner = whiteTimedOut ? match.PlayerTwoId : match.PlayerOneId;
        var ended = await EndMatchAsync(match, [match.PlayerOneId, match.PlayerTwoId], TerminationReason.Timeout, winner, now, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ended;
    }

    private async Task<bool> ExpireRoomAsync(Guid roomId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var room = await LockRoomAsync(roomId, ct);
        if (room is null || room.Status is not (RoomStatus.Waiting or RoomStatus.Ready))
            return false;

        if (room.ExpiresAt > clock.UtcNow.UtcDateTime) return false;

        room.Status = RoomStatus.Expired;
        var participants = await db.RoomParticipants.AsNoTracking()
            .Where(p => p.RoomId == roomId)
            .Select(p => p.UserId)
            .ToListAsync(ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await notifier.NotifyRoomAsync(roomId, "roomStateUpdated",
            new RoomStateUpdatedEvent(roomId, (short)RoomStatus.Expired, null, participants), ct);
        return true;
    }

    private async Task<MatchEndedInfo> EndMatchAsync(
        GameMatch match,
        IReadOnlyList<Guid> playerIds,
        TerminationReason reason,
        Guid? winnerUserId,
        DateTime now,
        CancellationToken ct)
    {
        match.Status = MatchStatus.Completed;
        match.EndedAt = now;
        // Settlement is Progression's gate (Phase 7); Gaming never flips it nor writes match_results.
        match.IsSettled = false;

        await db.ClearActiveRoomAsync(playerIds, match.RoomId, ct);

        // Durable outcome bridge for Phase 7 (spec §5.8): game_matches has no
        // winner/termination columns (§3 DDL is canonical), so settlement facts are merged
        // into the room's free-form settings document in the SAME transaction as the match
        // end. Progression re-derives winner + reason from PostgreSQL — the domain event
        // payload stays a pure trigger hint — which is what makes the restart sweeper
        // (`status = 2 AND is_settled = false`) able to settle matches whose event was lost.
        var outcomeJson = JsonSerializer.Serialize(
            new { outcome = new { winnerUserId, terminationReason = (short)reason, endedAt = now } },
            OutcomeJsonOptions);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE qahwa.game_rooms
            SET settings = settings || {outcomeJson}::jsonb
            WHERE id = {match.RoomId}
            """, ct);

        var realtime = new MatchEndedEvent(match.Id, (short)reason, winnerUserId, now);
        var domainEvent = new MatchEndedDomainEvent(match.Id, match.RoomId, winnerUserId, (short)reason, now);

        return new MatchEndedInfo(match, realtime, domainEvent);
    }

    private static readonly JsonSerializerOptions OutcomeJsonOptions = new(JsonSerializerDefaults.Web);

    private async Task DispatchMatchEndedAsync(MatchEndedInfo ended, CancellationToken ct)
    {
        // Post-commit only. Phase 7 registers an IDomainEventHandler<MatchEndedDomainEvent>
        // that settles the match idempotently; failures there are swallowed by the publisher
        // and the settlement sweeper (spec §5.8) is the durability net.
        await domainEvents.PublishAsync(ended.DomainEvent, ct);
        await notifier.NotifyMatchAsync(ended.Match.Id, "matchEnded", ended.Event, ct);
    }

    private Task<GameMatch?> LockMatchAsync(Guid matchId, CancellationToken ct) =>
        db.GameMatches
            .FromSqlInterpolated($"SELECT * FROM qahwa.game_matches WHERE id = {matchId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);

    private Task<GameRoom?> LockRoomAsync(Guid roomId, CancellationToken ct) =>
        db.GameRooms
            .FromSqlInterpolated($"SELECT * FROM qahwa.game_rooms WHERE id = {roomId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);

    private static bool IsParticipant(GameMatch match, Guid userId) =>
        match.PlayerOneId == userId || match.PlayerTwoId == userId;

    private static GamingOutcome<T> MatchNotFound<T>() =>
        GamingOutcome<T>.Fail(StatusCodes.Status404NotFound, "MATCH_NOT_FOUND", "Not Found", "Match was not found.");

    private sealed record MatchEndedInfo(GameMatch Match, MatchEndedEvent Event, MatchEndedDomainEvent DomainEvent);
}
