using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Qahwa.BuildingBlocks.DomainEvents;

namespace Qahwa.Modules.Progression;

/// <summary>
/// Progression (Phase 7) module registrations. The composition root supplies the SignalR
/// notifier implementation; this module registers the settlement engine, the read service,
/// the in-process domain-event handler (spec rule #2 — Gaming publishes, Progression reacts
/// without any module-to-module reference) and the restart-safe settlement sweeper.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddProgressionModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<ProgressionOptions>(configuration.GetSection(ProgressionOptions.SectionName));
        services.AddScoped<ISettlementService, SettlementService>();
        services.AddScoped<ProgressionReadService>();
        services.AddScoped<DailyBonusService>();
        services.AddTransient<IDomainEventHandler<MatchEndedDomainEvent>, MatchEndedSettlementHandler>();
        // Singleton so integration tests can resolve it and drive SweepOnceAsync explicitly
        // (the periodic timer is off in tests via Progression:SweeperEnabled, mirroring Gaming).
        services.AddSingleton<ProgressionSettlementSweeper>();
        services.AddHostedService(static sp => sp.GetRequiredService<ProgressionSettlementSweeper>());
        return services;
    }
}
