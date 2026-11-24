using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Identity;

public sealed class AuthService(QahwaDbContext db, IClock clock, IOptions<IdentityJwtOptions> jwtOptions)
{
    private readonly IdentityJwtOptions _jwt = jwtOptions.Value;
    private const string DummyHash = "$argon2id$v=19$m=65536,t=3,p=2$MDEyMzQ1Njc4OWFiY2RlZg$wTG5Wzv7iP5AGQrcDDiDHVQU4oAMzbfIo8K-mSnNGgY";

    public async Task<UserSummary> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow.UtcDateTime;
        var username = request.Username.Trim();
        var email = request.Email.Trim();
        var user = new User
        {
            Id = Guid.CreateVersion7(), Username = username, NormalizedUsername = username.ToLowerInvariant(),
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? username : request.DisplayName.Trim(),
            Email = email, NormalizedEmail = email.ToLowerInvariant(), PasswordHash = PasswordHasher.Hash(request.Password),
            CreatedAt = now, UpdatedAt = now,
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Users.Add(user);
        db.UserPresence.Add(new UserPresence { UserId = user.Id, PresenceStatus = PresenceStatus.Offline, LastSeenAt = now, UpdatedAt = now });
        db.PlayerStatistics.Add(new PlayerStatistic { UserId = user.Id, PlayerLevel = 1, TotalXp = 0, UpdatedAt = now });
        db.GameRatings.AddRange(
            new GameRating { UserId = user.Id, GameType = GameType.Chess, Rating = 1200, PeakRating = 1200, UpdatedAt = now },
            new GameRating { UserId = user.Id, GameType = GameType.Domino, Rating = 1200, PeakRating = 1200, UpdatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Summary(user);
    }

    public async Task<TokenPair?> LoginAsync(LoginRequest request, IPAddress? ipAddress, string? userAgent, CancellationToken cancellationToken)
    {
        var identifier = request.Identifier.Trim().ToLowerInvariant();
        var user = await db.Users.SingleOrDefaultAsync(u => u.NormalizedEmail == identifier || u.NormalizedUsername == identifier, cancellationToken);
        if (user is null)
        {
            _ = PasswordHasher.Verify(request.Password, DummyHash);
            return null;
        }
        if (!PasswordHasher.Verify(request.Password, user.PasswordHash)) return null;

        var now = clock.UtcNow;
        var session = new UserSession { Id = Guid.CreateVersion7(), UserId = user.Id, DeviceName = Truncate(request.DeviceName, 100), IpAddress = ipAddress, UserAgent = Truncate(userAgent, 255), CreatedAt = now.UtcDateTime, LastActiveAt = now.UtcDateTime };
        var refresh = RefreshTokenSecurity.Generate();
        var refreshExpiry = now.AddDays(_jwt.RefreshTokenDays);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.UserSessions.Add(session);
        db.RefreshTokens.Add(new RefreshToken { Id = Guid.CreateVersion7(), SessionId = session.Id, TokenHash = RefreshTokenSecurity.Hash(refresh), ExpiresAt = refreshExpiry.UtcDateTime, CreatedAt = now.UtcDateTime });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Tokens(user, session.Id, refresh, refreshExpiry);
    }

    public async Task<TokenPair?> RefreshAsync(string rawToken, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var token = await db.RefreshTokens.FromSqlInterpolated($"SELECT * FROM qahwa.refresh_tokens WHERE token_hash = {RefreshTokenSecurity.Hash(rawToken)} FOR UPDATE").SingleOrDefaultAsync(cancellationToken);
        if (token is null) { await transaction.RollbackAsync(cancellationToken); return null; }
        var session = await db.UserSessions.SingleAsync(s => s.Id == token.SessionId, cancellationToken);
        if (token.UsedAt is not null || token.RevokedAt is not null)
        {
            await RevokeSessionAsync(session, now.UtcDateTime, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        if (token.ExpiresAt <= now.UtcDateTime || session.IsRevoked) { await transaction.RollbackAsync(cancellationToken); return null; }
        var user = await db.Users.SingleAsync(u => u.Id == session.UserId, cancellationToken);
        var replacementRaw = RefreshTokenSecurity.Generate();
        var replacementExpiry = now.AddDays(_jwt.RefreshTokenDays);
        var replacement = new RefreshToken { Id = Guid.CreateVersion7(), SessionId = session.Id, TokenHash = RefreshTokenSecurity.Hash(replacementRaw), ExpiresAt = replacementExpiry.UtcDateTime, CreatedAt = now.UtcDateTime };
        token.UsedAt = now.UtcDateTime; token.ReplacedByTokenId = replacement.Id; session.LastActiveAt = now.UtcDateTime;
        db.RefreshTokens.Add(replacement);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Tokens(user, session.Id, replacementRaw, replacementExpiry);
    }

    public async Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var session = await db.UserSessions.SingleOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, cancellationToken);
        if (session is null) return false;
        var now = clock.UtcNow.UtcDateTime;
        await RevokeSessionAsync(session, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task RevokeSessionAsync(UserSession session, DateTime now, CancellationToken cancellationToken)
    {
        session.IsRevoked = true; session.RevokedAt ??= now;
        var active = await db.RefreshTokens.Where(t => t.SessionId == session.Id && t.RevokedAt == null).ToListAsync(cancellationToken);
        foreach (var token in active) token.RevokedAt = now;
    }

    public string CreateAccessToken(User user, Guid sessionId, out DateTimeOffset expiresAt)
    {
        var now = clock.UtcNow;
        expiresAt = now.AddMinutes(_jwt.AccessTokenMinutes);
        var claims = new[] { new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()), new Claim("username", user.Username), new Claim("sid", sessionId.ToString()), new Claim(JwtRegisteredClaimNames.Jti, Guid.CreateVersion7().ToString()), new Claim(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64) };
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwt.SigningKey)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(_jwt.Issuer, _jwt.Audience, claims, now.UtcDateTime, expiresAt.UtcDateTime, credentials));
    }

    private TokenPair Tokens(User user, Guid sessionId, string refresh, DateTimeOffset refreshExpiry)
    {
        var access = CreateAccessToken(user, sessionId, out var accessExpiry);
        return new TokenPair(access, refresh, accessExpiry, refreshExpiry, sessionId, Summary(user));
    }
    private static UserSummary Summary(User user) => new(user.Id, user.Username, user.DisplayName, user.Email, user.EmailVerified);
    private static string? Truncate(string? value, int max) => string.IsNullOrEmpty(value) ? value : value[..Math.Min(max, value.Length)];
}
