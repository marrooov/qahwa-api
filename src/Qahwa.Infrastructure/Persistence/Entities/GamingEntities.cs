namespace Qahwa.Infrastructure.Persistence.Entities;

public class GameRoom
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string RoomCode { get; set; } = string.Empty;
    public GameType GameType { get; set; }
    public RoomVisibility Visibility { get; set; }
    public RoomStatus Status { get; set; }
    public Guid HostUserId { get; set; }
    public User? HostUser { get; set; }
    public short MaxPlayers { get; set; } = 2;
    public string Settings { get; set; } = "{}";
    public DateTime ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public ICollection<RoomParticipant> Participants { get; set; } = new List<RoomParticipant>();
}

public class RoomParticipant
{
    public Guid RoomId { get; set; }
    public GameRoom? Room { get; set; }
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public short SeatIndex { get; set; }
    public bool IsReady { get; set; }
    public DateTime JoinedAt { get; set; }
}

public class GameMatch
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RoomId { get; set; }
    public GameRoom? Room { get; set; }
    public GameType GameType { get; set; }
    public Guid PlayerOneId { get; set; }
    public User? PlayerOne { get; set; }
    public Guid PlayerTwoId { get; set; }
    public User? PlayerTwo { get; set; }
    public MatchStatus Status { get; set; } = MatchStatus.Active;
    public Guid? CurrentTurnUserId { get; set; }
    public User? CurrentTurnUser { get; set; }
    public int MoveCount { get; set; }
    public bool IsSettled { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

public class ChessGameState
{
    public Guid MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public string CurrentFen { get; set; } = string.Empty;
    public int WhiteTimeRemainingMs { get; set; }
    public int BlackTimeRemainingMs { get; set; }
    public DateTime LastMoveAt { get; set; }
    public Guid? DrawOfferedByUserId { get; set; }
    public User? DrawOfferedByUser { get; set; }
    public bool IsCheck { get; set; }
}

public class DominoGameState
{
    public Guid MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public string RuleSet { get; set; } = "BlockDoubleSix";
    public string PlayerOneHand { get; set; } = "[]";
    public string PlayerTwoHand { get; set; } = "[]";
    public string Boneyard { get; set; } = "[]";
    public string BoardChain { get; set; } = "[]";
    public short? LeftOpenEnd { get; set; }
    public short? RightOpenEnd { get; set; }
    public short ConsecutivePasses { get; set; }
}

public class MatchMove
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public int MoveNumber { get; set; }
    public Guid PlayerId { get; set; }
    public User? Player { get; set; }
    public string MoveNotation { get; set; } = string.Empty;
    public string? StateSnapshot { get; set; }
    public DateTime PlayedAt { get; set; }
}

public class MatchResult
{
    public Guid MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public Guid? WinnerId { get; set; }
    public User? Winner { get; set; }
    public Guid? LoserId { get; set; }
    public User? Loser { get; set; }
    public bool IsDraw { get; set; }
    public TerminationReason TerminationReason { get; set; }
    public int DurationSeconds { get; set; }
    public int P1RatingBefore { get; set; }
    public int P1RatingAfter { get; set; }
    public int P2RatingBefore { get; set; }
    public int P2RatingAfter { get; set; }
    public int P1XpAwarded { get; set; }
    public int P2XpAwarded { get; set; }
    public DateTime RecordedAt { get; set; }
}
public class MatchmakingQueueEntry
{
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public GameType GameType { get; set; }
    public DateTime JoinedAt { get; set; }
}
