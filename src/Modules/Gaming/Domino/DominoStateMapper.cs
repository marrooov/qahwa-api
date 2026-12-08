using System.Text.Json;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Gaming.Domino;

internal static class DominoStateMapper
{
    public static DominoGameState ToEntity(DominoState state)
    {
        return new DominoGameState
        {
            MatchId = state.MatchId,
            RuleSet = state.RuleSet,
            PlayerOneHand = JsonSerializer.Serialize(state.PlayerOneHand.Select(t => t.Canonical().ToArray())),
            PlayerTwoHand = JsonSerializer.Serialize(state.PlayerTwoHand.Select(t => t.Canonical().ToArray())),
            Boneyard = JsonSerializer.Serialize(state.Boneyard.Select(t => t.Canonical().ToArray())),
            BoardChain = JsonSerializer.Serialize(state.BoardChain.Select(t => t.ToArray())),
            LeftOpenEnd = (short?)state.LeftOpenEnd,
            RightOpenEnd = (short?)state.RightOpenEnd,
            ConsecutivePasses = (short)state.ConsecutivePasses
        };
    }

    public static DominoState ToDomain(
        DominoGameState entity,
        Guid playerOneId,
        Guid playerTwoId,
        Guid currentTurnUserId)
    {
        return new DominoState
        {
            MatchId = entity.MatchId,
            RuleSet = entity.RuleSet,
            PlayerOneId = playerOneId,
            PlayerTwoId = playerTwoId,
            PlayerOneHand = ParseTileList(entity.PlayerOneHand),
            PlayerTwoHand = ParseTileList(entity.PlayerTwoHand),
            Boneyard = ParseTileList(entity.Boneyard),
            BoardChain = ParseTileList(entity.BoardChain),
            LeftOpenEnd = entity.LeftOpenEnd,
            RightOpenEnd = entity.RightOpenEnd,
            ConsecutivePasses = entity.ConsecutivePasses,
            CurrentTurnUserId = currentTurnUserId
        };
    }

    public static void ApplyToEntity(DominoState state, DominoGameState entity)
    {
        entity.PlayerOneHand = JsonSerializer.Serialize(state.PlayerOneHand.Select(t => t.Canonical().ToArray()));
        entity.PlayerTwoHand = JsonSerializer.Serialize(state.PlayerTwoHand.Select(t => t.Canonical().ToArray()));
        entity.Boneyard = JsonSerializer.Serialize(state.Boneyard.Select(t => t.Canonical().ToArray()));
        entity.BoardChain = JsonSerializer.Serialize(state.BoardChain.Select(t => t.ToArray()));
        entity.LeftOpenEnd = (short?)state.LeftOpenEnd;
        entity.RightOpenEnd = (short?)state.RightOpenEnd;
        entity.ConsecutivePasses = (short)state.ConsecutivePasses;
    }

    private static List<DominoTile> ParseTileList(string json)
    {
        var raw = JsonSerializer.Deserialize<List<int[]>>(json) ?? [];
        return raw.Select(DominoTile.FromArray).ToList();
    }
}