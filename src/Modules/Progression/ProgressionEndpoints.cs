using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Progression;

/// <summary>
/// Progression HTTP surface (WS3): read-only self statistics, levels, leaderboard, XP ledger
/// and the settled-match result contract from spec §5.8. All endpoints are GET — settlement
/// mutations happen only through the domain event / sweeper, never over HTTP.
/// </summary>
public static class ProgressionEndpoints
{
    public static IEndpointRouteBuilder MapProgressionEndpoints(this IEndpointRouteBuilder app)
    {
        var progression = app.MapGroup("/api/progression").RequireAuthorization().RequireRateLimiting("auth");
        progression.MapGet("/me", GetMe);
        progression.MapGet("/users/{username}", GetUser);
        progression.MapGet("/levels", GetLevels);
        progression.MapGet("/leaderboard", GetLeaderboard);
        progression.MapGet("/me/transactions", GetTransactions);
        progression.MapPost("/daily-bonus", ClaimDailyBonus);

        // Spec §5.8: participant-only result reads, registered by Progression (the settlement
        // authority) on the matches route.
        var matches = app.MapGroup("/api/matches").RequireAuthorization().RequireRateLimiting("auth");
        matches.MapGet("/{id:guid}/result", GetMatchResult);

        return app;
    }

    private static async Task<IResult> GetMe(
        ClaimsPrincipal principal,
        ProgressionReadService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetMeAsync(callerId, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> GetUser(
        string username,
        ClaimsPrincipal principal,
        ProgressionReadService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(username) || username.Length > 32) return BadRequest("USERNAME_INVALID");

        var outcome = await service.GetUserAsync(callerId, username, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> GetLevels(ProgressionReadService service, CancellationToken ct) =>
        Results.Ok(await service.GetLevelsAsync(ct));

    private static async Task<IResult> GetLeaderboard(
        int? gameType,
        int? limit,
        int? offset,
        ProgressionReadService service,
        CancellationToken ct)
    {
        var resolvedGameType = (GameType?)gameType ?? GameType.Chess;
        if (!Enum.IsDefined(resolvedGameType)) return BadRequest("GAME_TYPE_INVALID");

        var entries = await service.GetLeaderboardAsync(
            resolvedGameType,
            Math.Clamp(limit ?? 20, 1, 100),
            Math.Max(0, offset ?? 0),
            ct);

        return Results.Ok(entries);
    }

    private static async Task<IResult> GetTransactions(
        int? limit,
        int? offset,
        ClaimsPrincipal principal,
        ProgressionReadService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetTransactionsAsync(
            callerId, Math.Clamp(limit ?? 50, 1, 200), Math.Max(0, offset ?? 0), ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> ClaimDailyBonus(
        ClaimsPrincipal principal,
        DailyBonusService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.ClaimAsync(callerId, ct);

        if (outcome.StatusCode == StatusCodes.Status409Conflict && outcome.Value is DailyBonusDto claimed)
        {
            return Results.Json(new
            {
                code = outcome.Code,
                totalXp = claimed.TotalXp,
                playerLevel = claimed.PlayerLevel,
                nextAvailableAt = claimed.NextAvailableAt,
            }, statusCode: StatusCodes.Status409Conflict);
        }

        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> GetMatchResult(
        Guid id,
        ClaimsPrincipal principal,
        ProgressionReadService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetMatchResultAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static bool TryUserId(ClaimsPrincipal principal, out Guid userId) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out userId);

    private static IResult Unauthorized() =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");

    private static IResult BadRequest(string code) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad Request",
            extensions: new Dictionary<string, object?> { ["code"] = code });

    private static IResult Problem<T>(ProgressionOutcome<T> outcome) =>
        Results.Problem(
            statusCode: outcome.StatusCode,
            title: outcome.ErrorTitle,
            detail: outcome.ErrorDetail,
            extensions: outcome.Code is null
                ? null
                : new Dictionary<string, object?> { ["code"] = outcome.Code });
}
