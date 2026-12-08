using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Qahwa.Modules.Admin;

/// <summary>Configuration contract: <c>Admin:Usernames</c> (case-insensitive array).</summary>
public sealed class AdminOptions
{
    public const string SectionName = "Admin";

    public string[] Usernames { get; set; } = [];
}

public static class AdminPolicies
{
    public const string Admin = "admin";
}

/// <summary>Granted only when the caller's username is listed in <see cref="AdminOptions.Usernames"/>.</summary>
public sealed record AdminRequirement : IAuthorizationRequirement;

public sealed class AdminAuthorizationHandler(IOptionsMonitor<AdminOptions> options)
    : AuthorizationHandler<AdminRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        AdminRequirement requirement)
    {
        var username = context.User.FindFirst(ClaimTypes.Name)?.Value
            ?? context.User.FindFirst("username")?.Value;

        if (!string.IsNullOrWhiteSpace(username) &&
            IsAdmin(username, options.CurrentValue.Usernames))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }

    /// <summary>Case-insensitive lookup; blank configuration grants nobody.</summary>
    public static bool IsAdmin(string username, IEnumerable<string>? configured) =>
        configured is not null &&
        configured.Any(u => !string.IsNullOrWhiteSpace(u) &&
                            string.Equals(u.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase));
}
