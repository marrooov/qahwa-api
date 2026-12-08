using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Qahwa.BuildingBlocks.DomainEvents;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.Modules.Gaming.Chess;
using Qahwa.Modules.Gaming.Domino;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Room lifecycle: create, join (code or id), ready, leave, delete and start.
///
/// Documented rules:
/// <list type="bullet">
///   <item>Waiting rooms expire after <see cref="GamingOptions.RoomTtlMinutes"/> (default 30 min).</item>
///   <item>If the host leaves a waiting room, host transfers to the remaining participant;
///         when nobody remains the room is marked <c>Expired (4)</c>.</item>
///   <item>Host deletion is allowed for any non-InProgress room and deletes the room
///         (participants cascade). In-progress rooms cannot be left or deleted.</item>
///   <item>Any non-participant addressing a room by id receives <c>404</c> (no existence leak).</item>
/// </list>
/// </summary>
internal sealed class RoomService(
    QahwaDbContext db,
    IClock clock,
    IChessEngine chessEngine,
    IDominoEngine dominoEngine,
    IGamingRealtimeNotifier notifier,
    IDomainEventPublisher domainEvents,
    IOptions<GamingOptions> options)
{
    private const int MaxRoomCodeAttempts = 8;
    private const int MinDominoTurnTimeoutMs = 10_000;
    private const int MaxDominoTurnTimeoutMs = 3_600_000;
    private const int DefaultDominoTurnTimeoutMs = 60_000;

    private readonly GamingOptions _options = options.Value;

    public async Task<GamingOutcome<RoomDto>> CreateRoomAsync(
        Guid callerId,
        CreateRoomRequest request,
        CancellationToken ct)
    {
        if (request.GameType is not ((int)GameType.Chess or (int)GameType.Domino))
            return GamingOutcome<RoomDto>.Fail(
                StatusCodes.Status400BadRequest,
                "INVALID_GAME_TYPE",
                "Bad Request",
                "GameType must be 1 (Chess) or 2 (Domino).");

        if (request.Visibility is not ((int)RoomVisibility.Private or (int)RoomVisibility.Public))
            return GamingOutcome<RoomDto>.Fail(
                StatusCodes.Status400BadRequest,
                "INVALID_VISIBILITY",
                "Bad Request",
                "Visibility must be 0 (Private) or 1 (Public).");

        var settingsOutcome = ValidateAndNormalizeSettings((GameType)request.GameType, request.Settings);
        if (settingsOutcome.Error is not null)
            return settingsOutcome.Error;

        if (await db.HasActiveParticipationAsync(callerId, ct))
            return GamingOutcome<RoomDto>.Fail(
                StatusCodes.Status409Conflict,
                "ALREADY_IN_ROOM",
                "Conflict",
                "You are already in a waiting room or an in-progress match.");

        var now = clock.UtcNow.UtcDateTime;

        for (var attempt = 0; attempt < MaxRoomCodeAttempts; attempt++)
        {
            var room = new GameRoom
            {
                Id = Guid.CreateVersion7(),
                RoomCode = GamingQueries.GenerateRoomCode(),
                GameType = (GameType)request.GameType,
                Visibility = (RoomVisibility)request.Visibility,
                Status = RoomStatus.Waiting,
                HostUserId = callerId,
                MaxPlayers = 2,
                Settings = settingsOutcome.NormalizedJson!,
                ExpiresAt = now.AddMinutes(Math.Clamp(_options.RoomTtlMinutes, 1, 24 * 60)),
                CreatedAt = now,
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.GameRooms.Add(room);
            db.RoomParticipants.Add(new RoomParticipant
            {
                RoomId = room.Id,
                UserId = callerId,
                SeatIndex = 0,
                IsReady = false,
                JoinedAt = now,
            });

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch (DbUpdateException ex) when (GamingQueries.IsUniqueViolation(ex, "uq_game_rooms_room_code"))
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                continue;
            }

            var dto = await LoadRoomDtoAsync(room.Id, includeCode: true, ct);
            return new GamingOutcome<RoomDto>(StatusCodes.Status201Created, dto);
        }

        return GamingOutcome<RoomDto>.Fail(
            StatusCodes.Status503ServiceUnavailable,
            "ROOM_CODE_UNAVAILABLE",
            "Service Unavailable",
            "Could not allocate a unique room code; try again.");
    }

    /// <summary>Public waiting rooms. Pure read: no UPDATE is executed here.</summary>
    public async Task<IReadOnlyList<RoomDto>> ListPublicRoomsAsync(
        Guid callerId,
        int? gameType,
        int? limit,
        int? offset,
        CancellationToken ct)
    {
        var now = clock.UtcNow.UtcDateTime;
        var pageSize = Math.Clamp(limit ?? 20, 1, 50);
        var skip = Math.Max(0, offset ?? 0);

        var blocked = await db.BlockedUsers.AsNoTracking()
            .Where(b => b.BlockerId == callerId || b.BlockedId == callerId)
            .Select(b => b.BlockerId == callerId ? b.BlockedId : b.BlockerId)
            .Distinct()
            .ToListAsync(ct);

        var query = db.GameRooms.AsNoTracking()
            .Where(r => r.Visibility == RoomVisibility.Public
                        && r.Status == RoomStatus.Waiting
                        && r.ExpiresAt > now
                        && !blocked.Contains(r.HostUserId)
                        && !db.RoomParticipants.Any(p => p.RoomId == r.Id && blocked.Contains(p.UserId)));

        if (gameType is 1 or 2)
            query = query.Where(r => r.GameType == (GameType)gameType);

        var rooms = await query
            .OrderByDescending(r => r.CreatedAt)
            .Skip(skip)
            .Take(pageSize)
            .ToListAsync(ct);

        if (rooms.Count == 0) return [];

        var roomIds = rooms.Select(r => r.Id).ToList();
        var participants = await LoadParticipantsAsync(roomIds, ct);

        return rooms.Select(r => ToDto(
            r,
            roomCode: null,
            participants.TryGetValue(r.Id, out var list) ? list : [],
            matchId: null)).ToList();
    }

    public async Task<GamingOutcome<RoomDto>> GetRoomAsync(Guid callerId, Guid roomId, CancellationToken ct)
    {
        var isParticipant = await db.RoomParticipants.AsNoTracking()
            .AnyAsync(p => p.RoomId == roomId && p.UserId == callerId, ct);

        if (!isParticipant)
            return NotFound();

        var dto = await LoadRoomDtoAsync(roomId, includeCode: true, ct);
        return dto is null ? NotFound() : new GamingOutcome<RoomDto>(StatusCodes.Status200OK, dto);
    }

    public async Task<GamingOutcome<RoomDto>> JoinByCodeAsync(
        Guid callerId,
        string roomCode,
        CancellationToken ct)
    {
        var code = roomCode.Trim().ToUpperInvariant();
        var roomId = await db.GameRooms.AsNoTracking()
            .Where(r => r.RoomCode == code)
            .Select(r => (Guid?)r.Id)
            .SingleOrDefaultAsync(ct);

        return roomId is null ? NotFound() : await JoinCoreAsync(callerId, roomId.Value, requirePublic: false, ct);
    }

    public Task<GamingOutcome<RoomDto>> JoinByIdAsync(Guid callerId, Guid roomId, CancellationToken ct) =>
        JoinCoreAsync(callerId, roomId, requirePublic: true, ct);

    /// <summary>
    /// Phase 9 WS1: invite a user to a private/public waiting room. No row is written here — the
    /// invitation is delivered through <see cref="RoomInvitedDomainEvent"/> post-commit and
    /// materialized by the Notifications module. Returns 202 Accepted.
    /// </summary>
    public async Task<GamingOutcome<bool>> InviteAsync(
        Guid callerId,
        Guid roomId,
        string username,
        CancellationToken ct)
    {
        var normalized = username.Trim().ToLowerInvariant();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var room = await LockRoomAsync(roomId, ct);
        if (room is null) return RoomNotFound<bool>();

        var participants = await db.RoomParticipants.AsNoTracking()
            .Where(p => p.RoomId == roomId)
            .Select(p => p.UserId)
            .ToListAsync(ct);

        if (!participants.Contains(callerId)) return RoomNotFound<bool>();

        if (room.Status is not (RoomStatus.Waiting or RoomStatus.Ready))
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status409Conflict, "ROOM_NOT_JOINABLE", "Conflict", "The room is no longer waiting.");

        if (room.Visibility == RoomVisibility.Matchmaking)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status409Conflict, "ROOM_NOT_INVITABLE", "Conflict", "Matchmaking rooms cannot be invited to.");

        var invitee = await db.Users.AsNoTracking()
            .Where(u => u.NormalizedUsername == normalized)
            .Select(u => new { u.Id })
            .SingleOrDefaultAsync(ct);

        if (invitee is null)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status404NotFound, "USER_NOT_FOUND", "Not Found", "The invited user was not found.");

        if (invitee.Id == callerId)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status400BadRequest, "CANNOT_INVITE_SELF", "Bad Request", "You cannot invite yourself.");

        var blocked = await db.BlockedUsers.AsNoTracking().AnyAsync(
            b => (b.BlockerId == callerId && b.BlockedId == invitee.Id)
              || (b.BlockerId == invitee.Id && b.BlockedId == callerId), ct);

        if (blocked)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status409Conflict, "INVITE_BLOCKED", "Conflict", "An invitation cannot be sent while a block exists.");

        if (participants.Contains(invitee.Id))
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status409Conflict, "ALREADY_IN_ROOM", "Conflict", "The invited user is already in this room.");

        if (participants.Count >= room.MaxPlayers)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status409Conflict, "ROOM_FULL", "Conflict", "The room is already full.");

        await tx.CommitAsync(ct);

        await domainEvents.PublishAsync(new RoomInvitedDomainEvent(
            room.Id, callerId, invitee.Id, room.RoomCode, (short)room.GameType, clock.UtcNow), ct);

        return new GamingOutcome<bool>(StatusCodes.Status202Accepted, true);
    }

    public async Task<GamingOutcome<RoomDto>> SetReadyAsync(
        Guid callerId,
        Guid roomId,
        bool? ready,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var room = await LockRoomAsync(roomId, ct);
        if (room is null)
            return NotFound();

        var participant = await db.RoomParticipants
            .SingleOrDefaultAsync(p => p.RoomId == roomId && p.UserId == callerId, ct);

        if (participant is null)
            return NotFound();

        if (room.Status is not (RoomStatus.Waiting or RoomStatus.Ready))
            return GamingOutcome<RoomDto>.Fail(
                StatusCodes.Status409Conflict,
                "ROOM_NOT_JOINABLE",
                "Conflict",
                "The room is no longer waiting.");

        participant.IsReady = ready ?? !participant.IsReady;

        var participants = await db.RoomParticipants
            .Where(p => p.RoomId == roomId)
            .ToListAsync(ct);

        room.Status = participants.Count == room.MaxPlayers && participants.All(p => p.IsReady)
            ? RoomStatus.Ready
            : RoomStatus.Waiting;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var dto = await LoadRoomDtoAsync(roomId, includeCode: true, ct);
        await BroadcastRoomAsync(room, participants.Select(p => p.UserId).ToList(), ct);
        return new GamingOutcome<RoomDto>(StatusCodes.Status200OK, dto);
    }

    public async Task<GamingOutcome<RoomDto>> LeaveAsync(Guid callerId, Guid roomId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var room = await LockRoomAsync(roomId, ct);
        if (room is null)
            return NotFound();

        var participant = await db.RoomParticipants
            .SingleOrDefaultAsync(p => p.RoomId == roomId && p.UserId == callerId, ct);

        if (participant is null)
            return NotFound();

        if (room.Status == RoomStatus.InProgress)
            return GamingOutcome<RoomDto>.Fail(
                StatusCodes.Status409Conflict,
                "ROOM_IN_PROGRESS",
                "Conflict",
                "You cannot leave a room while its match is in progress.");

        db.RoomParticipants.Remove(participant);

        var remaining = await db.RoomParticipants
            .Where(p => p.RoomId == roomId && p.UserId != callerId)
            .OrderBy(p => p.SeatIndex)
            .ToListAsync(ct);

        if (remaining.Count == 0)
        {
            room.Status = RoomStatus.Expired;
        }
        else
        {
            if (room.HostUserId == callerId)
                room.HostUserId = remaining[0].UserId;

            if (room.Status == RoomStatus.Ready)
                room.Status = RoomStatus.Waiting;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await notifier.NotifyRoomAsync(roomId, "roomStateUpdated", new RoomStateUpdatedEvent(
            roomId,
            (short)room.Status,
            null,
            remaining.Select(p => p.UserId).Append(callerId).ToList()), ct);

        return new GamingOutcome<RoomDto>(StatusCodes.Status204NoContent);
    }

    public async Task<GamingOutcome<bool>> DeleteAsync(Guid callerId, Guid roomId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var room = await LockRoomAsync(roomId, ct);
        if (room is null)
            return GamingOutcome<bool>.Fail(StatusCodes.Status404NotFound, "ROOM_NOT_FOUND", "Not Found", "Room was not found.");

        var participants = await db.RoomParticipants
            .Where(p => p.RoomId == roomId)
            .Select(p => p.UserId)
            .ToListAsync(ct);

        if (!participants.Contains(callerId))
            return GamingOutcome<bool>.Fail(StatusCodes.Status404NotFound, "ROOM_NOT_FOUND", "Not Found", "Room was not found.");

        if (room.HostUserId != callerId)
            return GamingOutcome<bool>.Fail(StatusCodes.Status403Forbidden, "HOST_ONLY", "Forbidden", "Only the host can delete a room.");

        if (room.Status == RoomStatus.InProgress)
            return GamingOutcome<bool>.Fail(
                StatusCodes.Status409Conflict,
                "ROOM_IN_PROGRESS",
                "Conflict",
                "An in-progress room cannot be deleted.");

        db.GameRooms.Remove(room);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await notifier.NotifyRoomAsync(roomId, "roomStateUpdated", new RoomStateUpdatedEvent(
            roomId, (short)RoomStatus.Expired, null, participants), ct);

        return new GamingOutcome<bool>(StatusCodes.Status204NoContent, true);
    }

    /// <summary>
    /// Atomically starts a match for Chess or Domino:
    /// game_matches + (chess_game_states | domino_game_states) + room status + active_room_id.
    /// </summary>
    public async Task<GamingOutcome<MatchDto>> StartAsync(Guid callerId, Guid roomId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var room = await LockRoomAsync(roomId, ct);
        if (room is null)
            return GamingOutcome<MatchDto>.Fail(StatusCodes.Status404NotFound, "ROOM_NOT_FOUND", "Not Found", "Room was not found.");

        var participants = await db.RoomParticipants
            .Where(p => p.RoomId == roomId)
            .OrderBy(p => p.SeatIndex)
            .ToListAsync(ct);

        if (!participants.Any(p => p.UserId == callerId))
            return GamingOutcome<MatchDto>.Fail(StatusCodes.Status404NotFound, "ROOM_NOT_FOUND", "Not Found", "Room was not found.");

        if (room.HostUserId != callerId)
            return GamingOutcome<MatchDto>.Fail(StatusCodes.Status403Forbidden, "HOST_ONLY", "Forbidden", "Only the host can start the match.");

        if (room.Status is not (RoomStatus.Waiting or RoomStatus.Ready))
            return GamingOutcome<MatchDto>.Fail(StatusCodes.Status409Conflict, "ROOM_NOT_JOINABLE", "Conflict", "The room cannot be started.");

        if (participants.Count != 2 || !participants.All(p => p.IsReady))
            return GamingOutcome<MatchDto>.Fail(
                StatusCodes.Status409Conflict,
                "START_PRECONDITIONS",
                "Conflict",
                "Starting requires exactly two participants who are both ready.");

        var now = clock.UtcNow.UtcDateTime;
        var playerOne = participants[0].UserId;
        var playerTwo = participants[1].UserId;

        var match = new GameMatch
        {
            Id = Guid.CreateVersion7(),
            RoomId = roomId,
            GameType = room.GameType,
            PlayerOneId = playerOne,
            PlayerTwoId = playerTwo,
            Status = MatchStatus.Active,
            CurrentTurnUserId = playerOne,
            MoveCount = 0,
            IsSettled = false,
            StartedAt = now,
        };

        db.GameMatches.Add(match);

        var initialFen = string.Empty;
        var whiteMs = 0;
        var blackMs = 0;

        if (room.GameType == GameType.Chess)
        {
            var timeControl = GamingDtoProjections.TimeControlFor(room);
            var chessState = new ChessGameState
            {
                MatchId = match.Id,
                CurrentFen = chessEngine.InitialFen,
                WhiteTimeRemainingMs = timeControl.InitialMs,
                BlackTimeRemainingMs = timeControl.InitialMs,
                LastMoveAt = now,
                DrawOfferedByUserId = null,
                IsCheck = false,
            };

            db.ChessGameStates.Add(chessState);
            initialFen = chessState.CurrentFen;
            whiteMs = chessState.WhiteTimeRemainingMs;
            blackMs = chessState.BlackTimeRemainingMs;
        }
        else if (room.GameType == GameType.Domino)
        {
            var initialDomino = dominoEngine.CreateInitialState(match.Id, playerOne, playerTwo, Random.Shared);
            var dominoEntity = DominoStateMapper.ToEntity(initialDomino);
            db.DominoGameStates.Add(dominoEntity);
        }

        room.Status = RoomStatus.InProgress;

        await db.SetActiveRoomAsync([playerOne, playerTwo], roomId, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var matchDto = await GamingDtoProjections.LoadMatchDtoAsync(db, clock, match.Id, ct)
            ?? throw new InvalidOperationException($"Match {match.Id} disappeared immediately after creation.");

        await notifier.NotifyMatchAsync(match.Id, "matchStarted", new MatchStartedEvent(
            match.Id,
            playerOne,
            playerTwo,
            initialFen,
            whiteMs,
            blackMs), ct);

        await BroadcastRoomAsync(room, [playerOne, playerTwo], ct);

        return new GamingOutcome<MatchDto>(StatusCodes.Status201Created, matchDto);
    }

    private (string? NormalizedJson, GamingOutcome<RoomDto>? Error) ValidateAndNormalizeSettings(
        GameType gameType,
        JsonElement? settings)
    {
        if (gameType == GameType.Chess)
        {
            if (settings is { ValueKind: JsonValueKind.Object } obj)
            {
                if (obj.TryGetProperty("turnTimeoutMs", out _) || obj.TryGetProperty("ruleSet", out _))
                {
                    return (null, GamingOutcome<RoomDto>.Fail(
                        StatusCodes.Status400BadRequest,
                        "SETTINGS_INVALID",
                        "Bad Request",
                        "Domino-specific settings (turnTimeoutMs, ruleSet) are not valid for Chess rooms."));
                }
            }
            else if (settings is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
            {
                return (null, GamingOutcome<RoomDto>.Fail(
                    StatusCodes.Status400BadRequest,
                    "SETTINGS_INVALID",
                    "Bad Request",
                    "Settings must be a JSON object."));
            }

            var timeControl = ChessTimeControl.Parse(settings);
            return (timeControl.ToSettingsJson(), null);
        }

        var ruleSet = "BlockDoubleSix";
        var turnTimeoutMs = DefaultDominoTurnTimeoutMs;

        if (settings is { ValueKind: JsonValueKind.Object } domObj)
        {
            if (domObj.TryGetProperty("timeControl", out _) ||
                domObj.TryGetProperty("initialSeconds", out _) ||
                domObj.TryGetProperty("incrementSeconds", out _))
            {
                return (null, GamingOutcome<RoomDto>.Fail(
                    StatusCodes.Status400BadRequest,
                    "SETTINGS_INVALID",
                    "Bad Request",
                    "Chess timeControl settings are not valid for Domino rooms."));
            }

            if (domObj.TryGetProperty("ruleSet", out var ruleProp) && ruleProp.ValueKind != JsonValueKind.Null)
            {
                if (ruleProp.ValueKind != JsonValueKind.String)
                {
                    return (null, GamingOutcome<RoomDto>.Fail(
                        StatusCodes.Status400BadRequest,
                        "SETTINGS_INVALID",
                        "Bad Request",
                        "ruleSet must be a string."));
                }

                ruleSet = ruleProp.GetString() ?? string.Empty;
                if (!string.Equals(ruleSet, "BlockDoubleSix", StringComparison.Ordinal))
                {
                    return (null, GamingOutcome<RoomDto>.Fail(
                        StatusCodes.Status400BadRequest,
                        "RULE_SET_UNSUPPORTED",
                        "Bad Request",
                        $"Unsupported Domino ruleSet '{ruleSet}'. Supported: BlockDoubleSix."));
                }
            }

            if (domObj.TryGetProperty("turnTimeoutMs", out var timeoutProp) && timeoutProp.ValueKind != JsonValueKind.Null)
            {
                if (timeoutProp.ValueKind != JsonValueKind.Number || !timeoutProp.TryGetInt32(out var parsedTimeout))
                {
                    return (null, GamingOutcome<RoomDto>.Fail(
                        StatusCodes.Status400BadRequest,
                        "SETTINGS_INVALID",
                        "Bad Request",
                        "turnTimeoutMs must be an integer."));
                }

                if (parsedTimeout < MinDominoTurnTimeoutMs || parsedTimeout > MaxDominoTurnTimeoutMs)
                {
                    return (null, GamingOutcome<RoomDto>.Fail(
                        StatusCodes.Status400BadRequest,
                        "SETTINGS_INVALID",
                        "Bad Request",
                        $"turnTimeoutMs must be between {MinDominoTurnTimeoutMs} and {MaxDominoTurnTimeoutMs} ms."));
                }

                turnTimeoutMs = parsedTimeout;
            }
        }
        else if (settings is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            return (null, GamingOutcome<RoomDto>.Fail(
                StatusCodes.Status400BadRequest,
                "SETTINGS_INVALID",
                "Bad Request",
                "Settings must be a JSON object."));
        }

        var normalized = JsonSerializer.Serialize(new
        {
            ruleSet,
            turnTimeoutMs
        });

        return (normalized, null);
    }

    private async Task<GamingOutcome<RoomDto>> JoinCoreAsync(
        Guid callerId,
        Guid roomId,
        bool requirePublic,
        CancellationToken ct)
    {
        var isBlockedOrFull = false;
        var now = clock.UtcNow.UtcDateTime;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var room = await LockRoomAsync(roomId, ct);
        if (room is null)
            return NotFound();

        var participants = await db.RoomParticipants
            .Where(p => p.RoomId == roomId)
            .ToListAsync(ct);

        if (!participants.Any(p => p.UserId == callerId))
        {
            if (requirePublic && room.Visibility != RoomVisibility.Public)
            {
                await tx.RollbackAsync(ct);
                return NotFound();
            }
        }

        if (participants.Any(p => p.UserId == callerId))
        {
            await tx.CommitAsync(ct);
            var existing = await LoadRoomDtoAsync(roomId, includeCode: true, ct);
            return new GamingOutcome<RoomDto>(StatusCodes.Status200OK, existing);
        }

        if (room.Status is not (RoomStatus.Waiting or RoomStatus.Ready))
            return GamingOutcome<RoomDto>.Fail(StatusCodes.Status409Conflict, "ROOM_NOT_JOINABLE", "Conflict", "The room is not open for joining.");

        if (room.ExpiresAt <= now)
            return GamingOutcome<RoomDto>.Fail(StatusCodes.Status409Conflict, "ROOM_EXPIRED", "Conflict", "The room has expired.");

        if (participants.Count >= room.MaxPlayers)
            return GamingOutcome<RoomDto>.Fail(StatusCodes.Status409Conflict, "ROOM_FULL", "Conflict", "The room is full.");

        foreach (var participant in participants)
        {
            if (await db.IsBlockedBetweenAsync(callerId, participant.UserId, ct))
            {
                isBlockedOrFull = true;
                break;
            }
        }

        if (isBlockedOrFull)
            return GamingOutcome<RoomDto>.Fail(StatusCodes.Status409Conflict, "USER_BLOCKED", "Conflict", "A block exists between you and a room participant.");

        if (await db.HasActiveParticipationAsync(callerId, ct, excludeRoomId: roomId))
            return GamingOutcome<RoomDto>.Fail(
                StatusCodes.Status409Conflict,
                "ALREADY_IN_ROOM",
                "Conflict",
                "You are already in another waiting room or match.");

        var takenSeats = participants.Select(p => p.SeatIndex).ToHashSet();
        short seat = 0;
        while (takenSeats.Contains(seat)) seat++;

        db.RoomParticipants.Add(new RoomParticipant
        {
            RoomId = roomId,
            UserId = callerId,
            SeatIndex = seat,
            IsReady = false,
            JoinedAt = now,
        });

        if (room.Status == RoomStatus.Ready)
            room.Status = RoomStatus.Waiting;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var dto = await LoadRoomDtoAsync(roomId, includeCode: true, ct);
        await BroadcastRoomAsync(room, participants.Select(p => p.UserId).Append(callerId).ToList(), ct);
        return new GamingOutcome<RoomDto>(StatusCodes.Status200OK, dto);
    }

    private Task<GameRoom?> LockRoomAsync(Guid roomId, CancellationToken ct) =>
        db.GameRooms
            .FromSqlInterpolated($"SELECT * FROM qahwa.game_rooms WHERE id = {roomId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);

    private async Task BroadcastRoomAsync(GameRoom room, IReadOnlyList<Guid> participantIds, CancellationToken ct)
    {
        Guid? matchId = null;
        if (room.Status == RoomStatus.InProgress)
        {
            matchId = await db.GameMatches.AsNoTracking()
                .Where(m => m.RoomId == room.Id && m.Status == MatchStatus.Active)
                .Select(m => (Guid?)m.Id)
                .FirstOrDefaultAsync(ct);
        }

        await notifier.NotifyRoomAsync(room.Id, "roomStateUpdated",
            new RoomStateUpdatedEvent(room.Id, (short)room.Status, matchId, participantIds), ct);
    }

    private async Task<RoomDto?> LoadRoomDtoAsync(Guid roomId, bool includeCode, CancellationToken ct)
    {
        var room = await db.GameRooms.AsNoTracking().SingleOrDefaultAsync(r => r.Id == roomId, ct);
        if (room is null) return null;

        var participants = await LoadParticipantsAsync([roomId], ct);

        Guid? matchId = await db.GameMatches.AsNoTracking()
            .Where(m => m.RoomId == roomId)
            .OrderByDescending(m => m.StartedAt)
            .Select(m => (Guid?)m.Id)
            .FirstOrDefaultAsync(ct);

        return ToDto(room, includeCode ? room.RoomCode : null,
            participants.TryGetValue(roomId, out var list) ? list : [], matchId);
    }

    private async Task<Dictionary<Guid, List<RoomParticipantDto>>> LoadParticipantsAsync(
        IReadOnlyCollection<Guid> roomIds,
        CancellationToken ct)
    {
        var rows = await (
            from p in db.RoomParticipants.AsNoTracking()
            join u in db.Users.AsNoTracking() on p.UserId equals u.Id
            where roomIds.Contains(p.RoomId)
            orderby p.SeatIndex
            select new
            {
                p.RoomId,
                Dto = new RoomParticipantDto(
                    u.Id, u.Username, u.DisplayName, u.AvatarKey, u.AvatarVersion,
                    p.SeatIndex, p.IsReady, p.JoinedAt)
            })
            .ToListAsync(ct);

        return rows.GroupBy(r => r.RoomId).ToDictionary(g => g.Key, g => g.Select(x => x.Dto).ToList());
    }

    private static RoomDto ToDto(GameRoom room, string? roomCode, IReadOnlyList<RoomParticipantDto> participants, Guid? matchId) =>
        new(room.Id, roomCode, (short)room.GameType, (short)room.Visibility, (short)room.Status,
            room.HostUserId, room.MaxPlayers, room.Settings, room.ExpiresAt, room.CreatedAt, matchId, participants);

    private static GamingOutcome<RoomDto> NotFound() =>
        GamingOutcome<RoomDto>.Fail(StatusCodes.Status404NotFound, "ROOM_NOT_FOUND", "Not Found", "Room was not found.");

    private static GamingOutcome<T> RoomNotFound<T>() =>
        GamingOutcome<T>.Fail(StatusCodes.Status404NotFound, "ROOM_NOT_FOUND", "Not Found", "Room was not found.");
}