using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Email;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Identity;

/// <summary>
/// OTP lifecycle over <c>verification_codes</c> (spec §3, one live code per user+purpose via
/// <c>ux_verification_codes_active</c>):
/// <list type="bullet">
///   <item>Issuance rejects a request within 60 s of the live code (429), revokes all active rows
///         for the purpose, then inserts the new hash — with one unique-violation retry.</item>
///   <item>Consumption locks the candidate row <c>FOR UPDATE</c>; a wrong code increments
///         <c>attempt_count</c> and commits, revoking at 5 attempts; a valid code is marked
///         consumed in the same transaction as the caller's state change.</item>
/// </list>
/// Raw codes are only ever passed to the email sender.
/// </summary>
internal sealed class OtpService(
    QahwaDbContext db,
    IClock clock,
    IEmailSender emailSender,
    ILogger<OtpService> logger)
{
    public async Task<OtpIssueOutcome> IssueAsync(
        Guid userId,
        VerificationPurpose purpose,
        string recipientEmail,
        CancellationToken ct)
    {
        var now = clock.UtcNow.UtcDateTime;
        var expiresAt = now.AddMinutes(OtpCode.LifetimeMinutes);
        var purposeValue = (short)purpose;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            var inCooldown = await db.VerificationCodes.AsNoTracking()
                .AnyAsync(c => c.UserId == userId
                            && c.Purpose == purpose
                            && c.ConsumedAt == null
                            && c.RevokedAt == null
                            && c.CreatedAt > now - OtpCode.ResendCooldown, ct);

            if (inCooldown)
            {
                await tx.RollbackAsync(ct);
                return new OtpIssueOutcome(429, "OTP_RESEND_COOLDOWN");
            }

            // Supersede before insert: the active unique index has no NOW() predicate.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE qahwa.verification_codes
                SET revoked_at = {now}
                WHERE user_id = {userId}
                  AND purpose = {purposeValue}
                  AND consumed_at IS NULL
                  AND revoked_at IS NULL
                """, ct);

            var code = OtpCode.Generate();
            db.VerificationCodes.Add(new VerificationCode
            {
                Id = Guid.CreateVersion7(),
                UserId = userId,
                Purpose = purpose,
                CodeHash = OtpCode.Hash(code),
                AttemptCount = 0,
                ExpiresAt = expiresAt,
                CreatedAt = now,
            });

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex) && attempt == 0)
            {
                // 23505 backstop: a concurrent issuance won the active-code index. Retry once.
                db.ChangeTracker.Clear();
                logger.LogWarning("OTP issuance unique violation for user {UserId} purpose {Purpose}; retrying once.", userId, purpose);
                continue;
            }

            // Post-commit delivery. Production without a transport surfaces 503 to the caller.
            try
            {
                var message = purpose == VerificationPurpose.EmailVerification
                    ? OtpMessages.Verification(recipientEmail, code)
                    : OtpMessages.PasswordReset(recipientEmail, code);
                await emailSender.SendAsync(message, ct);
            }
            catch (EmailNotConfiguredException)
            {
                logger.LogError("OTP issued for user {UserId} but email delivery is not configured.", userId);
                return new OtpIssueOutcome(503, "EMAIL_NOT_CONFIGURED");
            }

            return new OtpIssueOutcome(202);
        }

        return new OtpIssueOutcome(429, "OTP_RESEND_COOLDOWN");
    }

    /// <summary>
    /// Locks the live candidate and validates it. On success the row is marked consumed and
    /// <paramref name="onConsumed"/> runs inside the same transaction before the single commit.
    /// </summary>
    public async Task<OtpConsumeOutcome> ConsumeAsync(
        Guid userId,
        VerificationPurpose purpose,
        string code,
        Func<CancellationToken, Task>? onConsumed,
        CancellationToken ct)
    {
        var now = clock.UtcNow.UtcDateTime;
        var purposeValue = (short)purpose;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var candidate = await db.VerificationCodes
            .FromSqlInterpolated($"""
                SELECT * FROM qahwa.verification_codes
                WHERE user_id = {userId}
                  AND purpose = {purposeValue}
                  AND consumed_at IS NULL
                  AND revoked_at IS NULL
                ORDER BY created_at DESC
                LIMIT 1
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(ct);

        if (candidate is null)
        {
            await tx.RollbackAsync(ct);
            return new OtpConsumeOutcome(400, "OTP_INVALID");
        }

        if (candidate.ExpiresAt <= now)
        {
            await tx.RollbackAsync(ct);
            return new OtpConsumeOutcome(400, "OTP_EXPIRED");
        }

        if (!OtpCode.Matches(code, candidate.CodeHash))
        {
            candidate.AttemptCount = (short)(candidate.AttemptCount + 1);
            if (candidate.AttemptCount >= OtpCode.MaxAttempts)
            {
                candidate.RevokedAt = now;
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new OtpConsumeOutcome(400, "OTP_INVALID");
        }

        candidate.ConsumedAt = now;
        if (onConsumed is not null) await onConsumed(ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new OtpConsumeOutcome(204);
    }

    private static bool IsUniqueViolation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.GetType().GetProperty("SqlState")?.GetValue(current) as string == "23505")
                return true;
        }
        return false;
    }
}
