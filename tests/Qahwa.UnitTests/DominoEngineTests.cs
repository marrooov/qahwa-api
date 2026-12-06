using System.Text.Json;
using Qahwa.Modules.Gaming.Domino;
using Xunit;

namespace Qahwa.UnitTests;

public sealed class DominoEngineTests
{
    private static readonly Guid Player1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Player2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly DominoEngine _engine = new();

    [Fact]
    public void CreateInitialState_Deals28UniqueTiles_7Each_14Boneyard()
    {
        var state = _engine.CreateInitialState(Guid.NewGuid(), Player1, Player2, new Random(42));

        Assert.Equal(7, state.PlayerOneHand.Count);
        Assert.Equal(7, state.PlayerTwoHand.Count);
        Assert.Equal(14, state.Boneyard.Count);
        Assert.Empty(state.BoardChain);
        Assert.Null(state.LeftOpenEnd);
        Assert.Null(state.RightOpenEnd);
        Assert.Equal(0, state.ConsecutivePasses);
        Assert.Equal(Player1, state.CurrentTurnUserId);

        var allTiles = state.PlayerOneHand
            .Concat(state.PlayerTwoHand)
            .Concat(state.Boneyard)
            .Select(t => t.Canonical())
            .ToList();

        Assert.Equal(28, allTiles.Distinct().Count());
    }

    [Theory]
    [InlineData("play:6-6:left", DominoMoveKind.Play, 6, 6, DominoBoardSide.Left, "play:6-6:left")]
    [InlineData("  PLAY:3-5:RIGHT ", DominoMoveKind.Play, 3, 5, DominoBoardSide.Right, "play:3-5:right")]
    [InlineData("PASS", DominoMoveKind.Pass, null, null, null, "pass")]
    public void Parser_ValidMoves_ReturnsSuccess(
        string raw, DominoMoveKind kind, int? a, int? b, DominoBoardSide? side, string expectedNotation)
    {
        var result = DominoMoveParser.Parse(raw);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value);
        Assert.Equal(kind, result.Value.Kind);
        Assert.Equal(expectedNotation, result.Value.NormalizedNotation);
        if (kind == DominoMoveKind.Play)
        {
            Assert.Equal(new DominoTile(a!.Value, b!.Value), result.Value.Tile);
            Assert.Equal(side, result.Value.Side);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("play:7-1:left")]
    [InlineData("play:-1-2:left")]
    [InlineData("play:1-2:center")]
    [InlineData("draw")]
    [InlineData("play:1-2:left:extra_padding_exceeding_32_chars")]
    public void Parser_InvalidMoves_ReturnsIllegalMoveFailure(string raw)
    {
        var result = DominoMoveParser.Parse(raw);

        Assert.True(result.IsFailure);
        Assert.Equal("ILLEGAL_MOVE", result.Error?.Code);
    }

    [Fact]
    public void ValidateAndApply_OrientsTilesOnLeftAndRight_AndResetsConsecutivePasses()
    {
        var state = new DominoState
        {
            MatchId = Guid.NewGuid(),
            PlayerOneId = Player1,
            PlayerTwoId = Player2,
            PlayerOneHand = [new(6, 6), new(2, 4)],
            PlayerTwoHand = [new(3, 6), new(1, 5)],
            Boneyard = [],
            BoardChain = [],
            ConsecutivePasses = 1,
            CurrentTurnUserId = Player1
        };

        var move1 = _engine.ValidateAndApply(state, Player1, DominoMoveParser.Parse("play:6-6:left").Value!);
        Assert.True(move1.IsSuccess);
        Assert.Equal(6, state.LeftOpenEnd);
        Assert.Equal(6, state.RightOpenEnd);
        Assert.Equal(0, state.ConsecutivePasses);
        Assert.Equal(Player2, state.CurrentTurnUserId);

        var move2 = _engine.ValidateAndApply(state, Player2, DominoMoveParser.Parse("play:3-6:right").Value!);
        Assert.True(move2.IsSuccess);
        Assert.Equal(6, state.LeftOpenEnd);
        Assert.Equal(3, state.RightOpenEnd);
        Assert.Equal([new DominoTile(6, 6), new DominoTile(6, 3)], state.BoardChain);

        var badMove = _engine.ValidateAndApply(state, Player1, DominoMoveParser.Parse("play:2-4:left").Value!);
        Assert.True(badMove.IsFailure);
        Assert.Equal("ILLEGAL_MOVE", badMove.Error?.Code);
    }

