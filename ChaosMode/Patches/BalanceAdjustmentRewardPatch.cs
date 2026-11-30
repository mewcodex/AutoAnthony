using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;

namespace AutoAnthony.Patches;

[HarmonyPatch]
internal static class BalanceAdjustmentRewardPatch
{
    private static MethodBase TargetMethod() => AccessTools.AsyncMoveNext(
        AccessTools.Method(typeof(CombatRoom), nameof(CombatRoom.OfferRoomEndRewards)));

    // Insert the checkpoint ahead of the native rolls. The native method still creates every player's reward
    // set, runs modifier hooks and uses the vanilla multiplayer reward synchronizer.
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var generate = AccessTools.Method(typeof(RewardsCmd), nameof(RewardsCmd.GenerateForRoomEnd));
        var wrapped = AccessTools.Method(typeof(BalanceAdjustmentRewardPatch), nameof(GenerateForRoomEnd));
        var matched = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(generate))
            {
                instruction.operand = wrapped;
                matched++;
            }
            yield return instruction;
        }
        if (matched != 1)
            throw new InvalidOperationException($"Expected one native combat reward generation call, found {matched}.");
    }

    private static Task<RewardsSet> GenerateForRoomEnd(Player player, AbstractRoom room)
    {
        if (room is CombatRoom combat)
        {
            foreach (var modifier in combat.CombatState.RunState.Modifiers)
                if (modifier is BalanceAdjustmentModifier balance && balance.HasPendingRewardBatch(combat))
                    return PrepareAndGenerate(player, combat, balance);
        }
        return RewardsCmd.GenerateForRoomEnd(player, room);
    }

    private static async Task<RewardsSet> PrepareAndGenerate(Player player, CombatRoom room,
        BalanceAdjustmentModifier balance)
    {
        await balance.PrepareRewardBatch(room);
        return await RewardsCmd.GenerateForRoomEnd(player, room);
    }
}
