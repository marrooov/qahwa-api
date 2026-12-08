using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Qahwa.BuildingBlocks.DomainEvents;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Social;

public sealed record SocialOutcome<T>(int StatusCode, T? Value = default, string? ErrorTitle = null, string? ErrorDetail = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

public sealed class SocialService(QahwaDbContext db, IClock clock, IDomainEventPublisher domainEvents)
{
    public async Task<SocialOutcome<FriendRequestDto>> SendFriendRequestAsync(
        Guid callerId,
        string targetUsername,
        CancellationToken ct)
    {
        var target = await FindUserByUsernameAsync(targetUsername, ct);
        if (target is null)
            return Fail<FriendRequestDto>(StatusCodes.Status404NotFound, "Not Found", "Target user was not found.");

        if (target.Id == callerId)
            return Fail<FriendRequestDto>(StatusCodes.Status400BadRequest, "Bad Request", "Cannot send a friend request to yourself.");

        var (low, high) = CanonicalPair.Order(callerId, target.Id);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AcquirePairLockAsync(low, high, ct);

        var isBlocked = await db.BlockedUsers.AsNoTracking().AnyAsync(
            b => (b.BlockerId == callerId && b.BlockedId == target.Id)
              || (b.BlockerId == target.Id && b.BlockedId == callerId),
            ct);

        if (isBlocked)
            return Fail<FriendRequestDto>(StatusCodes.Status403Forbidden, "Forbidden", "Cannot send a friend request when a block exists.");

        var alreadyFriends = await db.Friendships.AsNoTracking()
            .AnyAsync(f => f.UserLowId == low && f.UserHighId == high, ct);

        if (alreadyFriends)
            return Fail<FriendRequestDto>(StatusCodes.Status409Conflict, "Conflict", "Users are already friends.");

        var existingPending = await db.FriendRequests.AsNoTracking()
            .AnyAsync(r => r.Status == FriendRequestStatus.Pending
                        && ((r.RequesterId == callerId && r.AddresseeId == target.Id)
                         || (r.RequesterId == target.Id && r.AddresseeId == callerId)), ct);

        if (existingPending)
            return Fail<FriendRequestDto>(StatusCodes.Status409Conflict, "Conflict", "An active friend request already exists between these users.");

        var now = clock.UtcNow.UtcDateTime;
        var entity = new FriendRequest
        {
            Id = Guid.CreateVersion7(),
            RequesterId = callerId,
            AddresseeId = target.Id,
            Status = FriendRequestStatus.Pending,
            CreatedAt = now,
        };

        db.FriendRequests.Add(entity);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            return Fail<FriendRequestDto>(StatusCodes.Status409Conflict, "Conflict", "An active friend request already exists between these users.");
        }

        // Phase 9: Notifications reacts to the committed request without a module reference.
        await domainEvents.PublishAsync(
            new FriendRequestSentDomainEvent(callerId, target.Id, entity.Id, clock.UtcNow), ct);

        var callerUsername = await db.Users.AsNoTracking()
            .Where(u => u.Id == callerId)
            .Select(u => u.Username)
            .SingleAsync(ct);

        return new SocialOutcome<FriendRequestDto>(
            StatusCodes.Status201Created,
            new FriendRequestDto(entity.Id, callerId, callerUsername, target.Id, target.Username, entity.Status, entity.CreatedAt, entity.RespondedAt));
    }

    public async Task<SocialOutcome<FriendRequestDto>> AcceptFriendRequestAsync(
        Guid callerId,
        Guid requestId,
        CancellationToken ct)
    {
        var reqMeta = await db.FriendRequests.AsNoTracking()
            .Where(r => r.Id == requestId)
            .Select(r => new { r.Id, r.RequesterId, r.AddresseeId })
            .SingleOrDefaultAsync(ct);

        if (reqMeta is null)
            return Fail<FriendRequestDto>(StatusCodes.Status404NotFound, "Not Found", "Friend request was not found.");

        if (reqMeta.AddresseeId != callerId)
            return Fail<FriendRequestDto>(StatusCodes.Status403Forbidden, "Forbidden", "Only the addressee can accept a friend request.");

        var (low, high) = CanonicalPair.Order(reqMeta.RequesterId, reqMeta.AddresseeId);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AcquirePairLockAsync(low, high, ct);

        var req = await db.FriendRequests.SingleAsync(r => r.Id == requestId, ct);
        if (req.Status != FriendRequestStatus.Pending)
            return Fail<FriendRequestDto>(StatusCodes.Status409Conflict, "Conflict", "Friend request is no longer pending.");

        var isBlocked = await db.BlockedUsers.AsNoTracking().AnyAsync(
            b => (b.BlockerId == req.RequesterId && b.BlockedId == req.AddresseeId)
              || (b.BlockerId == req.AddresseeId && b.BlockedId == req.RequesterId),
            ct);

        if (isBlocked)
            return Fail<FriendRequestDto>(StatusCodes.Status403Forbidden, "Forbidden", "Cannot accept a friend request when a block exists.");

        var now = clock.UtcNow.UtcDateTime;
        req.Status = FriendRequestStatus.Accepted;
        req.RespondedAt = now;

        var alreadyFriends = await db.Friendships.AsNoTracking()
            .AnyAsync(f => f.UserLowId == low && f.UserHighId == high, ct);

        if (!alreadyFriends)
        {
            db.Friendships.Add(new Friendship { UserLowId = low, UserHighId = high, CreatedAt = now });
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await domainEvents.PublishAsync(
            new FriendRequestAcceptedDomainEvent(req.RequesterId, req.AddresseeId, req.Id, clock.UtcNow), ct);

        var dto = await LoadRequestDtoAsync(req.Id, ct);
        return new SocialOutcome<FriendRequestDto>(StatusCodes.Status200OK, dto);
    }

    public async Task<SocialOutcome<FriendRequestDto>> RejectFriendRequestAsync(
        Guid callerId,
        Guid requestId,
        CancellationToken ct)
    {
        var reqMeta = await db.FriendRequests.AsNoTracking()
            .Where(r => r.Id == requestId)
            .Select(r => new { r.Id, r.RequesterId, r.AddresseeId })
            .SingleOrDefaultAsync(ct);

        if (reqMeta is null)
            return Fail<FriendRequestDto>(StatusCodes.Status404NotFound, "Not Found", "Friend request was not found.");

        if (reqMeta.AddresseeId != callerId)
            return Fail<FriendRequestDto>(StatusCodes.Status403Forbidden, "Forbidden", "Only the addressee can reject a friend request.");

        var (low, high) = CanonicalPair.Order(reqMeta.RequesterId, reqMeta.AddresseeId);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AcquirePairLockAsync(low, high, ct);

        var req = await db.FriendRequests.SingleAsync(r => r.Id == requestId, ct);
        if (req.Status != FriendRequestStatus.Pending)
            return Fail<FriendRequestDto>(StatusCodes.Status409Conflict, "Conflict", "Friend request is no longer pending.");

        req.Status = FriendRequestStatus.Rejected;
        req.RespondedAt = clock.UtcNow.UtcDateTime;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var dto = await LoadRequestDtoAsync(req.Id, ct);
        return new SocialOutcome<FriendRequestDto>(StatusCodes.Status200OK, dto);
    }

    public async Task<SocialOutcome<FriendRequestDto>> CancelFriendRequestAsync(
        Guid callerId,
        Guid requestId,
        CancellationToken ct)
    {
        var reqMeta = await db.FriendRequests.AsNoTracking()
            .Where(r => r.Id == requestId)
            .Select(r => new { r.Id, r.RequesterId, r.AddresseeId })
            .SingleOrDefaultAsync(ct);

        if (reqMeta is null)
            return Fail<FriendRequestDto>(StatusCodes.Status404NotFound, "Not Found", "Friend request was not found.");

        if (reqMeta.RequesterId != callerId)
            return Fail<FriendRequestDto>(StatusCodes.Status403Forbidden, "Forbidden", "Only the requester can cancel a friend request.");

        var (low, high) = CanonicalPair.Order(reqMeta.RequesterId, reqMeta.AddresseeId);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AcquirePairLockAsync(low, high, ct);

        var req = await db.FriendRequests.SingleAsync(r => r.Id == requestId, ct);
        if (req.Status != FriendRequestStatus.Pending)
            return Fail<FriendRequestDto>(StatusCodes.Status409Conflict, "Conflict", "Friend request is no longer pending.");

        req.Status = FriendRequestStatus.Cancelled;
        req.RespondedAt = clock.UtcNow.UtcDateTime;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var dto = await LoadRequestDtoAsync(req.Id, ct);
        return new SocialOutcome<FriendRequestDto>(StatusCodes.Status200OK, dto);
    }

    public async Task<IReadOnlyList<FriendDto>> GetFriendsAsync(Guid callerId, CancellationToken ct)
    {
        var lowFriends = await (
            from f in db.Friendships.AsNoTracking()
            join u in db.Users.AsNoTracking() on f.UserHighId equals u.Id
            join p in db.UserPresence.AsNoTracking() on u.Id equals p.UserId
            where f.UserLowId == callerId
            select new FriendDto(u.Id, u.Username, u.DisplayName, u.AvatarKey, u.AvatarVersion, p.PresenceStatus, f.CreatedAt))
            .ToListAsync(ct);

        var highFriends = await (
            from f in db.Friendships.AsNoTracking()
            join u in db.Users.AsNoTracking() on f.UserLowId equals u.Id
            join p in db.UserPresence.AsNoTracking() on u.Id equals p.UserId
            where f.UserHighId == callerId
            select new FriendDto(u.Id, u.Username, u.DisplayName, u.AvatarKey, u.AvatarVersion, p.PresenceStatus, f.CreatedAt))
            .ToListAsync(ct);

        return lowFriends.Concat(highFriends).OrderBy(x => x.Username, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<FriendRequestDto>> GetFriendRequestsAsync(
        Guid callerId,
        string? direction,
        CancellationToken ct)
    {
        var dir = direction?.Trim().ToLowerInvariant() ?? "all";
        var query =
            from r in db.FriendRequests.AsNoTracking()
            join reqU in db.Users.AsNoTracking() on r.RequesterId equals reqU.Id
            join addU in db.Users.AsNoTracking() on r.AddresseeId equals addU.Id
            where r.Status == FriendRequestStatus.Pending
            select new { r, reqU.Username, AddresseeUsername = addU.Username };

        query = dir switch
        {
            "incoming" => query.Where(x => x.r.AddresseeId == callerId),
            "outgoing" => query.Where(x => x.r.RequesterId == callerId),
            _ => query.Where(x => x.r.AddresseeId == callerId || x.r.RequesterId == callerId),
        };

        return await query
            .OrderByDescending(x => x.r.CreatedAt)
            .Select(x => new FriendRequestDto(
                x.r.Id,
                x.r.RequesterId,
                x.Username,
                x.r.AddresseeId,
                x.AddresseeUsername,
                x.r.Status,
                x.r.CreatedAt,
                x.r.RespondedAt))
            .ToListAsync(ct);
    }

    public async Task<SocialOutcome<bool>> RemoveFriendAsync(Guid callerId, string username, CancellationToken ct)
    {
        var target = await FindUserByUsernameAsync(username, ct);
        if (target is null)
            return Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Target user was not found.");

        if (target.Id == callerId)
            return Fail<bool>(StatusCodes.Status400BadRequest, "Bad Request", "Cannot unfriend yourself.");

        var (low, high) = CanonicalPair.Order(callerId, target.Id);
        var deleted = await db.Friendships
            .Where(f => f.UserLowId == low && f.UserHighId == high)
            .ExecuteDeleteAsync(ct);

        return deleted == 0
            ? Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Friendship was not found.")
            : new SocialOutcome<bool>(StatusCodes.Status204NoContent, true);
    }

    public async Task<SocialOutcome<BlockedUserDto>> BlockUserAsync(Guid callerId, string username, CancellationToken ct)
    {
        var target = await FindUserByUsernameAsync(username, ct);
        if (target is null)
            return Fail<BlockedUserDto>(StatusCodes.Status404NotFound, "Not Found", "Target user was not found.");

        if (target.Id == callerId)
            return Fail<BlockedUserDto>(StatusCodes.Status400BadRequest, "Bad Request", "Cannot block yourself.");

        var (low, high) = CanonicalPair.Order(callerId, target.Id);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AcquirePairLockAsync(low, high, ct);

        var now = clock.UtcNow.UtcDateTime;

        await db.Friendships
            .Where(f => f.UserLowId == low && f.UserHighId == high)
            .ExecuteDeleteAsync(ct);

        await db.FriendRequests
            .Where(r => r.Status == FriendRequestStatus.Pending
                     && ((r.RequesterId == callerId && r.AddresseeId == target.Id)
                      || (r.RequesterId == target.Id && r.AddresseeId == callerId)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, FriendRequestStatus.Cancelled)
                .SetProperty(r => r.RespondedAt, now), ct);

        var existing = await db.BlockedUsers.AsNoTracking()
            .SingleOrDefaultAsync(b => b.BlockerId == callerId && b.BlockedId == target.Id, ct);

        if (existing is null)
        {
            existing = new BlockedUser { BlockerId = callerId, BlockedId = target.Id, CreatedAt = now };
            db.BlockedUsers.Add(existing);
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);

        return new SocialOutcome<BlockedUserDto>(
            StatusCodes.Status200OK,
            new BlockedUserDto(target.Id, target.Username, target.DisplayName, existing.CreatedAt));
    }

    public async Task<SocialOutcome<bool>> UnblockUserAsync(Guid callerId, string username, CancellationToken ct)
    {
        var target = await FindUserByUsernameAsync(username, ct);
        if (target is null)
            return Fail<bool>(StatusCodes.Status404NotFound, "Not Found", "Target user was not found.");

        if (target.Id == callerId)
            return Fail<bool>(StatusCodes.Status400BadRequest, "Bad Request", "Cannot unblock yourself.");

        await db.BlockedUsers
            .Where(b => b.BlockerId == callerId && b.BlockedId == target.Id)
            .ExecuteDeleteAsync(ct);

        return new SocialOutcome<bool>(StatusCodes.Status204NoContent, true);
    }

    public async Task<IReadOnlyList<BlockedUserDto>> GetBlocksAsync(Guid callerId, CancellationToken ct) =>
        await (
            from b in db.BlockedUsers.AsNoTracking()
            join u in db.Users.AsNoTracking() on b.BlockedId equals u.Id
            where b.BlockerId == callerId
            orderby b.CreatedAt descending
            select new BlockedUserDto(u.Id, u.Username, u.DisplayName, b.CreatedAt))
            .ToListAsync(ct);

    private Task AcquirePairLockAsync(Guid low, Guid high, CancellationToken ct)
    {
        var lockKey = $"qahwa:friendship:{low:D}:{high:D}";
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }

    private Task<UserIdentityProjection?> FindUserByUsernameAsync(string username, CancellationToken ct)
    {
        var normalized = username.Trim().ToLowerInvariant();
        return db.Users.AsNoTracking()
            .Where(u => u.NormalizedUsername == normalized)
            .Select(u => new UserIdentityProjection(u.Id, u.Username, u.DisplayName))
            .SingleOrDefaultAsync(ct);
    }

    private Task<FriendRequestDto> LoadRequestDtoAsync(Guid requestId, CancellationToken ct) =>
        (from r in db.FriendRequests.AsNoTracking()
         join reqU in db.Users.AsNoTracking() on r.RequesterId equals reqU.Id
         join addU in db.Users.AsNoTracking() on r.AddresseeId equals addU.Id
         where r.Id == requestId
         select new FriendRequestDto(
             r.Id,
             r.RequesterId,
             reqU.Username,
             r.AddresseeId,
             addU.Username,
             r.Status,
             r.CreatedAt,
             r.RespondedAt))
        .SingleAsync(ct);

    private static SocialOutcome<T> Fail<T>(int status, string title, string detail) =>
        new(status, default, title, detail);

    private static bool IsUniqueViolation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.GetType().GetProperty("SqlState")?.GetValue(current) as string == "23505")
                return true;
        }
        return false;
    }

    private sealed record UserIdentityProjection(Guid Id, string Username, string DisplayName);
}
