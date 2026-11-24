namespace Qahwa.Modules.Identity;

/// <summary>JWT settings bound by the API composition root; duplicated as a module contract to avoid a module-to-API dependency.</summary>
public sealed class IdentityJwtOptions
{
    public const string SectionName = "Jwt";
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string SigningKey { get; set; } = string.Empty;
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 30;
}
