namespace Qahwa.Infrastructure.Persistence.Entities;

/// <summary>Canonical order invariant #3: user_low_id &lt; user_high_id (UUID ordinal compare).</summary>
public class Friendship
{
    public Guid UserLowId { get; set; }
    public User? UserLow { get; set; }
    public Guid UserHighId { get; set; }
    public User? UserHigh { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class FriendRequest
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RequesterId { get; set; }
    public User? Requester { get; set; }
    public Guid AddresseeId { get; set; }
    public User? Addressee { get; set; }
    public FriendRequestStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? RespondedAt { get; set; }
}

public class BlockedUser
{
    public Guid BlockerId { get; set; }
    public User? Blocker { get; set; }
    public Guid BlockedId { get; set; }
    public User? Blocked { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>One row per SignalR connection — presence source of truth (invariant #11).</summary>
public class UserConnection
{
    public string ConnectionId { get; set; } = string.Empty;
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public Guid? SessionId { get; set; }
    public UserSession? Session { get; set; }
    public Guid? ActiveRoomId { get; set; }
    public GameRoom? ActiveRoom { get; set; }
    public DateTime ConnectedAt { get; set; }
}
