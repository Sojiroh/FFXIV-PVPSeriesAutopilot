using AutoPvpSeriesGrind.Core.Game;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.DalamudServices;
using System.Numerics;

namespace AutoPvpSeriesGrind.Core.LimitBreak;

// Both scans fill a list the caller keeps, sorted by HP ascending. The only allocation of their own is Dalamud boxing
// each party member, once per ally scan.
internal static class TargetSelector
{
    private static readonly List<uint> PartyEntityIds = new(8);

    public static void ScanHostiles(IPlayerCharacter self, float rangeYalms, List<IBattleChara> result)
    {
        result.Clear();
        var rangeSquared = rangeYalms * rangeYalms;
        // Objectives and minions are hostile too; only outside a match do NPCs (striking dummies) count.
        var playersOnly = PvpTerritory.Current() is not null;
        foreach (var gameObject in Svc.Objects)
        {
            if (gameObject is not IBattleChara character || character.GameObjectId == self.GameObjectId
                || (playersOnly && character is not IPlayerCharacter)
                || character.IsDead || !character.IsTargetable || !MatchState.IsEnemyPlayer(character)
                || !WithinRange(character.Position, self.Position, rangeSquared))
            {
                continue;
            }

            InsertByHp(result, character);
        }
    }

    public static void ScanAllies(IPlayerCharacter self, float rangeYalms, List<IBattleChara> result)
    {
        result.Clear();
        InsertByHp(result, self);
        var rangeSquared = rangeYalms * rangeYalms;
        // Team limit breaks reach party members only. With no party list (solo testing) any friendly player counts.
        ReadPartyEntityIds();
        var partyOnly = PartyEntityIds.Count > 0;
        foreach (var gameObject in Svc.Objects)
        {
            if (gameObject is not IPlayerCharacter player || player.GameObjectId == self.GameObjectId
                || player.IsDead || !player.IsTargetable || MatchState.IsEnemyPlayer(player)
                || !WithinRange(player.Position, self.Position, rangeSquared)
                || (partyOnly && !PartyEntityIds.Contains(player.EntityId)))
            {
                continue;
            }

            InsertByHp(result, player);
        }
    }

    private static void ReadPartyEntityIds()
    {
        PartyEntityIds.Clear();
        for (var memberIndex = 0; memberIndex < Svc.Party.Length; memberIndex++)
        {
            if (Svc.Party[memberIndex] is { } member)
            {
                PartyEntityIds.Add(member.EntityId);
            }
        }
    }

    private static bool WithinRange(Vector3 position, Vector3 origin, float rangeSquared)
    {
        var deltaX = position.X - origin.X;
        var deltaZ = position.Z - origin.Z;
        return deltaX * deltaX + deltaZ * deltaZ <= rangeSquared;
    }

    private static void InsertByHp(List<IBattleChara> list, IBattleChara character)
    {
        var insertIndex = list.Count;
        list.Add(character);
        while (insertIndex > 0 && list[insertIndex - 1].CurrentHp > character.CurrentHp)
        {
            list[insertIndex] = list[insertIndex - 1];
            insertIndex--;
        }

        list[insertIndex] = character;
    }
}
