namespace Qahwa.BuildingBlocks.Time;

/// <summary>Abstracts the clock so token expiry and lease logic stay unit-testable.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
