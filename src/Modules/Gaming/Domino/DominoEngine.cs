using Qahwa.BuildingBlocks.Results;

namespace Qahwa.Modules.Gaming.Domino;

internal sealed class DominoEngine : IDominoEngine
{
    public const int TerminationDominoOut = 2;
    public const int TerminationBlockedPips = 3;
    public const int TerminationBlockedDraw = 7;

    public DominoState CreateInitialState(Guid matchId, Guid playerOneId, Guid playerTwoId, Random rng)
    {
        ArgumentNullException.ThrowIfNull(rng);

        var deck = new List<DominoTile>(28);
        for (var i = 0; i <= 6; i++)
        {
            for (var j = i; j <= 6; j++)
            {
                deck.Add(new DominoTile(i, j));
            }
        }

        // Fisher-Yates shuffle
        for (var i = deck.Count - 1; i > 0; i--)
        {
            var swapIndex = rng.Next(i + 1);
            (deck[i], deck[swapIndex]) = (deck[swapIndex], deck[i]);
        }

        return new DominoState
        {
            MatchId = matchId,
            RuleSet = "BlockDoubleSix",
            PlayerOneId = playerOneId,
            PlayerTwoId = playerTwoId,
            PlayerOneHand = deck.GetRange(0, 7),
            PlayerTwoHand = deck.GetRange(7, 7),
            Boneyard = deck.GetRange(14, 14),
            BoardChain = new List<DominoTile>(28),
            LeftOpenEnd = null,
            RightOpenEnd = null,
            ConsecutivePasses = 0,
            CurrentTurnUserId = playerOneId
        };
    }

    public Result<DominoMoveResult> ValidateAndApply(DominoState state, Guid callerId, ParsedDominoMove move)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(move);

        if (callerId != state.PlayerOneId && callerId != state.PlayerTwoId)
            return Result<DominoMoveResult>.Failure("NOT_PARTICIPANT", "Caller is not a participant in this match.");

        if (state.CurrentTurnUserId != callerId)
            return Result<DominoMoveResult>.Failure("WRONG_TURN", "It is not your turn.");

        var isPlayerOne = callerId == state.PlayerOneId;
        var callerHand = isPlayerOne ? state.PlayerOneHand : state.PlayerTwoHand;
        var opponentId = isPlayerOne ? state.PlayerTwoId : state.PlayerOneId;

