using Microsoft.Extensions.DependencyInjection;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Composition entry point for the Gaming module: Room management and the authoritative Chess engine (Domino joins when its feature phase starts).
/// Registered by Qahwa.Api (the composition root); modules never register each other.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddGamingModule(this IServiceCollection services)
    {
        // Feature services are registered here as the module is implemented.
        return services;
    }
}