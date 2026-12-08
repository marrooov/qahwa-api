using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Qahwa.Infrastructure.Email;

/// <summary>SMTP transport. Configuration is read once per send from <see cref="EmailOptions"/>.</summary>
public sealed class SmtpEmailSender(
    IOptions<EmailOptions> options,
    ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        var smtp = options.Value.Smtp;

        using var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = smtp.UseSsl };
        if (!string.IsNullOrWhiteSpace(smtp.Username))
        {
            client.Credentials = new NetworkCredential(smtp.Username, smtp.Password);
        }

        using var mail = new MailMessage(smtp.From, message.To, message.Subject, message.Body);
        await client.SendMailAsync(mail, cancellationToken);

        logger.LogInformation("Sent email subject {Subject} to {Recipient}.", message.Subject, message.To);
    }
}

/// <summary>
/// Development transport: writes a formatted message (including the code in the body) to a
/// directory instead of sending it, and logs the path at Warning so it is easy to find.
/// </summary>
public sealed class DevFileEmailSender(
    IOptions<EmailOptions> options,
    ILogger<DevFileEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        var directory = string.IsNullOrWhiteSpace(options.Value.DevOutboxPath)
            ? Path.Combine(Path.GetTempPath(), "qahwa-email-outbox")
            : options.Value.DevOutboxPath;

        Directory.CreateDirectory(directory);

        var fileName = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.CreateVersion7():N}.eml";
        var path = Path.Combine(directory, fileName);

        var contents = new StringBuilder()
            .AppendLine($"To: {message.To}")
            .AppendLine($"Subject: {message.Subject}")
            .AppendLine($"Date: {DateTime.UtcNow:O}")
            .AppendLine()
            .AppendLine(message.Body)
            .ToString();

        await File.WriteAllTextAsync(path, contents, cancellationToken);

        logger.LogWarning(
            "Email delivery is in development file mode. Wrote message for {Recipient} to {Path}.",
            message.To, path);
    }
}

/// <summary>Production fallback when SMTP is disabled: fails predictably with a 503-mapped exception.</summary>
public sealed class UnconfiguredEmailSender : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default) =>
        throw new EmailNotConfiguredException();
}
