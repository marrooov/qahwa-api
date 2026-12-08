namespace Qahwa.Infrastructure.Email;

/// <summary>
/// Delivery configuration for OTP mail. <c>Email:Smtp:Enabled</c> selects SMTP; in Development an
/// unconfigured sender writes messages to <see cref="DevOutboxPath"/> instead. Production with no
/// SMTP configuration fails with <see cref="EmailNotConfiguredException"/> (HTTP 503).
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>Directory for the development file outbox. Defaults to %TEMP%/qahwa-email-outbox.</summary>
    public string DevOutboxPath { get; set; } = Path.Combine(Path.GetTempPath(), "qahwa-email-outbox");

    public SmtpOptions Smtp { get; set; } = new();
}

public sealed class SmtpOptions
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string From { get; set; } = "no-reply@qahwa.local";
    public bool Enabled { get; set; }
    public bool UseSsl { get; set; } = true;
}

/// <summary>A plain-text transactional message. Bodies never contain secrets other than the OTP.</summary>
public sealed record EmailMessage(string To, string Subject, string Body);

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default);
}

/// <summary>Raised when Production has no usable email transport; maps to 503 EMAIL_NOT_CONFIGURED.</summary>
public sealed class EmailNotConfiguredException()
    : Exception("Email delivery is not configured. Set Email:Smtp:Enabled and Email:Smtp:Host.");
