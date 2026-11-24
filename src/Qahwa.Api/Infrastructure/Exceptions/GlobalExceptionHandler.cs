using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Qahwa.Api.Infrastructure.Exceptions;

/// <summary>
/// Central exception handling: known SQL constraint failures map to precise status codes;
/// everything else becomes a generic 500 with no internal details exposed.
/// Registered via AddProblemDetails + AddExceptionHandler&lt;GlobalExceptionHandler&gt;.
/// </summary>
public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        // Known PostgreSQL constraint violations → precise, safe responses.
        var mapped = SqlStateMapper.TryMap(exception);
        if (mapped is not null)
        {
            logger.LogWarning(
                "Handled database constraint violation {SqlState} for {Method} {Path} → HTTP {Status}",
                SqlStateMapper.ExtractSqlState(exception),
                httpContext.Request.Method,
                httpContext.Request.Path,
                mapped.Status);

            httpContext.Response.StatusCode = mapped.Status!.Value;
            await httpContext.Response.WriteAsJsonAsync(mapped, cancellationToken);
            return true;
        }

        // Unexpected: log full detail server-side, return opaque 500 to the client.
        logger.LogError(
            exception,
            "Unhandled exception for {Method} {Path}",
            httpContext.Request.Method,
            httpContext.Request.Path);

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await httpContext.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = StatusCodes.Status500InternalServerError,
            Title = "An unexpected error occurred.",
            Detail = "Please try again later.",
            Type = "https://httpstatuses.com/500",
        }, cancellationToken);

        return true;
    }
}
