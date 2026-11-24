using FluentValidation;

namespace Qahwa.Modules.Identity;

public sealed record RegisterRequest(string Username, string? DisplayName, string Email, string Password);
public sealed record LoginRequest(string Identifier, string Password, string? DeviceName);
public sealed record RefreshRequest(string RefreshToken);
public sealed record UserSummary(Guid Id, string Username, string DisplayName, string Email, bool EmailVerified);
public sealed record TokenPair(string AccessToken, string RefreshToken, DateTimeOffset AccessTokenExpiresAt, DateTimeOffset RefreshTokenExpiresAt, Guid SessionId, UserSummary User);

public sealed class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(x => x.Username).NotEmpty().Length(3, 24);
        RuleFor(x => x.DisplayName).MaximumLength(40).When(x => !string.IsNullOrWhiteSpace(x.DisplayName));
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(255);
        RuleFor(x => x.Password).NotEmpty().MinimumLength(12).MaximumLength(128);
    }
}

public sealed class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(x => x.Identifier).NotEmpty().MaximumLength(255);
        RuleFor(x => x.Password).NotEmpty().MaximumLength(128);
        RuleFor(x => x.DeviceName).MaximumLength(100).When(x => x.DeviceName is not null);
    }
}

public sealed class RefreshRequestValidator : AbstractValidator<RefreshRequest>
{
    public RefreshRequestValidator() => RuleFor(x => x.RefreshToken).NotEmpty().MaximumLength(512);
}
