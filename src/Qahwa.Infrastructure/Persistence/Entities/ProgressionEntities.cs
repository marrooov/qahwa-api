namespace Qahwa.Infrastructure.Persistence.Entities;

public class PlayerStatistic
{
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public int PlayerLevel { get; set; } = 1;
    public long TotalXp { get; set; }
    public int TotalWins { get; set; }
    public int TotalLosses { get; set; }
    public int TotalDraws { get; set; }
    public int TotalGamesPlayed { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class GameRating
{
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public GameType GameType { get; set; }
    public int Rating { get; set; }
    public int PeakRating { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public int Draws { get; set; }
    public int GamesPlayed { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Matches qahwa.xp_transactions (01_schema.sql): (user_id, match_id) partial-unique idempotency.</summary>
public class XpTransaction
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public Guid? MatchId { get; set; }
    public GameMatch? Match { get; set; }
    public XpSourceType SourceType { get; set; }
    public int XpDelta { get; set; }
    public long XpAfter { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class LevelDefinition
{
    public int Level { get; set; }
    public long RequiredTotalXp { get; set; }
    public string? Title { get; set; }
}
