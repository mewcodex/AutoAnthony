using static ChaosCardGenerator.GenerationParameters;

namespace ChaosCardGenerator;

/// <summary>Effects of a card that can operate without playing that card to arm them.</summary>
internal sealed class PassiveCardEffects
{
    // Passive effects use a fixed same-rarity reference shell. A 2-Energy shell leaves room for native
    // exhaust rewards such as Drum of Battle within the 40% passive allowance.
    internal static double MinimumActiveShare => Factor("ActiveShare");
    private static double ReferenceCost => Param("ActiveShare", 1);

    private readonly bool[] _passive;
    internal bool IsLegal { get; }

    private PassiveCardEffects(bool[] passive, bool isLegal)
    {
        _passive = passive;
        IsLegal = isLegal;
    }

    internal bool Contains(int index) => _passive[index];

    internal static PassiveCardEffects? Classify(IReadOnlyList<GeneratorOperation> operations)
    {
        bool[]? passive = null;
        bool[]? followsMovement = null;
        var legal = true;
        for (var index = 0; index < operations.Count; index++)
        {
            var operation = operations[index];
            var parent = operation.Parameters.GetValueOrDefault("triggerIndex", -1);
            if (parent < 0 && index > 0 && passive?[index - 1] == true
                && CardEffectRules.IsDependencyPrefix(operations[index - 1])
                && CardEffectRules.IsLegalDependencyPayoff(operations[index - 1], operation))
                parent = index - 1;
            var parentIsPassive = parent >= 0 && parent < index && passive?[parent] == true;
            if (!parentIsPassive && (parent >= 0 || !IsIndependentRoot(operation))) continue;

            var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
            (passive ??= new bool[operations.Count])[index] = true;
            var movement = spec.Trigger?.Kind is "self_exhausted" or "this_card_drawn"
                || operation.Template == "R:WheneverDrawn"
                || parentIsPassive && followsMovement![parent];
            (followsMovement ??= new bool[operations.Count])[index] = movement;
            var isGate = CardEffectRules.TriggerNeedsLinkedEffect(operation)
                || CardEffectRules.IsDependencyPrefix(operation)
                || spec.Opcode == "condition";
            if (!isGate && !movement && !IsSelfMutation(operation)
                && !CardEffectRules.IsSelfCardMovementOrReplay(operation)
                && !CardEffectRules.MovesTriggeredEventCard(operation)
                && spec.Opcode is not ("move_card" or "exhaust_card" or "discard_card"
                    or "draw_cards" or "draw_and_discard"))
                legal = false;
        }
        return passive is null ? null : new(passive, legal);
    }

    private static bool IsIndependentRoot(GeneratorOperation operation) =>
        operation.Scope is OperationScope.ConditionalTrigger or OperationScope.Modifier
            && (OperationRuntimeSpecCompiler.GetOrCompile(operation).Trigger?.Kind is
                    "self_exhausted" or "this_card_drawn" or "arrow_shot_if_self_in_discard"
                || CardEffectRules.IsSelfZoneStateCondition(operation))
        || operation.Template is "R:PlayAtTurnEndIfTopOfDraw" or "R:ReturnAfterSkillsPlayed"
            or "NCR:WheneverHighCostCardPlayed" or "NCR:ReturnFromDiscardOnHighCostPlay"
            or "D:WheneverStatusGenerated" or "NCR:WheneverCreatureDies" or "R:WheneverDrawn"
        || IsSelfMutation(operation);

    private static bool IsSelfMutation(GeneratorOperation operation) =>
        operation.Template is "F:CostPerMelody" or "F:CostIfWahKi" or "R:CostDownWhenDrawn"
            or "R:DamageUpWhenDrawn" or "D:CostDownWhenStatusGenerated"
            or "NCR:CostDownPerVoidPlayed" or "NCR:CostDownWhenCreatureDies" or "NCR:SetCostZeroIfOstyAttacked"
            or "C:whileInCombat" or "C:whileInCombatSkillCostReduction";

    internal static double ReplayFrequency(GeneratorOperation operation,
        IReadOnlyList<GeneratorOperation> operations) => operation.Template switch
    {
        "I:PlayThisCard" or "R:PlayThisCard"
            when operation.Parameters.TryGetValue("triggerIndex", out var owner)
                && (uint)owner < (uint)operations.Count =>
            EffectBalanceModel.RelativeTriggerFrequency(operations[owner]),
        "R:PlayAtTurnEndIfTopOfDraw" or "R:AtTurnEndWhenTopOfDraw" =>
            EffectBalanceModel.ExpectedTriggerResolutions(operation),
        _ => 0d
    };

    internal static double ReferenceScale(GeneratedRarity rarity, double activeCost) =>
        ComponentAssemblyGenerator.CalibratedWholeCardCenter(rarity, activeCost)
        / ComponentAssemblyGenerator.CalibratedWholeCardCenter(rarity, ReferenceCost);

    internal GeneratorOperation[] SelectOperations(IReadOnlyList<GeneratorOperation> operations, bool passive)
    {
        var result = new List<GeneratorOperation>(operations.Count);
        Span<int> indices = stackalloc int[operations.Count];
        indices.Fill(-1);
        for (var index = 0; index < operations.Count; index++)
        {
            if (Contains(index) != passive) continue;
            indices[index] = result.Count;
            var operation = operations[index];
            if (operation.Parameters.TryGetValue("triggerIndex", out var parent)
                && parent >= 0 && parent < index && indices[parent] != parent)
            {
                var parameters = new Dictionary<string, int>(operation.Parameters);
                if (indices[parent] >= 0) parameters["triggerIndex"] = indices[parent];
                else parameters.Remove("triggerIndex");
                operation = operation with { Parameters = parameters };
            }
            result.Add(operation);
        }
        return result.ToArray();
    }
}

internal readonly record struct ActivePassiveCardValue(double Active, double Passive, bool HasActivePayload = true)
{
    internal double Total => Active + Passive;
    internal bool MeetsActiveShare => HasActivePayload && (Passive <= 0d
        || Active >= PassiveCardEffects.MinimumActiveShare * Total && Active > 0d);
}
