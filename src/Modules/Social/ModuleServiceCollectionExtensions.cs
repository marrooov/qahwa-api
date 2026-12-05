using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace Qahwa.Modules.Social;

/// <summary>
/// Composition entry point for the Social module: Friendships, friend requests, blocking enforcement.
/// Registered by Qahwa.Api (the composition root); modules never register each other.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddSocialModule(this IServiceCollection services)
    {
        services.AddScoped<SocialService>();
        services.AddScoped<IValidator<UsernameTargetRequest>, UsernameTargetRequestValidator>();
        return services;
    }
}