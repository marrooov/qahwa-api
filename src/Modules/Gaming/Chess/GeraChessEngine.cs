using System.Text.RegularExpressions;
using Chess;

namespace Qahwa.Modules.Gaming.Chess;

/// <summary>
/// <see cref="IChessEngine"/> implementation backed by Gera.Chess 1.2.0 (pinned in the
/// Gaming csproj). The library's board is rebuilt from the authoritative FEN for every
/// move, so no mutable game state survives between requests.
/// </summary>
internal sealed partial class GeraChessEngine : IChessEngine
{
    public const string StartingFen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";
    private const int MaxFenLength = 100;
    private const int MaxSanLength = 32;

    public string InitialFen => StartingFen;

    public bool IsValidPosition(string fen)
    {
        if (string.IsNullOrWhiteSpace(fen) || fen.Length > MaxFenLength) return false;
        try
        {
            ChessBoard.LoadFromFen(fen, AutoEndgameRules.All);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public ChessMoveApplication ApplyMove(string fen, string move, IReadOnlyList<string> positionHistory)
    {
        if (string.IsNullOrWhiteSpace(fen) || fen.Length > MaxFenLength)
            return ChessMoveApplication.Illegal("The stored position is not a valid FEN.");

        if (string.IsNullOrWhiteSpace(move))
            return ChessMoveApplication.Illegal("Move is required.");

        var input = move.Trim();
        if (input.Length > MaxSanLength)
            return ChessMoveApplication.Illegal("Move notation exceeds 32 characters.");

        ChessBoard board;
        try
        {
            board = ChessBoard.LoadFromFen(fen, AutoEndgameRules.All);
        }
        catch (Exception)
        {
            return ChessMoveApplication.Illegal("The stored position is not a valid FEN.");
        }

        var resolved = ResolveMove(board, input);
        if (resolved is null)
            return ChessMoveApplication.Illegal($"'{input}' is not a legal move in the current position.");

        if (!board.IsValidMove(resolved))
            return ChessMoveApplication.Illegal($"'{input}' is not a legal move in the current position.");

        string san;
        try
        {
            san = board.ParseToSan(resolved);
        }
        catch (Exception)
        {
            return ChessMoveApplication.Illegal($"'{input}' could not be converted to SAN.");
        }

        if (san.Length is 0 or > MaxSanLength)
            return ChessMoveApplication.Illegal("Move notation exceeds 32 characters.");

        try
        {
            board.Move(resolved);
        }
        catch (Exception)
        {
            return ChessMoveApplication.Illegal($"'{input}' is not a legal move in the current position.");
        }

        var newFen = board.ToFen();
        if (newFen.Length > MaxFenLength)
            return ChessMoveApplication.Illegal("Resulting position exceeds the 100-character FEN limit.");

        var isCheck = board.Turn == PieceColor.White ? board.WhiteKingChecked : board.BlackKingChecked;

        var (termination, winner) = Classify(board, newFen, positionHistory);

        return new ChessMoveApplication(true, san, newFen, isCheck, termination, winner, null);
    }

    public string PositionKey(string fen)
    {
        // Placement, side to move, castling rights and en-passant target define repetition;
        // the halfmove/fullmove counters do not.
        var fields = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 4 ? string.Join(' ', fields[0], fields[1], fields[2], fields[3]) : fen;
    }

    private (ChessTermination Termination, ChessSide Winner) Classify(
        ChessBoard board,
        string newFen,
        IReadOnlyList<string> positionHistory)
    {
        if (board.IsEndGame && board.EndGame is not null)
        {
            return board.EndGame.EndgameType switch
            {
                EndgameType.Checkmate => (ChessTermination.Checkmate, ToSide(board.EndGame.WonSide)),
                EndgameType.Stalemate => (ChessTermination.Stalemate, ChessSide.None),
                EndgameType.InsufficientMaterial => (ChessTermination.InsufficientMaterial, ChessSide.None),
                EndgameType.FiftyMoveRule => (ChessTermination.FiftyMoveRule, ChessSide.None),
                EndgameType.Repetition => (ChessTermination.ThreefoldRepetition, ChessSide.None),
                // Resigned / Timeout / DrawDeclared never originate from a board move.
                _ => (ChessTermination.None, ChessSide.None),
            };
        }

        var key = PositionKey(newFen);
        var occurrences = 1;
        foreach (var previous in positionHistory)
        {
            if (string.Equals(PositionKey(previous), key, StringComparison.Ordinal)) occurrences++;
        }

        return occurrences >= 3
            ? (ChessTermination.ThreefoldRepetition, ChessSide.None)
            : (ChessTermination.None, ChessSide.None);
    }

    private static ChessSide ToSide(PieceColor? color) =>
        color == PieceColor.White ? ChessSide.White
        : color == PieceColor.Black ? ChessSide.Black
        : ChessSide.None;

    private static Move? ResolveMove(ChessBoard board, string input)
    {
        if (UciMove().IsMatch(input))
        {
            var from = new Position(input[..2]);
            var to = new Position(input[2..4]);
            foreach (var candidate in board.Moves())
            {
                if (candidate.OriginalPosition.Equals(from) && candidate.NewPosition.Equals(to))
                    return candidate;
            }
            return null;
        }

        try
        {
            return board.TryParseFromSan(input, out var parsed, resetSan: true) ? parsed : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [GeneratedRegex("^[a-h][1-8][a-h][1-8][qrbn]?$", RegexOptions.IgnoreCase)]
    private static partial Regex UciMove();
}
