using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
namespace Qahwa.Modules.Profiles;
public static class ProfilesServiceCollectionExtensions { public static IServiceCollection AddProfilesVerticalSlice(this IServiceCollection services) { services.AddScoped<IValidator<UpdateProfileRequest>,UpdateProfileRequestValidator>(); return services; } }
