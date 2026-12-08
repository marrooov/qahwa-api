using System.Security.Claims;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Gaming;

/// <summary>
/// Rooms and Matches HTTP surface. Every mutation is POST/DELETE here — the SignalR hub is
/// used only for group joins and event delivery. Non-participants always receive 404 so room
/// and match identifiers cannot be enumerated.
/// </summary>
public static class GamingEndpoints
{
    public static IEndpointRouteBuilder MapGamingEndpoints(this IEndpointRouteBuilder app)
    {
        var rooms = app.MapGroup("/api/rooms").RequireAuthorization().RequireRateLimiting("auth");
        rooms.MapPost("/", CreateRoom);
        rooms.MapGet("/", ListRooms);
        rooms.MapGet("/{id:guid}", GetRoom);
        rooms.MapPost("/join", JoinByCode);
        rooms.MapPost("/{id:guid}/join", JoinById);
        rooms.MapPost("/{id:guid}/ready", SetReady);
        rooms.MapPost("/{id:guid}/invite", Invite);
        rooms.MapPost("/{id:guid}/leave", Leave);
        rooms.MapDelete("/{id:guid}", Delete);
        rooms.MapPost("/{id:guid}/start", Start);

        var matches = app.MapGroup("/api/matches").RequireAuthorization().RequireRateLimiting("auth");
        matches.MapGet("/{id:guid}", GetMatch);
        matches.MapGet("/{id:guid}/domino", GetDominoView);
        matches.MapGet("/{id:guid}/moves", GetMoves);
        matches.MapPost("/{id:guid}/moves", PlayMove);
        matches.MapPost("/{id:guid}/draw/offer", OfferDraw);
        matches.MapPost("/{id:guid}/draw/accept", AcceptDraw);
        matches.MapPost("/{id:guid}/draw/decline", DeclineDraw);
        matches.MapPost("/{id:guid}/resign", Resign);

        var matchmaking = app.MapGroup("/api/matchmaking").RequireAuthorization().RequireRateLimiting("auth");
        matchmaking.MapPost("/join", JoinMatchmaking);
        // Phase 9 WS0 compatibility alias used by the startup-migration test and docs.
        matchmaking.MapPost("/queue", JoinMatchmaking);
        matchmaking.MapDelete("/leave", LeaveMatchmaking);
        matchmaking.MapGet("/status", GetMatchmakingStatus);

        return app;
    }

    private static async Task<IResult> CreateRoom(
        CreateRoomRequest request,
        ClaimsPrincipal principal,
        IValidator<CreateRoomRequest> validator,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.CreateRoomAsync(callerId, request, ct);
        return outcome.IsSuccess
            ? Results.Created($"/api/rooms/{outcome.Value!.Id}", outcome.Value)
            : Problem(outcome);
    }

    private static async Task<IResult> ListRooms(
        int? gameType,
        int? limit,
        int? offset,
        ClaimsPrincipal principal,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        return Results.Ok(await service.ListPublicRoomsAsync(callerId, gameType, limit, offset, ct));
    }

