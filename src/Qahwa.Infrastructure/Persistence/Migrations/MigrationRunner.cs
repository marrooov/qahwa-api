using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Qahwa.Infrastructure.Persistence.Migrations;

/// <summary>
/// Applies ordered SQL upgrade scripts from database/migrations/ and records them in
/// qahwa_schema_migrations. Separate from EF (no EF migrations) and from database/init/.
///
/// Least privilege: the application role (qahwa_app) has no DDL rights, so an
/// already-migrated database is handled by READING history only. DDL runs solely when the
/// history table does not exist yet (uninitialized database); that path needs owner rights,
/// fails with SQLSTATE 42501, and is turned into a fail-fast by the startup host.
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
        await EnsureHistoryUsableAsync(cancellationToken);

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
        await EnsureHistoryUsableAsync(cancellationToken);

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

    /// <summary>
    /// Guarantees migration history is usable by the current role WITHOUT issuing DDL when
    /// the history table already exists.
    ///
    /// PostgreSQL checks ACLs before existence, so even an <c>IF NOT EXISTS</c> statement
    /// fails with 42501 under the least-privileged application role. A fully migrated database
    /// must therefore start by reading only; DDL is reserved for the uninitialized-database
    /// path, which requires owner rights (and fails fast with a remediation under qahwa_app).
    /// </summary>
    private async Task EnsureHistoryUsableAsync(CancellationToken cancellationToken)
    {
        // to_regclass resolves the unqualified name exactly like the SELECTs below and needs no
        // table privilege: NULL = history table missing (create it); non-NULL = present (a
        // missing SELECT grant then surfaces as 42501 from the queries that follow).
        var history = await _db.Database
            .SqlQuery<string>($"SELECT COALESCE(to_regclass('qahwa_schema_migrations')::text, '') AS \"Value\"")
            .ToListAsync(cancellationToken);
        if (history.Count > 0 && history[0].Length > 0) return;

        // Uninitialized database: create the schema, the users stub and the history table.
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

        // Whoever creates the history table makes it readable by the application role, so a
        // database initialized by a non-owner superuser still starts. Mirrors the grant in
        // database/migrations/0000_create_migration_history.sql (owner-run bootstrap).
        // A failure here is not fatal: the first SELECT against history fails loudly instead.
        try
        {
            await _db.Database.ExecuteSqlRawAsync(
                "GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa_schema_migrations TO qahwa_app;",
                cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState is
            PostgresErrorCodes.UndefinedObject or PostgresErrorCodes.InsufficientPrivilege)
        {
            _logger.LogWarning(ex,
                "Migration history was created but could not be granted to qahwa_app; " +
                "history verification under the application role will fail until the table owner runs: " +
                "GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa_schema_migrations TO qahwa_app;");
        }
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
