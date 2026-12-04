namespace Qahwa.Modules.Gaming.Chess;

/// <summary>
/// Pure clock arithmetic for authoritative chess timing. Both clocks are stored as
/// <c>int</c> milliseconds in <c>chess_game_states</c>; elapsed time is derived from
/// <c>last_move_at</c>, never from a client-supplied value.
/// </summary>
public static class ChessClock
{
    /// <summary>Milliseconds elapsed since the active player's turn began, clamped at zero.</summary>
    public static int ElapsedMs(DateTime lastMoveAtUtc, DateTime nowUtc)
    {
        var elapsed = (nowUtc - lastMoveAtUtc).TotalMilliseconds;
        if (elapsed <= 0) return 0;
        return elapsed >= int.MaxValue ? int.MaxValue : (int)Math.Round(elapsed, MidpointRounding.AwayFromZero);
    }

    /// <summary>Mover's remaining time after deducting elapsed milliseconds, clamped at zero.</summary>
    public static int RemainingAfterElapsed(int remainingMs, int elapsedMs) =>
        Math.Max(0, remainingMs - Math.Max(0, elapsedMs));

    /// <summary>
    /// Exact boundary rule: a player is timed out when elapsed time reaches or exceeds
    /// their remaining time (elapsed == remaining is a loss, not a zero-clock move).
    /// </summary>
    public static bool IsTimedOut(int remainingMs, int elapsedMs) =>
        Math.Max(0, elapsedMs) >= Math.Max(0, remainingMs);

    /// <summary>Adds the configured per-move increment, never returning a negative clock.</summary>
    public static int ApplyIncrement(int remainingMs, int incrementMs) =>
        (int)Math.Max(0, (long)remainingMs + Math.Max(0, incrementMs));

    /// <summary>Live remaining clock for a player whose turn is running; 0 otherwise.</summary>
    public static int LiveRemainingMs(bool isTurn, int remainingMs, int elapsedMs) =>
        isTurn ? RemainingAfterElapsed(remainingMs, elapsedMs) : Math.Max(0, remainingMs);
}
