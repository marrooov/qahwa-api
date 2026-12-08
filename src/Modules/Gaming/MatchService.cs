using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Qahwa.BuildingBlocks.DomainEvents;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.Modules.Gaming.Chess;
using Qahwa.Modules.Gaming.Domino;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Authoritative Chess and Domino match play. Every mutation locks
/// <c>game_matches</c> (and its <c>chess_game_states</c> or <c>domino_game_states</c> row)
/// <c>FOR UPDATE</c> before reading status or turn ownership.
/// </summary>
internal sealed class MatchService(
    QahwaDbContext db,
    IClock clock,
    IChessEngine chessEngine,
    IDominoEngine dominoEngine,
    IGamingRealtimeNotifier notifier,
    IDomainEventPublisher domainEvents,
    IOptions<GamingOptions> options,
    ILogger<MatchService> logger)
{
    private const int HistoryWindow = 32;
    private readonly GamingOptions _options = options.Value;

    public async Task<GamingOutcome<MatchDto>> GetMatchAsync(Guid callerId, Guid matchId, CancellationToken ct)
    {
        var matchInfo = await db.GameMatches.AsNoTracking()
            .Where(m => m.Id == matchId && (m.PlayerOneId == callerId || m.PlayerTwoId == callerId))
            .Select(m => new { m.GameType })
            .SingleOrDefaultAsync(ct);

        if (matchInfo is null) return MatchNotFound<MatchDto>();

        // Secondary lazy timeout check: only an actual expiry writes (never a no-op read path).
        var ended = matchInfo.GameType == GameType.Domino
            ? await TerminateTimedOutDominoAsync(matchId, ct)
            : await TerminateTimedOutChessAsync(matchId, ct);

        if (ended is not null)
            await DispatchMatchEndedAsync(ended, ct);

        var dto = await GamingDtoProjections.LoadMatchDtoAsync(db, clock, matchId, ct);
        return dto is null ? MatchNotFound<MatchDto>() : new GamingOutcome<MatchDto>(StatusCodes.Status200OK, dto);
    }

    public async Task<GamingOutcome<DominoPlayerViewDto>> GetDominoViewAsync(
        Guid callerId,
        Guid matchId,
        CancellationToken ct)
    {
        var match = await db.GameMatches.AsNoTracking()
            .SingleOrDefaultAsync(m => m.Id == matchId, ct);

        if (match is null || match.GameType != GameType.Domino || !IsParticipant(match, callerId))
            return MatchNotFound<DominoPlayerViewDto>();

        if (match.Status == MatchStatus.Active)
        {
            var ended = await TerminateTimedOutDominoAsync(matchId, ct);
            if (ended is not null)
            {
                await DispatchMatchEndedAsync(ended, ct);
                match = await db.GameMatches.AsNoTracking().SingleAsync(m => m.Id == matchId, ct);
            }
        }

        var dominoEntity = await db.DominoGameStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.MatchId == matchId, ct);

        if (dominoEntity is null)
            return MatchNotFound<DominoPlayerViewDto>();

        var domainState = DominoStateMapper.ToDomain(
            dominoEntity,
            match.PlayerOneId,
            match.PlayerTwoId,
            match.CurrentTurnUserId ?? match.PlayerOneId);

        var viewResult = dominoEngine.ToPlayerView(domainState, callerId);
        if (viewResult.IsFailure || viewResult.Value is null)
            return MatchNotFound<DominoPlayerViewDto>();

        return new GamingOutcome<DominoPlayerViewDto>(StatusCodes.Status200OK, viewResult.Value);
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

        if (match.GameType != GameType.Chess)
            return GamingOutcome<MovePlayedResponse>.Fail(
                StatusCodes.Status409Conflict, "WRONG_GAME_TYPE", "Conflict", "Use the Domino move path for Domino matches.");

        var state = await LockChessStateAsync(matchId, ct);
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

    public async Task<GamingOutcome<DominoMoveResponse>> PlayDominoMoveAsync(
        Guid callerId,
        Guid matchId,
        string move,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || !IsParticipant(match, callerId))
            return MatchNotFound<DominoMoveResponse>();

        if (match.GameType != GameType.Domino)
            return GamingOutcome<DominoMoveResponse>.Fail(
                StatusCodes.Status409Conflict, "WRONG_GAME_TYPE", "Conflict", "This match is not a Domino match.");

        var dominoEntity = await LockDominoStateAsync(matchId, ct);
        if (dominoEntity is null)
            return MatchNotFound<DominoMoveResponse>();

        if (match.Status != MatchStatus.Active)
            return GamingOutcome<DominoMoveResponse>.Fail(
                StatusCodes.Status409Conflict, "MATCH_NOT_ACTIVE", "Conflict", "The match is no longer active.");

        if (match.CurrentTurnUserId != callerId)
            return GamingOutcome<DominoMoveResponse>.Fail(
                StatusCodes.Status409Conflict, "WRONG_TURN", "Conflict", "It is not your turn.");

        var now = clock.UtcNow.UtcDateTime;
        var room = await db.GameRooms.AsNoTracking().SingleAsync(r => r.Id == match.RoomId, ct);
        var turnTimeoutMs = DominoRoomSettings.TurnTimeoutMsFor(room.Settings, _options.DominoTurnTimeoutMs);

        var lastTurnAt = await db.MatchMoves.AsNoTracking()
            .Where(m => m.MatchId == matchId)
            .MaxAsync(m => (DateTime?)m.PlayedAt, ct) ?? match.StartedAt;

        if ((now - lastTurnAt).TotalMilliseconds > turnTimeoutMs)
        {
            var opponentId = callerId == match.PlayerOneId ? match.PlayerTwoId : match.PlayerOneId;
            var ended = await EndMatchAsync(match, [match.PlayerOneId, match.PlayerTwoId], TerminationReason.Timeout, opponentId, now, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            await DispatchMatchEndedAsync(ended, ct);

            return GamingOutcome<DominoMoveResponse>.Fail(
                StatusCodes.Status409Conflict, "MATCH_TIMEOUT", "Conflict", "The match ended because the turn timer expired.");
        }

        var parsed = DominoMoveParser.Parse(move);
        if (parsed.IsFailure || parsed.Value is null)
            return GamingOutcome<DominoMoveResponse>.Fail(
                StatusCodes.Status400BadRequest, "INVALID_MOVE_FORMAT", "Bad Request", parsed.Error?.Message ?? "Invalid Domino move notation.");

        var domainState = DominoStateMapper.ToDomain(
            dominoEntity,
            match.PlayerOneId,
            match.PlayerTwoId,
            match.CurrentTurnUserId.Value);

        var outcome = dominoEngine.ValidateAndApply(domainState, callerId, parsed.Value);
        if (outcome.IsFailure || outcome.Value is null)
        {
            var errCode = outcome.Error?.Code ?? "ILLEGAL_MOVE";
            return errCode switch
            {
                "NOT_PARTICIPANT" => MatchNotFound<DominoMoveResponse>(),
                "WRONG_TURN" => GamingOutcome<DominoMoveResponse>.Fail(
                    StatusCodes.Status409Conflict, errCode, "Conflict", outcome.Error?.Message ?? "It is not your turn."),
                _ => GamingOutcome<DominoMoveResponse>.Fail(
                    StatusCodes.Status400BadRequest, errCode, "Bad Request", outcome.Error?.Message ?? "Illegal Domino move.")
            };
        }

        var applyResult = outcome.Value;
        DominoStateMapper.ApplyToEntity(domainState, dominoEntity);

        var viewResult = dominoEngine.ToPlayerView(domainState, callerId);
        if (viewResult.IsFailure || viewResult.Value is null)
            return MatchNotFound<DominoMoveResponse>();

        // Boneyard draw that yielded a playable tile: state updated, player keeps turn, no MatchMove yet.
        if (!applyResult.TurnConsumed)
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return new GamingOutcome<DominoMoveResponse>(StatusCodes.Status200OK, new DominoMoveResponse(
                matchId,
                match.MoveCount,
                applyResult.NormalizedNotation,
                TurnConsumed: false,
                NextTurnUserId: callerId,
                MatchEnded: false,
                TerminationReason: null,
                WinnerUserId: null,
                View: viewResult.Value,
                ServerTimeUtc: now));
        }

        var moveNumber = match.MoveCount + 1;
        var snapshot = $"{domainState.LeftOpenEnd}:{domainState.RightOpenEnd}|chain={domainState.BoardChain.Count}|bone={domainState.Boneyard.Count}|p1={domainState.PlayerOneHand.Count}|p2={domainState.PlayerTwoHand.Count}";
        if (snapshot.Length > 120) snapshot = snapshot[..120];

        db.MatchMoves.Add(new MatchMove
        {
            Id = Guid.CreateVersion7(),
            MatchId = matchId,
            MoveNumber = moveNumber,
            PlayerId = callerId,
            MoveNotation = applyResult.NormalizedNotation,
            StateSnapshot = snapshot,
            PlayedAt = now,
        });

        match.MoveCount = moveNumber;
        match.CurrentTurnUserId = applyResult.NextTurnUserId;

        MatchEndedInfo? endedMatch = null;
        if (applyResult.IsTerminal)
        {
            var reason = (TerminationReason)(applyResult.TerminationReason ?? (short)TerminationReason.DominoOut);
            endedMatch = await EndMatchAsync(
                match,
                [match.PlayerOneId, match.PlayerTwoId],
                reason,
                applyResult.WinnerId,
                now,
                ct);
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
            return GamingOutcome<DominoMoveResponse>.Fail(
                StatusCodes.Status409Conflict, "CONCURRENT_MOVE", "Conflict", "A concurrent move won the race; reload the match.");
        }

        await notifier.NotifyMatchAsync(matchId, "dominoMovePlayed", new DominoMovePlayedEvent(
            matchId,
            moveNumber,
            callerId,
            applyResult.NormalizedNotation,
            domainState.BoardChain.Select(t => t.ToArray()).ToList(),
            domainState.LeftOpenEnd,
            domainState.RightOpenEnd,
            domainState.Boneyard.Count,
            domainState.PlayerOneHand.Count,
            domainState.PlayerTwoHand.Count,
            applyResult.NextTurnUserId,
            now), ct);

        if (endedMatch is not null)
            await DispatchMatchEndedAsync(endedMatch, ct);

        return new GamingOutcome<DominoMoveResponse>(StatusCodes.Status200OK, new DominoMoveResponse(
            matchId,
            moveNumber,
            applyResult.NormalizedNotation,
            TurnConsumed: true,
            NextTurnUserId: applyResult.NextTurnUserId,
            MatchEnded: endedMatch is not null,
            TerminationReason: endedMatch?.Event.TerminationReason,
            WinnerUserId: endedMatch?.Event.WinnerUserId,
            View: viewResult.Value,
            ServerTimeUtc: now));
    }

    public async Task<GamingOutcome<bool>> OfferDrawAsync(Guid callerId, Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || !IsParticipant(match, callerId))
            return MatchNotFound<bool>();

        if (match.GameType == GameType.Domino)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status409Conflict, "NOT_SUPPORTED_FOR_GAME", "Conflict", "Draw offers are not supported for Domino matches.");

        var state = await LockChessStateAsync(matchId, ct);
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

        if (match.GameType == GameType.Domino)
            return GamingOutcome<MatchEndedEvent>.Fail(
                StatusCodes.Status409Conflict, "NOT_SUPPORTED_FOR_GAME", "Conflict", "Draw offers are not supported for Domino matches.");

        var state = await LockChessStateAsync(matchId, ct);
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

        if (match.GameType == GameType.Domino)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status409Conflict, "NOT_SUPPORTED_FOR_GAME", "Conflict", "Draw offers are not supported for Domino matches.");

        var state = await LockChessStateAsync(matchId, ct);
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
    /// Unified sweeper body:
    /// 1. Active Chess matches whose running clock expired.
    /// 2. Waiting/Ready rooms past expires_at.
    /// 3. Active Domino matches whose per-turn timer expired.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var swept = 0;

        // Sweep #1: Expired Chess clocks
        var expiredChessMatchIds = await db.Database.SqlQuery<Guid>($"""
            SELECT m.id AS "Value"
            FROM qahwa.game_matches m
            JOIN qahwa.chess_game_states s ON s.match_id = m.id
            WHERE m.status = 1
              AND m.game_type = 1
              AND s.last_move_at + (
                    CASE WHEN m.current_turn_user_id = m.player_one_id
                         THEN s.white_time_remaining_ms
                         ELSE s.black_time_remaining_ms
                    END * interval '1 millisecond') <= now()
            """).ToListAsync(ct);

        foreach (var matchId in expiredChessMatchIds)
        {
            try
            {
                var ended = await TerminateTimedOutChessAsync(matchId, ct);
                if (ended is null) continue;
                swept++;
                await DispatchMatchEndedAsync(ended, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Gaming sweeper failed to terminate timed-out chess match {MatchId}", matchId);
            }
        }

        // Sweep #2: Expired rooms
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

        // Sweep #3: Expired Domino turns
        var defaultTimeout = Math.Clamp(_options.DominoTurnTimeoutMs, DominoRoomSettings.MinTurnTimeoutMs, DominoRoomSettings.MaxTurnTimeoutMs);
        var expiredDominoMatchIds = await db.Database.SqlQuery<Guid>($"""
            SELECT m.id AS "Value"
            FROM qahwa.game_matches m
            JOIN qahwa.game_rooms r ON r.id = m.room_id
            WHERE m.status = 1
              AND m.game_type = 2
              AND EXTRACT(EPOCH FROM (now() - COALESCE(
                    (SELECT MAX(mm.played_at) FROM qahwa.match_moves mm WHERE mm.match_id = m.id),
                    m.started_at
                  ))) * 1000.0 > COALESCE((r.settings->>'turnTimeoutMs')::int, {defaultTimeout})
            LIMIT 50
            """).ToListAsync(ct);

        foreach (var matchId in expiredDominoMatchIds)
        {
            try
            {
                var ended = await TerminateTimedOutDominoAsync(matchId, ct);
                if (ended is null) continue;
                swept++;
                await DispatchMatchEndedAsync(ended, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Gaming sweeper failed to terminate timed-out domino match {MatchId}", matchId);
            }
        }

        return swept;
    }

    private async Task<MatchEndedInfo?> TerminateTimedOutChessAsync(Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || match.Status != MatchStatus.Active || match.GameType != GameType.Chess)
            return null;

        var state = await LockChessStateAsync(matchId, ct);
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

    private async Task<MatchEndedInfo?> TerminateTimedOutDominoAsync(Guid matchId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(matchId, ct);
        if (match is null || match.Status != MatchStatus.Active || match.GameType != GameType.Domino)
            return null;

        var room = await db.GameRooms.AsNoTracking().SingleAsync(r => r.Id == match.RoomId, ct);
        var turnTimeoutMs = DominoRoomSettings.TurnTimeoutMsFor(room.Settings, _options.DominoTurnTimeoutMs);

        var lastTurnAt = await db.MatchMoves.AsNoTracking()
            .Where(m => m.MatchId == matchId)
            .MaxAsync(m => (DateTime?)m.PlayedAt, ct) ?? match.StartedAt;

        var now = clock.UtcNow.UtcDateTime;
        if ((now - lastTurnAt).TotalMilliseconds <= turnTimeoutMs)
            return null;

        var winner = match.CurrentTurnUserId == match.PlayerOneId ? match.PlayerTwoId : match.PlayerOneId;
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
        match.IsSettled = false;

        await db.ClearActiveRoomAsync(playerIds, match.RoomId, ct);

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
        await domainEvents.PublishAsync(ended.DomainEvent, ct);
        await notifier.NotifyMatchAsync(ended.Match.Id, "matchEnded", ended.Event, ct);
    }

    private Task<GameMatch?> LockMatchAsync(Guid matchId, CancellationToken ct) =>
        db.GameMatches
            .FromSqlInterpolated($"SELECT * FROM qahwa.game_matches WHERE id = {matchId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);

    private Task<ChessGameState?> LockChessStateAsync(Guid matchId, CancellationToken ct) =>
        db.ChessGameStates
            .FromSqlInterpolated($"SELECT * FROM qahwa.chess_game_states WHERE match_id = {matchId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);

    private Task<DominoGameState?> LockDominoStateAsync(Guid matchId, CancellationToken ct) =>
        db.DominoGameStates
            .FromSqlInterpolated($"SELECT * FROM qahwa.domino_game_states WHERE match_id = {matchId} FOR UPDATE")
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