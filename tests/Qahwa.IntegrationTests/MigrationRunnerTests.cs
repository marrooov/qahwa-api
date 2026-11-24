using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Migrations;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>
/// Migration-history mechanism: ordered scripts from database/migrations/ are applied
/// exactly once, tracked in qahwa_schema_migrations, and checksum-verified.
/// Separate from database/init/01_schema.sql (WS3).
///
/// Each test creates its own throwaway database inside the disposable container so
/// history state never leaks between tests (and never touches the dev volume).
/// </summary>
[Collection("postgres")]
public class MigrationRunnerTests
{
    private readonly PostgresFixture _postgres;

    public MigrationRunnerTests(PostgresFixture postgres) => _postgres = postgres;

    /// <summary>Creates an isolated database inside the disposable container.</summary>
    private async Task<string> CreateIsolatedDatabaseAsync(string name)
    {
        await using (var admin = new NpgsqlConnection(_postgres.ConnectionString))
        {
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                $"CREATE DATABASE \"{name}\"", admin);
            await cmd.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(_postgres.ConnectionString)
        {
            Database = name,
        };
        return builder.ConnectionString;
    }

    private static QahwaDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<QahwaDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new QahwaDbContext(options);
    }

    [Fact]
    public async Task History_table_created_on_first_run()
    {
        var cs = await CreateIsolatedDatabaseAsync("mig_history");
        await using var db = CreateContext(cs);

        var runner = new MigrationRunner(db, NullLogger<MigrationRunner>.Instance);
        await runner.ApplyPendingAsync();

        var tables = await db.Database.SqlQuery<string>(
                $"SELECT table_name AS Value FROM information_schema.tables WHERE table_schema='public' AND table_name='qahwa_schema_migrations'")
            .ToListAsync();
        Assert.Single(tables);
    }

    [Fact]
    public async Task Runner_is_idempotent_across_runs()
    {
        var cs = await CreateIsolatedDatabaseAsync("mig_idempotent");
        await using var db = CreateContext(cs);

        var runner = new MigrationRunner(db, NullLogger<MigrationRunner>.Instance);

        await runner.ApplyPendingAsync();
        var second = await runner.ApplyPendingAsync();

        Assert.True(second.Count == 0,
            $"Expected no pending migrations on second run, got: {string.Join(", ", second)}");
    }

    [Fact]
    public async Task Pending_script_is_applied_once_and_recorded()
    {
        var cs = await CreateIsolatedDatabaseAsync("mig_apply");
        await using var db = CreateContext(cs);

        // Use a temp migrations dir so this test does not depend on repo migration inventory.
        var tempDir = Path.Combine(Path.GetTempPath(), "qahwa_mig_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "9001_create_widget_table.sql"),
                "CREATE TABLE IF NOT EXISTS migration_test_widget (id int PRIMARY KEY);");

            var runner = new MigrationRunner(db, NullLogger<MigrationRunner>.Instance, tempDir);

            var applied = await runner.ApplyPendingAsync();
            Assert.Single(applied);
            Assert.Equal("9001", applied[0]);

            // Table really exists.
            var cols = await db.Database.SqlQuery<string>(
                    $"SELECT table_name AS Value FROM information_schema.tables WHERE table_name='migration_test_widget'")
                .ToListAsync();
            Assert.Single(cols);

            // Recorded with a SHA-256 checksum.
            var rows = await db.Database.SqlQuery<MigrationRow>(
                    $"SELECT version AS Version, script_name AS ScriptName, checksum AS Checksum FROM qahwa_schema_migrations WHERE version='9001'")
                .ToListAsync();
            Assert.Single(rows);
            Assert.Equal(64, rows[0].Checksum.Length);

            // Second run applies nothing.
            var again = await runner.ApplyPendingAsync();
            Assert.Empty(again);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Modified_applied_script_fails_checksum_verification()
    {
        var cs = await CreateIsolatedDatabaseAsync("mig_checksum");
        await using var db = CreateContext(cs);

        var tempDir = Path.Combine(Path.GetTempPath(), "qahwa_mig_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "9002_seed_something.sql"),
                "CREATE TABLE IF NOT EXISTS migration_checksum_probe (id int PRIMARY KEY);");

            var runner = new MigrationRunner(db, NullLogger<MigrationRunner>.Instance, tempDir);
            await runner.ApplyPendingAsync();

            // Verification passes while the file is untouched.
            await runner.VerifyChecksumsAsync();

            // Tamper with the recorded checksum → verification must fail fast.
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE qahwa_schema_migrations SET checksum = 'deadbeef' WHERE version = '9002'");

            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.VerifyChecksumsAsync());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Migrations_directory_is_separate_from_init_directory()
    {
        Assert.True(Directory.Exists(SchemaPaths.MigrationsDirectory));
        Assert.True(File.Exists(SchemaPaths.InitSchema));

        var initDir = Path.GetDirectoryName(SchemaPaths.InitSchema)!;
        Assert.NotEqual(Path.GetFullPath(initDir), Path.GetFullPath(SchemaPaths.MigrationsDirectory));

        // The canonical init schema must never be duplicated into migrations/.
        Assert.False(File.Exists(Path.Combine(SchemaPaths.MigrationsDirectory, "01_schema.sql")));
    }

    [Fact]
    public void Migration_scripts_follow_NNNN_description_naming()
    {
        var scripts = Directory.EnumerateFiles(SchemaPaths.MigrationsDirectory, "*.sql")
            .Select(Path.GetFileName)
            .Where(n => n is not null)
            .Select(n => n!)
            .ToList();

        Assert.NotEmpty(scripts);
        foreach (var name in scripts)
        {
            Assert.Matches(@"^\d{4}_[a-z0-9_]+\.sql$", name);
        }
    }

    private sealed record MigrationRow(string Version, string ScriptName, string Checksum);
}
