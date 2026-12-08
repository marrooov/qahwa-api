namespace Qahwa.Modules.Gaming;

/// <summary>
/// Rating window used by FIFO matchmaking. Queue order stays strictly first-in-first-out, but a
/// queued player is only paired with an opponent whose rating falls inside a window that widens
/// with the time each side has been waiting — so a sparse queue drains instead of starving on a
/// rating cliff, while a fresh queue still prefers close ratings.
/// </summary>
internal static class MatchmakingEloWindow
{
    /// <summary>
    /// Window (in rating points) for a player who queued at <paramref name="joinedAtUtc"/>:
    /// <paramref name="baseWindow"/> plus <paramref name="stepPerInterval"/> for every complete
    /// <paramref name="intervalSeconds"/> waited, capped at <paramref name="maxWindow"/>.
    /// </summary>
    public static int For(
        DateTime joinedAtUtc,
        DateTime nowUtc,
        int baseWindow,
        int stepPerInterval,
        int intervalSeconds,
        int maxWindow)
    {
        var floor = Math.Max(0, baseWindow);
        var ceiling = Math.Max(floor, maxWindow);

        if (intervalSeconds <= 0) return ceiling;

        var waitedSeconds = Math.Max(0d, (nowUtc - joinedAtUtc).TotalSeconds);
        var intervals = (int)Math.Floor(waitedSeconds / intervalSeconds);
        var window = (long)floor + (long)Math.Max(0, stepPerInterval) * intervals;

        return (int)Math.Min(ceiling, window);
    }

    /// <summary>Two players are compatible when the gap fits the wider of their two windows.</summary>
    public static bool IsCompatible(int ratingA, int ratingB, int windowA, int windowB) =>
        Math.Abs((long)ratingA - ratingB) <= Math.Max(0, Math.Max(windowA, windowB));
}
