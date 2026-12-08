using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Qahwa.Modules.Admin;

public static class ModuleServiceCollectionExtensions
{
    public static IServiceCollection AddAdminModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AdminOptions>(configuration.GetSection(AdminOptions.SectionName));
        services.AddScoped<AdminService>();
        services.AddScoped<IValidator<AdminXpAdjustRequest>, AdminXpAdjustRequestValidator>();
        services.TryAddSingleton<IAdminAuditSink, LoggingAdminAuditSink>();
        services.AddSingleton<IAuthorizationHandler, AdminAuthorizationHandler>();
        return services;
    }
}
