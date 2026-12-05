using FluentValidation;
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
        services.AddScoped<MessagingService>();
        services.AddScoped<IValidator<CreateDirectConversationRequest>, CreateDirectConversationRequestValidator>();
        services.AddScoped<IValidator<SendMessageRequest>, SendMessageRequestValidator>();
        services.AddScoped<IValidator<MarkReadRequest>, MarkReadRequestValidator>();
        return services;
    }
}