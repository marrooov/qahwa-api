using Qahwa.Api.Infrastructure.Exceptions;
using Xunit;

namespace Qahwa.UnitTests;

/// <summary>
/// SQLSTATE → HTTP mapping. Known constraint codes map precisely; everything else must
/// NOT map (so it never becomes a misleading 400).
/// </summary>
public class SqlStateMapperTests
{
    private static Exception WithSqlState(string sqlState, Exception? inner = null)
    {
        // Duck-typed stand-in for Npgsql's PostgresException: SqlState is read reflectively.
        return new FakePostgresException(sqlState, inner);
    }

    private sealed class FakePostgresException(string sqlState, Exception? inner)
        : Exception("fake pg error", inner)
    {
        // ReSharper disable once UnusedMember.Local — read via reflection by SqlStateMapper.
        public string SqlState { get; } = sqlState;
    }

    [Theory]
    [InlineData("23505", 409)] // unique violation
    [InlineData("23514", 400)] // check violation
    [InlineData("23502", 400)] // not-null violation
    [InlineData("23503", 409)] // foreign-key violation
    public void Known_constraint_codes_map_to_expected_status(string sqlState, int expectedStatus)
    {
        var problem = SqlStateMapper.TryMap(WithSqlState(sqlState));

        Assert.NotNull(problem);
        Assert.Equal(expectedStatus, problem!.Status);
    }

    [Theory]
    [InlineData("08006")] // connection failure
    [InlineData("53300")] // too many connections
    [InlineData("40001")] // serialization failure (transient → 500 + retry, not 400)
    [InlineData("42P01")] // undefined table (deploy bug → 500)
    [InlineData("22001")] // string too long (data error, not mapped here)
    public void Unknown_or_infra_codes_are_not_mapped(string sqlState)
    {
        var problem = SqlStateMapper.TryMap(WithSqlState(sqlState));

        Assert.Null(problem);
    }

    [Fact]
    public void Plain_exceptions_are_not_mapped()
    {
        Assert.Null(SqlStateMapper.TryMap(new InvalidOperationException("nope")));
    }

    [Fact]
    public void SqlState_is_found_on_nested_exception()
    {
        var wrapped = new Exception("outer", new Exception("middle", WithSqlState("23505")));

        var problem = SqlStateMapper.TryMap(wrapped);

        Assert.NotNull(problem);
        Assert.Equal(409, problem!.Status);
    }

    [Fact]
    public void Mapped_problem_never_leaks_constraint_names_or_sql()
    {
        var problem = SqlStateMapper.TryMap(WithSqlState(
            "23505", new Exception("duplicate key value violates unique constraint \"uq_users_email\"")));

        Assert.NotNull(problem);
        var text = problem!.Detail + problem.Title;
        Assert.DoesNotContain("constraint", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("uq_users", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT", text, StringComparison.OrdinalIgnoreCase);
    }
}
