using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Identity;

/// <summary>
/// Email verification and password lifecycle (Phase 9 WS2). Password resets revoke every session
/// and refresh token, then terminate the user's live SignalR transports through the composition
/// root's <see cref="IIdentitySessionTerminator"/>.
/// </summary>
internal sealed class IdentitySecurityService(
    QahwaDbContext db,
    IClock clock,
    OtpService otp,
    IIdentitySessionTerminator terminator,
    ILogger<IdentitySecurityService> logger)
{
    public async Task<IdentityOutcome> RequestEmailVerificationAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return new IdentityOutcome(404, "USER_NOT_FOUND");

        if (user.EmailVerified)
            return new IdentityOutcome(200, Value: new { alreadyVerified = true });

        var issue = await otp.IssueAsync(user.Id, VerificationPurpose.EmailVerification, user.Email, ct);
        return new IdentityOutcome(issue.StatusCode, issue.Code);
    }

    public async Task<IdentityOutcome> ConfirmEmailAsync(Guid userId, string code, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return new IdentityOutcome(404, "USER_NOT_FOUND");

        if (user.EmailVerified)
            return new IdentityOutcome(200, Value: new { alreadyVerified = true });

        var now = clock.UtcNow.UtcDateTime;
        var consume = await otp.ConsumeAsync(
            userId,
            VerificationPurpose.EmailVerification,
            code,
            _ =>
            {
                user.EmailVerified = true;
                user.UpdatedAt = now;
                return Task.CompletedTask;
            },
            ct);

        return consume.IsSuccess ? new IdentityOutcome(204) : new IdentityOutcome(400, consume.Code);
    }

    /// <summary>Always answers 202 — an unknown identifier is indistinguishable from a known one.</summary>
    public async Task<IdentityOutcome> ForgotPasswordAsync(string identifier, CancellationToken ct)
    {
        var normalized = identifier.Trim().ToLowerInvariant();
        var user = await db.Users.AsNoTracking()
            .SingleOrDefaultAsync(u => u.NormalizedEmail == normalized || u.NormalizedUsername == normalized, ct);

        if (user is not null)
        {
            // Cooldown/transport failures are intentionally swallowed: surfacing them would leak
            // whether the account exists (anti-enumeration contract).
            var issue = await otp.IssueAsync(user.Id, VerificationPurpose.PasswordReset, user.Email, ct);
            if (issue.StatusCode is not (202 or 429))
            {
                logger.LogWarning(
                    "Password-reset OTP could not be delivered for user {UserId}: {Code}.",
                    user.Id, issue.Code);
            }
        }

        return new IdentityOutcome(202);
    }

    public async Task<IdentityOutcome> ResetPasswordAsync(
        string identifier,
        string code,
        string newPassword,
        CancellationToken ct)
    {
        var normalized = identifier.Trim().ToLowerInvariant();
        var user = await db.Users
            .SingleOrDefaultAsync(u => u.NormalizedEmail == normalized || u.NormalizedUsername == normalized, ct);

        if (user is null) return new IdentityOutcome(400, "PASSWORD_RESET_INVALID");

        var now = clock.UtcNow.UtcDateTime;
        var sessionIds = await db.UserSessions.AsNoTracking()
            .Where(s => s.UserId == user.Id && !s.IsRevoked)
            .Select(s => s.Id)
            .ToListAsync(ct);

        var consume = await otp.ConsumeAsync(
            user.Id,
            VerificationPurpose.PasswordReset,
            code,
            async token =>
            {
                user.PasswordHash = PasswordHasher.Hash(newPassword);
                user.UpdatedAt = now;

                await db.UserSessions
                    .Where(s => s.UserId == user.Id && !s.IsRevoked)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.IsRevoked, true)
                        .SetProperty(x => x.RevokedAt, now), token);

                if (sessionIds.Count > 0)
                {
                    await db.RefreshTokens
                        .Where(t => sessionIds.Contains(t.SessionId) && t.RevokedAt == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), token);
                }
            },
            ct);

        if (!consume.IsSuccess)
            return new IdentityOutcome(400, consume.Code ?? "OTP_INVALID");

        await terminator.TerminateAllAsync(user.Id, ct);
        logger.LogInformation("Password reset completed for user {UserId}; all sessions revoked.", user.Id);
        return new IdentityOutcome(204);
    }

    public async Task<IdentityOutcome> ChangePasswordAsync(
        Guid userId,
        Guid currentSessionId,
        string currentPassword,
        string newPassword,
        CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return new IdentityOutcome(404, "USER_NOT_FOUND");

        if (!PasswordHasher.Verify(currentPassword, user.PasswordHash))
            return new IdentityOutcome(400, "INVALID_CURRENT_PASSWORD");

        var now = clock.UtcNow.UtcDateTime;
        user.PasswordHash = PasswordHasher.Hash(newPassword);
        user.UpdatedAt = now;

        var otherSessionIds = await db.UserSessions.AsNoTracking()
            .Where(s => s.UserId == userId && s.Id != currentSessionId && !s.IsRevoked)
            .Select(s => s.Id)
            .ToListAsync(ct);

        if (otherSessionIds.Count > 0)
        {
            await db.UserSessions
                .Where(s => otherSessionIds.Contains(s.Id) && !s.IsRevoked)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.IsRevoked, true)
                    .SetProperty(x => x.RevokedAt, now), ct);

            await db.RefreshTokens
                .Where(t => otherSessionIds.Contains(t.SessionId) && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
        }

        await db.SaveChangesAsync(ct);

        if (otherSessionIds.Count > 0)
            await terminator.TerminateSessionsAsync(userId, otherSessionIds, ct);

        logger.LogInformation(
            "Password changed for user {UserId}; {Count} other session(s) revoked.",
            userId, otherSessionIds.Count);
        return new IdentityOutcome(204);
    }
}
