using Microsoft.AspNetCore.Http;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Progression;

/// <summary>Result envelope used by Progression services (mirrors Gaming/Messaging conventions).</summary>
public sealed record ProgressionOutcome<T>(
    int StatusCode,
    T? Value = default,
    string? Code = null,
    string? ErrorTitle = null,
    string? ErrorDetail = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;

    public static ProgressionOutcome<T> Fail(int status, string code, string title, string detail) =>
        new(status, default, code, title, detail);
}

/// <summary>Configuration knobs for Progression (settlement sweeper).</summary>
public sealed class ProgressionOptions
{
    public const string SectionName = "Progression";

    /// <summary>Periodic sweep over <c>status = 2 AND is_settled = false</c>. Default 10 seconds.</summary>
    public int SettlementSweepIntervalSeconds { get; set; } = 10;

    /// <summary>Disabled by integration tests that drive the sweeper explicitly.</summary>
    public bool SweeperEnabled { get; set; } = true;

    /// <summary>Once-per-UTC-day XP award (Phase 9 WS4), clamped to 0..1000. Default 25.</summary>
    public int DailyBonusXp { get; set; } = 25;
}

/// <summary>POST /api/progression/daily-bonus success payload.</summary>
public sealed record DailyBonusDto(
    int XpAwarded,
    long TotalXp,
    int PlayerLevel,
    DateTime NextAvailableAt);

/// <summary>Post-commit SignalR payload: <c>dailyBonusClaimed</c>.</summary>
public sealed record DailyBonusClaimedEvent(int XpAwarded, long TotalXp, int PlayerLevel);

/// <summary>Outcome of one <see cref="ISettlementService.SettleMatchAsync"/> call.</summary>
public enum SettlementStatus
{
    /// <summary>This call inserted the gate row and committed XP/ratings/level.</summary>
    Settled,

    /// <summary>The gate rejected the insert — a result row already exists (duplicate delivery).</summary>
    AlreadySettled,

    /// <summary>No such match.</summary>
    NotFound,

    /// <summary>Match exists but is not <c>status = 2</c> completed-and-unsettled (fast path).</summary>
    NotEligible,

    /// <summary>Completed match whose durable outcome bridge (room settings) is missing — cannot settle.</summary>
    OutcomeUnavailable,

    /// <summary>Outcome failed invariant #8 validation (participants/termination mismatch) — programming bug.</summary>
    Invalid,
}

public sealed record SettlementResult(
    SettlementStatus Status,
    MatchSettledEvent? Settled = null,
    LevelUpEvent? LevelUp = null);

/// <summary>Post-commit SignalR payload: <c>matchSettled</c>.</summary>
public sealed record MatchSettledEvent(
    Guid MatchId,
    Guid? WinnerUserId,
    Guid? LoserUserId,
    bool IsDraw,
    short TerminationReason,
    bool IsAntiAbuse,
    int P1RatingBefore,
    int P1RatingAfter,
    int P2RatingBefore,
    int P2RatingAfter,
    int P1XpAwarded,
    int P2XpAwarded);

/// <summary>Post-commit SignalR payload: <c>levelUp</c> (emitted only when the level increased).</summary>
public sealed record LevelUpEvent(Guid UserId, int OldLevel, int NewLevel, string? Title);

/// <summary>
/// Delivered by the SignalR implementation in the composition root. Dispatch is strictly
/// post-commit; transport failures are logged and never fail the caller (mirrors
/// <c>IGamingRealtimeNotifier</c>).
/// </summary>
public interface IProgressionRealtimeNotifier
{
    Task NotifyUserAsync(Guid userId, string eventName, object payload, CancellationToken cancellationToken = default);
}

/// <summary>Single idempotent entry point for match settlement (spec invariants #6/#8/#9).</summary>
public interface ISettlementService
{
    Task<SettlementResult> SettleMatchAsync(Guid matchId, CancellationToken cancellationToken = default);
}

// ---------------------------------------------------------------------------
// Read DTOs (WS3)
// ---------------------------------------------------------------------------

public sealed record LevelDto(int Level, long RequiredTotalXp, string? Title);

public sealed record RatingSummaryDto(
    GameType GameType,
    int Rating,
    int PeakRating,
    int Wins,
    int Losses,
    int Draws,
    int GamesPlayed);

public sealed record ProgressionMeDto(
    Guid UserId,
    string Username,
    int PlayerLevel,
    string? Title,
    long TotalXp,
    long XpIntoCurrentLevel,
    long? XpRequiredForNextLevel,
    long XpRemainingToNextLevel,
    bool IsMaxLevel,
    int TotalWins,
    int TotalLosses,
    int TotalDraws,
    int TotalGamesPlayed,
    DateTime UpdatedAt,
    IReadOnlyList<RatingSummaryDto> Ratings);

/// <summary>
/// Public statistics of another player (<c>GET /api/progression/users/{username}</c>). Deliberately
/// excludes account data (email, sessions, ledger) — only level, XP total and per-game ratings.
/// </summary>
public sealed record ProgressionUserDto(
    Guid UserId,
    string Username,
    string DisplayName,
    string? AvatarKey,
    int AvatarVersion,
    int PlayerLevel,
    string? Title,
    long TotalXp,
    int TotalWins,
    int TotalLosses,
    int TotalDraws,
    int TotalGamesPlayed,
    IReadOnlyList<RatingSummaryDto> Ratings);

public sealed record LeaderboardEntryDto(
    int Rank,
    Guid UserId,
    string Username,
    string DisplayName,
    string? AvatarKey,
    int AvatarVersion,
    int Rating,
    int PeakRating,
    int Wins,
    int Losses,
    int Draws,
    int GamesPlayed);

public sealed record XpTransactionDto(
    Guid Id,
    Guid? MatchId,
    XpSourceType SourceType,
    int XpDelta,
    long XpAfter,
    DateTime CreatedAt);

public sealed record MatchResultDto(
    Guid MatchId,
    Guid? WinnerUserId,
    Guid? LoserUserId,
    bool IsDraw,
    short TerminationReason,
    int DurationSeconds,
    int MoveCount,
    bool IsAntiAbuse,
    int P1RatingBefore,
    int P1RatingAfter,
    int P2RatingBefore,
    int P2RatingAfter,
    int P1XpAwarded,
    int P2XpAwarded,
    DateTime RecordedAt);
