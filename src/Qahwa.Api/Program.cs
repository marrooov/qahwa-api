using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Qahwa.Api.Infrastructure.Configuration;
using Qahwa.Api.Infrastructure.Events;
using Qahwa.Api.Infrastructure.Exceptions;
using Qahwa.Api.Infrastructure.Health;
using Qahwa.Api.Infrastructure.Realtime;
using Qahwa.Api.Infrastructure.Startup;
using Qahwa.Api.Infrastructure.Storage;
using Qahwa.BuildingBlocks.DomainEvents;
using Qahwa.Infrastructure.Email;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Migrations;
using Qahwa.Modules.Admin;
using Qahwa.Modules.Gaming;
using Qahwa.Modules.Identity;
using Qahwa.Modules.Messaging;
using Qahwa.Modules.Notifications;
using Qahwa.Modules.Progression;
using Qahwa.Modules.Profiles;
using Qahwa.Modules.Social;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Configuration contract
//   ConnectionStrings:Qahwa  → env var ConnectionStrings__Qahwa
//   (Docker Compose .env feeds compose only; local runs use user-secrets/env vars.)
// ---------------------------------------------------------------------------
builder.Services.AddOptions<DatabaseOptions>()
    .Bind(builder.Configuration.GetSection(DatabaseOptions.SectionName))
    .Validate(o => !string.IsNullOrWhiteSpace(o.Qahwa), "ConnectionStrings:Qahwa is required.")
    .ValidateOnStart();
builder.Services.AddOptions<JwtOptions>()
    .Bind(builder.Configuration.GetSection(JwtOptions.SectionName))
    .ValidateOnStart();
builder.Services.Configure<IdentityJwtOptions>(builder.Configuration.GetSection(IdentityJwtOptions.SectionName));

var rateLimitConfig = builder.Configuration.GetSection(RateLimitOptions.SectionName).Get<RateLimitOptions>()
    ?? new RateLimitOptions();
builder.Services.Configure<CorsOptions>(builder.Configuration.GetSection(CorsOptions.SectionName));
builder.Services.Configure<R2Options>(builder.Configuration.GetSection(R2Options.SectionName));
builder.Services.AddSingleton<IAvatarStorage, R2AvatarStorage>();
builder.Services.AddSingleton<StartupValidator>();

// Phase 9: email transport selection. SMTP when configured; development file outbox otherwise;
// production without SMTP fails OTP endpoints with 503 EMAIL_NOT_CONFIGURED.
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.SectionName));
var emailOptions = builder.Configuration.GetSection(EmailOptions.SectionName).Get<EmailOptions>()
    ?? new EmailOptions();
if (emailOptions.Smtp.Enabled && !string.IsNullOrWhiteSpace(emailOptions.Smtp.Host))
{
    builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
}
else if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<IEmailSender, DevFileEmailSender>();
}
else
{
    builder.Services.AddSingleton<IEmailSender, UnconfiguredEmailSender>();
}
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.Configure<GamingOptions>(builder.Configuration.GetSection(GamingOptions.SectionName));

// ---------------------------------------------------------------------------
// Persistence: single canonical context; schema comes from database/init, never EF migrations.
// ---------------------------------------------------------------------------
var connectionString = builder.Configuration.GetConnectionString("Qahwa")
    ?? throw new InvalidOperationException(
        "ConnectionStrings:Qahwa is missing. Set ConnectionStrings__Qahwa, user-secrets, or appsettings.");

builder.Services.AddDbContext<QahwaDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddScoped<MigrationRunner>();

// ---------------------------------------------------------------------------
// Modules (composition root registers modules; modules never reference each other)
// ---------------------------------------------------------------------------
builder.Services.AddIdentityModule();
builder.Services.AddProfilesModule();
builder.Services.AddProfilesVerticalSlice();
builder.Services.AddSocialModule();
builder.Services.AddMessagingModule();
builder.Services.AddGamingModule();
builder.Services.AddProgressionModule(builder.Configuration);
builder.Services.AddNotificationsModule();
builder.Services.AddAdminModule(builder.Configuration);

// ---------------------------------------------------------------------------
// ProblemDetails + centralized exception handling (SQLSTATE-aware)
// ---------------------------------------------------------------------------
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = ctx =>
    {
        ctx.ProblemDetails.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier;
    };
});
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

// ---------------------------------------------------------------------------
// Structured logging (console JSON in production; readable console in Development)
// ---------------------------------------------------------------------------
builder.Logging.ClearProviders();
if (builder.Environment.IsDevelopment())
{
    builder.Logging.AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "HH:mm:ss ";
    });
}
else
{
    builder.Logging.AddJsonConsole(o =>
    {
        o.IncludeScopes = true;
        o.TimestampFormat = "O";
    });
}

// ---------------------------------------------------------------------------
// JWT authentication — enabled only when Jwt config is present (validated at startup)
// ---------------------------------------------------------------------------
var jwtSection = builder.Configuration.GetSection(JwtOptions.SectionName);
var jwtConfigured = jwtSection.Exists();

if (jwtConfigured)
{
    var jwt = jwtSection.Get<JwtOptions>()!;
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = jwt.Issuer,
                ValidateAudience = true,
                ValidAudience = jwt.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
            };
            // SignalR connects via the access_token query parameter, not the Authorization header.
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;
                    if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                    {
                        context.Token = accessToken;
                    }
                    return Task.CompletedTask;
                },
            };
        });
}
else
{
    // No JWT config yet: still register authentication so UseAuthentication is never
    // silently omitted and [Authorize] fails closed (401) instead of being skipped.
    builder.Services.AddAuthentication();
}

