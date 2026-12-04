using FluentValidation;
using Qahwa.Modules.Identity;
using Xunit;

namespace Qahwa.UnitTests;

public sealed class IdentitySecurityTests
{
    [Fact]
    public void Argon2id_phc_hash_verifies_only_the_original_password()
    {
        var hash = PasswordHasher.Hash("CorrectHorseBatteryStaple!");

        Assert.StartsWith("$argon2id$v=19$m=65536,t=3,p=2$", hash, StringComparison.Ordinal);
        Assert.True(PasswordHasher.Verify("CorrectHorseBatteryStaple!", hash));
        Assert.False(PasswordHasher.Verify("incorrect", hash));
    }

    [Fact]
    public void Tampered_argon_hash_is_rejected()
    {
        var hash = PasswordHasher.Hash("CorrectHorseBatteryStaple!");
        // Tamper in the middle of the payload: the final base64 character can carry only
        // padding bits, so changing it sometimes decodes to the identical bytes.
        const int index = 24;
        var tampered = hash[..index] + (hash[index] == 'A' ? 'B' : 'A') + hash[(index + 1)..];

        Assert.False(PasswordHasher.Verify("CorrectHorseBatteryStaple!", tampered));
    }

    [Fact]
    public void Refresh_tokens_are_random_and_only_sha256_hashes_are_persistable()
    {
        var first = RefreshTokenSecurity.Generate();
        var second = RefreshTokenSecurity.Generate();
        var hash = RefreshTokenSecurity.Hash(first);

        Assert.NotEqual(first, second);
        Assert.Matches("^[a-f0-9]{64}$", hash);
        Assert.NotEqual(first, hash);
    }

    [Fact]
    public async Task Registration_validation_rejects_short_password_and_invalid_email()
    {
        var validation = await new RegisterRequestValidator().ValidateAsync(new RegisterRequest("ab", null, "not-an-email", "short"));

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, e => e.PropertyName == nameof(RegisterRequest.Username));
        Assert.Contains(validation.Errors, e => e.PropertyName == nameof(RegisterRequest.Email));
        Assert.Contains(validation.Errors, e => e.PropertyName == nameof(RegisterRequest.Password));
    }
}
