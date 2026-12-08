using Microsoft.Extensions.DependencyInjection;
using FluentValidation;

namespace Qahwa.Modules.Identity;

/// <summary>
/// Composition entry point for the Identity module: Registration, login, Argon2id, JWT, refresh-token rotation, sessions, verification codes.
/// Registered by Qahwa.Api (the composition root); modules never register each other.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddIdentityModule(this IServiceCollection services)
    {
        services.AddScoped<AuthService>();
        services.AddScoped<OtpService>();
        services.AddScoped<IdentitySecurityService>();
        services.AddScoped<IValidator<RegisterRequest>, RegisterRequestValidator>();
        services.AddScoped<IValidator<LoginRequest>, LoginRequestValidator>();
        services.AddScoped<IValidator<RefreshRequest>, RefreshRequestValidator>();
        services.AddScoped<IValidator<VerificationEmailConfirmRequest>, VerificationEmailConfirmRequestValidator>();
        services.AddScoped<IValidator<PasswordForgotRequest>, PasswordForgotRequestValidator>();
        services.AddScoped<IValidator<PasswordForgotConfirmRequest>, PasswordForgotConfirmRequestValidator>();
        services.AddScoped<IValidator<PasswordChangeRequest>, PasswordChangeRequestValidator>();
        return services;
    }
}
