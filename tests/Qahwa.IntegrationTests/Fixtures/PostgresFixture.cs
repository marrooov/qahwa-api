using DotNet.Testcontainers.Builders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Migrations;
using Testcontainers.PostgreSql;
using Xunit;

namespace Qahwa.IntegrationTests.Fixtures;

/// <summary>
/// Disposable PostgreSQL 16 container, initialized from database/init/01_schema.sql.
/// The canonical script is copied into /docker-entrypoint-initdb.d/ before start so the
/// postgres entrypoint executes it with full psql semantics (\set, \gset, \if, DO $$ blocks).
///
/// Every run gets a fresh container destroyed afterwards — NEVER the qahwa-postgres
/// dev container or the qahwa-api_qahwa_pgdata volume.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        // Map before start: the entrypoint runs /docker-entrypoint-initdb.d/*.sql on first boot.
        var schema = new FileInfo(SchemaPaths.InitSchema);
        if (!schema.Exists)
        {
            throw new FileNotFoundException(
                $"Canonical schema not found at {schema.FullName}. " +
                "Integration tests require database/init/01_schema.sql.");
        }

        _container = new PostgreSqlBuilder("postgres:16")
            .WithReuse(false) // always disposable — never reuse dev state
            .WithResourceMapping(
                FilePath.Of(schema.FullName),
                DirectoryPath.Of("/docker-entrypoint-initdb.d"))
            .Build();

        await _container.StartAsync();
        ConnectionString = _container.GetConnectionString();

        // Apply versioned migrations (e.g. 0001_matchmaking_queue.sql) so migration-only
        // tables exist for schema-contract and matchmaking integration tests.
        var options = new DbContextOptionsBuilder<QahwaDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;
        await using var db = new QahwaDbContext(options);
        var runner = new MigrationRunner(db, NullLogger<MigrationRunner>.Instance, SchemaPaths.MigrationsDirectory);
        await runner.ApplyPendingAsync();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
            _container = null;
        }
    }
}

[CollectionDefinition("postgres")]
public class PostgresCollection : ICollectionFixture<PostgresFixture>;

/// <summary>Locates repository database scripts regardless of test working directory.</summary>
public static class SchemaPaths
{
    public static string RepositoryRoot
    {
        get
        {
            var dir = AppContext.BaseDirectory;
            for (var i = 0; i < 10 && dir is not null; i++)
            {
                if (File.Exists(Path.Combine(dir, "database", "init", "01_schema.sql")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
            throw new DirectoryNotFoundException(
                "Could not locate repository root containing database/init/01_schema.sql.");
        }
    }

    public static string InitSchema => Path.Combine(RepositoryRoot, "database", "init", "01_schema.sql");
    public static string MigrationsDirectory => Path.Combine(RepositoryRoot, "database", "migrations");
}
