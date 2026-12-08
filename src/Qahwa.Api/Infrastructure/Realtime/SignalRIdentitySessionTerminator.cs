using Microsoft.AspNetCore.SignalR;
using Qahwa.Modules.Identity;

namespace Qahwa.Api.Infrastructure.Realtime;

/// <summary>
/// Aborts the live SignalR transports of revoked sessions. Notifies each connection with
/// <c>sessionRevoked</c> first, then calls <see cref="HubCallerContext.Abort"/> so the socket
/// closes and the hub's OnDisconnectedAsync clears presence.
/// </summary>
public sealed class SignalRIdentitySessionTerminator(
    IHubContext<QahwaHub> hubContext,
    HubConnectionRegistry registry,
    ILogger<SignalRIdentitySessionTerminator> logger) : IIdentitySessionTerminator
{
    public async Task TerminateAllAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var contexts = registry.ForUser(userId);
        await NotifyGroupAsync(userId, cancellationToken);
        AbortAll(contexts, userId);
    }

    public async Task TerminateSessionsAsync(
        Guid userId,
        IReadOnlyCollection<Guid> sessionIds,
        CancellationToken cancellationToken = default)
    {
        if (sessionIds.Count == 0) return;

        var connections = registry.ForSessions(userId, sessionIds);
        foreach (var (connectionId, _) in connections)
        {
            try
            {
                await hubContext.Clients.Client(connectionId)
                    .SendAsync("sessionRevoked", new { reason = "session_revoked" }, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Failed to notify connection {ConnectionId} of session revocation.", connectionId);
            }
        }

        AbortAll(connections.Select(c => c.Context), userId);
    }

    private async Task NotifyGroupAsync(Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            await hubContext.Clients.Group($"user:{userId:D}")
                .SendAsync("sessionRevoked", new { reason = "session_revoked" }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to notify user {UserId} group of session revocation.", userId);
        }
    }

    private void AbortAll(IEnumerable<HubCallerContext> contexts, Guid userId)
    {
        foreach (var context in contexts)
        {
            try
            {
                context.Abort();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to abort a connection for user {UserId}.", userId);
            }
        }
    }
}
