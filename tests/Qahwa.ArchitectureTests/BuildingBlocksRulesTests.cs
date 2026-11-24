using Xunit;

namespace Qahwa.ArchitectureTests;

/// <summary>
/// Shared abstractions must stay generic: no entities, no persistence, no module logic.
/// </summary>
public class BuildingBlocksRulesTests
{
    [Fact]
    public void BuildingBlocks_namespace_contains_no_entity_classes()
    {
        var assembly = typeof(BuildingBlocks.AssemblyMarker).Assembly;

        var offenders = assembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith("Qahwa.BuildingBlocks", StringComparison.Ordinal) == true)
            .Where(t => t.Name.EndsWith("Entity", StringComparison.Ordinal)
                || t.Name.EndsWith("DbContext", StringComparison.Ordinal)
                || t.Name.EndsWith("Repository", StringComparison.Ordinal))
            .Select(t => t.FullName)
            .ToList();

        Assert.True(offenders.Count == 0,
            $"BuildingBlocks must not contain persistence types: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Api_contains_the_composition_root_marker()
    {
        // Program is partial and public so WebApplicationFactory can host it.
        var programType = typeof(Qahwa.Api.Marker.AssemblyMarker).Assembly
            .GetType("Program", throwOnError: false);

        Assert.NotNull(programType);
        Assert.True(programType!.IsPublic);
    }
}
