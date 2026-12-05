using System.Text.Json;
using FluentValidation;

namespace Qahwa.Modules.Gaming;

/// <summary>Result envelope used by Gaming services (mirrors Messaging/Social conventions).</summary>
public sealed record GamingOutcome<T>(
    int StatusCode,
    T? Value = default,
    string? Code = null,
    string? ErrorTitle = null,
    string? ErrorDetail = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;

    public static GamingOutcome<T> Fail(int status, string code, string title, string detail) =>
        new(status, default, code, title, detail);
}

/// <summary>Configuration knobs for rooms and the cleanup worker.</summary>
public sealed class GamingOptions
{
    public const string SectionName = "Gaming";

    /// <summary>Waiting-room lifetime (documented TTL). Default 30 minutes.</summary>
    public int RoomTtlMinutes { get; set; } = 30;

    /// <summary>Unified sweeper interval (timeouts + expired rooms). Default 5 seconds.</summary>
    public int CleanupIntervalSeconds { get; set; } = 5;

    /// <summary>Disabled by integration tests that drive the sweeper explicitly.</summary>
    public bool CleanupWorkerEnabled { get; set; } = true;
}

/// <summary>
/// Time-control contract carried in <c>game_rooms.settings</c>:
/// <code>{ "timeControl": { "initialMs": 300000, "incrementMs": 0 } }</code>
/// Defaults to 5 minutes + 0 increment. Bounds keep clocks inside <c>int</c> and sane.
/// </summary>
public sealed record ChessTimeControl(int InitialMs, int IncrementMs)
{
    public const int DefaultInitialMs = 300_000;
    public const int DefaultIncrementMs = 0;
    public const int MinInitialMs = 10_000;
    public const int MaxInitialMs = 3_600_000;
    public const int MaxIncrementMs = 60_000;

    public static ChessTimeControl Default => new(DefaultInitialMs, DefaultIncrementMs);

    public static ChessTimeControl Parse(JsonElement? settings)
    {
        var initial = DefaultInitialMs;
        var increment = DefaultIncrementMs;

        if (settings is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("timeControl", out var tc) &&
            tc.ValueKind == JsonValueKind.Object)
        {
            if (tc.TryGetProperty("initialMs", out var i) && i.TryGetInt32(out var initialMs))
                initial = initialMs;
            if (tc.TryGetProperty("incrementMs", out var n) && n.TryGetInt32(out var incrementMs))
                increment = incrementMs;
        }

        return new ChessTimeControl(
            Math.Clamp(initial, MinInitialMs, MaxInitialMs),
            Math.Clamp(increment, 0, MaxIncrementMs));
    }

