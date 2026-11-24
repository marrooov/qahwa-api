using Microsoft.Extensions.Diagnostics.HealthChecks;
using Qahwa.Infrastructure.Persistence;

namespace Qahwa.Api.Infrastructure.Health;

/// <summary>Liveness: process is up. No dependency on PostgreSQL (spec: /health/live).</summary>
public sealed class LivenessHealthCheck : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(HealthCheckResult.Healthy("Process is running."));
}

/// <summary>
/// Readiness: one cheap database round-trip (provider SELECT 1 via CanConnectAsync).
/// On failure returns Unhealthy with a fixed message — no connection string, SQL,
/// constraint names, or provider details are surfaced through the health endpoint.
/// </summary>
public sealed class ReadinessHealthCheck(QahwaDbContext dbContext) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var canConnect = await dbContext.Database.CanConnectAsync(cancellationToken);
            return canConnect
                ? HealthCheckResult.Healthy("Database is reachable.")
                : HealthCheckResult.Unhealthy("Database is unreachable.");
        }
        catch (Exception)
        {
            // Deliberately swallow details: health responses must not leak internals.
            return HealthCheckResult.Unhealthy("Database is unreachable.");
        }
    }
}
