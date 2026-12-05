using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Unified Gaming cleanup worker (spec WS3): every <see cref="GamingOptions.CleanupIntervalSeconds"/>
/// it terminates active matches whose running clock expired and expires waiting rooms past
/// their TTL. Work is delegated to <see cref="MatchService.SweepAsync"/> so the same logic is
/// directly testable. Disconnect never forfeits; the chess clock is the backstop
/// (termination reason 6 is reserved for a future idle policy).
/// </summary>
public sealed class GamingCleanupWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<GamingOptions> options,
    ILogger<GamingCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.CleanupWorkerEnabled)
        {
            logger.LogInformation("Gaming cleanup worker is disabled by configuration.");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Clamp(settings.CleanupIntervalSeconds, 1, 300));
        using var timer = new PeriodicTimer(interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<MatchService>();
                var swept = await service.SweepAsync(stoppingToken);
                if (swept > 0)
                    logger.LogInformation("Gaming cleanup swept {Count} expired match/room record(s).", swept);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Gaming cleanup sweep failed; retrying on the next interval.");
            }
        }
    }
}
