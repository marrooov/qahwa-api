using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Qahwa.Infrastructure.Email;
using Qahwa.Modules.Admin;
using Qahwa.Modules.Identity;
using Qahwa.Modules.Notifications;
using Qahwa.Modules.Progression;
using Xunit;

namespace Qahwa.UnitTests;

public class Phase9UnitTests
{
    // ---------------------------------------------------------------------
    // OTP
    // ---------------------------------------------------------------------

    [Fact]
    public void Otp_codes_are_six_numeric_digits()
    {
        for (var i = 0; i < 100; i++)
        {
            var code = OtpCode.Generate();
            Assert.Equal(6, code.Length);
            Assert.True(code.All(char.IsAsciiDigit), $"'{code}' is not numeric.");
            Assert.InRange(int.Parse(code), 0, 999_999);
        }
    }

    [Fact]
    public void Otp_hash_is_lowercase_sha256_hex_and_never_the_raw_code()
    {
        var code = "042731";
        var hash = OtpCode.Hash(code);

        Assert.Equal(64, hash.Length);
        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.NotEqual(code, hash);
        Assert.Equal(hash, OtpCode.Hash(code)); // deterministic
        Assert.NotEqual(OtpCode.Hash("042732"), hash);
        Assert.True(OtpCode.Matches(code, hash));
        Assert.True(OtpCode.Matches($"  {code}  ", hash));
        Assert.False(OtpCode.Matches("999999", hash));
    }

    [Fact]
    public void Notification_policy_never_notifies_the_actor_about_their_own_action()
    {
        var userId = Guid.CreateVersion7();
        Assert.False(NotificationPolicy.ShouldNotify(userId, userId));
        Assert.True(NotificationPolicy.ShouldNotify(userId, Guid.CreateVersion7()));
        Assert.True(NotificationPolicy.ShouldNotify(userId, null));
    }

    // ---------------------------------------------------------------------
    // Daily bonus UTC day boundary
    // ---------------------------------------------------------------------

    [Fact]
    public void Daily_bonus_uses_utc_midnight_as_the_boundary()
    {
        var beforeMidnight = new DateTimeOffset(2026, 12, 8, 23, 59, 59, TimeSpan.Zero);
        var afterMidnight = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc), DailyBonusClock.NextUtcMidnight(beforeMidnight));
        Assert.Equal(new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc), DailyBonusClock.NextUtcMidnight(afterMidnight));

        Assert.True(DailyBonusClock.IsSameUtcDay(
            new DateTime(2026, 12, 9, 1, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 9, 23, 59, 0, DateTimeKind.Utc)));
        Assert.False(DailyBonusClock.IsSameUtcDay(
            new DateTime(2026, 12, 9, 23, 59, 59, DateTimeKind.Utc),
            new DateTime(2026, 12, 10, 0, 0, 1, DateTimeKind.Utc)));
    }

    // ---------------------------------------------------------------------
    // Admin authorization
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("admin", true)]
    [InlineData("ADMIN", true)]
    [InlineData(" Admin ", true)]
    [InlineData("someone", false)]
    public async Task Admin_handler_grants_only_configured_usernames(string username, bool expected)
    {
        var handler = new AdminAuthorizationHandler(
            new StaticOptionsMonitor<AdminOptions>(new AdminOptions { Usernames = ["Admin"] }));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("username", username)], authenticationType: "test"));
        var context = new AuthorizationHandlerContext([new AdminRequirement()], principal, resource: null);

        await handler.HandleAsync(context);

        Assert.Equal(expected, context.HasSucceeded);
    }

    [Fact]
    public async Task Admin_handler_denies_anonymous_and_unconfigured_callers()
    {
        var handler = new AdminAuthorizationHandler(
            new StaticOptionsMonitor<AdminOptions>(new AdminOptions()));

        var anonymous = new AuthorizationHandlerContext(
            [new AdminRequirement()], new ClaimsPrincipal(new ClaimsIdentity()), null);
        await handler.HandleAsync(anonymous);
        Assert.False(anonymous.HasSucceeded);

        var named = new AuthorizationHandlerContext(
            [new AdminRequirement()],
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test")),
            null);
        await handler.HandleAsync(named);
        Assert.False(named.HasSucceeded);
    }

    // ---------------------------------------------------------------------
    // Dev file email sender
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Dev_file_email_sender_writes_message_including_the_code()
    {
        var directory = Path.Combine(Path.GetTempPath(), "qahwa-email-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sender = new DevFileEmailSender(
                Options.Create(new EmailOptions { DevOutboxPath = directory }),
                NullLogger<DevFileEmailSender>.Instance);

            await sender.SendAsync(new EmailMessage(
                "dev@example.test", "Your Qahwa verification code", "Your code is 123456."));

            var file = Assert.Single(Directory.GetFiles(directory, "*.eml"));
            var contents = await File.ReadAllTextAsync(file);
            Assert.Contains("To: dev@example.test", contents);
            Assert.Contains("Subject: Your Qahwa verification code", contents);
            Assert.Contains("123456", contents);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
