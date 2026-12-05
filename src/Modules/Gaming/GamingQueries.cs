using Microsoft.EntityFrameworkCore;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Shared Gaming persistence primitives. Every mutating operation locks its aggregate row
/// (<c>FOR UPDATE</c>) inside the transaction before reading state, per spec rule #3.
/// </summary>
internal static class GamingQueries
{
    /// <summary>Single Active Room/Match invariant: open/waiting rooms plus in-progress matches.</summary>
    public static async Task<bool> HasActiveParticipationAsync(
        this QahwaDbContext db,
        Guid userId,
        CancellationToken ct,
        Guid? excludeRoomId = null)
    {
        var inRoom = await db.RoomParticipants.AsNoTracking()
            .Where(p => p.UserId == userId)
            .Join(
                db.GameRooms.AsNoTracking().Where(r => r.Status == RoomStatus.Waiting || r.Status == RoomStatus.Ready),
                p => p.RoomId,
                r => r.Id,
                (p, r) => new { r.Id })
            .AnyAsync(x => excludeRoomId == null || x.Id != excludeRoomId, ct);

        if (inRoom) return true;

        return await db.GameMatches.AsNoTracking()
            .AnyAsync(m => m.Status == MatchStatus.Active && (m.PlayerOneId == userId || m.PlayerTwoId == userId), ct);
    }

    public static Task<bool> IsBlockedBetweenAsync(
        this QahwaDbContext db,
        Guid a,
        Guid b,
        CancellationToken ct) =>
        db.BlockedUsers.AsNoTracking().AnyAsync(
            x => (x.BlockerId == a && x.BlockedId == b) || (x.BlockerId == b && x.BlockedId == a),
            ct);

    /// <summary>Invariant #11: every active connection of the player points at the active room.</summary>
    public static Task SetActiveRoomAsync(
        this QahwaDbContext db,
        IEnumerable<Guid> userIds,
        Guid? roomId,
        CancellationToken ct)
    {
        var ids = userIds.Distinct().ToArray();
        return db.UserConnections
            .Where(c => ids.Contains(c.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ActiveRoomId, roomId), ct);
    }

    public static Task ClearActiveRoomAsync(
        this QahwaDbContext db,
        IEnumerable<Guid> userIds,
        Guid roomId,
        CancellationToken ct)
    {
        var ids = userIds.Distinct().ToArray();
        return db.UserConnections
            .Where(c => ids.Contains(c.UserId) && c.ActiveRoomId == roomId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ActiveRoomId, (Guid?)null), ct);
    }

    public static string GenerateRoomCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> buffer = stackalloc char[6];
        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = alphabet[Random.Shared.Next(alphabet.Length)];
        return new string(buffer);
    }

    public static bool IsUniqueViolation(Exception exception, string? constraintName = null)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.GetType().GetProperty("SqlState")?.GetValue(current) as string != "23505")
                continue;

            if (constraintName is null) return true;

            var name = current.GetType().GetProperty("ConstraintName")?.GetValue(current) as string;
            if (string.Equals(name, constraintName, StringComparison.Ordinal)) return true;
        }

        return false;
    }
}
