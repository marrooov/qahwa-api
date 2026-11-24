using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Api.Infrastructure.Realtime;

/// <summary>
/// SignalR foundation hub at /hubs/qahwa. Business events (messages, presence, game state)
/// are added by their owning modules later — this establishes transport, auth, and
/// connection lifecycle only (WS5).
/// </summary>
[Authorize]
public sealed class QahwaHub : Hub
{
    private readonly ILogger<QahwaHub> _logger;
    private readonly QahwaDbContext _db;
    private readonly IClock _clock;

    public QahwaHub(ILogger<QahwaHub> logger, QahwaDbContext db, IClock clock) => (_logger, _db, _clock) = (logger, db, clock);

    public override async Task OnConnectedAsync()
    {
        if (!TryIdentity(out var userId, out var sessionId) || !await _db.UserSessions.AnyAsync(s => s.Id == sessionId && s.UserId == userId && !s.IsRevoked, Context.ConnectionAborted))
        {
            Context.Abort();
            return;
        }
        var now = _clock.UtcNow.UtcDateTime;
        _db.UserConnections.Add(new UserConnection { ConnectionId = Context.ConnectionId, UserId = userId, SessionId = sessionId, ConnectedAt = now });
        var presence = await _db.UserPresence.SingleAsync(p => p.UserId == userId, Context.ConnectionAborted);
        if (presence.PresenceStatus == PresenceStatus.Offline) { presence.PresenceStatus = PresenceStatus.Online; presence.UpdatedAt = now; }
        await _db.SaveChangesAsync(Context.ConnectionAborted);
        _logger.LogDebug("Connection {ConnectionId} connected for user {UserId}",
            Context.ConnectionId, Context.UserIdentifier);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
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

    /// <summary>Round-trip ping; verifies the authenticated pipe end-to-end.</summary>
    public Task<string> Ping() => Task.FromResult("pong");

    private bool TryIdentity(out Guid userId, out Guid sessionId)
    {
        userId = Guid.Empty;
        sessionId = Guid.Empty;
        return Guid.TryParse(Context.User?.FindFirst("sub")?.Value, out userId)
            && Guid.TryParse(Context.User?.FindFirst("sid")?.Value, out sessionId);
    }
}
