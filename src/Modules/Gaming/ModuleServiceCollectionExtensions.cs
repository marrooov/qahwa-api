using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qahwa.Modules.Gaming.Chess;
using Qahwa.Modules.Gaming.Domino;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Composition entry point for the Gaming module: authoritative chess (rooms, matches,
/// clocks, cleanup worker). Domino remains out of scope for this phase and returns 501.
/// Registered by Qahwa.Api (the composition root); modules never register each other.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddGamingModule(this IServiceCollection services)
    {
        services.TryAddSingleton<IChessEngine, GeraChessEngine>();
        services.TryAddSingleton<IDominoEngine, DominoEngine>();
        services.AddScoped<RoomService>();
        services.AddScoped<MatchService>();
        services.AddSingleton<GamingCleanupWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<GamingCleanupWorker>());

        services.AddScoped<IValidator<CreateRoomRequest>, CreateRoomRequestValidator>();
        services.AddScoped<IValidator<JoinRoomByCodeRequest>, JoinRoomByCodeRequestValidator>();
        services.AddScoped<IValidator<PlayMoveRequest>, PlayMoveRequestValidator>();
        return services;
    }
}
