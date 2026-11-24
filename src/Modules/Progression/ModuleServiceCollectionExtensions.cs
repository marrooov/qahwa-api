using Microsoft.Extensions.DependencyInjection;

namespace Qahwa.Modules.Progression;

/// <summary>
/// Composition entry point for the Progression module: Atomic match settlement, XP ledger, levels and Elo ratings.
/// Registered by Qahwa.Api (the composition root); modules never register each other.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddProgressionModule(this IServiceCollection services)
    {
        // Feature services are registered here as the module is implemented.
        return services;
    }
}