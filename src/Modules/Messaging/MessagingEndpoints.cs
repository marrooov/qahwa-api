using System.Security.Claims;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Qahwa.Modules.Messaging;

public static class MessagingEndpoints
{
    public static IEndpointRouteBuilder MapMessagingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/conversations")
            .RequireAuthorization()
            .RequireRateLimiting("auth");

        group.MapPost("/", CreateOrGetDirect);
        group.MapGet("/", Inbox);
        group.MapGet("/{id:guid}", Detail);
        group.MapPost("/group", GroupNotImplemented);

        group.MapPost("/{id:guid}/messages", SendMessage);
        group.MapGet("/{id:guid}/messages", GetMessages);
        group.MapDelete("/{id:guid}/messages/{messageId:guid}", DeleteForEveryone);
        group.MapPost("/{id:guid}/messages/{messageId:guid}/hide", HideMessage);
        group.MapDelete("/{id:guid}/messages/{messageId:guid}/hide", UnhideMessage);
        group.MapPost("/{id:guid}/read", MarkRead);

        return app;
    }

    private static async Task<IResult> CreateOrGetDirect(
        CreateDirectConversationRequest request,
        ClaimsPrincipal principal,
        IValidator<CreateDirectConversationRequest> validator,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.CreateOrGetDirectConversationAsync(callerId, request.Username, ct);
        if (!outcome.IsSuccess) return Problem(outcome);

        return outcome.StatusCode == StatusCodes.Status201Created
            ? Results.Created($"/api/conversations/{outcome.Value!.Id}", outcome.Value)
            : Results.Ok(outcome.Value);
    }

    private static async Task<IResult> Inbox(
        ClaimsPrincipal principal,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var items = await service.GetInboxAsync(callerId, ct);
        return Results.Ok(items);
    }

    private static async Task<IResult> Detail(
        Guid id,
        ClaimsPrincipal principal,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var detail = await service.GetConversationDetailAsync(callerId, id, ct);
        return detail is null
            ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found", detail: "Conversation was not found.")
            : Results.Ok(detail);
    }

    private static IResult GroupNotImplemented() =>
        Results.Problem(
            statusCode: StatusCodes.Status501NotImplemented,
            title: "Not Implemented",
            detail: "Group conversations are not implemented in this phase.");

    private static async Task<IResult> SendMessage(
        Guid id,
        SendMessageRequest request,
        ClaimsPrincipal principal,
        IValidator<SendMessageRequest> validator,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.SendMessageAsync(callerId, id, request, ct);
        if (!outcome.IsSuccess) return Problem(outcome);

        return outcome.StatusCode == StatusCodes.Status201Created
            ? Results.Created($"/api/conversations/{id}/messages/{outcome.Value!.Id}", outcome.Value)
            : Results.Ok(outcome.Value);
    }

    private static async Task<IResult> GetMessages(
        Guid id,
        Guid? before,
        int? limit,
        ClaimsPrincipal principal,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetMessagesAsync(callerId, id, before, limit, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> DeleteForEveryone(
        Guid id,
        Guid messageId,
        ClaimsPrincipal principal,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.DeleteForEveryoneAsync(callerId, id, messageId, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> HideMessage(
        Guid id,
        Guid messageId,
        ClaimsPrincipal principal,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.HideMessageAsync(callerId, id, messageId, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> UnhideMessage(
        Guid id,
        Guid messageId,
        ClaimsPrincipal principal,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.UnhideMessageAsync(callerId, id, messageId, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> MarkRead(
        Guid id,
        MarkReadRequest request,
        ClaimsPrincipal principal,
        IValidator<MarkReadRequest> validator,
        MessagingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.MarkReadAsync(callerId, id, request.LastReadMessageId, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static bool TryUserId(ClaimsPrincipal principal, out Guid userId) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out userId);

    private static IResult Unauthorized() =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");

    private static IResult Problem<T>(MessagingOutcome<T> outcome) =>
        Results.Problem(statusCode: outcome.StatusCode, title: outcome.ErrorTitle, detail: outcome.ErrorDetail);

    private static IResult Validation(ValidationResult result) =>
        Results.ValidationProblem(
            result.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()),
            statusCode: StatusCodes.Status400BadRequest);
}
