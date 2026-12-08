using System.Net;
using System.Net.Http.Json;
using DotNet.Testcontainers.Builders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qahwa.Infrastructure.Persistence;
using Qahwa.IntegrationTests.Fixtures;
using Testcontainers.PostgreSql;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>
/// WS0 regression: a database initialized with ONLY <c>database/init/01_schema.sql</c> (no manual
/// MigrationRunner call in the fixture) must be migrated by application startup, so
/// <c>qahwa.matchmaking_queue</c> exists and matchmaking works.
/// </summary>
[Collection("postgres")]
public sealed class FreshSchemaStartupTests : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private QahwaApiFactory? _factory;

    public async Task InitializeAsync()
    {
        var schema = new FileInfo(SchemaPaths.InitSchema);
        if (!schema.Exists)
            throw new FileNotFoundException($"Canonical schema not found at {schema.FullName}.");

        _container = new PostgreSqlBuilder("postgres:16")
            .WithReuse(false)
            .WithResourceMapping(
                FilePath.Of(schema.FullName),
                DirectoryPath.Of("/docker-entrypoint-initdb.d"))
            .Build();

        await _container.StartAsync();
        _factory = new QahwaApiFactory(_container.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        _factory?.Dispose();
        if (_container is not null) await _container.DisposeAsync();
    }

    [Fact]
    public async Task Startup_applies_pending_migrations_on_a_schema_only_database()
    {
        using var client = _factory!.CreateClient(); // host build runs StartupMigrations

        using (var scope = _factory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();

            var table = await db.Database
                .SqlQuery<string>($"SELECT to_regclass('qahwa.matchmaking_queue')::text AS \"Value\"")
                .SingleAsync();
            Assert.False(string.IsNullOrWhiteSpace(table));

            var versions = await db.Database
                .SqlQuery<string>($"SELECT version AS \"Value\" FROM qahwa_schema_migrations")
                .ToListAsync();
            Assert.Contains("0001", versions);
        }

        var username = "p9_fresh";
        var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            username,
            email = "p9_fresh@phase9.test",
            password = "Fresh-P@ssw0rd-123",
        });
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = username,
            password = "Fresh-P@ssw0rd-123",
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var tokens = await login.Content.ReadFromJsonAsync<TokenPayload>();
        Assert.NotNull(tokens);

        using var authed = _factory.CreateClient();
        authed.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", tokens!.AccessToken);

        var queue = await authed.PostAsJsonAsync("/api/matchmaking/queue", new { gameType = 1 });
        Assert.Equal(HttpStatusCode.Accepted, queue.StatusCode);
    }

    private sealed record TokenPayload(string AccessToken);
}