// Phase 9 WS3: config-based admin policy (Admin:Usernames, case-insensitive).
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AdminPolicies.Admin, policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new AdminRequirement()));
});

// ---------------------------------------------------------------------------
// CORS: only configured browser origins. Flutter native clients send no Origin
// header and pass through unaffected (they are not browser-origin clients).
// ---------------------------------------------------------------------------
var corsOptions = builder.Configuration.GetSection(CorsOptions.SectionName).Get<CorsOptions>()
    ?? new CorsOptions();
builder.Services.AddCors(options =>
{
    if (corsOptions.AllowedOrigins.Length > 0)
    {
        options.AddPolicy("configured", policy => policy
            .WithOrigins(corsOptions.AllowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
    }
});

// ---------------------------------------------------------------------------
// Rate limiting: separate anonymous vs authenticated budgets
// ---------------------------------------------------------------------------
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("anon", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rateLimitConfig.AnonymousPermitLimit,
                Window = TimeSpan.FromSeconds(rateLimitConfig.WindowSeconds),
            }));

    options.AddPolicy("auth", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.User.Identity?.Name
                ?? httpContext.User.FindFirst("sub")?.Value
                ?? httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rateLimitConfig.AuthenticatedPermitLimit,
                Window = TimeSpan.FromSeconds(rateLimitConfig.WindowSeconds),
            }));

    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            type = "https://httpstatuses.com/429",
            title = "Too many requests.",
            status = 429,
        }, cancellationToken);
    };
});

// ---------------------------------------------------------------------------
// API documentation: OpenAPI generation + Swashbuckle UI as separate concerns
// ---------------------------------------------------------------------------
builder.Services.AddOpenApi();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Qahwa API",
        Version = "v1",
        Description = "Qahwa backend — modular monolith foundation.",
    });
    if (jwtConfigured)
    {
        options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Paste the access token (without the 'Bearer ' prefix).",
        });
        options.AddSecurityRequirement(_ => new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecuritySchemeReference("Bearer"),
                new List<string>()
            },
        });
    }
});

// ---------------------------------------------------------------------------
// SignalR foundation (WS5) — business events land with their modules
// ---------------------------------------------------------------------------
builder.Services.AddSignalR();
builder.Services.AddSingleton<IMessagingRealtimeNotifier, SignalRMessagingRealtimeNotifier>();
builder.Services.AddSingleton<IGamingRealtimeNotifier, SignalRGamingRealtimeNotifier>();
builder.Services.AddSingleton<IProgressionRealtimeNotifier, SignalRProgressionRealtimeNotifier>();
builder.Services.AddSingleton<HubConnectionRegistry>();
builder.Services.AddSingleton<INotificationRealtimeNotifier, SignalRNotificationRealtimeNotifier>();
builder.Services.AddSingleton<IIdentitySessionTerminator, SignalRIdentitySessionTerminator>();

// In-process domain events (spec rule #2): Gaming publishes MatchEnded post-commit;
// Progression (Phase 7) registers the settlement handler without a module reference.
builder.Services.AddSingleton<IDomainEventPublisher, InProcessDomainEventPublisher>();

// ---------------------------------------------------------------------------
// Health: /health/live (no DB) and /health/ready (cheap DB probe)
// ---------------------------------------------------------------------------
builder.Services.AddHealthChecks()
    .AddCheck<LivenessHealthCheck>("liveness", tags: ["live"])
    .AddCheck<ReadinessHealthCheck>("readiness", tags: ["ready"]);

var app = builder.Build();

// Fail fast on broken configuration before serving traffic.
app.Services.GetRequiredService<StartupValidator>().Validate();

// Phase 9 WS0: apply ordered SQL migrations (default on) and verify checksums before serving.
// Transient connection failures retry with backoff; 42501 logs CRITICAL and fails fast.
var applyMigrationsOnStartup = app.Configuration.GetValue<bool?>("Database:ApplyMigrationsOnStartup") ?? true;
await StartupMigrations.RunAsync(
    app.Services, applyMigrationsOnStartup, app.Logger, app.Lifetime.ApplicationStopping);

// Trusted proxy: honor X-Forwarded-* only when explicitly enabled (Kestrel/forwarded headers).
var forwardHeaders = app.Configuration.GetValue<bool>("ForwardedHeaders:Enabled");
if (forwardHeaders)
{
    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
    });
}

app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Swagger UI (separate package) at /swagger — served in all environments for the
// foundation phase; gate behind Development before production launch.
app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/openapi/v1.json", "Qahwa API v1");
    options.RoutePrefix = "swagger";
});

// CORS before auth; authentication must run before authorization.
if (corsOptions.AllowedOrigins.Length > 0)
{
    app.UseCors("configured");
}
app.UseAuthentication();
app.UseAuthorization();

app.UseRateLimiter();

app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live"),
    ResponseWriter = HealthResponseWriter.WriteAsync,
}).AllowAnonymous();

app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteAsync,
}).AllowAnonymous();

app.MapHub<QahwaHub>("/hubs/qahwa").RequireAuthorization();
app.MapIdentityEndpoints();
app.MapProfilesEndpoints();
app.MapSocialEndpoints();
app.MapMessagingEndpoints();
app.MapGamingEndpoints();
app.MapProgressionEndpoints();
app.MapNotificationEndpoints();
app.MapAdminEndpoints();

app.Run();

/// <summary>Exposed for WebApplicationFactory-based integration tests.</summary>
public partial class Program;
