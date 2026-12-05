using Qahwa.BuildingBlocks.Results;
using Xunit;

namespace Qahwa.UnitTests;

public class ResultTests
{
    [Fact]
    public void Success_reports_success_and_no_error()
    {
        var result = Result.Success();

        Assert.True(result.IsSuccess);
        Assert.False(result.IsFailure);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Failure_carries_code_and_message()
    {
        var result = Result.Failure("user.not_found", "User was not found.");

        Assert.True(result.IsFailure);
        Assert.Equal("user.not_found", result.Error!.Code);
        Assert.Equal("User was not found.", result.Error.Message);
    }

    [Fact]
    public void Generic_success_carries_value()
    {
        var result = Result<int>.Success(42);

        Assert.True(result.IsSuccess);
        Assert.Equal(42, result.Value);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Generic_failure_has_no_value()
    {
        var result = Result<int>.Failure("boom", "It broke.");

        Assert.True(result.IsFailure);
        Assert.Equal(0, result.Value);
        Assert.Equal("boom", result.Error!.Code);
    }

    [Fact]
    public void Failure_rejects_null_error()
    {
        Assert.Throws<ArgumentNullException>(() => Result.Failure(null!));
    }

    [Fact]
    public void Error_is_a_value_record()
    {
        var a = new Error("code", "message");
        var b = new Error("code", "message");

        Assert.Equal(a, b);
    }
}
