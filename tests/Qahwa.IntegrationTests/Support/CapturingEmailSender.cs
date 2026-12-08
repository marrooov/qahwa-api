using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Qahwa.Infrastructure.Email;

namespace Qahwa.IntegrationTests.Support;

/// <summary>
/// Deterministic email capture for integration tests. The production registration is replaced
/// in <see cref="QahwaApiFactory"/> so OTP endpoints exercise the real issuance/consumption
/// logic without touching SMTP or the development outbox.
/// </summary>
public sealed class CapturingEmailSender : IEmailSender
{
    public static readonly CapturingEmailSender Instance = new();

    private readonly ConcurrentDictionary<string, EmailMessage> _latest =
        new(StringComparer.OrdinalIgnoreCase);

    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        _latest[message.To] = message;
        return Task.CompletedTask;
    }

    public EmailMessage? Latest(string recipient) =>
        _latest.TryGetValue(recipient, out var message) ? message : null;

    public string? LatestCode(string recipient)
    {
        var body = Latest(recipient)?.Body;
        return body is null ? null : Regex.Match(body, @"\b(\d{6})\b").Groups[1].Value;
    }
}

public static class Phase9Admin
{
    public const string Username = "phase9_admin";
    public const string Password = "Admin-P@ssw0rd-123";
}
