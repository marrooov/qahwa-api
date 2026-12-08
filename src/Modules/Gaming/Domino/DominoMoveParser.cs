using Qahwa.BuildingBlocks.Results;

namespace Qahwa.Modules.Gaming.Domino;

public static class DominoMoveParser
{
    public static Result<ParsedDominoMove> Parse(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return Result<ParsedDominoMove>.Failure("ILLEGAL_MOVE", "Move notation cannot be empty.");

        var normalized = rawInput.Trim().ToLowerInvariant();

        // Enforces ck_match_moves_notation (VARCHAR(32))
        if (normalized.Length > 32)
            return Result<ParsedDominoMove>.Failure("ILLEGAL_MOVE", "Move notation exceeds 32 characters.");

        if (normalized == "pass")
            return Result<ParsedDominoMove>.Success(ParsedDominoMove.Pass());

        // Expected grammar: play:<a>-<b>:<left|right>
        var parts = normalized.Split(':');
        if (parts.Length != 3 || parts[0] != "play")
            return Result<ParsedDominoMove>.Failure(
                "ILLEGAL_MOVE",
                "Invalid domino move format. Expected 'play:<a>-<b>:<left|right>' or 'pass'.");

        DominoBoardSide side;
        if (parts[2] == "left")
            side = DominoBoardSide.Left;
        else if (parts[2] == "right")
            side = DominoBoardSide.Right;
        else
            return Result<ParsedDominoMove>.Failure("ILLEGAL_MOVE", "Board side must be 'left' or 'right'.");

        var pips = parts[1].Split('-');
        if (pips.Length != 2
            || !int.TryParse(pips[0], out var a)
            || !int.TryParse(pips[1], out var b)
            || a < 0 || a > 6
            || b < 0 || b > 6)
        {
            return Result<ParsedDominoMove>.Failure(
                "ILLEGAL_MOVE",
                "Domino tile pips must be integers between 0 and 6.");
        }

        return Result<ParsedDominoMove>.Success(ParsedDominoMove.Play(new DominoTile(a, b), side));
    }
}