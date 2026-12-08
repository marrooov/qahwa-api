using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Qahwa.Infrastructure.Persistence.Migrations;

namespace Qahwa.Api.Infrastructure.Startup;

/// <summary>
/// Runs the ordered <c>database/migrations</c> scripts at startup when
/// <c>Database:ApplyMigrationsOnStartup</c> is true, then verifies every applied checksum.
///
/// Contract:
/// <list type="bullet">
///   <item>Transient PostgreSQL connection failures retry with exponential backoff.</item>
///   <item>The database is never created here; only ordered scripts are applied.</item>
///   <item>SQLSTATE 42501 (least-privilege <c>qahwa_app</c>: pending migrations it cannot apply,
///         or a history table it cannot read) logs CRITICAL remediation and fails fast.</item>
///   <item>Any other failure also fails fast — a partially migrated database must not serve.</item>
/// </list>
/// </summary>
public static class StartupMigrations
{
    private const int MaxAttempts = 6;

    public static async Task RunAsync(
        IServiceProvider services,
        bool applyPending,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var scope = services.CreateScope();
                var runner = scope.ServiceProvider.GetRequiredService<MigrationRunner>();

                if (applyPending)
                {
                    var applied = await runner.ApplyPendingAsync(cancellationToken);
                    if (applied.Count > 0)
                    {
                        logger.LogInformation(
                            "Applied {Count} database migration(s): {Versions}.",
                            applied.Count, string.Join(", ", applied));
                    }
                }

                await runner.VerifyChecksumsAsync(cancellationToken);
                logger.LogInformation(
                    "Database migrations are {State} (ApplyMigrationsOnStartup={Apply}).",
                    applyPending ? "applied and verified" : "verified", applyPending);
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                logger.LogCritical(ex,
                    "CRITICAL: PostgreSQL rejected migration work with SQLSTATE 42501 (insufficient privilege) " +
                    "while running as the application role. Remediation (choose one): " +
                    "(1) if database/migrations has pending scripts, run them out-of-band as the schema owner " +
                    "(qahwa_admin) — the app role never runs DDL; " +
                    "(2) if the history table exists but the app cannot read it, run as the table owner: " +
                    "GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa_schema_migrations TO qahwa_app; " +
                    "(3) set Database:ApplyMigrationsOnStartup=false and manage migrations out-of-band. " +
                    "The API will not start until this is resolved.");
                throw;
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < MaxAttempts)
            {
                var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
                logger.LogWarning(ex,
                    "Database is not ready for migration verification (attempt {Attempt}/{Max}); retrying in {Delay}s.",
                    attempt, MaxAttempts, delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex,
                    "CRITICAL: database migrations could not be applied or verified after {Attempt} attempt(s). " +
                    "The API will not start. Check ConnectionStrings:Qahwa and that PostgreSQL is reachable.",
                    attempt);
                throw;
            }
        }
    }

    private static bool IsTransient(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres.IsTransient;
            }

            if (current is NpgsqlException or TimeoutException or IOException or System.Net.Sockets.SocketException)
            {
                return true;
            }
        }

        return false;
    }
}
