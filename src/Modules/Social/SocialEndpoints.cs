using System.Security.Claims;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Qahwa.Modules.Social;

public static class SocialEndpoints
{
    public static IEndpointRouteBuilder MapSocialEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/social")
            .RequireAuthorization()
            .RequireRateLimiting("auth");

        group.MapPost("/friends/requests", SendFriendRequest);
        group.MapPost("/friends/requests/{id:guid}/accept", AcceptFriendRequest);
        group.MapPost("/friends/requests/{id:guid}/reject", RejectFriendRequest);
        group.MapPost("/friends/requests/{id:guid}/cancel", CancelFriendRequest);
        group.MapGet("/friends", GetFriends);
        group.MapGet("/friends/requests", GetFriendRequests);
        group.MapDelete("/friends/{username}", RemoveFriend);

        group.MapPost("/blocks", BlockUser);
        group.MapDelete("/blocks", UnblockUserByQuery);
        group.MapDelete("/blocks/{username}", UnblockUserByRoute);
        group.MapGet("/blocks", GetBlocks);

        return app;
    }

    private static async Task<IResult> SendFriendRequest(
        UsernameTargetRequest request,
        ClaimsPrincipal principal,
        IValidator<UsernameTargetRequest> validator,
        SocialService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.SendFriendRequestAsync(callerId, request.Username, ct);
        return outcome.IsSuccess
            ? Results.Created($"/api/social/friends/requests/{outcome.Value!.Id}", outcome.Value)
            : Problem(outcome);
    }

    private static async Task<IResult> AcceptFriendRequest(Guid id, ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.AcceptFriendRequestAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> RejectFriendRequest(Guid id, ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.RejectFriendRequestAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> CancelFriendRequest(Guid id, ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.CancelFriendRequestAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> GetFriends(ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        return Results.Ok(await service.GetFriendsAsync(callerId, ct));
    }

    private static async Task<IResult> GetFriendRequests(string? direction, ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        return Results.Ok(await service.GetFriendRequestsAsync(callerId, direction, ct));
    }

    private static async Task<IResult> RemoveFriend(string username, ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.RemoveFriendAsync(callerId, username, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> BlockUser(
        UsernameTargetRequest request,
        ClaimsPrincipal principal,
        IValidator<UsernameTargetRequest> validator,
        SocialService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.BlockUserAsync(callerId, request.Username, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> UnblockUserByQuery(string? username, ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(username))
            return Results.ValidationProblem(new Dictionary<string, string[]> { { "username", ["Username is required."] } }, statusCode: 400);

        var outcome = await service.UnblockUserAsync(callerId, username, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> UnblockUserByRoute(string username, ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.UnblockUserAsync(callerId, username, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> GetBlocks(ClaimsPrincipal principal, SocialService service, CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        return Results.Ok(await service.GetBlocksAsync(callerId, ct));
    }

    private static bool TryUserId(ClaimsPrincipal principal, out Guid userId) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out userId);

    private static IResult Unauthorized() => Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");

    private static IResult Problem<T>(SocialOutcome<T> outcome) =>
        Results.Problem(statusCode: outcome.StatusCode, title: outcome.ErrorTitle, detail: outcome.ErrorDetail);

    private static IResult Validation(ValidationResult result) =>
        Results.ValidationProblem(
            result.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()),
            statusCode: StatusCodes.Status400BadRequest);
}
