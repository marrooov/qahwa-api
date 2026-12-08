using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Migrations;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>
/// Phase 9 WS0 regression (startup migration runner under the least-privileged role).
///
/// PostgreSQL checks ACLs before existence, so an unconditional
/// <c>CREATE SCHEMA/CREATE TABLE</c> history bootstrap fails with SQLSTATE 42501 under
/// <c>qahwa_app</c> even when every object already exists — the API then refused to start on a
/// fully migrated database. The contract these tests pin:
///   1. an already-migrated database verifies with READS ONLY (no DDL at all);
///   2. pending migrations under the app role still fail fast with 42501;
///   3. the owner-run bootstrap script (0000) grants the app role read access to history.
/// </summary>
[Collection("postgres")]
public sealed class LeastPrivilegeStartupTests
{
    private readonly PostgresFixture _postgres;

    public LeastPrivilegeStartupTests(PostgresFixture postgres) => _postgres = postgres;

    private static QahwaDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<QahwaDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new QahwaDbContext(options);
    }

    /// <summary>
    /// Application-role password: QAHWA_APP_PASSWORD wins when the container was started with
    /// it, otherwise the development default declared in database/init/01_schema.sql.
    /// </summary>
    private static string AppRolePassword()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("QAHWA_APP_PASSWORD");
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;

        var match = Regex.Match(
            File.ReadAllText(SchemaPaths.InitSchema),
            @"\\set qahwa_app_password '([^']*)'");
        return match.Success
            ? match.Groups[1].Value
            : throw new InvalidOperationException(
                "Could not determine qahwa_app password from QAHWA_APP_PASSWORD or 01_schema.sql.");
    }

    /// <summary>Connection string as the application role, optionally on another database.</summary>
    private string AppRoleConnectionString(string? database = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(_postgres.ConnectionString)
        {
            Username = "qahwa_app",
            Password = AppRolePassword(),
        };
        if (database is not null) builder.Database = database;
        return builder.ConnectionString;
    }

    /// <summary>Isolated database inside the disposable container; never the dev volume.</summary>
    private async Task<string> CreateIsolatedDatabaseAsync(string name)
    {
        await using (var admin = new NpgsqlConnection(_postgres.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync();

            // The app role only has CONNECT on the initialized database.
            await using var grant = new NpgsqlCommand(
                $"GRANT CONNECT, TEMP ON DATABASE \"{name}\" TO qahwa_app", admin);
            await grant.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(_postgres.ConnectionString)
        {
            Database = name,
        }.ConnectionString;
    }

    [Fact]
    public async Task Fully_migrated_database_verifies_under_the_least_privileged_app_role()
    {
        // The collection fixture already ran database/migrations as a superuser, so history
        // exists and nothing is pending — the exact production shape of the dev database.
        await using var db = CreateContext(AppRoleConnectionString());
        var runner = new MigrationRunner(
            db, NullLogger<MigrationRunner>.Instance, SchemaPaths.MigrationsDirectory);

        // Must complete with reads only: any DDL here surfaces as SQLSTATE 42501.
        var applied = await runner.ApplyPendingAsync();

        Assert.Empty(applied);
        await runner.VerifyChecksumsAsync();
    }

    [Fact]
    public async Task Pending_migrations_under_the_app_role_fail_fast_with_42501()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(
            await CreateIsolatedDatabaseAsync("mig_least_priv"))
        {
            Username = "qahwa_app",
            Password = AppRolePassword(),
        }.ConnectionString;

        await using var db = CreateContext(connectionString);
        var runner = new MigrationRunner(
            db, NullLogger<MigrationRunner>.Instance, SchemaPaths.MigrationsDirectory);

        var ex = await Assert.ThrowsAnyAsync<PostgresException>(
            () => runner.ApplyPendingAsync());

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
    }

    [Fact]
    public async Task Owner_bootstrap_script_grants_the_app_role_read_access_to_history()
    {
        var name = "mig_bootstrap_grant";
        var adminConnectionString = await CreateIsolatedDatabaseAsync(name);

        var bootstrapScript = await File.ReadAllTextAsync(
            Path.Combine(SchemaPaths.MigrationsDirectory, "0000_create_migration_history.sql"));

        await using (var admin = CreateContext(adminConnectionString))
        {
            await admin.Database.ExecuteSqlRawAsync(bootstrapScript);
        }

        await using var app = CreateContext(AppRoleConnectionString(name));
        var counts = await app.Database
            .SqlQuery<int>($"SELECT count(*) AS \"Value\" FROM qahwa_schema_migrations")
            .ToListAsync();

        Assert.Equal(0, counts[0]);
    }
}