        return move.Kind switch
        {
            DominoMoveKind.Play => ApplyPlay(state, callerId, opponentId, callerHand, move),
            DominoMoveKind.Pass => ApplyPass(state, callerId, opponentId, callerHand, move),
            _ => Result<DominoMoveResult>.Failure("ILLEGAL_MOVE", "Unsupported move kind.")
        };
    }

    public Result<DominoPlayerViewDto> ToPlayerView(DominoState state, Guid viewerUserId)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (viewerUserId != state.PlayerOneId && viewerUserId != state.PlayerTwoId)
            return Result<DominoPlayerViewDto>.Failure("NOT_PARTICIPANT", "Viewer is not a participant in this match.");

        var isPlayerOne = viewerUserId == state.PlayerOneId;
        var myHand = isPlayerOne ? state.PlayerOneHand : state.PlayerTwoHand;
        var opponentHand = isPlayerOne ? state.PlayerTwoHand : state.PlayerOneHand;

        var dto = new DominoPlayerViewDto(
            MatchId: state.MatchId,
            RuleSet: state.RuleSet,
            MyHand: myHand.Select(t => t.Canonical().ToArray()).ToList(),
            OpponentTileCount: opponentHand.Count,
            BoneyardCount: state.Boneyard.Count,
            BoardChain: state.BoardChain.Select(t => t.ToArray()).ToList(),
            LeftOpenEnd: state.LeftOpenEnd,
            RightOpenEnd: state.RightOpenEnd,
            ConsecutivePasses: state.ConsecutivePasses,
            CurrentTurnUserId: state.CurrentTurnUserId);

        return Result<DominoPlayerViewDto>.Success(dto);
    }

    private static Result<DominoMoveResult> ApplyPlay(
        DominoState state,
        Guid callerId,
        Guid opponentId,
        List<DominoTile> callerHand,
        ParsedDominoMove move)
    {
        var requested = move.Tile!.Value;
        var canonical = requested.Canonical();
        var side = move.Side!.Value;

        var handIndex = callerHand.FindIndex(t => t.Canonical() == canonical);
        if (handIndex < 0)
            return Result<DominoMoveResult>.Failure("ILLEGAL_MOVE", "You do not hold the specified domino tile.");

        if (state.BoardChain.Count == 0)
        {
            callerHand.RemoveAt(handIndex);
            state.BoardChain.Add(requested);
            state.LeftOpenEnd = requested.Left;
            state.RightOpenEnd = requested.Right;
        }
        else if (side == DominoBoardSide.Left)
        {
            var openLeft = state.LeftOpenEnd!.Value;
            if (!requested.Contains(openLeft))
                return Result<DominoMoveResult>.Failure(
                    "ILLEGAL_MOVE",
                    $"Tile {requested.Left}-{requested.Right} does not match left open end {openLeft}.");

            var exposedPip = requested.Left == openLeft ? requested.Right : requested.Left;
            var oriented = new DominoTile(exposedPip, openLeft);

            callerHand.RemoveAt(handIndex);
            state.BoardChain.Insert(0, oriented);
            state.LeftOpenEnd = exposedPip;
        }
        else
        {
            var openRight = state.RightOpenEnd!.Value;
            if (!requested.Contains(openRight))
                return Result<DominoMoveResult>.Failure(
                    "ILLEGAL_MOVE",
                    $"Tile {requested.Left}-{requested.Right} does not match right open end {openRight}.");

            var exposedPip = requested.Left == openRight ? requested.Right : requested.Left;
            var oriented = new DominoTile(openRight, exposedPip);

            callerHand.RemoveAt(handIndex);
            state.BoardChain.Add(oriented);
            state.RightOpenEnd = exposedPip;
        }

        state.ConsecutivePasses = 0;

        if (callerHand.Count == 0)
        {
            return Result<DominoMoveResult>.Success(new DominoMoveResult(
                TurnConsumed: true,
                TilesDrawnCount: 0,
                NormalizedNotation: move.NormalizedNotation,
                IsTerminal: true,
                WinnerId: callerId,
                TerminationReason: TerminationDominoOut,
                IsDraw: false,
                NextTurnUserId: opponentId));
        }

        state.CurrentTurnUserId = opponentId;
        return Result<DominoMoveResult>.Success(new DominoMoveResult(
            TurnConsumed: true,
            TilesDrawnCount: 0,
            NormalizedNotation: move.NormalizedNotation,
            IsTerminal: false,
            WinnerId: null,
            TerminationReason: null,
            IsDraw: false,
            NextTurnUserId: opponentId));
    }

    private static Result<DominoMoveResult> ApplyPass(
        DominoState state,
        Guid callerId,
        Guid opponentId,
        List<DominoTile> callerHand,
        ParsedDominoMove move)
    {
        if (HasPlayableTile(callerHand, state.LeftOpenEnd, state.RightOpenEnd))
            return Result<DominoMoveResult>.Failure("ILLEGAL_MOVE", "You must play a legal tile when one is available.");

        var drawn = 0;
        while (!HasPlayableTile(callerHand, state.LeftOpenEnd, state.RightOpenEnd) && state.Boneyard.Count > 0)
        {
            var nextTile = state.Boneyard[0];
            state.Boneyard.RemoveAt(0);
            callerHand.Add(nextTile);
            drawn++;
        }

        if (HasPlayableTile(callerHand, state.LeftOpenEnd, state.RightOpenEnd))
        {
            return Result<DominoMoveResult>.Success(new DominoMoveResult(
                TurnConsumed: false,
                TilesDrawnCount: drawn,
                NormalizedNotation: move.NormalizedNotation,
                IsTerminal: false,
                WinnerId: null,
                TerminationReason: null,
                IsDraw: false,
                NextTurnUserId: callerId));
        }

        state.ConsecutivePasses++;

        if (state.ConsecutivePasses >= 2 && state.Boneyard.Count == 0)
        {
            var p1Pips = state.PlayerOneHand.Sum(t => t.PipSum);
            var p2Pips = state.PlayerTwoHand.Sum(t => t.PipSum);

            if (p1Pips < p2Pips)
            {
                return Result<DominoMoveResult>.Success(new DominoMoveResult(
                    TurnConsumed: true,
                    TilesDrawnCount: drawn,
                    NormalizedNotation: move.NormalizedNotation,
                    IsTerminal: true,
                    WinnerId: state.PlayerOneId,
                    TerminationReason: TerminationBlockedPips,
                    IsDraw: false,
                    NextTurnUserId: opponentId));
            }

            if (p2Pips < p1Pips)
            {
                return Result<DominoMoveResult>.Success(new DominoMoveResult(
                    TurnConsumed: true,
                    TilesDrawnCount: drawn,
                    NormalizedNotation: move.NormalizedNotation,
                    IsTerminal: true,
                    WinnerId: state.PlayerTwoId,
                    TerminationReason: TerminationBlockedPips,
                    IsDraw: false,
                    NextTurnUserId: opponentId));
            }

            return Result<DominoMoveResult>.Success(new DominoMoveResult(
                TurnConsumed: true,
                TilesDrawnCount: drawn,
                NormalizedNotation: move.NormalizedNotation,
                IsTerminal: true,
                WinnerId: null,
                TerminationReason: TerminationBlockedDraw,
                IsDraw: true,
                NextTurnUserId: opponentId));
        }

        state.CurrentTurnUserId = opponentId;
        return Result<DominoMoveResult>.Success(new DominoMoveResult(
            TurnConsumed: true,
            TilesDrawnCount: drawn,
            NormalizedNotation: move.NormalizedNotation,
            IsTerminal: false,
            WinnerId: null,
            TerminationReason: null,
            IsDraw: false,
            NextTurnUserId: opponentId));
    }

    private static bool HasPlayableTile(List<DominoTile> hand, int? leftEnd, int? rightEnd)
    {
        if (leftEnd is null || rightEnd is null)
            return hand.Count > 0;

        return hand.Any(t => t.Contains(leftEnd.Value) || t.Contains(rightEnd.Value));
    }
}