    private static async Task<IResult> GetRoom(
        Guid id,
        ClaimsPrincipal principal,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetRoomAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> JoinByCode(
        JoinRoomByCodeRequest request,
        ClaimsPrincipal principal,
        IValidator<JoinRoomByCodeRequest> validator,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.JoinByCodeAsync(callerId, request.RoomCode, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> JoinById(
        Guid id,
        ClaimsPrincipal principal,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.JoinByIdAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> SetReady(
        Guid id,
        ReadyRequest? request,
        ClaimsPrincipal principal,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.SetReadyAsync(callerId, id, request?.Ready, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> Invite(
        Guid id,
        InviteRequest request,
        ClaimsPrincipal principal,
        IValidator<InviteRequest> validator,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.InviteAsync(callerId, id, request.Username, ct);
        return outcome.StatusCode == StatusCodes.Status202Accepted
            ? Results.Accepted(value: new { invited = true })
            : Problem(outcome);
    }

    private static async Task<IResult> Leave(
        Guid id,
        ClaimsPrincipal principal,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.LeaveAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> Delete(
        Guid id,
        ClaimsPrincipal principal,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.DeleteAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> Start(
        Guid id,
        ClaimsPrincipal principal,
        RoomService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.StartAsync(callerId, id, ct);
        return outcome.IsSuccess
            ? Results.Created($"/api/matches/{outcome.Value!.Id}", outcome.Value)
            : Problem(outcome);
    }

    private static async Task<IResult> GetMatch(
        Guid id,
        ClaimsPrincipal principal,
        MatchService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetMatchAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> GetDominoView(
        Guid id,
        ClaimsPrincipal principal,
        MatchService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetDominoViewAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> GetMoves(
        Guid id,
        ClaimsPrincipal principal,
        MatchService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetMovesAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> PlayMove(
        Guid id,
        PlayMoveRequest request,
        ClaimsPrincipal principal,
        IValidator<PlayMoveRequest> validator,
        QahwaDbContext db,
        MatchService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var gameType = await db.GameMatches.AsNoTracking()
            .Where(m => m.Id == id)
            .Select(m => (GameType?)m.GameType)
            .SingleOrDefaultAsync(ct);

        if (gameType == GameType.Domino)
        {
            var dominoOutcome = await service.PlayDominoMoveAsync(callerId, id, request.Move, ct);
            return dominoOutcome.IsSuccess ? Results.Ok(dominoOutcome.Value) : Problem(dominoOutcome);
        }

        var outcome = await service.PlayMoveAsync(callerId, id, request.Move, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> OfferDraw(
        Guid id,
        ClaimsPrincipal principal,
        MatchService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.OfferDrawAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(new { drawOffered = true }) : Problem(outcome);
    }

    private static async Task<IResult> AcceptDraw(
        Guid id,
        ClaimsPrincipal principal,
        MatchService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.AcceptDrawAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> DeclineDraw(
        Guid id,
        ClaimsPrincipal principal,
        MatchService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.DeclineDrawAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(new { drawResolved = true, accepted = false }) : Problem(outcome);
    }

    private static async Task<IResult> Resign(
        Guid id,
        ClaimsPrincipal principal,
        MatchService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.ResignAsync(callerId, id, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static async Task<IResult> JoinMatchmaking(
        JoinMatchmakingRequest request,
        ClaimsPrincipal principal,
        IValidator<JoinMatchmakingRequest> validator,
        MatchmakingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Validation(validation);

        var outcome = await service.JoinAsync(callerId, request.GameType, ct);
        return outcome.StatusCode switch
        {
            StatusCodes.Status200OK => Results.Ok(outcome.Value),
            StatusCodes.Status202Accepted => Results.Accepted(value: outcome.Value),
            _ => Problem(outcome)
        };
    }

    private static async Task<IResult> LeaveMatchmaking(
        ClaimsPrincipal principal,
        MatchmakingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.LeaveAsync(callerId, ct);
        return outcome.IsSuccess ? Results.NoContent() : Problem(outcome);
    }

    private static async Task<IResult> GetMatchmakingStatus(
        ClaimsPrincipal principal,
        MatchmakingService service,
        CancellationToken ct)
    {
        if (!TryUserId(principal, out var callerId)) return Unauthorized();
        var outcome = await service.GetStatusAsync(callerId, ct);
        return outcome.IsSuccess ? Results.Ok(outcome.Value) : Problem(outcome);
    }

    private static bool TryUserId(ClaimsPrincipal principal, out Guid userId) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out userId);

    private static IResult Unauthorized() =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");

    private static IResult Problem<T>(GamingOutcome<T> outcome) =>
        Results.Problem(
            statusCode: outcome.StatusCode,
            title: outcome.ErrorTitle,
            detail: outcome.ErrorDetail,
            extensions: outcome.Code is null
                ? null
                : new Dictionary<string, object?> { ["code"] = outcome.Code });

    private static IResult Validation(ValidationResult result) =>
        Results.ValidationProblem(
            result.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()),
            statusCode: StatusCodes.Status400BadRequest);
}