    [Fact]
    public void ValidateAndApply_WrongTurnOrNonParticipant_ReturnsExpectedFailure()
    {
        var state = _engine.CreateInitialState(Guid.NewGuid(), Player1, Player2, new Random(1));
        var outsider = Guid.NewGuid();

        var outsiderResult = _engine.ValidateAndApply(state, outsider, DominoMoveParser.Parse("pass").Value!);
        Assert.True(outsiderResult.IsFailure);
        Assert.Equal("NOT_PARTICIPANT", outsiderResult.Error?.Code);

        var wrongTurnResult = _engine.ValidateAndApply(state, Player2, DominoMoveParser.Parse("pass").Value!);
        Assert.True(wrongTurnResult.IsFailure);
        Assert.Equal("WRONG_TURN", wrongTurnResult.Error?.Code);
    }

    [Fact]
    public void ValidateAndApply_LastTilePlayed_TerminatesWithDominoOut()
    {
        var state = new DominoState
        {
            MatchId = Guid.NewGuid(),
            PlayerOneId = Player1,
            PlayerTwoId = Player2,
            PlayerOneHand = [new(4, 6)],
            PlayerTwoHand = [new(1, 2), new(3, 3)],
            Boneyard = [],
            BoardChain = [new(6, 6)],
            LeftOpenEnd = 6,
            RightOpenEnd = 6,
            CurrentTurnUserId = Player1
        };

        var result = _engine.ValidateAndApply(state, Player1, DominoMoveParser.Parse("play:4-6:left").Value!);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value);
        Assert.True(result.Value.IsTerminal);
        Assert.Equal(DominoEngine.TerminationDominoOut, result.Value.TerminationReason);
        Assert.Equal(Player1, result.Value.WinnerId);
        Assert.False(result.Value.IsDraw);
        Assert.Empty(state.PlayerOneHand);
    }

    [Fact]
    public void Pass_WhenPlayableTileExists_ReturnsIllegalMoveFailure()
    {
        var state = new DominoState
        {
            MatchId = Guid.NewGuid(),
            PlayerOneId = Player1,
            PlayerTwoId = Player2,
            PlayerOneHand = [new(2, 6)],
            PlayerTwoHand = [new(1, 1)],
            Boneyard = [],
            BoardChain = [new(6, 6)],
            LeftOpenEnd = 6,
            RightOpenEnd = 6,
            CurrentTurnUserId = Player1
        };

        var result = _engine.ValidateAndApply(state, Player1, DominoMoveParser.Parse("pass").Value!);

        Assert.True(result.IsFailure);
        Assert.Equal("ILLEGAL_MOVE", result.Error?.Code);
    }

    [Fact]
    public void Pass_DrawsUntilPlayable_AndKeepsTurnForPlayerToPlaceTile()
    {
        var state = new DominoState
        {
            MatchId = Guid.NewGuid(),
            PlayerOneId = Player1,
            PlayerTwoId = Player2,
            PlayerOneHand = [new(0, 1)],
            PlayerTwoHand = [new(2, 2)],
            Boneyard = [new(3, 4), new(5, 6)],
            BoardChain = [new(6, 6)],
            LeftOpenEnd = 6,
            RightOpenEnd = 6,
            CurrentTurnUserId = Player1
        };

        var result = _engine.ValidateAndApply(state, Player1, DominoMoveParser.Parse("pass").Value!);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value);
        Assert.False(result.Value.TurnConsumed);
        Assert.Equal(2, result.Value.TilesDrawnCount);
        Assert.Equal(Player1, state.CurrentTurnUserId);
        Assert.Equal(3, state.PlayerOneHand.Count);
        Assert.Empty(state.Boneyard);
    }

    [Fact]
    public void Pass_ExhaustsBoneyardWithNoPlayableTile_ConsumesTurnAndIncrementsPasses()
    {
        var state = new DominoState
        {
            MatchId = Guid.NewGuid(),
            PlayerOneId = Player1,
            PlayerTwoId = Player2,
            PlayerOneHand = [new(0, 1)],
            PlayerTwoHand = [new(2, 6)],
            Boneyard = [new(3, 4)],
            BoardChain = [new(6, 6)],
            LeftOpenEnd = 6,
            RightOpenEnd = 6,
            ConsecutivePasses = 0,
            CurrentTurnUserId = Player1
        };

        var result = _engine.ValidateAndApply(state, Player1, DominoMoveParser.Parse("pass").Value!);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value);
        Assert.True(result.Value.TurnConsumed);
        Assert.False(result.Value.IsTerminal);
        Assert.Equal(1, result.Value.TilesDrawnCount);
        Assert.Equal(1, state.ConsecutivePasses);
        Assert.Equal(Player2, state.CurrentTurnUserId);
        Assert.Empty(state.Boneyard);
    }

    [Fact]
    public void BlockedGame_LowerPipsWins_EqualPipsDraws()
    {
        var stateLowerWins = new DominoState
        {
            MatchId = Guid.NewGuid(),
            PlayerOneId = Player1,
            PlayerTwoId = Player2,
            PlayerOneHand = [new(0, 1)], // 1 pip
            PlayerTwoHand = [new(5, 6)], // 11 pips
            Boneyard = [],
            BoardChain = [new(3, 4)],
            LeftOpenEnd = 3,
            RightOpenEnd = 4,
            ConsecutivePasses = 1,
            CurrentTurnUserId = Player2
        };

        var winResult = _engine.ValidateAndApply(stateLowerWins, Player2, DominoMoveParser.Parse("pass").Value!);
        Assert.True(winResult.IsSuccess);
        Assert.NotNull(winResult.Value);
        Assert.True(winResult.Value.IsTerminal);
        Assert.Equal(DominoEngine.TerminationBlockedPips, winResult.Value.TerminationReason);
        Assert.Equal(Player1, winResult.Value.WinnerId);
        Assert.False(winResult.Value.IsDraw);

        var stateDraw = new DominoState
        {
            MatchId = Guid.NewGuid(),
            PlayerOneId = Player1,
            PlayerTwoId = Player2,
            PlayerOneHand = [new(1, 2)], // 3 pips
            PlayerTwoHand = [new(0, 3)], // 3 pips
            Boneyard = [],
            BoardChain = [new(5, 6)],
            LeftOpenEnd = 5,
            RightOpenEnd = 6,
            ConsecutivePasses = 1,
            CurrentTurnUserId = Player2
        };

        var drawResult = _engine.ValidateAndApply(stateDraw, Player2, DominoMoveParser.Parse("pass").Value!);
        Assert.True(drawResult.IsSuccess);
        Assert.NotNull(drawResult.Value);
        Assert.True(drawResult.Value.IsTerminal);
        Assert.Equal(DominoEngine.TerminationBlockedDraw, drawResult.Value.TerminationReason);
        Assert.Null(drawResult.Value.WinnerId);
        Assert.True(drawResult.Value.IsDraw);
    }

    [Fact]
    public void ToPlayerView_NeverLeaksOpponentHandOrBoneyardTiles()
    {
        var state = new DominoState
        {
            MatchId = Guid.NewGuid(),
            PlayerOneId = Player1,
            PlayerTwoId = Player2,
            PlayerOneHand = [new(0, 1)],
            PlayerTwoHand = [new(5, 6), new(4, 6)],
            Boneyard = [new(3, 3)],
            BoardChain = [new(2, 2)],
            LeftOpenEnd = 2,
            RightOpenEnd = 2,
            CurrentTurnUserId = Player1
        };

        var viewResult = _engine.ToPlayerView(state, Player1);
        Assert.True(viewResult.IsSuccess);
        Assert.NotNull(viewResult.Value);

        var json = JsonSerializer.Serialize(viewResult.Value);

        Assert.Equal(2, viewResult.Value.OpponentTileCount);
        Assert.Equal(1, viewResult.Value.BoneyardCount);
        Assert.DoesNotContain("[5,6]", json);
        Assert.DoesNotContain("[4,6]", json);
        Assert.DoesNotContain("[3,3]", json);
        Assert.DoesNotContain("playerTwoHand", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("boneyard\":[", json, StringComparison.OrdinalIgnoreCase);
    }
}