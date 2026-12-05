using Qahwa.BuildingBlocks.GuardClauses;
using Xunit;

namespace Qahwa.UnitTests;

public class GuardTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NotNullOrWhiteSpace_rejects_blank(string? value)
    {
        Assert.Throws<ArgumentException>(() => Guard.NotNullOrWhiteSpace(value, "param"));
    }

    [Fact]
    public void NotNullOrWhiteSpace_returns_value_when_valid()
    {
        Assert.Equal("ok", Guard.NotNullOrWhiteSpace("ok", "param"));
    }

    [Fact]
    public void NotNull_rejects_null()
    {
        Assert.Throws<ArgumentNullException>(() => Guard.NotNull<string>(null, "param"));
    }

    [Theory]
    [InlineData(-1, 0, 10)]
    [InlineData(11, 0, 10)]
    public void InRange_rejects_out_of_bounds(int value, int min, int max)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Guard.InRange(value, min, max, "param"));
    }

    [Fact]
    public void InRange_accepts_bounds_inclusive()
    {
        Assert.Equal(0, Guard.InRange(0, 0, 10, "param"));
        Assert.Equal(10, Guard.InRange(10, 0, 10, "param"));
    }
}
