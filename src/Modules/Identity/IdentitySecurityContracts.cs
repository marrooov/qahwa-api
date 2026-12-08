using FluentValidation;
using Qahwa.Infrastructure.Email;

namespace Qahwa.Modules.Identity;

public sealed record VerificationEmailConfirmRequest(string Code);
public sealed record PasswordForgotRequest(string Identifier);
public sealed record PasswordForgotConfirmRequest(string Identifier, string Code, string NewPassword);
public sealed record PasswordChangeRequest(string CurrentPassword, string NewPassword);

public sealed record IdentityOutcome(int StatusCode, string? Code = null, object? Value = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

/// <summary>Issuance outcome: 202 accepted, 429 cooldown, 503 email not configured.</summary>
public sealed record OtpIssueOutcome(int StatusCode, string? Code = null);

/// <summary>Consumption outcome: 204 consumed, 400 OTP_INVALID / OTP_EXPIRED.</summary>
public sealed record OtpConsumeOutcome(int StatusCode, string? Code = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

/// <summary>
/// Implemented in the composition root: aborts the SignalR transports of revoked sessions.
/// Identity depends only on this interface, never on the Api project.
/// </summary>
public interface IIdentitySessionTerminator
{
    Task TerminateAllAsync(Guid userId, CancellationToken cancellationToken = default);
    Task TerminateSessionsAsync(Guid userId, IReadOnlyCollection<Guid> sessionIds, CancellationToken cancellationToken = default);
}

public sealed class VerificationEmailConfirmRequestValidator : AbstractValidator<VerificationEmailConfirmRequest>
{
    public VerificationEmailConfirmRequestValidator()
    {
        RuleFor(x => x.Code).NotEmpty().Matches("^[0-9]{6}$").WithMessage("Code must be exactly 6 digits.");
    }
}

public sealed class PasswordForgotRequestValidator : AbstractValidator<PasswordForgotRequest>
{
    public PasswordForgotRequestValidator() =>
        RuleFor(x => x.Identifier).NotEmpty().MaximumLength(255);
}

public sealed class PasswordForgotConfirmRequestValidator : AbstractValidator<PasswordForgotConfirmRequest>
{
    public PasswordForgotConfirmRequestValidator()
    {
        RuleFor(x => x.Identifier).NotEmpty().MaximumLength(255);
        RuleFor(x => x.Code).NotEmpty().Matches("^[0-9]{6}$").WithMessage("Code must be exactly 6 digits.");
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(12).MaximumLength(128);
    }
}

public sealed class PasswordChangeRequestValidator : AbstractValidator<PasswordChangeRequest>
{
    public PasswordChangeRequestValidator()
    {
        RuleFor(x => x.CurrentPassword).NotEmpty().MaximumLength(128);
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(12).MaximumLength(128);
    }
}

/// <summary>Renders the two transactional OTP messages (dev outbox and SMTP share this text).</summary>
public static class OtpMessages
{
    public static EmailMessage Verification(string to, string code) => new(
        to,
        "Your Qahwa verification code",
        $"Your Qahwa verification code is {code}. It expires in {OtpCode.LifetimeMinutes} minutes. " +
        "If you did not request this, you can ignore this message.");

    public static EmailMessage PasswordReset(string to, string code) => new(
        to,
        "Reset your Qahwa password",
        $"Your Qahwa password reset code is {code}. It expires in {OtpCode.LifetimeMinutes} minutes. " +
        "If you did not request this, someone may have mistyped your account name; no change has been made.");
}
