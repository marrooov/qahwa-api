using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Qahwa.Modules.Notifications;

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var notifications = app.MapGroup("/api/notifications")
            .RequireAuthorization()
            .RequireRateLimiting("auth");

        notifications.MapGet("/", List);
        notifications.MapGet("/unread-count", UnreadCount);
        notifications.MapPost("/{id:guid}/read", MarkRead);
        notifications.MapPost("/read-all", MarkAllRead);

        return app;
    }

    private static async Task<IResult> List(
        Guid? before,
        int? limit,
        ClaimsPrincipal principal,
        NotificationService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var userId)) return Unauthorized();
        return Results.Ok(await service.ListAsync(userId, before, limit, ct));
    }

    private static async Task<IResult> UnreadCount(
        ClaimsPrincipal principal,
        NotificationService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var userId)) return Unauthorized();
        return Results.Ok(new NotificationUnreadCountDto(await service.UnreadCountAsync(userId, ct)));
    }

    private static async Task<IResult> MarkRead(
        Guid id,
        ClaimsPrincipal principal,
        NotificationService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var userId)) return Unauthorized();
        return await service.MarkReadAsync(userId, id, ct)
            ? Results.NoContent()
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found");
    }

    private static async Task<IResult> MarkAllRead(
        ClaimsPrincipal principal,
        NotificationService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var userId)) return Unauthorized();
        return Results.Ok(new NotificationReadAllDto(await service.MarkAllReadAsync(userId, ct)));
    }

    private static bool TryUserId(ClaimsPrincipal principal, out Guid userId) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out userId);

    private static IResult Unauthorized() =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");
}
