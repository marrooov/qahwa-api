using Qahwa.BuildingBlocks.Results;

namespace Qahwa.Modules.Gaming.Domino;

internal interface IDominoEngine
{
    DominoState CreateInitialState(Guid matchId, Guid playerOneId, Guid playerTwoId, Random rng);

    Result<DominoMoveResult> ValidateAndApply(DominoState state, Guid callerId, ParsedDominoMove move);

    Result<DominoPlayerViewDto> ToPlayerView(DominoState state, Guid viewerUserId);
}