using System.Security.Cryptography;
using System.Text;

namespace Qahwa.Modules.Identity;

/// <summary>
/// Numeric one-time codes. Raw codes are never persisted or logged: only the lowercase
/// 64-character SHA-256 hex digest is stored in <c>verification_codes.code_hash</c>.
/// </summary>
public static class OtpCode
{
    public const int Length = 6;
    public const int LifetimeMinutes = 10;
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    public const short MaxAttempts = 5;

    public static string Generate() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public static string Hash(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();

    public static bool Matches(string code, string storedHash)
    {
        var computed = Hash(code.Trim());
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(computed),
            Encoding.UTF8.GetBytes(storedHash));
    }
}
