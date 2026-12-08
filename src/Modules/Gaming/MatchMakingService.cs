using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.Modules.Gaming.Chess;
using Qahwa.Modules.Gaming.Domino;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// FIFO PostgreSQL-backed matchmaking queue (1v1 Chess &amp; Domino).
/// Serializes pairing per game_type via a transactional advisory lock so concurrent joins
/// can never double-pair the same waiting player.
/// </summary>
internal sealed class MatchmakingService(
    QahwaDbContext db,
    IClock clock,
    IChessEngine chessEngine,
    IDominoEngine dominoEngine,
    IGamingRealtimeNotifier notifier,
    IOptions<GamingOptions> options)
{
    private const int MaxRoomCodeAttempts = 8;
    private const int DefaultRating = 1200;
    private readonly GamingOptions _options = options.Value;

    public async Task<GamingOutcome<MatchmakingStatusResponse>> JoinAsync(
        Guid callerId,
        int gameTypeInt,
        CancellationToken ct)
    {
        if (gameTypeInt is not ((int)GameType.Chess or (int)GameType.Domino))
            return GamingOutcome<MatchmakingStatusResponse>.Fail(
                StatusCodes.Status400BadRequest,
                "INVALID_GAME_TYPE",
                "Bad Request",
                "GameType must be 1 (Chess) or 2 (Domino).");

        var gameType = (GameType)gameTypeInt;

        if (await db.HasActiveParticipationAsync(callerId, ct))
            return GamingOutcome<MatchmakingStatusResponse>.Fail(
                StatusCodes.Status409Conflict,
                "ALREADY_IN_ROOM",
                "Conflict",
                "You are already in a waiting room or an in-progress match.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Serialize matchmaking per game_type for the duration of this transaction.
        var lockKey = $"qahwa:matchmaking:{gameTypeInt}";
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

        // Re-check active participation under lock.
        if (await db.HasActiveParticipationAsync(callerId, ct))
            return GamingOutcome<MatchmakingStatusResponse>.Fail(
                StatusCodes.Status409Conflict,
                "ALREADY_IN_ROOM",
                "Conflict",
                "You are already in a waiting room or an in-progress match.");

        var existingEntry = await db.MatchmakingQueue
            .SingleOrDefaultAsync(q => q.UserId == callerId, ct);

        if (existingEntry is not null && existingEntry.GameType != gameType)
            return GamingOutcome<MatchmakingStatusResponse>.Fail(
                StatusCodes.Status409Conflict,
                "ALREADY_IN_QUEUE",
                "Conflict",
                "You are already queued for a different game type. Leave the queue first.");

        // Find oldest eligible FIFO opponent for the same game_type.
        var candidates = await db.MatchmakingQueue
            .Where(q => q.GameType == gameType && q.UserId != callerId)
            .OrderBy(q => q.JoinedAt)
            .ThenBy(q => q.UserId)
            .ToListAsync(ct);

        var now = clock.UtcNow.UtcDateTime;

        // Elo-aware window: FIFO order is preserved, but a pair only forms when both ratings fit
        // a window that widens with the time each side has been queued.
        var candidateIds = candidates.Select(c => c.UserId).ToList();
        var candidateRatings = candidateIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await db.GameRatings.AsNoTracking()
                .Where(r => r.GameType == gameType && candidateIds.Contains(r.UserId))
                .ToDictionaryAsync(r => r.UserId, r => r.Rating, ct);

        var callerRating = await db.GameRatings.AsNoTracking()
            .Where(r => r.UserId == callerId && r.GameType == gameType)
            .Select(r => (int?)r.Rating)
            .SingleOrDefaultAsync(ct) ?? DefaultRating;
        var callerWindow = EloWindowFor(existingEntry?.JoinedAt ?? now, now);

        MatchmakingQueueEntry? matchedPeer = null;
        foreach (var candidate in candidates)
        {
            if (await db.IsBlockedBetweenAsync(callerId, candidate.UserId, ct))
                continue;

            if (await db.HasActiveParticipationAsync(candidate.UserId, ct))
            {
                // Stale queue row whose user entered a room/match; clean it up.
                db.MatchmakingQueue.Remove(candidate);
                continue;
            }

            var candidateRating = candidateRatings.TryGetValue(candidate.UserId, out var rating)
                ? rating
                : DefaultRating;

            if (!MatchmakingEloWindow.IsCompatible(
                    callerRating,
                    candidateRating,
                    callerWindow,
                    EloWindowFor(candidate.JoinedAt, now)))
                continue;

            matchedPeer = candidate;
            break;
        }

        // No opponent available: enqueue caller (or return existing queue status idempotently).
        if (matchedPeer is null)
        {
            if (existingEntry is null)
            {
                existingEntry = new MatchmakingQueueEntry
                {
                    UserId = callerId,
                    GameType = gameType,
                    JoinedAt = now
                };
                db.MatchmakingQueue.Add(existingEntry);
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            var position = await db.MatchmakingQueue.AsNoTracking()
                .CountAsync(q => q.GameType == gameType && q.JoinedAt <= existingEntry.JoinedAt, ct);

            return new GamingOutcome<MatchmakingStatusResponse>(
                StatusCodes.Status202Accepted,
                new MatchmakingStatusResponse(
                    InQueue: true,
                    Matched: false,
                    GameType: (short)gameType,
                    JoinedAt: existingEntry.JoinedAt,
                    QueuePosition: Math.Max(1, position),
                    RoomId: null,
                    MatchId: null));
        }

        // Pair found: remove both from queue and atomically create room + participants + active match.
        if (existingEntry is not null)
            db.MatchmakingQueue.Remove(existingEntry);
        db.MatchmakingQueue.Remove(matchedPeer);

        var playerOne = matchedPeer.UserId; // Seat 0 (oldest waiter)
        var playerTwo = callerId;           // Seat 1

        var roomSettingsJson = gameType == GameType.Chess
            ? ChessTimeControl.Default.ToSettingsJson()
            : JsonSerializer.Serialize(new
            {
                ruleSet = "BlockDoubleSix",
                turnTimeoutMs = Math.Clamp(_options.DominoTurnTimeoutMs, DominoRoomSettings.MinTurnTimeoutMs, DominoRoomSettings.MaxTurnTimeoutMs)
            });

        GameRoom? createdRoom = null;
        for (var attempt = 0; attempt < MaxRoomCodeAttempts; attempt++)
        {
            var candidateCode = GamingQueries.GenerateRoomCode();
            var codeExists = await db.GameRooms.AnyAsync(r => r.RoomCode == candidateCode, ct);
            if (codeExists) continue;

            createdRoom = new GameRoom
            {
                Id = Guid.CreateVersion7(),
                RoomCode = candidateCode,
                GameType = gameType,
                Visibility = RoomVisibility.Matchmaking,
                Status = RoomStatus.InProgress,
                HostUserId = playerOne,
                MaxPlayers = 2,
                Settings = roomSettingsJson,
                ExpiresAt = now.AddMinutes(Math.Clamp(_options.RoomTtlMinutes, 1, 24 * 60)),
                CreatedAt = now
            };
            break;
        }

        if (createdRoom is null)
        {
            await tx.RollbackAsync(ct);
            return GamingOutcome<MatchmakingStatusResponse>.Fail(
                StatusCodes.Status503ServiceUnavailable,
                "ROOM_CODE_UNAVAILABLE",
                "Service Unavailable",
                "Could not allocate a unique room code; try again.");
        }

        db.GameRooms.Add(createdRoom);
        db.RoomParticipants.AddRange(
            new RoomParticipant
            {
                RoomId = createdRoom.Id,
                UserId = playerOne,
                SeatIndex = 0,
                IsReady = true,
                JoinedAt = now
            },
            new RoomParticipant
            {
                RoomId = createdRoom.Id,
                UserId = playerTwo,
                SeatIndex = 1,
                IsReady = true,
                JoinedAt = now
            });

        var match = new GameMatch
        {
            Id = Guid.CreateVersion7(),
            RoomId = createdRoom.Id,
            GameType = gameType,
            PlayerOneId = playerOne,
            PlayerTwoId = playerTwo,
            Status = MatchStatus.Active,
            CurrentTurnUserId = playerOne,
            MoveCount = 0,
            IsSettled = false,
            StartedAt = now
        };
        db.GameMatches.Add(match);

        var initialFen = string.Empty;
        var whiteMs = 0;
        var blackMs = 0;

        if (gameType == GameType.Chess)
        {
            var tc = ChessTimeControl.Default;
            var chessState = new ChessGameState
            {
                MatchId = match.Id,
                CurrentFen = chessEngine.InitialFen,
                WhiteTimeRemainingMs = tc.InitialMs,
                BlackTimeRemainingMs = tc.InitialMs,
                LastMoveAt = now,
                DrawOfferedByUserId = null,
                IsCheck = false
            };
            db.ChessGameStates.Add(chessState);
            initialFen = chessState.CurrentFen;
            whiteMs = chessState.WhiteTimeRemainingMs;
            blackMs = chessState.BlackTimeRemainingMs;
        }
        else
        {
            var initialDomino = dominoEngine.CreateInitialState(match.Id, playerOne, playerTwo, Random.Shared);
            db.DominoGameStates.Add(DominoStateMapper.ToEntity(initialDomino));
        }

        await db.SaveChangesAsync(ct);
        // Room/participants/match must exist before pointing live connections at the new room
        // (user_connections.active_room_id has an FK to game_rooms).
        await db.SetActiveRoomAsync([playerOne, playerTwo], createdRoom.Id, ct);
        await tx.CommitAsync(ct);

        // Post-commit real-time events only.
        await notifier.NotifyUserAsync(playerOne, "matchFound",
            new MatchFoundEvent(createdRoom.Id, match.Id, (short)gameType, playerTwo), ct);
        await notifier.NotifyUserAsync(playerTwo, "matchFound",
            new MatchFoundEvent(createdRoom.Id, match.Id, (short)gameType, playerOne), ct);

        await notifier.NotifyMatchAsync(match.Id, "matchStarted",
            new MatchStartedEvent(match.Id, playerOne, playerTwo, initialFen, whiteMs, blackMs), ct);

        return new GamingOutcome<MatchmakingStatusResponse>(
            StatusCodes.Status200OK,
            new MatchmakingStatusResponse(
                InQueue: false,
                Matched: true,
                GameType: (short)gameType,
                JoinedAt: null,
                QueuePosition: null,
                RoomId: createdRoom.Id,
                MatchId: match.Id));
    }

    private int EloWindowFor(DateTime joinedAt, DateTime now) =>
        MatchmakingEloWindow.For(
            joinedAt,
            now,
            _options.MatchmakingBaseEloWindow,
            _options.MatchmakingEloWindowStep,
            _options.MatchmakingEloWindowStepSeconds,
            _options.MatchmakingMaxEloWindow);

    public async Task<GamingOutcome<bool>> LeaveAsync(Guid callerId, CancellationToken ct)
    {
        var entry = await db.MatchmakingQueue
            .SingleOrDefaultAsync(q => q.UserId == callerId, ct);

        if (entry is null)
            return new GamingOutcome<bool>(StatusCodes.Status204NoContent, true);

        db.MatchmakingQueue.Remove(entry);
        await db.SaveChangesAsync(ct);
        return new GamingOutcome<bool>(StatusCodes.Status204NoContent, true);
    }

    public async Task<GamingOutcome<MatchmakingStatusResponse>> GetStatusAsync(Guid callerId, CancellationToken ct)
    {
        var entry = await db.MatchmakingQueue.AsNoTracking()
            .SingleOrDefaultAsync(q => q.UserId == callerId, ct);

        if (entry is not null)
        {
            var position = await db.MatchmakingQueue.AsNoTracking()
                .CountAsync(q => q.GameType == entry.GameType && q.JoinedAt <= entry.JoinedAt, ct);

            return new GamingOutcome<MatchmakingStatusResponse>(
                StatusCodes.Status200OK,
                new MatchmakingStatusResponse(
                    InQueue: true,
                    Matched: false,
                    GameType: (short)entry.GameType,
                    JoinedAt: entry.JoinedAt,
                    QueuePosition: Math.Max(1, position),
                    RoomId: null,
                    MatchId: null));
        }

        // Check if the user was recently matched into an active matchmaking room/match.
        var activeMatchmakingMatch = await (
            from m in db.GameMatches.AsNoTracking()
            join r in db.GameRooms.AsNoTracking() on m.RoomId equals r.Id
            where m.Status == MatchStatus.Active
                  && r.Visibility == RoomVisibility.Matchmaking
                  && (m.PlayerOneId == callerId || m.PlayerTwoId == callerId)
            orderby m.StartedAt descending
            select new { m.Id, m.RoomId, m.GameType })
            .FirstOrDefaultAsync(ct);

        if (activeMatchmakingMatch is not null)
        {
            return new GamingOutcome<MatchmakingStatusResponse>(
                StatusCodes.Status200OK,
                new MatchmakingStatusResponse(
                    InQueue: false,
                    Matched: true,
                    GameType: (short)activeMatchmakingMatch.GameType,
                    JoinedAt: null,
                    QueuePosition: null,
                    RoomId: activeMatchmakingMatch.RoomId,
                    MatchId: activeMatchmakingMatch.Id));
        }

        return new GamingOutcome<MatchmakingStatusResponse>(
            StatusCodes.Status200OK,
            new MatchmakingStatusResponse(
                InQueue: false,
                Matched: false,
                GameType: null,
                JoinedAt: null,
                QueuePosition: null,
                RoomId: null,
                MatchId: null));
    }
}