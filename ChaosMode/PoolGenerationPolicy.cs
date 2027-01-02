using ChaosCardGenerator;

namespace AutoAnthony;

/// <summary>
/// Declarative constraints applied after individual cards are generated. These are pool-shape guarantees rather
/// than card-value rules, so they stay outside the component generator and can be changed without touching its
/// sampling pipeline.
/// </summary>
internal sealed record PoolGenerationPolicy(
    bool EnforceStartingCoverage,
    bool EnforceSpecialXMinimum,
    int StartingDeckSize,
    int MinimumStartingDamage,
    int MinimumStartingDefense,
    int OrdinaryXMaximum,
    int SpecialXMinimum,
    int SpecialXMaximum,
    int MinimumTotalX,
    int ReplacementAttemptLimit)
{
    internal static PoolGenerationPolicy For(GeneratedCharacter character, GenerationPolicies? rules = null)
    {
        rules ??= GenerationPolicies.Default;
        var coverage = rules.Get(PolicyKind.StartingCoverage);
        var quotas = rules.Get(PolicyKind.XQuota);
        var playable = character != GeneratedCharacter.Colorless;
        return new PoolGenerationPolicy(
            EnforceStartingCoverage: playable && coverage is not null,
            EnforceSpecialXMinimum: playable && quotas is not null,
            StartingDeckSize: ChaosRunDefinitions.BasicCountFor(character),
            MinimumStartingDamage: coverage?[0] ?? 0,
            MinimumStartingDefense: coverage?[1] ?? 0,
            OrdinaryXMaximum: quotas?[0] ?? int.MaxValue,
            SpecialXMinimum: quotas?[1] ?? 0,
            SpecialXMaximum: quotas?[2] ?? int.MaxValue,
            MinimumTotalX: quotas?[3] ?? 0,
            ReplacementAttemptLimit: 20_000);
    }

    internal int RollSpecialXTarget(Random random, int ordinaryXCount)
    {
        var target = SpecialXMinimum + random.Next(SpecialXMaximum - SpecialXMinimum + 1);
        return Math.Max(target, MinimumTotalX - ordinaryXCount);
    }

    internal bool IsValidXDistribution(int ordinaryCount, int specialCount) =>
        ordinaryCount <= OrdinaryXMaximum
        && (!EnforceSpecialXMinimum
            || specialCount >= SpecialXMinimum && specialCount <= SpecialXMaximum
            && ordinaryCount + specialCount >= MinimumTotalX);

    internal static void Validate()
    {
        var character = For(GeneratedCharacter.Ironclad);
        var silent = For(GeneratedCharacter.Silent);
        var colorless = For(GeneratedCharacter.Colorless);
        if (!character.EnforceStartingCoverage || !character.EnforceSpecialXMinimum
            || character.StartingDeckSize != 10
            || silent.StartingDeckSize != ChaosRunDefinitions.SilentBasicCount
            || character.MinimumStartingDamage != 4 || character.MinimumStartingDefense != 4
            || !character.IsValidXDistribution(1, 1) || character.IsValidXDistribution(3, 1)
            || colorless.EnforceStartingCoverage || colorless.EnforceSpecialXMinimum)
            throw new InvalidOperationException("卡池覆盖或X费配额配置无效。");
    }
}
