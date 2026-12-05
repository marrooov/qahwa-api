namespace Qahwa.Modules.Gaming.Chess;

/// <summary>
/// Terminal outcome reported by the engine. Only the states an authoritative server can
/// observe from a position/move stream are represented; resignation, timeout and draw
/// agreement are service-level decisions and never come from the board.
/// </summary>
internal enum ChessTermination
{
    None = 0,
    Checkmate = 1,
    Stalemate = 3,
    InsufficientMaterial = 4,
    FiftyMoveRule = 5,
    ThreefoldRepetition = 6,
}

internal enum ChessSide
{
    None = 0,
    White = 1,
    Black = 2,
}

/// <summary>Result of attempting a move against a FEN.</summary>
internal sealed record ChessMoveApplication(
    bool IsLegal,
    string? San,
    string? NewFen,
    bool IsCheck,
    ChessTermination Termination,
    ChessSide Winner,
    string? Error)
{
    public static ChessMoveApplication Illegal(string error) =>
        new(false, null, null, false, ChessTermination.None, ChessSide.None, error);
}

/// <summary>
/// Internal anti-corruption boundary around the third-party chess library. Nothing outside
/// the Gaming module may reference the library; application/API layers only see this contract.
/// </summary>
internal interface IChessEngine
{
    /// <summary>Standard starting position (56 chars, well within the DB's 100-char CHECK).</summary>
    string InitialFen { get; }

    /// <summary>True when the FEN parses and fits the canonical <c>1..100</c> length constraint.</summary>
    bool IsValidPosition(string fen);

    /// <summary>
    /// Validates and applies a move expressed as SAN (<c>Nf3</c>, <c>O-O</c>, <c>exd6</c>, <c>e8=Q</c>)
    /// or UCI (<c>e2e4</c>). <paramref name="positionHistory"/> holds previous position keys so
    /// threefold repetition can be detected without relying on in-memory move history.
    /// </summary>
    ChessMoveApplication ApplyMove(string fen, string move, IReadOnlyList<string> positionHistory);

    /// <summary>Position identity for repetition counting (placement, side, castling, en passant).</summary>
    string PositionKey(string fen);
}
