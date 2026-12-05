using Microsoft.Extensions.Options;

namespace Qahwa.Api.Infrastructure.Configuration;

/// <summary>
/// Fail-fast configuration validation at startup: missing connection string or incomplete
/// JWT config stops the app instead of failing on the first request.
/// </summary>
public sealed class StartupValidator
{
    private readonly DatabaseOptions _database;
    private readonly JwtOptions _jwt;
    private readonly IConfiguration _configuration;

    public StartupValidator(
        IOptions<DatabaseOptions> database,
        IOptions<JwtOptions> jwt,
        IConfiguration configuration)
    {
        _database = database.Value;
        _jwt = jwt.Value;
        _configuration = configuration;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> listing every violated contract.</summary>
    public void Validate()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(_database.Qahwa))
        {
            errors.Add(
                "ConnectionStrings:Qahwa is missing. Set it via user-secrets, " +
                "the ConnectionStrings__Qahwa environment variable, or appsettings.");
        }

        // JWT is validated only when Identity/JWT is actually configured (section present).
        if (_configuration.GetSection(JwtOptions.SectionName).Exists())
        {
            if (string.IsNullOrWhiteSpace(_jwt.Issuer))
                errors.Add("Jwt:Issuer is required when the Jwt section is present.");
            if (string.IsNullOrWhiteSpace(_jwt.Audience))
                errors.Add("Jwt:Audience is required when the Jwt section is present.");
            if (string.IsNullOrWhiteSpace(_jwt.SigningKey) || _jwt.SigningKey.Length < 32)
                errors.Add("Jwt:SigningKey is required and must be at least 32 characters when the Jwt section is present.");
            if (_jwt.AccessTokenMinutes <= 0)
                errors.Add("Jwt:AccessTokenMinutes must be a positive integer.");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Invalid application configuration:\n - " + string.Join("\n - ", errors));
        }
    }
}
