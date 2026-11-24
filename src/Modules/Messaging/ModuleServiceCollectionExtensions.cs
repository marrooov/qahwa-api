using Microsoft.Extensions.DependencyInjection;

namespace Qahwa.Modules.Messaging;

/// <summary>
/// Composition entry point for the Messaging module: 1:1 conversations, idempotent messages, delivery/read receipts.
/// Registered by Qahwa.Api (the composition root); modules never register each other.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddMessagingModule(this IServiceCollection services)
    {
        // Feature services are registered here as the module is implemented.
        return services;
    }
}