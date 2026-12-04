using Qahwa.Modules.Gaming.Chess;
using Xunit;

namespace Qahwa.UnitTests;

/// <summary>Fixtures for the internal IChessEngine wrapper (Gera.Chess 1.2.0).</summary>
public class ChessEngineTests
{
    private static readonly IChessEngine Engine = new GeraChessEngine();

    private static ChessMoveApplication Play(string fen, string move, params string[] history) =>
        Engine.ApplyMove(fen, move, history);

    [Fact]
    public void Initial_position_is_valid_and_within_database_limits()
    {
        Assert.True(Engine.IsValidPosition(Engine.InitialFen));
        Assert.True(Engine.InitialFen.Length is >= 1 and <= 100);
    }

    [Fact]
    public void Fen_longer_than_100_characters_is_rejected()
    {
        var fen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1" + new string('x', 60);
        Assert.True(fen.Length > 100);
        Assert.False(Engine.IsValidPosition(fen));
        Assert.False(Play(fen, "e4").IsLegal);
    }

    [Fact]
    public void Scholars_mate_reports_checkmate_for_white_with_bounded_san()
    {
        var fen = Engine.InitialFen;
        var history = new List<string>();
        foreach (var move in new[] { "e4", "e5", "Qh5", "Nc6", "Bc4", "Nf6" })
        {
            var applied = Engine.ApplyMove(fen, move, history);
            Assert.True(applied.IsLegal, applied.Error);
            history.Add(fen);
            fen = applied.NewFen!;
        }

        var mate = Engine.ApplyMove(fen, "Qxf7#", history);
        Assert.True(mate.IsLegal, mate.Error);
        Assert.Equal("Qxf7#", mate.San);
        Assert.True(mate.San!.Length <= 32);
        Assert.Equal(ChessTermination.Checkmate, mate.Termination);
        Assert.Equal(ChessSide.White, mate.Winner);
        Assert.True(mate.NewFen!.Length <= 100);
    }

    [Fact]
    public void Stalemate_is_termination_stalemate_with_no_winner()
    {
        // Black king a8, white queen c6 → Qb6 leaves black with no legal moves and no check.
        var result = Play("k7/8/2Q5/8/8/8/8/6K1 w - - 0 1", "Qb6");

        Assert.True(result.IsLegal, result.Error);
        Assert.Equal(ChessTermination.Stalemate, result.Termination);
        Assert.Equal(ChessSide.None, result.Winner);
    }

    [Fact]
    public void Insufficient_material_is_a_draw_termination()
    {
        // K+B vs K after White captures Black's only remaining piece (the rook on a8).
        var result = Play("r6k/8/8/8/8/8/6B1/7K w - - 0 1", "Bxa8");

        Assert.True(result.IsLegal, result.Error);
        Assert.Equal(ChessTermination.InsufficientMaterial, result.Termination);
        Assert.Equal(ChessSide.None, result.Winner);
    }

    [Fact]
    public void Fifty_move_rule_triggers_at_the_hundredth_halfmove()
    {
        var result = Play("k7/8/8/8/8/8/8/K6R w - - 99 1", "Rh2");

        Assert.True(result.IsLegal, result.Error);
        Assert.Equal(ChessTermination.FiftyMoveRule, result.Termination);
    }

    [Fact]
    public void Threefold_repetition_is_detected_from_supplied_position_history()
    {
        var fen = Engine.InitialFen;
        var history = new List<string>();
        ChessMoveApplication last = null!;

        // Knight shuffle returns to the initial position three times.
        foreach (var move in new[] { "Nf3", "Nf6", "Ng1", "Ng8", "Nf3", "Nf6", "Ng1", "Ng8" })
        {
            history.Add(fen);
            last = Engine.ApplyMove(fen, move, history);
            Assert.True(last.IsLegal, last.Error);
            fen = last.NewFen!;
            if (last.Termination != ChessTermination.None) break;
        }

        Assert.Equal(ChessTermination.ThreefoldRepetition, last.Termination);
        Assert.Equal(ChessSide.None, last.Winner);
    }

    [Fact]
    public void Castling_requires_rights_path_clearance_and_no_check_involvement()
    {
        Assert.True(Play("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1", "O-O").IsLegal);
        Assert.True(Play("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1", "O-O-O").IsLegal);

        // Rights removed.
        Assert.False(Play("r3k2r/8/8/8/8/8/8/R3K2R w kq - 0 1", "O-O").IsLegal);

        // Path blocked.
        Assert.False(Play("r3k2r/8/8/8/8/8/8/R2BK1NR w KQkq - 0 1", "O-O").IsLegal);

        // Cannot castle out of check.
        Assert.False(Play("r3k2r/8/8/8/8/8/4r3/R3K2R w KQkq - 0 1", "O-O").IsLegal);

        // Cannot castle through an attacked square (f1 attacked along the f-file).
        Assert.False(Play("r3kr1r/8/8/8/8/8/8/R3K2R w KQkq - 0 1", "O-O").IsLegal);
    }

    [Fact]
    public void En_passant_is_legal_and_rejected_when_it_exposes_the_king()
    {
        var legal = Play("8/8/8/3pP3/8/8/8/K6k w - d6 0 1", "exd6");
        Assert.True(legal.IsLegal, legal.Error);
        Assert.StartsWith("exd6", legal.San);

        // Removing both pawns from rank 5 exposes the white king on a5 to the rook on h5.
        var pinned = Play("8/8/8/K2pP2r/8/8/8/7k w - d6 0 1", "exd6");
        Assert.False(pinned.IsLegal);
    }

    [Fact]
    public void Promotion_supports_san_and_uci_notation()
    {
        var san = Play("8/2P5/8/8/8/8/8/K6k w - - 0 1", "c8=Q");
        Assert.True(san.IsLegal, san.Error);
        Assert.Contains("Q", san.San);
        Assert.Contains("Q", san.NewFen!.Split(' ')[0]);

        var uci = Play("8/2P5/8/8/8/8/8/K6k w - - 0 1", "c7c8");
        Assert.True(uci.IsLegal, uci.Error);
    }

    [Fact]
    public void Uci_notation_is_accepted()
    {
        var result = Play(Engine.InitialFen, "e2e4");

        Assert.True(result.IsLegal, result.Error);
        Assert.Equal("e4", result.San);
    }

    [Fact]
    public void Moves_that_do_not_evade_check_are_rejected()
    {
        const string inCheck = "4k3/8/8/8/8/8/8/1N2K2r w - - 0 1";

        Assert.False(Play(inCheck, "Nc3").IsLegal);
        Assert.True(Play(inCheck, "Kd2").IsLegal);
        Assert.Equal(ChessTermination.None, Play(inCheck, "Kd2").Termination);
    }

    [Fact]
    public void Garbage_and_oversized_moves_are_rejected()
    {
        Assert.False(Play(Engine.InitialFen, "not-a-move").IsLegal);
        Assert.False(Play(Engine.InitialFen, new string('N', 33)).IsLegal);
        Assert.False(Play(Engine.InitialFen, "e2e5").IsLegal);
        Assert.False(Play(Engine.InitialFen, "").IsLegal);
    }

    [Fact]
    public void Position_key_ignores_move_counters_but_tracks_turn_and_rights()
    {
        var a = Engine.PositionKey("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1");
        var b = Engine.PositionKey("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 7 42");
        var c = Engine.PositionKey("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR b KQkq - 0 1");

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }
}
