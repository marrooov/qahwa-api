using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Qahwa.BuildingBlocks.Time;
using Qahwa.Infrastructure.Persistence;
using SixLabors.ImageSharp;

namespace Qahwa.Modules.Profiles;

public sealed record UpdateProfileRequest(string DisplayName);
public sealed class UpdateProfileRequestValidator : AbstractValidator<UpdateProfileRequest> { public UpdateProfileRequestValidator() => RuleFor(x => x.DisplayName).NotEmpty().Must(x => !string.IsNullOrWhiteSpace(x)).MaximumLength(40); }

public static class ProfilesEndpoints
{
    public static IEndpointRouteBuilder MapProfilesEndpoints(this IEndpointRouteBuilder app)
    {
        var profiles = app.MapGroup("/api/profiles");
        profiles.MapGet("/me", Me).RequireAuthorization().RequireRateLimiting("auth");
        profiles.MapPatch("/me", Update).RequireAuthorization().RequireRateLimiting("auth");
        profiles.MapPost("/me/avatar", UploadAvatar)
            .RequireAuthorization()
            .RequireRateLimiting("auth")
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(AvatarProcessor.MaxBytes));
        profiles.MapGet("/search", Search).RequireAuthorization().RequireRateLimiting("auth");
        profiles.MapGet("/{username}", Public).RequireRateLimiting("anon"); return app;
    }

    private static async Task<IResult> UploadAvatar(
        IFormFile? file,
        ClaimsPrincipal p,
        IAvatarStorage storage,
        QahwaDbContext db,
        IClock clock,
        CancellationToken ct)
    {
        if (!TryUserId(p, out var id)) return Unauthorized();
        if (!storage.IsConfigured)
            return Results.Problem(statusCode: StatusCodes.Status501NotImplemented, title: "Not Implemented", detail: "Avatar storage is not configured.");
        if (file is null || file.Length == 0)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad Request", detail: "Avatar file is required.");
        if (file.Length > AvatarProcessor.MaxBytes)
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Payload Too Large", detail: "Avatar must be 2 MB or smaller.");

        MemoryStream webpStream;
        try
        {
            await using var input = file.OpenReadStream();
            webpStream = await AvatarProcessor.ProcessToWebpAsync(input, ct);
        }
        catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad Request", detail: "Unsupported or invalid image file.");
        }

        await using (webpStream)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var user = await db.Users.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (user is null) return NotFound();

            var nextVersion = user.AvatarVersion + 1;
            var key = $"avatars/{user.Id:D}/v{nextVersion}.webp";

            await storage.UploadWebpAsync(key, webpStream, ct);

            user.AvatarKey = key;
            user.AvatarVersion = nextVersion;
            user.UpdatedAt = clock.UtcNow.UtcDateTime;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return Results.Ok(new AvatarUploadResponse(user.Id, key, nextVersion, user.UpdatedAt));
        }
    }
    private static async Task<IResult> Public(string username, ClaimsPrincipal p, QahwaDbContext db, CancellationToken ct) { var u=await db.Users.AsNoTracking().SingleOrDefaultAsync(x=>x.NormalizedUsername==username.Trim().ToLowerInvariant(),ct); if(u is null)return NotFound(); if(TryUserId(p,out var viewer)&&await db.BlockedUsers.AnyAsync(b=>(b.BlockerId==viewer&&b.BlockedId==u.Id)||(b.BlockerId==u.Id&&b.BlockedId==viewer),ct))return NotFound(); var presence=await db.UserPresence.AsNoTracking().SingleAsync(x=>x.UserId==u.Id,ct); return Results.Ok(new{u.Id,u.Username,u.DisplayName,u.AvatarKey,u.AvatarVersion,PresenceStatus=presence.PresenceStatus,presence.LastSeenAt,u.CreatedAt}); }
    private static async Task<IResult> Me(ClaimsPrincipal p,QahwaDbContext db,CancellationToken ct) { if(!TryUserId(p,out var id))return Unauthorized(); var r=await(from u in db.Users.AsNoTracking() join x in db.UserPresence.AsNoTracking() on u.Id equals x.UserId where u.Id==id select new{u.Id,u.Username,u.DisplayName,u.Email,u.EmailVerified,u.AvatarKey,u.AvatarVersion,PresenceStatus=x.PresenceStatus,x.LastSeenAt,u.CreatedAt,u.UpdatedAt}).SingleOrDefaultAsync(ct);return r is null?NotFound():Results.Ok(r); }
    private static async Task<IResult> Update(UpdateProfileRequest r,ClaimsPrincipal p,IValidator<UpdateProfileRequest> v,QahwaDbContext db,IClock clock,CancellationToken ct) {if(!TryUserId(p,out var id))return Unauthorized();var validation=await v.ValidateAsync(r,ct);if(!validation.IsValid)return Results.ValidationProblem(validation.Errors.GroupBy(e=>e.PropertyName).ToDictionary(g=>g.Key,g=>g.Select(e=>e.ErrorMessage).ToArray()),statusCode:400);var u=await db.Users.SingleOrDefaultAsync(x=>x.Id==id,ct);if(u is null)return NotFound();u.DisplayName=r.DisplayName.Trim();u.UpdatedAt=clock.UtcNow.UtcDateTime;await db.SaveChangesAsync(ct);return Results.Ok(new{u.Id,u.Username,u.DisplayName,u.AvatarKey,u.AvatarVersion,u.UpdatedAt});}
    private static async Task<IResult> Search(string? q,int? limit,ClaimsPrincipal p,QahwaDbContext db,CancellationToken ct){if(!TryUserId(p,out var id))return Unauthorized();var query=q?.Trim().ToLowerInvariant()??string.Empty;if(query.Length is <2 or >24)return Results.ValidationProblem(new Dictionary<string,string[]>{{"q",["Query must contain 2 to 24 characters."]}},statusCode:400);var users=await(from u in db.Users.AsNoTracking() join x in db.UserPresence.AsNoTracking() on u.Id equals x.UserId where u.Id!=id&&u.NormalizedUsername.Contains(query)&&!db.BlockedUsers.Any(b=>(b.BlockerId==id&&b.BlockedId==u.Id)||(b.BlockerId==u.Id&&b.BlockedId==id)) select new{u.Id,u.Username,u.DisplayName,u.AvatarKey,u.AvatarVersion,PresenceStatus=x.PresenceStatus}).Take(Math.Clamp(limit??10,1,25)).ToListAsync(ct);return Results.Ok(users);}
    private static bool TryUserId(ClaimsPrincipal principal, out Guid userId) => Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out userId);
    private static IResult NotFound()=>Results.Problem(statusCode:404,title:"Not Found"); private static IResult Unauthorized()=>Results.Problem(statusCode:401,title:"Unauthorized");
}
