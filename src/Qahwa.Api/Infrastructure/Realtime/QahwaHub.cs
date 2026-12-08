using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Api.Infrastructure.Realtime;

/// <summary>
/// SignalR hub at /hubs/qahwa. Game mutations stay on HTTP POST endpoints; the hub only
/// validates and adds connections to server-controlled groups:
/// <c>user:{id}</c>, <c>room:{id}</c> and <c>match:{id}</c>. Arbitrary group names are
/// impossible because every method takes a Guid that is checked against PostgreSQL.
/// </summary>
[Authorize]
public sealed class QahwaHub : Hub
{
    private readonly ILogger<QahwaHub> _logger;
    private readonly QahwaDbContext _db;
    private readonly IClock _clock;
    private readonly HubConnectionRegistry _registry;

    public QahwaHub(ILogger<QahwaHub> logger, QahwaDbContext db, IClock clock, HubConnectionRegistry registry) =>
        (_logger, _db, _clock, _registry) = (logger, db, clock, registry);

    public override async Task OnConnectedAsync()
    {
        if (!TryIdentity(out var userId, out var sessionId) || !await _db.UserSessions.AnyAsync(s => s.Id == sessionId && s.UserId == userId && !s.IsRevoked, Context.ConnectionAborted))
        {
            Context.Abort();
            return;
        }
        var now = _clock.UtcNow.UtcDateTime;

        // Reconnect policy: re-derive the active room/match from PostgreSQL (never from the
        // client) so SIGKILL/relaunch resumes the same presence link. Disconnect alone never
        // forfeits — the authoritative chess clock is the backstop.
        var activeRoomId = await _db.RoomParticipants.AsNoTracking()
            .Where(p => p.UserId == userId)
            .Join(_db.GameRooms.AsNoTracking().Where(r => r.Status == RoomStatus.Waiting
                || r.Status == RoomStatus.Ready
                || r.Status == RoomStatus.InProgress),
                p => p.RoomId, r => r.Id, (p, r) => (Guid?)r.Id)
            .FirstOrDefaultAsync(Context.ConnectionAborted);

        var activeMatchId = activeRoomId is null
            ? await _db.GameMatches.AsNoTracking()
                .Where(m => m.Status == MatchStatus.Active && (m.PlayerOneId == userId || m.PlayerTwoId == userId))
                .Select(m => (Guid?)m.Id)
                .FirstOrDefaultAsync(Context.ConnectionAborted)
            : null;

        if (activeRoomId is null && activeMatchId is not null)
        {
            activeRoomId = await _db.GameMatches.AsNoTracking()
                .Where(m => m.Id == activeMatchId)
                .Select(m => (Guid?)m.RoomId)
                .FirstOrDefaultAsync(Context.ConnectionAborted);
        }

        _db.UserConnections.Add(new UserConnection
        {
            ConnectionId = Context.ConnectionId,
            UserId = userId,
            SessionId = sessionId,
            ActiveRoomId = activeRoomId,
            ConnectedAt = now,
        });

        var presence = await _db.UserPresence.SingleAsync(p => p.UserId == userId, Context.ConnectionAborted);
        if (presence.PresenceStatus == PresenceStatus.Offline)
        {
            presence.PresenceStatus = PresenceStatus.Online;
            presence.UpdatedAt = now;
        }
        await _db.SaveChangesAsync(Context.ConnectionAborted);

        await Groups.AddToGroupAsync(Context.ConnectionId, $"user:{userId:D}", Context.ConnectionAborted);
        if (activeRoomId is not null)
            await Groups.AddToGroupAsync(Context.ConnectionId, $"room:{activeRoomId:D}", Context.ConnectionAborted);
        if (activeMatchId is not null)
            await Groups.AddToGroupAsync(Context.ConnectionId, $"match:{activeMatchId:D}", Context.ConnectionAborted);

        // Keep the abort handle so a password reset/change can close this transport server-side.
        _registry.Register(Context.ConnectionId, userId, sessionId, Context);

        _logger.LogDebug("Connection {ConnectionId} connected for user {UserId}", Context.ConnectionId, userId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _registry.Unregister(Context.ConnectionId);

        if (TryIdentity(out var userId, out _))
        {
            var connection = await _db.UserConnections.SingleOrDefaultAsync(c => c.ConnectionId == Context.ConnectionId, Context.ConnectionAborted);
            if (connection is not null) _db.UserConnections.Remove(connection);
            var hasConnections = await _db.UserConnections.AnyAsync(c => c.UserId == userId && c.ConnectionId != Context.ConnectionId, Context.ConnectionAborted);
            if (!hasConnections)
            {
                var presence = await _db.UserPresence.SingleAsync(p => p.UserId == userId, Context.ConnectionAborted);
                var now = _clock.UtcNow.UtcDateTime;
                presence.PresenceStatus = PresenceStatus.Offline;
                presence.LastSeenAt = now;
                presence.UpdatedAt = now;
            }
            await _db.SaveChangesAsync(Context.ConnectionAborted);
        }
        if (exception is not null)
        {
            _logger.LogDebug("Connection {ConnectionId} disconnected with error: {Message}",
                Context.ConnectionId, exception.Message);
        }
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>Joins <c>room:{roomId}</c> only if the caller is a current participant.</summary>
    public async Task JoinRoom(Guid roomId)
    {
        var userId = RequireUserId();
        var isParticipant = await _db.RoomParticipants.AsNoTracking()
            .AnyAsync(p => p.RoomId == roomId && p.UserId == userId, Context.ConnectionAborted);

        if (!isParticipant)
        {
            _logger.LogWarning("Rejected hub JoinRoom for non-participant {UserId} on room {RoomId}", userId, roomId);
            throw new HubException("You are not a participant of this room.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, $"room:{roomId:D}", Context.ConnectionAborted);
    }

    /// <summary>Joins <c>match:{matchId}</c> only if the caller is one of the two players.</summary>
    public async Task JoinMatch(Guid matchId)
    {
        var userId = RequireUserId();
        var isParticipant = await _db.GameMatches.AsNoTracking()
            .AnyAsync(m => m.Id == matchId && (m.PlayerOneId == userId || m.PlayerTwoId == userId), Context.ConnectionAborted);

        if (!isParticipant)
        {
            _logger.LogWarning("Rejected hub JoinMatch for non-participant {UserId} on match {MatchId}", userId, matchId);
            throw new HubException("You are not a participant of this match.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, $"match:{matchId:D}", Context.ConnectionAborted);
    }

    /// <summary>Round-trip ping; verifies the authenticated pipe end-to-end.</summary>
    public Task<string> Ping() => Task.FromResult("pong");

    private Guid RequireUserId() =>
        TryIdentity(out var userId, out _) ? userId : throw new HubException("Unauthenticated connection.");

    private bool TryIdentity(out Guid userId, out Guid sessionId)
    {
        userId = Guid.Empty;
        sessionId = Guid.Empty;
        var sub = Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? Context.User?.FindFirst("sub")?.Value;
        return Guid.TryParse(sub, out userId)
            && Guid.TryParse(Context.User?.FindFirst("sid")?.Value, out sessionId);
    }
}
