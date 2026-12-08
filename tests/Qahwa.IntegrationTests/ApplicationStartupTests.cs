using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.IntegrationTests.Support;
using Qahwa.Infrastructure.Email;
using Qahwa.Infrastructure.Persistence;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>
/// Hosts the real Program against a disposable PostgreSQL 16 container.
/// The connection string is injected via ConnectionStrings__Qahwa (the documented contract).
/// </summary>
public sealed class QahwaApiFactory : WebApplicationFactory<Program>
{
    private readonly string _connectionString;

    public QahwaApiFactory(string connectionString) => _connectionString = connectionString;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Qahwa", _connectionString);
        builder.UseSetting("Jwt:Issuer", "qahwa-test");
        builder.UseSetting("Jwt:Audience", "qahwa-test-clients");
        builder.UseSetting("Jwt:SigningKey", new string('t', 48));
        builder.UseSetting("Environment", "Development");
        // Tests drive MatchService.SweepAsync explicitly; the periodic worker would race them.
        builder.UseSetting("Gaming:CleanupWorkerEnabled", "false");
        // Same for Progression: tests drive SweepOnceAsync / SettleMatchAsync explicitly.
        builder.UseSetting("Progression:SweeperEnabled", "false");
        // Phase 9: deterministic admin identity and in-memory OTP capture.
        builder.UseSetting("Admin:Usernames:0", Phase9Admin.Username);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(CapturingEmailSender.Instance);
        });
    }

    /// <summary>Creates a scope for direct DbContext access.</summary>
    public IServiceScope CreateScope() => Services.CreateScope();
}

[Collection("postgres")]
public class ApplicationStartupTests : IDisposable
{
    private readonly QahwaApiFactory _factory;

    public ApplicationStartupTests(PostgresFixture postgres)
    {
        _factory = new QahwaApiFactory(postgres.ConnectionString);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _factory.Dispose();
    }

    [Fact]
    public async Task Application_starts_and_serves_requests()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Liveness_endpoint_does_not_depend_on_database()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/health/live");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"status\":\"healthy\"", body, StringComparison.Ordinal);
        // No database internals in liveness payload.
        Assert.DoesNotContain("PostgreSQL", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Host=", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Readiness_endpoint_reports_healthy_with_database()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/health/ready");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"status\":\"healthy\"", body, StringComparison.Ordinal);
        // Must not leak connection details even when healthy.
        Assert.DoesNotContain("Host=", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Password", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Health_payload_never_contains_exception_details()
    {
        using var client = _factory.CreateClient();

        foreach (var path in new[] { "/health/live", "/health/ready" })
        {
            var response = await client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();

            Assert.DoesNotContain("Exception", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("stack", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SELECT", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Database_connectivity_works_via_ef()
    {
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();

        Assert.True(await db.Database.CanConnectAsync());
        // Shared disposable container: assert the seeded schema is visible through EF rather
        // than assuming an empty table (other tests in this collection create users).
        Assert.Equal(20, await db.LevelDefinitions.CountAsync());
    }

    [Fact]
    public void Configuration_contract_is_satisfied()
    {
        var configuration = _factory.Services.GetRequiredService<IConfiguration>();

        Assert.False(string.IsNullOrWhiteSpace(configuration.GetConnectionString("Qahwa")));
    }

    [Fact]
    public void Authentication_and_authorization_are_registered()
    {
        // Not silently omitted: both middleware are in the pipeline (WS4).
        using var scope = _factory.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAuthenticationService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>());
    }

    [Fact]
    public void SignalR_hub_service_is_registered()
    {
        Assert.NotNull(_factory.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<
            Qahwa.Api.Infrastructure.Realtime.QahwaHub>>());
    }

    [Fact]
    public async Task OpenApi_document_is_served()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/openapi/v1.json");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Swagger_ui_is_served_separately_from_openapi()
    {
        using var client = _factory.CreateClient();

        var ui = await client.GetAsync("/swagger/index.html");

        Assert.Equal(System.Net.HttpStatusCode.OK, ui.StatusCode);
    }

    [Fact]
    public async Task Unauthorized_hub_connection_is_rejected()
    {
        using var client = _factory.CreateClient();

        // /hubs/qahwa requires authorization; no token → 401.
        var response = await client.GetAsync("/hubs/qahwa/negotiate");

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_route_returns_problem_details_not_html()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/definitely-not-a-route");

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("application/problem", response.Content.Headers.ContentType?.MediaType ?? string.Empty,
            StringComparison.Ordinal);
    }
}
