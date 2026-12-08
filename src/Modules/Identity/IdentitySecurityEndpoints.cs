using System.Security.Claims;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Qahwa.Modules.Identity;

public static class IdentitySecurityEndpoints
{
    public static IEndpointRouteBuilder MapIdentitySecurityEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth");

        auth.MapPost("/verification/email/request", RequestEmailVerification)
            .RequireAuthorization().RequireRateLimiting("auth");
        auth.MapPost("/verification/email/confirm", ConfirmEmail)
            .RequireAuthorization().RequireRateLimiting("auth");
        auth.MapPost("/password/forgot", ForgotPassword)
            .RequireRateLimiting("anon");
        auth.MapPost("/password/forgot/confirm", ResetPassword)
            .RequireRateLimiting("anon");
        auth.MapPost("/password/change", ChangePassword)
            .RequireAuthorization().RequireRateLimiting("auth");

        return app;
    }

    private static async Task<IResult> RequestEmailVerification(
        ClaimsPrincipal principal,
        IdentitySecurityService service,
        CancellationToken ct)
    {
        if (!TryIdentity(principal, out var userId, out _)) return Unauthorized();
        return ToResult(await service.RequestEmailVerificationAsync(userId, ct));
    }

    private static async Task<IResult> ConfirmEmail(
        VerificationEmailConfirmRequest request,
        ClaimsPrincipal principal,
        IValidator<VerificationEmailConfirmRequest> validator,
        IdentitySecurityService service,
        CancellationToken ct)
    {
        if (!TryIdentity(principal, out var userId, out _)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        return ToResult(await service.ConfirmEmailAsync(userId, request.Code, ct));
    }

    private static async Task<IResult> ForgotPassword(
        PasswordForgotRequest request,
        IValidator<PasswordForgotRequest> validator,
        IdentitySecurityService service,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        // Always 202, even for an unknown identifier (anti-enumeration).
        await service.ForgotPasswordAsync(request.Identifier, ct);
        return Results.Accepted();
    }

    private static async Task<IResult> ResetPassword(
        PasswordForgotConfirmRequest request,
        IValidator<PasswordForgotConfirmRequest> validator,
        IdentitySecurityService service,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        return ToResult(await service.ResetPasswordAsync(request.Identifier, request.Code, request.NewPassword, ct));
    }

    private static async Task<IResult> ChangePassword(
        PasswordChangeRequest request,
        ClaimsPrincipal principal,
        IValidator<PasswordChangeRequest> validator,
        IdentitySecurityService service,
        CancellationToken ct)
    {
        if (!TryIdentity(principal, out var userId, out var sessionId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        return ToResult(await service.ChangePasswordAsync(
            userId, sessionId, request.CurrentPassword, request.NewPassword, ct));
    }

    private static IResult ToResult(IdentityOutcome outcome)
    {
        if (outcome.StatusCode == StatusCodes.Status204NoContent) return Results.NoContent();
        if (outcome.StatusCode == StatusCodes.Status202Accepted) return Results.Accepted();
        if (outcome.StatusCode == StatusCodes.Status200OK) return Results.Ok(outcome.Value ?? new { });

        return Results.Problem(
            statusCode: outcome.StatusCode,
            title: outcome.StatusCode switch
            {
                StatusCodes.Status404NotFound => "Not Found",
                StatusCodes.Status429TooManyRequests => "Too Many Requests",
                StatusCodes.Status503ServiceUnavailable => "Service Unavailable",
                _ => "Bad Request",
            },
            detail: outcome.Code,
            extensions: outcome.Code is null
                ? null
                : new Dictionary<string, object?> { ["code"] = outcome.Code });
    }

    private static bool TryIdentity(ClaimsPrincipal principal, out Guid userId, out Guid sessionId)
    {
        userId = Guid.Empty;
        sessionId = Guid.Empty;
        return Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out userId)
            && Guid.TryParse(principal.FindFirstValue("sid"), out sessionId);
    }

    private static IResult Unauthorized() =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");

    private static IResult Validation(ValidationResult result) =>
        Results.ValidationProblem(
            result.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()),
            statusCode: StatusCodes.Status400BadRequest);
}
