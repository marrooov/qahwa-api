using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Qahwa.Api.Infrastructure.Exceptions;

/// <summary>
/// Maps known PostgreSQL SQLSTATE codes to HTTP ProblemDetails. Unknown codes are NOT
/// mapped to 400 — they surface as 500 with no database details leaked.
/// </summary>
public static class SqlStateMapper
{
    /// <summary>Returns a ProblemDetails for a known constraint SQLSTATE, or null when unmapped.</summary>
    public static ProblemDetails? TryMap(Exception exception)
    {
        var sqlState = ExtractSqlState(exception);
        if (sqlState is null) return null;

        return sqlState switch
        {
            // unique_violation → 409 Conflict (resource already exists)
            "23505" => Problem(StatusCodes.Status409Conflict, "conflict", "The resource already exists."),
            // check_violation → 400 (request violated a domain rule)
            "23514" => Problem(StatusCodes.Status400BadRequest, "validation_failed", "The request violates a data rule."),
            // not_null_violation → 400 (missing required field reached the store)
            "23502" => Problem(StatusCodes.Status400BadRequest, "validation_failed", "A required value is missing."),
            // foreign_key_violation → 409 when referencing a missing parent (stale/incorrect reference),
            // not 400: the client's reference targets something that does not exist.
            "23503" => Problem(StatusCodes.Status409Conflict, "reference_conflict", "A referenced resource does not exist."),
            // integrity_constraint_violation / others in the 23xxx class stay unmapped → 500
            _ => null,
        };
    }

    /// <summary>
    /// Extracts SQLSTATE from an exception chain (Npgsql wraps it in PostgresException).
    /// </summary>
    public static string? ExtractSqlState(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            // PostgresException.SqlState via duck-typed property access avoids a hard
            // Npgsql reference in the API project (Npgsql comes transitively via EF).
            var sqlState = current.GetType().GetProperty("SqlState")?.GetValue(current) as string;
            if (!string.IsNullOrEmpty(sqlState)) return sqlState;
        }
        return null;
    }

    private static ProblemDetails Problem(int status, string code, string detail) => new()
    {
        Status = status,
        Title = code switch
        {
            "conflict" => "Conflict",
            "reference_conflict" => "Conflict",
            _ => "Bad Request",
        },
        Detail = detail,
        Type = $"https://httpstatuses.com/{status}",
    };
}
