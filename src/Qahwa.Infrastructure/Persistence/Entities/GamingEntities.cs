namespace Qahwa.Infrastructure.Persistence.Entities;

public class GameRoom
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid CreatorId { get; set; }
    public User? Creator { get; set; }
    public GameType GameType { get; set; }
    public string? Name { get; set; }
    public RoomVisibility Visibility { get; set; }
    public RoomStatus Status { get; set; }
    public short MaxPlayers { get; set; }
    public string? SettingsJson { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public ICollection<RoomParticipant> Participants { get; set; } = new List<RoomParticipant>();
}

public class RoomParticipant
{
    public Guid RoomId { get; set; }
    public GameRoom? Room { get; set; }
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public short SeatNumber { get; set; }
    public short? Team { get; set; }
    public bool Ready { get; set; }
    public DateTime JoinedAt { get; set; }
}

public class GameMatch
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RoomId { get; set; }
    public GameRoom? Room { get; set; }
    public GameType GameType { get; set; }
    public MatchStatus Status { get; set; }
    public TerminationReason? TerminationReason { get; set; }
    public Guid? WinnerId { get; set; }
    public User? Winner { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public Guid? WhitePlayerId { get; set; }
    public User? WhitePlayer { get; set; }
    public Guid? BlackPlayerId { get; set; }
    public User? BlackPlayer { get; set; }
}

public class ChessGameState
{
    public Guid MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public string FenString { get; set; } = string.Empty;
    public short MoveCount { get; set; }
    public string CurrentTurn { get; set; } = string.Empty;
    public string? ClockJson { get; set; }
    public string? StateHash { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class DominoGameState
{
    public Guid MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public string? BoneyardJson { get; set; }
    public string? PlayerHandsJson { get; set; }
    public string? BoardJson { get; set; }
    public string? CurrentTurn { get; set; }
    public short MoveCount { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class MatchMove
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public Guid PlayerId { get; set; }
    public User? Player { get; set; }
    public short MoveNumber { get; set; }
    public short PlayerAction { get; set; }
    public string? MoveDataJson { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class MatchResult
{
    public Guid MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public short Result { get; set; }
    public Guid? WinnerId { get; set; }
    public User? Winner { get; set; }
    public TerminationReason? TerminationReason { get; set; }
    public DateTime SettledAt { get; set; }
    public string? SettlementTxId { get; set; }
    public Guid? WhitePlayerId { get; set; }
    public User? WhitePlayer { get; set; }
    public Guid? BlackPlayerId { get; set; }
    public User? BlackPlayer { get; set; }
}
