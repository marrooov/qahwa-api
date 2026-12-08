using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qahwa.Modules.Gaming.Chess;
using Qahwa.Modules.Gaming.Domino;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Composition entry point for the Gaming module: rooms, FIFO matchmaking,
/// authoritative Chess and Domino engines, clocks, and background cleanup worker.
/// Registered by Qahwa.Api (the composition root); modules never register each other.
/// </summary>
public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddGamingModule(this IServiceCollection services)
    {
        services.TryAddSingleton<IChessEngine, GeraChessEngine>();
        services.TryAddSingleton<IDominoEngine, DominoEngine>();
        services.AddScoped<MatchmakingService>();
        services.AddScoped<RoomService>();
        services.AddScoped<MatchService>();
        services.AddSingleton<GamingCleanupWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<GamingCleanupWorker>());

        services.AddScoped<IValidator<CreateRoomRequest>, CreateRoomRequestValidator>();
        services.AddScoped<IValidator<JoinRoomByCodeRequest>, JoinRoomByCodeRequestValidator>();
        services.AddScoped<IValidator<InviteRequest>, InviteRequestValidator>();
        services.AddScoped<IValidator<PlayMoveRequest>, PlayMoveRequestValidator>();
        services.AddScoped<IValidator<JoinMatchmakingRequest>, JoinMatchmakingRequestValidator>();
        return services;
    }
}