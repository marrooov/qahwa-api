using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Qahwa.Modules.Identity;

/// <summary>Argon2id PHC helper. Costs: 64 MiB memory, 3 iterations, 2 lanes; a 16-byte salt is unique per password.</summary>
public static class PasswordHasher
{
    private const int MemoryKb = 65_536;
    private const int Iterations = 3;
    private const int Parallelism = 2;
    private const int HashBytes = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Derive(password, salt, MemoryKb, Iterations, Parallelism);
        return $"$argon2id$v=19$m={MemoryKb},t={Iterations},p={Parallelism}${Base64(salt)}${Base64(hash)}";
    }

    public static bool Verify(string password, string encoded)
    {
        try
        {
            var parts = encoded.Split('$');
            if (parts.Length != 6 || parts[1] != "argon2id" || parts[2] != "v=19") return false;
            var values = parts[3].Split(',').ToDictionary(x => x[..x.IndexOf('=')], x => int.Parse(x[(x.IndexOf('=') + 1)..]));
            var salt = FromBase64(parts[4]);
            var expected = FromBase64(parts[5]);
            var actual = Derive(password, salt, values["m"], values["t"], values["p"], expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception) { return false; }
    }

    private static byte[] Derive(string password, byte[] salt, int memory, int iterations, int parallelism, int hashBytes = HashBytes)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password)) { Salt = salt, MemorySize = memory, Iterations = iterations, DegreeOfParallelism = parallelism };
        return argon.GetBytes(hashBytes);
    }

    private static string Base64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] FromBase64(string data) => Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/') + new string('=', (4 - data.Length % 4) % 4));
}

public static class RefreshTokenSecurity
{
    public static string Generate() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
}
