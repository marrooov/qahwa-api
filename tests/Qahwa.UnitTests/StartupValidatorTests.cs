using Microsoft.Extensions.Configuration;
using Qahwa.Api.Infrastructure.Configuration;
using Xunit;

namespace Qahwa.UnitTests;

public class StartupValidatorTests
{
    private static StartupValidator Create(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        var database = configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>()
            ?? new DatabaseOptions();
        var jwt = configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>()
            ?? new JwtOptions();

        return new StartupValidator(
            Microsoft.Extensions.Options.Options.Create(database),
            Microsoft.Extensions.Options.Options.Create(jwt),
            configuration);
    }

    [Fact]
    public void Valid_database_configuration_passes()
    {
        var validator = Create(new()
        {
            ["ConnectionStrings:Qahwa"] = "Host=localhost;Database=qahwa;Username=x;Password=y",
        });

        validator.Validate(); // must not throw
    }

    [Fact]
    public void Missing_connection_string_fails_with_actionable_message()
    {
        var validator = Create(new());

        var ex = Assert.Throws<InvalidOperationException>(() => validator.Validate());

        Assert.Contains("ConnectionStrings:Qahwa", ex.Message);
        Assert.Contains("ConnectionStrings__Qahwa", ex.Message);
    }

    [Fact]
    public void Jwt_section_without_signing_key_fails()
    {
        var validator = Create(new()
        {
            ["ConnectionStrings:Qahwa"] = "Host=localhost;Database=qahwa",
            ["Jwt:Issuer"] = "qahwa",
            ["Jwt:Audience"] = "qahwa-clients",
            ["Jwt:SigningKey"] = "too-short",
        });

        var ex = Assert.Throws<InvalidOperationException>(() => validator.Validate());

        Assert.Contains("SigningKey", ex.Message);
    }

    [Fact]
    public void Jwt_section_with_full_config_passes()
    {
        var validator = Create(new()
        {
            ["ConnectionStrings:Qahwa"] = "Host=localhost;Database=qahwa",
            ["Jwt:Issuer"] = "qahwa",
            ["Jwt:Audience"] = "qahwa-clients",
            ["Jwt:SigningKey"] = new string('k', 48),
        });

        validator.Validate(); // must not throw
    }

    [Fact]
    public void No_jwt_section_skips_jwt_validation()
    {
        var validator = Create(new()
        {
            ["ConnectionStrings:Qahwa"] = "Host=localhost;Database=qahwa",
        });

        validator.Validate(); // must not throw
    }

    [Fact]
    public void Multiple_errors_are_all_reported()
    {
        var validator = Create(new()
        {
            ["Jwt:Issuer"] = "qahwa",
        });

        var ex = Assert.Throws<InvalidOperationException>(() => validator.Validate());

        Assert.Contains("ConnectionStrings:Qahwa", ex.Message);
        Assert.Contains("Audience", ex.Message);
        Assert.Contains("SigningKey", ex.Message);
    }
}
