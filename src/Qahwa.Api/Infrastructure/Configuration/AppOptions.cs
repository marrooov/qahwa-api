namespace Qahwa.Api.Infrastructure.Configuration;

/// <summary>
/// Connection string contract: ConnectionStrings:Qahwa (env var ConnectionStrings__Qahwa).
/// Docker Compose .env only feeds compose — local dotnet run needs user-secrets or explicit env vars.
/// </summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "ConnectionStrings";

    public string Qahwa { get; set; } = string.Empty;
}

/// <summary>JWT settings. When TokenValidationParameters are incomplete the app fails fast at startup.</summary>
public sealed class JwtOptions
{
    public const string SectionName = "Jwt";

    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    /// <summary>Symmetric signing key. Must be present and at least 32 bytes when JWT auth is enabled.</summary>
    public string SigningKey { get; set; } = string.Empty;
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 30;
}

/// <summary>Baseline rate-limit policy knobs.</summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimiting";

    public int AnonymousPermitLimit { get; set; } = 30;
    public int AuthenticatedPermitLimit { get; set; } = 120;
    public int WindowSeconds { get; set; } = 60;
}

/// <summary>
/// CORS: only configured browser origins are allowed. Flutter native clients send no
/// Origin header and are unaffected (they are not browser-origin clients).
/// </summary>
public sealed class CorsOptions
{
    public const string SectionName = "Cors";

    /// <summary>Browser origins to allow, e.g. http://localhost:5173. Empty = CORS disabled.</summary>
    public string[] AllowedOrigins { get; set; } = [];
}
