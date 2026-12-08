using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace Qahwa.Api.Infrastructure.Realtime;

/// <summary>
/// Registry of live <see cref="HubCallerContext"/> instances keyed by connection id. Populated by
/// <see cref="QahwaHub"/> on connect; lets the composition root abort a user's transports when
/// their sessions are revoked (password reset / change). SignalR itself has no server-side
/// "disconnect user" API, so the hub keeps the abort handles here.
/// </summary>
public sealed class HubConnectionRegistry
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public void Register(string connectionId, Guid userId, Guid? sessionId, HubCallerContext context) =>
        _entries[connectionId] = new Entry(connectionId, userId, sessionId, context);

    public void Unregister(string connectionId) => _entries.TryRemove(connectionId, out _);

    public IReadOnlyList<HubCallerContext> ForUser(Guid userId) =>
        _entries.Values.Where(e => e.UserId == userId).Select(e => e.Context).ToList();

    public IReadOnlyList<(string ConnectionId, HubCallerContext Context)> ForSessions(
        Guid userId, IReadOnlyCollection<Guid> sessionIds) =>
        _entries.Values
            .Where(e => e.UserId == userId && e.SessionId is { } sid && sessionIds.Contains(sid))
            .Select(e => (e.ConnectionId, e.Context))
            .ToList();

    private sealed record Entry(string ConnectionId, Guid UserId, Guid? SessionId, HubCallerContext Context);
}
