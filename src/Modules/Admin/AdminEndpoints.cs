using System.Security.Claims;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Qahwa.Modules.Admin;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin")
            .RequireAuthorization(AdminPolicies.Admin)
            .RequireRateLimiting("auth");

        admin.MapGet("/stats", GetStats);
        admin.MapGet("/users", SearchUsers);
        admin.MapPost("/users/{id:guid}/verify-email", VerifyEmail);
        admin.MapPost("/users/{id:guid}/xp", AdjustXp);

        return app;
    }

    private static async Task<IResult> GetStats(AdminService service, CancellationToken ct) =>
        Results.Ok(await service.GetStatsAsync(ct));

    private static async Task<IResult> SearchUsers(
        string? query,
        int? limit,
        int? offset,
        AdminService service,
        CancellationToken ct) =>
        Results.Ok(await service.SearchUsersAsync(query, limit, offset, ct));

    private static async Task<IResult> VerifyEmail(
        Guid id,
        ClaimsPrincipal principal,
        AdminService service,
        CancellationToken ct)
    {
        var outcome = await service.VerifyEmailAsync(id, Actor(principal), ct);
        return outcome.StatusCode == StatusCodes.Status204NoContent
            ? Results.NoContent()
            : Problem(outcome);
    }

    private static async Task<IResult> AdjustXp(
        Guid id,
        AdminXpAdjustRequest request,
        ClaimsPrincipal principal,
        IValidator<AdminXpAdjustRequest> validator,
        AdminService service,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.AdjustXpAsync(id, request.Delta, request.Reason, Actor(principal), ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static string Actor(ClaimsPrincipal principal) =>
        principal.FindFirst(ClaimTypes.Name)?.Value
        ?? principal.FindFirst("username")?.Value
        ?? "unknown";

    private static IResult Problem(AdminOutcome outcome) =>
        Results.Problem(
            statusCode: outcome.StatusCode,
            title: outcome.StatusCode switch
            {
                StatusCodes.Status404NotFound => "Not Found",
                _ => "Bad Request",
            },
            detail: outcome.Code,
            extensions: outcome.Code is null
                ? null
                : new Dictionary<string, object?> { ["code"] = outcome.Code });

    private static IResult Validation(ValidationResult result) =>
        Results.ValidationProblem(
            result.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()),
            statusCode: StatusCodes.Status400BadRequest);
}
