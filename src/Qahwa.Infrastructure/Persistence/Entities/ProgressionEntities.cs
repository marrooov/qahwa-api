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

public class XpTransaction
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public XpSourceType SourceType { get; set; }
    public int Amount { get; set; }
    public int BalanceAfter { get; set; }
    public string? ReferenceId { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class LevelDefinition
{
    public int Level { get; set; }
    public int RequiredXp { get; set; }
    public string? Title { get; set; }
}
