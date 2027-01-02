using static ChaosCardGenerator.GenerationParameters;

namespace ChaosCardGenerator;

/// <summary>
/// Whole-card upgrade prior fitted from v111's single-player component-pool cards. A source audit of 464 directly
/// parseable OnUpgrade methods found an approximate median gain of 400 common value units (damage=100/point,
/// Block=120/point), with rarity medians of 360/360/450/500/1000. The generated center is deliberately a little
/// higher, while candidate-specific native numeric deltas remain owned by <see cref="NativeUpgradeValueModel"/>.
/// </summary>
internal static class NativeUpgradeStrengthModel
{
    // Native cards with at least two upgrade actions: Basic 10.5%, Common 25.5%, Uncommon 12.9%, Rare 6.6%,
    // Ancient 30.0% (small n=10). These remain the full-strength two-effect gates. A separate post-pass may add
    // one fixed-200-value numeric improvement (minimum printed delta 1) to an otherwise single, non-resource
    // upgrade; do not fold that modest rider back into these native-rate probabilities.
    internal static int MultipleEffectChance(GeneratedRarity rarity) => rarity switch
    {
        GeneratedRarity.Basic => Param("DoubleUpgrade"),
        GeneratedRarity.Common => Param("DoubleUpgrade", 1),
        GeneratedRarity.Uncommon => Param("DoubleUpgrade", 2),
        GeneratedRarity.Rare => Param("DoubleUpgrade", 3),
        GeneratedRarity.Ancient => Param("DoubleUpgrade", 4),
        _ => 25
    };

    internal static double SampleTargetValue(GeneratedRarity rarity, Random random)
    {
        var center = CenterValue(rarity);
        var multiplier = Band(random.Next(1000), "GainBand") switch
        {
            0 => 0.75d,
            1 => 1.00d,
            2 => 1.20d,
            _ => 1.45d
        };
        return center * multiplier;
    }

    internal static double CenterValue(GeneratedRarity rarity) => rarity switch
        {
            GeneratedRarity.Basic => Param("UpgradeCenters"),
            GeneratedRarity.Common => Param("UpgradeCenters", 1),
            GeneratedRarity.Uncommon => Param("UpgradeCenters", 2),
            GeneratedRarity.Rare => Param("UpgradeCenters", 3),
            GeneratedRarity.Ancient => Param("UpgradeCenters", 4),
            _ => 450d
        };

    /// <summary>
    /// Final whole-upgrade ceiling. Candidate proximity alone is insufficient: when only one legal candidate
    /// remains, a minimum +1 on a high-frequency/multiplicative field can be far above the sampled native target.
    /// Bound both the sampled tail and the gain relative to the unupgraded card while retaining native-sized
    /// upgrades for low-value cards.
    /// </summary>
    internal static double MaximumPlanGain(GeneratedCard card, double sampledTarget)
    {
        var baseValue = EffectBalanceModel.EstimatedPositiveCardValue(card.Operations, card.Cost);
        // The low 0.75 target roll changes preference, not whether a card has any legal visible +1 upgrade.
        // Never push the hard ceiling below the rarity's native center.
        var targetCeiling = Math.Max(CenterValue(card.Rarity), sampledTarget * Factor("UpgradePower"));
        var relativeCeiling = Math.Max(CenterValue(card.Rarity), baseValue * Factor("UpgradePower", 1));
        return Math.Max(1d, Math.Min(targetCeiling, relativeCeiling));
    }

    /// <summary>Weights a legal candidate by how closely its whole-card marginal gain fits the remaining budget.</summary>
    internal static int CandidateWeight(double gain, double desiredGain)
    {
        gain = Math.Max(1d, gain);
        desiredGain = Math.Max(1d, desiredGain);
        var distance = Math.Abs(gain - desiredGain) / Math.Max(Param("UpgradePref"), desiredGain);
        return Math.Max(1, (int)Math.Round(10_000d / Math.Pow(1d + distance * Factor("UpgradePref", 1), 2d)));
    }

    internal static double NonOperationGain(CardUpgradeEffect effect, GeneratedCard card) => effect.Kind switch
    {
        CardUpgradeKind.ReduceSelfDamage => Math.Abs(effect.Delta ?? -1) * Param("UpgradeNeg"),
        CardUpgradeKind.ReduceNegativeNumber => Math.Abs(effect.Delta ?? -1) * Param("UpgradeNeg", 1),
        CardUpgradeKind.ReduceThreshold => Param("UpgradeNeg", 2),
        CardUpgradeKind.UpgradeDerivative => Param("UpgradeNeg", 3),
        CardUpgradeKind.UpgradeGeneratedCards => Param("UpgradeBenefits"),
        CardUpgradeKind.ChooseExhaust => Param("UpgradeBenefits", 1),
        CardUpgradeKind.RepeatOperation => Param("UpgradeBenefits", 2),
        CardUpgradeKind.ExecuteOperationOnPlay => Param("UpgradeBenefits", 3),
        CardUpgradeKind.UpgradeReferencedCards => Param("UpgradeBenefits", 4),
        CardUpgradeKind.SelectAllCards => Param("UpgradeBenefits", 5),
        CardUpgradeKind.GrantInnate => Param("UpgradeLifecycle"),
        CardUpgradeKind.GrantRetain => Param("UpgradeLifecycle", 1),
        CardUpgradeKind.RemoveEthereal => Param("UpgradeLifecycle", 2),
        CardUpgradeKind.RemoveExhaust => Math.Max(Param("UpgradeLifecycle", 3),
            EffectBalanceModel.EstimatedPositiveCardValue(card.Operations, card.Cost) * Factor("UpgradeLifecycle", 4)),
        CardUpgradeKind.ReduceCost => ResourceReductionGain(card, 1d),
        CardUpgradeKind.ReduceStarCost => ResourceReductionGain(card, 0.5d),
        _ => 200d
    };

    private static double ResourceReductionGain(GeneratedCard card, double reduction)
    {
        if (card.Cost < 0) return 500d;
        var oldCost = card.Cost + CardEffectRules.StarCostEnergyEquivalent(card.StarCost);
        var newCost = Math.Max(0d, oldCost - reduction);
        var rarityScale = 800 + card.Rarity switch
        {
            GeneratedRarity.Basic => -100,
            GeneratedRarity.Common => 0,
            GeneratedRarity.Uncommon => Param("UpgradeScale"),
            GeneratedRarity.Rare => Param("UpgradeScale", 1),
            GeneratedRarity.Ancient => Param("UpgradeScale", 2),
            _ => 0
        };
        return Math.Max(Param("UpgradeScale", 3), rarityScale
            * (ResourceEconomyModel.BudgetStrength(oldCost) - ResourceEconomyModel.BudgetStrength(newCost)));
    }

    internal static void Validate()
    {
        if (MultipleEffectChance(GeneratedRarity.Rare) >= MultipleEffectChance(GeneratedRarity.Common)
            || MultipleEffectChance(GeneratedRarity.Basic) >= MultipleEffectChance(GeneratedRarity.Common)
            || SampleTargetValue(GeneratedRarity.Ancient, new Random(7))
                <= SampleTargetValue(GeneratedRarity.Basic, new Random(7))
            || CandidateWeight(450d, 450d) <= CandidateWeight(1_200d, 450d))
            throw new InvalidOperationException("原版升级强度先验或候选接近度权重失效。");
    }
}
