using System.Text.Json.Serialization;

namespace Qahwa.Modules.Gaming.Domino;

public readonly record struct DominoTile(int Left, int Right)
{
    public int PipSum => Left + Right;

    public bool IsDouble => Left == Right;

    public bool Contains(int pip) => Left == pip || Right == pip;

    /// <summary>
    /// Canonical unordered representation (Low <= High) used in hands and boneyard.
    /// </summary>
    public DominoTile Canonical() => Left <= Right ? this : new DominoTile(Right, Left);

    public int[] ToArray() => [Left, Right];

    public static DominoTile FromArray(int[] pair)
    {
        if (pair is null || pair.Length != 2)
            throw new ArgumentException("Domino tile array must have length 2.", nameof(pair));
        if (pair[0] < 0 || pair[0] > 6 || pair[1] < 0 || pair[1] > 6)
            throw new ArgumentOutOfRangeException(nameof(pair), "Domino pips must be between 0 and 6.");

        return new DominoTile(pair[0], pair[1]);
    }
}

public enum DominoMoveKind
{
    Play,
    Pass
}

public enum DominoBoardSide
{
    Left,
    Right
}

public sealed record ParsedDominoMove(
    DominoMoveKind Kind,
    DominoTile? Tile,
    DominoBoardSide? Side,
    string NormalizedNotation)
{
    public static ParsedDominoMove Pass() =>
        new(DominoMoveKind.Pass, null, null, "pass");

    public static ParsedDominoMove Play(DominoTile tile, DominoBoardSide side)
    {
        var sideText = side == DominoBoardSide.Left ? "left" : "right";
        return new(DominoMoveKind.Play, tile, side, $"play:{tile.Left}-{tile.Right}:{sideText}");
    }
}

/// <summary>
/// Internal authoritative Domino state. Never serialize directly over HTTP or SignalR.
/// </summary>
internal sealed class DominoState
{
    public required Guid MatchId { get; init; }
    public string RuleSet { get; init; } = "BlockDoubleSix";
    public required Guid PlayerOneId { get; init; }
    public required Guid PlayerTwoId { get; init; }
    public required List<DominoTile> PlayerOneHand { get; init; }
    public required List<DominoTile> PlayerTwoHand { get; init; }
    public required List<DominoTile> Boneyard { get; init; }
    public required List<DominoTile> BoardChain { get; init; }
    public int? LeftOpenEnd { get; set; }
    public int? RightOpenEnd { get; set; }
    public int ConsecutivePasses { get; set; }
    public Guid CurrentTurnUserId { get; set; }
}

/// <summary>
/// Hidden-information-safe projection for a specific participant.
/// </summary>
public sealed record DominoPlayerViewDto(
    [property: JsonPropertyName("matchId")] Guid MatchId,
    [property: JsonPropertyName("ruleSet")] string RuleSet,
    [property: JsonPropertyName("myHand")] IReadOnlyList<int[]> MyHand,
    [property: JsonPropertyName("opponentTileCount")] int OpponentTileCount,
    [property: JsonPropertyName("boneyardCount")] int BoneyardCount,
    [property: JsonPropertyName("boardChain")] IReadOnlyList<int[]> BoardChain,
    [property: JsonPropertyName("leftOpenEnd")] int? LeftOpenEnd,
    [property: JsonPropertyName("rightOpenEnd")] int? RightOpenEnd,
    [property: JsonPropertyName("consecutivePasses")] int ConsecutivePasses,
    [property: JsonPropertyName("currentTurnUserId")] Guid CurrentTurnUserId);

internal sealed record DominoMoveResult(
    bool TurnConsumed,
    int TilesDrawnCount,
    string NormalizedNotation,
    bool IsTerminal,
    Guid? WinnerId,
    int? TerminationReason,
    bool IsDraw,
    Guid NextTurnUserId);