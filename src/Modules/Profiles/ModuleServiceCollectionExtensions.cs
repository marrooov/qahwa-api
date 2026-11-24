using Microsoft.Extensions.DependencyInjection;

namespace Qahwa.Modules.Profiles;

/// <summary>
/// Composition entry point for the Profiles module: Player profiles, avatar lifecycle (ImageSharp + R2) — storage pipeline lands with the feature phase.
/// Registered by Qahwa.Api (the composition root); modules never register each other.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddProfilesModule(this IServiceCollection services)
    {
        // Feature services are registered here as the module is implemented.
        return services;
    }
}