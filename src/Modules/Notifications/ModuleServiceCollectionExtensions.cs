using Microsoft.Extensions.DependencyInjection;
using Qahwa.BuildingBlocks.DomainEvents;

namespace Qahwa.Modules.Notifications;

/// <summary>
/// Composition entry point for the Notifications module. Handlers consume domain events already
/// published post-commit by Social, Gaming and Progression — no module-to-module references.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddNotificationsModule(this IServiceCollection services)
    {
        services.AddScoped<NotificationWriter>();
        services.AddScoped<NotificationService>();

        services.AddTransient<IDomainEventHandler<FriendRequestSentDomainEvent>, FriendRequestSentNotificationHandler>();
        services.AddTransient<IDomainEventHandler<FriendRequestAcceptedDomainEvent>, FriendRequestAcceptedNotificationHandler>();
        services.AddTransient<IDomainEventHandler<RoomInvitedDomainEvent>, RoomInvitedNotificationHandler>();
        services.AddTransient<IDomainEventHandler<LevelUpDomainEvent>, LevelUpNotificationHandler>();
        services.AddTransient<IDomainEventHandler<MatchEndedDomainEvent>, MatchEndedNotificationHandler>();

        return services;
    }
}
