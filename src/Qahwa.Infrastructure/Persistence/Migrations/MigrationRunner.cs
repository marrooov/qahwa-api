using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Qahwa.Infrastructure.Persistence.Migrations;

/// <summary>
/// Applies ordered SQL upgrade scripts from database/migrations/ and records them in
/// qahwa_schema_migrations. Separate from EF (no EF migrations) and from database/init/.
/// </summary>
public sealed class MigrationRunner
{
    private readonly QahwaDbContext _db;
    private readonly ILogger<MigrationRunner> _logger;
    private readonly string _migrationsDirectory;

    public MigrationRunner(QahwaDbContext db, ILogger<MigrationRunner> logger, string? migrationsDirectory = null)
    {
        _db = db;
        _logger = logger;
        _migrationsDirectory = migrationsDirectory ?? DefaultMigrationsDirectory();
    }

    /// <summary>Resolves database/migrations relative to the content root.</summary>
    public static string DefaultMigrationsDirectory()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, "database", "migrations");
            if (Directory.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        return Path.Combine(AppContext.BaseDirectory, "database", "migrations");
    }

    /// <summary>Applies all pending migrations. Returns the versions applied in this run.</summary>
    public async Task<IReadOnlyList<string>> ApplyPendingAsync(CancellationToken cancellationToken = default)
    {
        await EnsureHistoryTableAsync(cancellationToken);

        var applied = await _db.Database
            .SqlQuery<string>($"SELECT version AS Value FROM qahwa_schema_migrations")
            .ToListAsync(cancellationToken);
        var appliedSet = applied.ToHashSet(StringComparer.Ordinal);

        var scripts = LoadScripts();
        var appliedNow = new List<string>();

        foreach (var script in scripts)
        {
            if (appliedSet.Contains(script.Version)) continue;

            _logger.LogInformation("Applying database migration {Version} ({ScriptName})", script.Version, script.ScriptName);

            // Each script runs in its own transaction; the history row commits with it.
            var strategy = _db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
                await _db.Database.ExecuteSqlRawAsync(sql: script.Sql, cancellationToken: cancellationToken);
                await _db.Database.ExecuteSqlRawAsync(
                    "INSERT INTO qahwa_schema_migrations (version, script_name, checksum) VALUES ({0}, {1}, {2})",
                    parameters: new object[] { script.Version, script.ScriptName, script.Checksum },
                    cancellationToken: cancellationToken);
                await tx.CommitAsync(cancellationToken);
            });

            appliedNow.Add(script.Version);
        }

        return appliedNow;
    }

    /// <summary>Fails if an already-applied script's content changed since it was recorded.</summary>
    public async Task VerifyChecksumsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureHistoryTableAsync(cancellationToken);

        var recorded = await _db.Database.SqlQuery<MigrationRecord>(
            $"SELECT version AS \"Version\", script_name AS \"ScriptName\", checksum AS \"Checksum\" FROM qahwa_schema_migrations")
            .ToListAsync(cancellationToken);
        if (recorded.Count == 0) return;

        var byVersion = LoadScripts().ToDictionary(s => s.Version, StringComparer.Ordinal);
        foreach (var row in recorded)
        {
            if (!byVersion.TryGetValue(row.Version, out var script))
            {
                throw new InvalidOperationException(
                    $"Applied migration '{row.Version}' has no corresponding script in database/migrations/.");
            }
            if (!string.Equals(script.Checksum, row.Checksum, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Applied migration '{row.Version}' ({row.ScriptName}) was modified after it ran; add a new migration instead.");
            }
        }
    }

    private async Task EnsureHistoryTableAsync(CancellationToken cancellationToken)
    {
        // Ensure the qahwa schema exists before creating the history table.
        // This is required because isolated test databases may not have the schema.
        await _db.Database.ExecuteSqlRawAsync(
            "CREATE SCHEMA IF NOT EXISTS qahwa AUTHORIZATION qahwa_admin;", cancellationToken);

        // Stub qahwa.users so migrations with FKs to it can run on fresh scratch databases.
        await _db.Database.ExecuteSqlRawAsync(
            "CREATE TABLE IF NOT EXISTS qahwa.users (id uuid PRIMARY KEY);", cancellationToken);

        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS qahwa_schema_migrations (
                version        text        PRIMARY KEY,
                script_name    text        NOT NULL,
                checksum       text        NOT NULL,
                applied_at     timestamptz NOT NULL DEFAULT now(),
                applied_by     text        NOT NULL DEFAULT current_user
            );
            """, cancellationToken);
    }

    private List<MigrationScript> LoadScripts()
    {
        if (!Directory.Exists(_migrationsDirectory)) return [];

        return Directory.EnumerateFiles(_migrationsDirectory, "*.sql")
            .Select(path => Path.GetFileName(path))
            .Where(name => !string.Equals(name, "0000_create_migration_history.sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name =>
            {
                var fullPath = Path.Combine(_migrationsDirectory, name);
                var sql = File.ReadAllText(fullPath);
                var version = name.Split('_')[0];
                return new MigrationScript(version, name, sql, Sha256(sql));
            })
            .ToList();
    }

    private static string Sha256(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private sealed record MigrationScript(string Version, string ScriptName, string Sql, string Checksum);

    private sealed record MigrationRecord(string Version, string ScriptName, string Checksum);
}
