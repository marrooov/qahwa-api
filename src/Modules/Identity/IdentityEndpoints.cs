using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Qahwa.Infrastructure.Persistence;

namespace Qahwa.Modules.Identity;

public static class IdentityEndpoints
{
    public static IEndpointRouteBuilder MapIdentityEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth");
        auth.MapPost("/register", Register).RequireRateLimiting("anon");
        auth.MapPost("/login", Login).RequireRateLimiting("anon");
        auth.MapPost("/refresh", Refresh).RequireRateLimiting("anon");
        auth.MapPost("/logout", Logout).RequireAuthorization().RequireRateLimiting("auth");
        auth.MapGet("/me", Me).RequireAuthorization().RequireRateLimiting("auth");
        auth.MapGet("/sessions", Sessions).RequireAuthorization().RequireRateLimiting("auth");
        auth.MapDelete("/sessions/{id:guid}", DeleteSession).RequireAuthorization().RequireRateLimiting("auth");

        // Phase 9 WS2: email OTP verification and password lifecycle.
        app.MapIdentitySecurityEndpoints();
        return app;
    }

    private static async Task<IResult> Register(RegisterRequest request, IValidator<RegisterRequest> validator, AuthService service, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);
        var user = await service.RegisterAsync(request, ct);
        return Results.Created($"/api/auth/me", user);
    }
    private static async Task<IResult> Login(LoginRequest request, HttpContext context, IValidator<LoginRequest> validator, AuthService service, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);
        var pair = await service.LoginAsync(request, context.Connection.RemoteIpAddress, context.Request.Headers.UserAgent, ct);
        return pair is null ? Unauthorized() : Results.Ok(pair);
    }
    private static async Task<IResult> Refresh(RefreshRequest request, IValidator<RefreshRequest> validator, AuthService service, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);
        var pair = await service.RefreshAsync(request.RefreshToken, ct);
        return pair is null ? Unauthorized() : Results.Ok(pair);
    }
    private static async Task<IResult> Logout(ClaimsPrincipal principal, AuthService service, CancellationToken ct)
    {
        if (!TryIdentity(principal, out var userId, out var sessionId)) return Unauthorized();
        await service.RevokeSessionAsync(userId, sessionId, ct);
        return Results.NoContent();
    }
    private static async Task<IResult> Me(ClaimsPrincipal principal, QahwaDbContext db, CancellationToken ct)
    {
        if (!TryIdentity(principal, out var userId, out var sessionId) || !await ActiveSession(db, userId, sessionId, ct)) return Unauthorized();
        var profile = await (from u in db.Users.AsNoTracking()
                             join p in db.UserPresence.AsNoTracking() on u.Id equals p.UserId
                             join s in db.PlayerStatistics.AsNoTracking() on u.Id equals s.UserId
                             where u.Id == userId
                             select new { u.Id, u.Username, u.DisplayName, u.Email, u.EmailVerified, u.AvatarKey, u.AvatarVersion, PresenceStatus = p.PresenceStatus, u.CreatedAt, PlayerLevel = s.PlayerLevel, s.TotalXp }).SingleAsync(ct);
        var ratings = await db.GameRatings.AsNoTracking().Where(r => r.UserId == userId).Select(r => new { r.GameType, r.Rating, r.PeakRating }).ToListAsync(ct);
        return Results.Ok(new { profile.Id, profile.Username, profile.DisplayName, profile.Email, profile.EmailVerified, profile.AvatarKey, profile.AvatarVersion, profile.PresenceStatus, profile.CreatedAt, SessionId = sessionId, profile.PlayerLevel, profile.TotalXp, Ratings = ratings });
    }
    private static async Task<IResult> Sessions(ClaimsPrincipal principal, QahwaDbContext db, CancellationToken ct)
    {
        if (!TryIdentity(principal, out var userId, out var sessionId)) return Unauthorized();
        var sessions = await db.UserSessions.AsNoTracking().Where(s => s.UserId == userId && !s.IsRevoked).OrderByDescending(s => s.LastActiveAt).Select(s => new { s.Id, s.DeviceName, s.IpAddress, s.UserAgent, s.CreatedAt, s.LastActiveAt, IsCurrent = s.Id == sessionId }).ToListAsync(ct);
        return Results.Ok(sessions);
    }
    private static async Task<IResult> DeleteSession(Guid id, ClaimsPrincipal principal, AuthService service, CancellationToken ct)
    {
        if (!TryIdentity(principal, out var userId, out _)) return Unauthorized();
        return await service.RevokeSessionAsync(userId, id, ct) ? Results.NoContent() : Results.NotFound(new ProblemDetails { Status = 404, Title = "Not Found" });
    }
    private static bool TryIdentity(ClaimsPrincipal principal, out Guid userId, out Guid sessionId)
    {
        userId = Guid.Empty;
        sessionId = Guid.Empty;
        return Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out userId)
            && Guid.TryParse(principal.FindFirstValue("sid"), out sessionId);
    }
    private static Task<bool> ActiveSession(QahwaDbContext db, Guid userId, Guid sessionId, CancellationToken ct) => db.UserSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.UserId == userId && !s.IsRevoked, ct);
    private static IResult Unauthorized() => Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized", detail: "Authentication failed or the session is no longer active.");
    private static IResult Validation(FluentValidation.Results.ValidationResult result) => Results.ValidationProblem(result.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()), statusCode: StatusCodes.Status400BadRequest);
}
