using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Qahwa.Infrastructure.Persistence;

namespace Qahwa.Modules.Progression;

/// <summary>
/// Restart-safe settlement sweeper (spec §5.8): settles matches matching
/// <c>status = 2 AND is_settled = false</c> so a crash between the match-end commit and the
/// domain-event handler can never orphan a finished match.
///
/// Starts with resilient backoff while PostgreSQL is unreachable (the host must not crash-loop —
/// /health/ready owns readiness), then ticks every
/// <see cref="ProgressionOptions.SettlementSweepIntervalSeconds"/> (default 10 s), 50 matches per pass.
/// The sweep body is public so integration tests can drive it explicitly (the periodic timer is
/// disabled via <c>Progression:SweeperEnabled</c> in tests, mirroring the Gaming worker).
/// </summary>
public sealed class ProgressionSettlementSweeper(
    IServiceScopeFactory scopeFactory,
    IOptions<ProgressionOptions> options,
    ILogger<ProgressionSettlementSweeper> logger) : BackgroundService
{
    private const int BatchLimit = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.SweeperEnabled)
        {
            logger.LogInformation("Progression settlement sweeper is disabled by configuration.");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Clamp(settings.SettlementSweepIntervalSeconds, 1, 300));
        var startupBackoff = TimeSpan.FromSeconds(2);
        var reachedDatabase = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var settled = await SweepOnceAsync(stoppingToken);
                if (!reachedDatabase)
                {
                    reachedDatabase = true;
                    logger.LogInformation("Progression settlement sweeper is healthy (interval {Interval}s).", interval);
                }

                if (settled > 0)
                    logger.LogInformation("Progression sweep settled {Count} match(es).", settled);

                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, reachedDatabase
                    ? "Progression settlement sweep failed; retrying on the next interval."
                    : "Progression settlement sweep cannot reach PostgreSQL yet; backing off.");

                try
                {
                    await Task.Delay(startupBackoff, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Exponential, capped: 2 -> 4 -> 8 -> ... -> 30 s until the database answers.
                startupBackoff = TimeSpan.FromSeconds(Math.Min(startupBackoff.TotalSeconds * 2, 30));
            }
        }
    }

    /// <summary>One settlement pass; returns how many matches this call settled.</summary>
    public async Task<int> SweepOnceAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var settlement = scope.ServiceProvider.GetRequiredService<ISettlementService>();

        var pending = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value"
            FROM qahwa.game_matches
            WHERE status = 2 AND is_settled = FALSE
            ORDER BY ended_at ASC NULLS LAST
            LIMIT {BatchLimit}
            """).ToListAsync(cancellationToken);

        var settled = 0;
        foreach (var matchId in pending)
        {
            try
            {
                var result = await settlement.SettleMatchAsync(matchId, cancellationToken);
                if (result.Status == SettlementStatus.Settled) settled++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Settlement sweep failed for match {MatchId}; it stays queued for the next pass.", matchId);
            }
        }

        return settled;
    }
}
