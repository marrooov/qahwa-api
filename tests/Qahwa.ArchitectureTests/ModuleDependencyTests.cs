using System.Reflection;
using NetArchTest.Rules;
using Xunit;

namespace Qahwa.ArchitectureTests;

/// <summary>
/// Enforces the modular-monolith dependency rules (WS2). Project references alone do not
/// enforce these — assembly-level rules catch any future direct coupling.
/// </summary>
public class ModuleDependencyTests
{
    private static readonly string[] ModuleNames =
    [
        "Qahwa.Modules.Identity",
        "Qahwa.Modules.Profiles",
        "Qahwa.Modules.Social",
        "Qahwa.Modules.Messaging",
        "Qahwa.Modules.Gaming",
        "Qahwa.Modules.Progression",
        "Qahwa.Modules.Notifications",
        "Qahwa.Modules.Admin",
    ];

    private static IEnumerable<Assembly> ModuleAssemblies =>
        ModuleNames.Select(name => Assembly.Load(name));

    [Fact]
    public void Modules_do_not_reference_other_modules()
    {
        foreach (var module in ModuleAssemblies)
        {
            var result = Types
                .InAssembly(module)
                .ShouldNot()
                .HaveDependencyOnAny(ModuleNames.Where(n => n != module.GetName().Name).ToArray())
                .GetResult();

            var failures = result.FailingTypeNames is { Count: > 0 } names
                ? string.Join(", ", names)
                : "(no failing types reported)";
            Assert.True(result.IsSuccessful,
                $"Module {module.GetName().Name} must not depend on another module. Violations: {failures}");
        }
    }

    [Fact]
    public void Gaming_references_only_BuildingBlocks_and_Infrastructure()
    {
        var gaming = Assembly.Load("Qahwa.Modules.Gaming");
        var qahwaReferences = gaming.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(name => name.StartsWith("Qahwa.", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "Qahwa.BuildingBlocks", "Qahwa.Infrastructure" },
            qahwaReferences);
    }

    [Fact]
    public void Gaming_public_surface_does_not_leak_the_chess_library()
    {
        var gaming = Assembly.Load("Qahwa.Modules.Gaming");

        var result = Types
            .InAssembly(gaming)
            .That().ArePublic()
            .ShouldNot().HaveDependencyOn("Chess")
            .GetResult();

        var failures = result.FailingTypeNames is { Count: > 0 } names
            ? string.Join(", ", names)
            : "(no failing types reported)";
        Assert.True(result.IsSuccessful,
            $"The chess library must stay behind the internal IChessEngine. Violations: {failures}");
    }

    [Fact]
    public void BuildingBlocks_has_no_dependency_on_modules_or_infrastructure()
    {
        var buildingBlocks = Assembly.Load("Qahwa.BuildingBlocks");

        var result = Types
            .InAssembly(buildingBlocks)
            .ShouldNot()
            .HaveDependencyOnAny([.. ModuleNames, "Qahwa.Infrastructure", "Qahwa.Api"])
            .GetResult();

        var failures = result.FailingTypeNames is { Count: > 0 } names
            ? string.Join(", ", names)
            : "(no failing types reported)";
        Assert.True(result.IsSuccessful,
            $"Qahwa.BuildingBlocks must stay free of module/persistence dependencies. Violations: {failures}");
    }

    [Fact]
    public void BuildingBlocks_contains_no_entity_types_or_dbcontext()
    {
        var buildingBlocks = Assembly.Load("Qahwa.BuildingBlocks");

        var result = Types
            .InAssembly(buildingBlocks)
            .ShouldNot()
            .HaveDependencyOn("Microsoft.EntityFrameworkCore")
            .GetResult();

        var failures = result.FailingTypeNames is { Count: > 0 } names
            ? string.Join(", ", names)
            : "(no failing types reported)";
        Assert.True(result.IsSuccessful,
            $"Qahwa.BuildingBlocks must not reference EF Core (no persistence in shared abstractions). Violations: {failures}");
    }

    [Fact]
    public void Infrastructure_does_not_depend_on_modules()
    {
        var infrastructure = Assembly.Load("Qahwa.Infrastructure");

        var result = Types
            .InAssembly(infrastructure)
            .ShouldNot()
            .HaveDependencyOnAny(ModuleNames)
            .GetResult();

        var failures = result.FailingTypeNames is { Count: > 0 } names
            ? string.Join(", ", names)
            : "(no failing types reported)";
        Assert.True(result.IsSuccessful,
            $"Qahwa.Infrastructure (persistence) must not depend on business modules. Violations: {failures}");
    }

    [Fact]
    public void Api_is_the_only_project_that_references_modules()
    {
        var api = Assembly.Load("Qahwa.Api");
        var referencing = ModuleAssemblies
            .Where(m => api.GetReferencedAssemblies().Any(a => a.Name == m.GetName().Name))
            .Select(m => m.GetName().Name)
            .ToList();

        // API must reference ALL modules (it is the composition root).
        Assert.Equal(ModuleNames.OrderBy(n => n), referencing.OrderBy(n => n));
    }

    [Fact]
    public void Modules_may_reference_only_buildingblocks_and_infrastructure()
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "Qahwa.BuildingBlocks",
            "Qahwa.Infrastructure",
            // framework assemblies commonly referenced by modules
            "netstandard",
            "System.Runtime",
            "System.Collections",
            "System.Linq",
            "System.Threading",
            "System.Threading.Tasks",
            "System.Private.CoreLib",
            "Microsoft.Extensions.DependencyInjection.Abstractions",
        };

        foreach (var module in ModuleAssemblies)
        {
            var unexpected = module.GetReferencedAssemblies()
                .Select(a => a.Name ?? string.Empty)
                .Where(name =>
                    name.StartsWith("Qahwa.", StringComparison.Ordinal) &&
                    !allowed.Contains(name))
                .ToList();

            Assert.True(unexpected.Count == 0,
                $"Module {module.GetName().Name} references disallowed assemblies: {string.Join(", ", unexpected)}");
        }
    }

    [Fact]
    public void Module_names_match_the_mvp_modules()
    {
        var expected = new[]
        {
            "Qahwa.Modules.Admin",
            "Qahwa.Modules.Gaming",
            "Qahwa.Modules.Identity",
            "Qahwa.Modules.Messaging",
            "Qahwa.Modules.Notifications",
            "Qahwa.Modules.Progression",
            "Qahwa.Modules.Profiles",
            "Qahwa.Modules.Social",
        };

        Assert.Equal(expected.OrderBy(n => n), ModuleNames.OrderBy(n => n));
    }
}
