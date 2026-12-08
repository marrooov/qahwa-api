using FluentValidation;
using Microsoft.Extensions.Logging;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Admin;

public sealed record AdminStatsDto(
    int Users,
    int ActiveMatches,
    int UnsettledMatches,
    int NotificationsUnread,
    int MatchesToday,
    int OtpCodesLive);

public sealed record AdminRatingDto(GameType GameType, int Rating, int PeakRating);

public sealed record AdminUserDto(
    Guid Id,
    string Username,
    string Email,
    bool EmailVerified,
    DateTime CreatedAt,
    int PlayerLevel,
    long TotalXp,
    IReadOnlyList<AdminRatingDto> Ratings);

public sealed record AdminUserPageDto(IReadOnlyList<AdminUserDto> Items, int Total);

public sealed record AdminXpAdjustRequest(int Delta, string Reason);

public sealed record AdminXpAdjustResponse(long TotalXp, int PlayerLevel, int XpDelta);

public sealed class AdminXpAdjustRequestValidator : AbstractValidator<AdminXpAdjustRequest>
{
    public const int MaxAbsoluteDelta = 10_000;

    public AdminXpAdjustRequestValidator()
    {
        RuleFor(x => x.Delta)
            .Must(d => d != 0).WithMessage("Delta must not be zero.")
            .Must(d => d is >= -MaxAbsoluteDelta and <= MaxAbsoluteDelta)
            .WithMessage($"Delta must be between {-MaxAbsoluteDelta} and {MaxAbsoluteDelta}.");
        RuleFor(x => x.Reason).NotEmpty().Must(r => !string.IsNullOrWhiteSpace(r)).MaximumLength(200);
    }
}

/// <summary>Structured <c>[Audit]</c> lines for every administrative mutation.</summary>
public interface IAdminAuditSink
{
    void Record(string action, Guid targetUserId, string actor, object details);
}

internal sealed class LoggingAdminAuditSink(ILogger<LoggingAdminAuditSink> logger) : IAdminAuditSink
{
    public void Record(string action, Guid targetUserId, string actor, object details) =>
        logger.LogInformation(
            "[Audit] {Action} targetUserId={TargetUserId} actor={Actor} details={@Details}",
            action, targetUserId, actor, details);
}

internal sealed record AdminOutcome(int StatusCode, string? Code = null, object? Value = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}