    /// <summary>Parses a stored <c>game_rooms.settings</c> JSONB string; malformed values fall back to defaults.</summary>
    public static ChessTimeControl Parse(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return Default;
        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    public string ToSettingsJson() =>
        JsonSerializer.Serialize(new { timeControl = new { initialMs = InitialMs, incrementMs = IncrementMs } });
}

// ---------------------------------------------------------------------------
// Requests
// ---------------------------------------------------------------------------

/// <summary><paramref name="Settings"/> is the raw JSONB object described by <see cref="ChessTimeControl"/>.</summary>
public sealed record CreateRoomRequest(int GameType, int Visibility, JsonElement? Settings);

public sealed class CreateRoomRequestValidator : AbstractValidator<CreateRoomRequest>
{
    public CreateRoomRequestValidator()
    {
        RuleFor(x => x.GameType)
            .Must(t => t is 1 or 2)
            .WithMessage("GameType must be 1 (Chess) or 2 (Domino).");
        RuleFor(x => x.Visibility)
            .Must(v => v is 0 or 1)
            .WithMessage("Visibility must be 0 (Private) or 1 (Public); matchmaking (2) is not available.");
        RuleFor(x => x.Settings)
            .Must(s => s is null || s.Value.ValueKind == JsonValueKind.Object)
            .WithMessage("Settings must be a JSON object.");
    }
}

public sealed record JoinRoomByCodeRequest(string RoomCode);

public sealed class JoinRoomByCodeRequestValidator : AbstractValidator<JoinRoomByCodeRequest>
{
    public JoinRoomByCodeRequestValidator()
        => RuleFor(x => x.RoomCode).NotEmpty().Must(c => !string.IsNullOrWhiteSpace(c)).MaximumLength(8);
}

public sealed record ReadyRequest(bool? Ready);

public sealed record PlayMoveRequest(string Move);

public sealed class PlayMoveRequestValidator : AbstractValidator<PlayMoveRequest>
{
    public PlayMoveRequestValidator()
        => RuleFor(x => x.Move).NotEmpty().Must(m => !string.IsNullOrWhiteSpace(m)).MaximumLength(32);
}

// ---------------------------------------------------------------------------
// Responses
// ---------------------------------------------------------------------------

public sealed record RoomParticipantDto(
    Guid UserId,
    string Username,
    string DisplayName,
    string? AvatarKey,
    int AvatarVersion,
    short SeatIndex,
    bool IsReady,
    DateTime JoinedAt);

/// <summary><c>RoomCode</c> is only populated for participants (never in the public listing).</summary>
public sealed record RoomDto(
    Guid Id,
    string? RoomCode,
    short GameType,
    short Visibility,
    short Status,
    Guid HostUserId,
    short MaxPlayers,
    string Settings,
    DateTime ExpiresAt,
    DateTime CreatedAt,
    Guid? MatchId,
    IReadOnlyList<RoomParticipantDto> Participants);

public sealed record MatchClockDto(
    int WhiteTimeRemainingMs,
    int BlackTimeRemainingMs,
    DateTime LastMoveAt,
    DateTime ServerTimeUtc,
    int WhiteLiveRemainingMs,
    int BlackLiveRemainingMs);

public sealed record MatchDto(
    Guid Id,
    Guid RoomId,
    short GameType,
    short Status,
    Guid PlayerOneId,
    Guid PlayerTwoId,
    Guid? CurrentTurnUserId,
    int MoveCount,
    bool IsSettled,
    DateTime StartedAt,
    DateTime? EndedAt,
    string CurrentFen,
    bool IsCheck,
    Guid? DrawOfferedByUserId,
    MatchClockDto Clock);

public sealed record MatchMoveDto(
    Guid Id,
    Guid MatchId,
    int MoveNumber,
    Guid PlayerId,
    string MoveNotation,
    string? StateSnapshot,
    DateTime PlayedAt);

/// <summary>Returned by <c>POST /api/matches/{id}/moves</c> after a successful move.</summary>
public sealed record MovePlayedResponse(
    Guid MatchId,
    int MoveNumber,
    string San,
    string Fen,
    Guid NextTurnUserId,
    bool IsCheck,
    int WhiteRemainingMs,
    int BlackRemainingMs,
    bool MatchEnded,
    int? TerminationReason,
    Guid? WinnerUserId,
    DateTime ServerTimeUtc);

// ---------------------------------------------------------------------------
// Real-time contracts (post-commit dispatch only)
// ---------------------------------------------------------------------------

public interface IGamingRealtimeNotifier
{
    Task NotifyRoomAsync(Guid roomId, string eventName, object payload, CancellationToken cancellationToken = default);
    Task NotifyMatchAsync(Guid matchId, string eventName, object payload, CancellationToken cancellationToken = default);
}

public sealed record RoomStateUpdatedEvent(
    Guid RoomId,
    short Status,
    Guid? MatchId,
    IReadOnlyList<Guid> ParticipantIds);

public sealed record MatchStartedEvent(
    Guid MatchId,
    Guid WhitePlayerId,
    Guid BlackPlayerId,
    string InitialFen,
    int WhiteTimeRemainingMs,
    int BlackTimeRemainingMs);

public sealed record MovePlayedEvent(
    Guid MatchId,
    int MoveNumber,
    string San,
    string NewFen,
    int WhiteRemainingMs,
    int BlackRemainingMs,
    Guid NextTurnUserId,
    bool IsCheck,
    DateTime ServerTimeUtc);

public sealed record DrawOfferedEvent(Guid MatchId, Guid OfferedByUserId);

public sealed record DrawResolvedEvent(Guid MatchId, bool Accepted, Guid ResolvedByUserId);

public sealed record MatchEndedEvent(Guid MatchId, short TerminationReason, Guid? WinnerUserId, DateTime EndedAt);
