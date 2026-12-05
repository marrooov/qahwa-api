using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Qahwa.Api.Infrastructure.Health;

/// <summary>
/// Minimal, uniform health payload: status only plus check names. Never includes
/// exception messages, connection strings, SQL, or other internals.
/// </summary>
public static class HealthResponseWriter
{
    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        var payload = JsonSerializer.Serialize(new
        {
            status = report.Status.ToString().ToLowerInvariant(),
            checks = report.Entries
                .Select(e => new { name = e.Key, status = e.Value.Status.ToString().ToLowerInvariant() })
                .OrderBy(c => c.name, StringComparer.Ordinal),
        });

        return context.Response.WriteAsync(payload);
    }
}
