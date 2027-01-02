using System.Diagnostics;

using static ChaosCardGenerator.GenerationParameters;

namespace ChaosCardGenerator;

/// <summary>
/// Re-applies pool support constraints to the ten generated cards used as the starting deck. Local replacements
/// preserve X class and caller-specified combat coverage, while complete-pool constraints are handled separately.
/// </summary>
public static class StartingPoolConstraintResolver
{
    public const int MaximumHighResourceCards = 2; // Public reference value for the original preset.

    private static int OstyGap(GeneratedCard card) => GenerationPolicies.Current.SupportGap(PolicyKind.OstySupport,
        OstyPoolConstraintResolver.HasOstyEffect(card) ? 1 : 0, OstyPoolConstraintResolver.HasSummonEffect(card) ? 1 : 0);

    private static int SlyGap(GeneratedCard card) => GenerationPolicies.Current.SupportGap(PolicyKind.SlySupport,
        SlyPoolConstraintResolver.HasSly(card) ? 1 : 0, SlyPoolConstraintResolver.HasDiscardEffect(card) ? 1 : 0);

    private static int StarGap(GeneratedCard card) => GenerationPolicies.Current.SupportGap(PolicyKind.StarterStars,
        ConsumesStars(card) ? 1 : 0, ProducesStars(card) ? 1 : 0);

    public static bool TryRepair(GeneratedCard[] cards, RandomCardGenerator generator, Random random,
        int minimumDamage, int minimumDefense, int replacementAttemptLimit, out string failure)
    {
        using var scope = new GenerationPolicies.Scope(generator.Policies);
        var rules = generator.Policies;
        var traceRepairs = Environment.GetEnvironmentVariable("AUTOANTHONY_TRACE_POOL_REPAIR") == "1";
        var maximumRepairs = cards.Length * (rules.Get(PolicyKind.RepairPasses)?[1] ?? 0);
        // Two additional passes allow one exact Attack and one exact Block fallback after ordinary constrained
        // generation has exhausted its bounded search.
        for (var repair = 0; repair <= maximumRepairs + 2; repair++)
        {
            var currentOstyGap = cards.Sum(OstyGap);
            var currentSlyGap = cards.Sum(SlyGap);
            var derivativeValid = true;
            if (rules.Get(PolicyKind.StarterSupply) is not null)
            {
                try { DerivativePoolConstraintResolver.Audit(cards, restrictProducersToCommonAndUncommon: false); }
                catch (InvalidOperationException) { derivativeValid = false; }
            }
            var currentDamage = cards.Count(CountsAsDamage);
            var currentDefense = cards.Count(CountsAsDefense);
            var currentHighResource = cards.Count(IsHighResourceCard);
            var enforceRegentStarBalance = rules.Get(PolicyKind.StarterStars) is not null && cards.Any(card =>
                card.Character == GeneratedCharacter.Regent || card.UnifiedChaos);
            var currentStarConsumers = enforceRegentStarBalance ? cards.Count(ConsumesStars) : 0;
            var currentStarProducers = enforceRegentStarBalance ? cards.Count(ProducesStars) : 0;
            var currentStarGap = rules.SupportGap(PolicyKind.StarterStars, currentStarConsumers, currentStarProducers);
            var damageValid = currentDamage >= minimumDamage;
            var defenseValid = currentDefense >= minimumDefense;
            var highResourceValid = currentHighResource <= GenerationPolicies.Current.ResourceLimit;
            var starBalanceValid = !enforceRegentStarBalance || currentStarGap <= 0;
            var needsDamageHeadroom = !highResourceValid && currentDamage <= minimumDamage
                && cards.Any(card => IsHighResourceCard(card) && CountsAsDamage(card));
            var needsDefenseHeadroom = !highResourceValid && currentDefense <= minimumDefense
                && cards.Any(card => IsHighResourceCard(card) && CountsAsDefense(card));
            if (currentOstyGap <= 0 && currentSlyGap <= 0 && derivativeValid && damageValid && defenseValid && highResourceValid
                && starBalanceValid)
            {
                failure = string.Empty;
                return true;
            }
            if (repair >= maximumRepairs)
            {
                if (TryApplyRegentCoverageFallback(cards, generator, random, minimumDamage, minimumDefense,
                        damageValid, defenseValid, highResourceValid, starBalanceValid,
                        currentDamage, currentDefense, currentHighResource, currentStarGap))
                    continue;
                break;
            }

            var candidates = Enumerable.Range(0, cards.Length)
                .Where(index => !damageValid && !CountsAsDamage(cards[index])
                    || !defenseValid && !CountsAsDefense(cards[index])
                    || currentOstyGap > 0
                        && OstyPoolConstraintResolver.HasOstyEffect(cards[index])
                        && !OstyPoolConstraintResolver.HasSummonEffect(cards[index])
                    || currentSlyGap > 0
                        && SlyPoolConstraintResolver.HasSly(cards[index])
                        && !SlyPoolConstraintResolver.HasDiscardEffect(cards[index])
                    || !highResourceValid && IsHighResourceCard(cards[index])
                    || !highResourceValid && !IsHighResourceCard(cards[index])
                        && (needsDamageHeadroom && !CountsAsDamage(cards[index])
                            || needsDefenseHeadroom && !CountsAsDefense(cards[index]))
                    // Supply can be repaired by adding a producer to a neutral slot, not only by deleting a
                    // consumer. A consumer may be the sole card providing both required Attack and Block.
                    || !starBalanceValid && !ProducesStars(cards[index])
                    || DerivativePoolConstraintResolver.HasProducedDerivativeReference(cards[index]))
                .OrderByDescending(index => On("RepairPriority") && currentOstyGap > 0
                    && OstyPoolConstraintResolver.HasOstyEffect(cards[index]) ? 1 : 0)
                .ThenByDescending(index => On("RepairPriority", 1) && currentSlyGap > 0
                    && SlyPoolConstraintResolver.HasSly(cards[index]) ? 1 : 0)
                // Remove the actual resource offender before trying to create coverage headroom in neutral
                // slots. Otherwise simultaneous high-cost and Star deficits demand a rare multi-role producer
                // from every neutral slot, even when replacing one Star-paying card solves both immediately.
                .ThenByDescending(index => On("RepairPriority", 2) && !highResourceValid && IsHighResourceCard(cards[index]) ? 1 : 0)
                .ThenByDescending(index => On("RepairPriority", 3) && !starBalanceValid
                    && ConsumesStars(cards[index]) && !ProducesStars(cards[index]) ? 1 : 0)
                // Prefer slots whose removal preserves both current coverage counts. When defense is exactly at
                // its minimum, replacing a defensive card while repairing damage would require the rare combined
                // damage+Block template; trying those slots first caused seconds of guaranteed low-yield search.
                .ThenByDescending(index =>
                    (currentDamage - (CountsAsDamage(cards[index]) ? 1 : 0) >= minimumDamage ? 1 : 0)
                    + (currentDefense - (CountsAsDefense(cards[index]) ? 1 : 0) >= minimumDefense ? 1 : 0))
                .ThenByDescending(index => !damageValid && !CountsAsDamage(cards[index]) ? 1 : 0)
                .ThenByDescending(index => !defenseValid && !CountsAsDefense(cards[index]) ? 1 : 0)
                .ThenBy(_ => random.Next())
                .ToArray();
            if (candidates.Length == 0)
            {
                failure = "Starting-deck support graph has no replaceable unsupported card.";
                return false;
            }

            var replaced = false;
            foreach (var index in candidates)
            {
                var replacementStarted = traceRepairs ? Stopwatch.GetTimestamp() : 0;
                var oldOrdinaryX = SpecialXCardConverter.IsOrdinaryX(cards[index]);
                var oldCard = cards[index];
                var repairingHighResource = !highResourceValid && IsHighResourceCard(cards[index]);
                var stagingCoverageForHighResource = !highResourceValid && !repairingHighResource;
                try
                {
                    var replacement = generator.GenerateReferenceFreeWithoutSpecialXMatching(
                        GeneratedRarity.Basic, candidate =>
                    {
                        // Ordinarily preserve the pool's X class. When the selected card itself violates the
                        // starting resource cap, that explicit rule takes precedence and permits a low-cost card.
                        if (On("EarlyCoverage", 2) && !repairingHighResource
                            && SpecialXCardConverter.IsOrdinaryX(candidate) != oldOrdinaryX) return false;
                        if (currentOstyGap > 0 && OstyPoolConstraintResolver.HasOstyEffect(candidate)) return false;
                        if (currentSlyGap > 0 && SlyPoolConstraintResolver.HasSly(candidate)) return false;
                        var prospectiveDamage = currentDamage - (CountsAsDamage(oldCard) ? 1 : 0)
                            + (CountsAsDamage(candidate) ? 1 : 0);
                        var prospectiveDefense = currentDefense - (CountsAsDefense(oldCard) ? 1 : 0)
                            + (CountsAsDefense(candidate) ? 1 : 0);
                        var prospectiveHighResource = currentHighResource - (IsHighResourceCard(oldCard) ? 1 : 0)
                            + (IsHighResourceCard(candidate) ? 1 : 0);
                        var prospectiveStarGap = currentStarGap - StarGap(oldCard) + StarGap(candidate);
                        if (damageValid ? prospectiveDamage < minimumDamage : prospectiveDamage < currentDamage)
                            return false;
                        if (defenseValid ? prospectiveDefense < minimumDefense : prospectiveDefense < currentDefense)
                            return false;
                        var createsCoverageHeadroom = stagingCoverageForHighResource
                            && (needsDamageHeadroom && prospectiveDamage > currentDamage
                                || needsDefenseHeadroom && prospectiveDefense > currentDefense);
                        if (highResourceValid
                                ? prospectiveHighResource > GenerationPolicies.Current.ResourceLimit
                                : prospectiveHighResource > currentHighResource)
                            return false;
                        if (enforceRegentStarBalance && (starBalanceValid
                                ? prospectiveStarGap > 0
                                : prospectiveStarGap > currentStarGap))
                            return false;
                        var coverageImproved = !damageValid && prospectiveDamage > currentDamage
                            || !defenseValid && prospectiveDefense > currentDefense
                            || !highResourceValid && prospectiveHighResource < currentHighResource
                            || !starBalanceValid && prospectiveStarGap < currentStarGap;
                        var prospectiveOstyGap = currentOstyGap - OstyGap(oldCard) + OstyGap(candidate);
                        var prospectiveSlyGap = currentSlyGap - SlyGap(oldCard) + SlyGap(candidate);
                        // Repair one deficit at a time without worsening another. Requiring every invalid
                        // ratio to improve in the same replacement made Star/resource/coverage conflicts
                        // search for effectively impossible cards, multiplying expensive bounded retries.
                        if (prospectiveOstyGap > currentOstyGap || prospectiveSlyGap > currentSlyGap)
                            return false;
                        return coverageImproved || createsCoverageHeadroom
                            || currentOstyGap > 0 && prospectiveOstyGap < currentOstyGap
                            || currentSlyGap > 0 && prospectiveSlyGap < currentSlyGap
                            || !derivativeValid && DerivativePoolConstraintResolver.HasProducedDerivativeReference(oldCard)
                                && !DerivativePoolConstraintResolver.HasProducedDerivativeReference(candidate);
                    }, shortRepairSearch: true);
                    cards[index] = replacement;
                    replaced = true;
                    if (traceRepairs)
                        Console.Error.WriteLine($"starter-repair[{repair}] {Stopwatch.GetElapsedTime(replacementStarted).TotalMilliseconds:F0}ms "
                            + $"slot={index}; damage={currentDamage}/{minimumDamage}; defense={currentDefense}/{minimumDefense}; "
                            + $"high={currentHighResource}/{GenerationPolicies.Current.ResourceLimit}; ostyGap={currentOstyGap}; "
                            + $"stars={currentStarConsumers}/{currentStarProducers}; slyGap={currentSlyGap}; "
                            + $"derivativeValid={derivativeValid}");
                }
                catch (InvalidOperationException)
                {
                    // Try another replaceable slot. The outer bounded pool attempt remains the final fallback.
                    if (traceRepairs)
                        Console.Error.WriteLine($"starter-repair[{repair}] rejected after "
                            + $"{Stopwatch.GetElapsedTime(replacementStarted).TotalMilliseconds:F0}ms slot={index}; "
                            + $"oldDamage={CountsAsDamage(oldCard)}; oldDefense={CountsAsDefense(oldCard)}; "
                            + $"oldHigh={IsHighResourceCard(oldCard)}; oldX={oldOrdinaryX}");
                }
                if (replaced) break;
            }
            if (!replaced)
            {
                if (TryApplyRegentCoverageFallback(cards, generator, random, minimumDamage, minimumDefense,
                        damageValid, defenseValid, highResourceValid, starBalanceValid,
                        currentDamage, currentDefense, currentHighResource, currentStarGap))
                    continue;
                failure = "Could not repair starting-deck support/coverage/resource cap without breaking another constraint.";
                return false;
            }
        }

        failure = $"Starting-deck support/coverage/Star repair exceeded {maximumRepairs} ordinary replacements.";
        return false;
    }

    private static bool TryApplyRegentCoverageFallback(GeneratedCard[] cards, RandomCardGenerator generator,
        Random random, int minimumDamage, int minimumDefense, bool damageValid, bool defenseValid,
        bool highResourceValid, bool starBalanceValid, int currentDamage, int currentDefense,
        int currentHighResource, int currentStarGap)
    {
        if (generator.Policies.Get(PolicyKind.RegentFallback) is null
            || !cards.Any(card => card.Character == GeneratedCharacter.Regent)
            || damageValid && defenseValid || !starBalanceValid)
            return false;

        var fallbackKinds = !damageValid && !defenseValid
            ? (currentDamage - minimumDamage <= currentDefense - minimumDefense
                ? new[] { true, false }
                : new[] { false, true })
            : new[] { !damageValid };
        foreach (var damage in fallbackKinds)
        {
            var prototype = RandomCardGenerator.RegentStartingCoverageFallbackPrototype(damage);
            if (damage ? !CountsAsDamage(prototype) : !CountsAsDefense(prototype)) continue;
            var prototypeExact = GeneratedCardEffectIdentity.Signature(prototype);
            var prototypeTemplate = GeneratedCardEffectIdentity.TemplateSignature(prototype);
            if (cards.Any(card => GeneratedCardEffectIdentity.Signature(card) == prototypeExact
                    || On("Similar") && GeneratedCardEffectIdentity.TemplateSignature(card) == prototypeTemplate))
                continue;

            var candidates = Enumerable.Range(0, cards.Length)
                // The exact fallback has no support/reference operation. Replacing a neutral slot therefore
                // cannot invalidate the already-repaired Osty, Sly, or derivative graphs.
                .Where(index => !TouchesSupportGraph(cards[index]))
                .Where(index =>
                {
                    var oldCard = cards[index];
                    var prospectiveDamage = currentDamage - (CountsAsDamage(oldCard) ? 1 : 0) + (damage ? 1 : 0);
                    var prospectiveDefense = currentDefense - (CountsAsDefense(oldCard) ? 1 : 0) + (damage ? 0 : 1);
                    var prospectiveHighResource = currentHighResource - (IsHighResourceCard(oldCard) ? 1 : 0) + 1;
                    var prospectiveStarGap = currentStarGap - StarGap(oldCard) + StarGap(prototype);
                    return (damage ? prospectiveDamage > currentDamage : prospectiveDefense > currentDefense)
                        && (!damageValid || prospectiveDamage >= minimumDamage)
                        && (!defenseValid || prospectiveDefense >= minimumDefense)
                        && (highResourceValid
                            ? prospectiveHighResource <= GenerationPolicies.Current.ResourceLimit
                            : prospectiveHighResource < currentHighResource)
                        && prospectiveStarGap <= 0;
                })
                .OrderByDescending(index => On("RepairPriority", 2) && IsHighResourceCard(cards[index]) ? 1 : 0)
                .ThenBy(_ => random.Next())
                .ToArray();
            if (candidates.Length == 0) continue;

            try
            {
                cards[candidates[0]] = generator.CreateRegentStartingCoverageFallback(damage);
                return true;
            }
            catch (InvalidOperationException)
            {
                // The bounded outer pool generator remains the final fallback if identity/upgrade generation fails.
            }
        }
        return false;
    }

    private static bool TouchesSupportGraph(GeneratedCard card) =>
        OstyPoolConstraintResolver.HasOstyEffect(card)
        || OstyPoolConstraintResolver.HasSummonEffect(card)
        || SlyPoolConstraintResolver.HasSly(card)
        || SlyPoolConstraintResolver.HasDiscardEffect(card)
        || DerivativePoolConstraintResolver.HasProducedDerivativeReference(card)
        || card.Operations.Any(operation => DerivativeSlotCatalog.IsProducer(operation.Template));

    public static bool CountsAsDamage(GeneratedCard card) => card.Operations.Any(operation =>
    {
        if (CardEffectRules.IsEnemyDamage(operation) || operation.Template == "N:RetaliateDamage")
        {
            var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
            var damage = RuntimeValueAtOne(spec, "damage", 0);
            var hits = RuntimeValueAtOne(spec, "hits", 1);
            return damage * hits >= GenerationPolicies.Current.Thresholds[0];
        }

        return OrbSlotCatalog.ResolveOutput(operation.OrbOutputId, operation.Template)?.DealsDamage == true
            && EffectBalanceModel.EstimatedEffectValue(operation) >= GenerationPolicies.Current.Thresholds[2];
    });

    public static bool CountsAsDefense(GeneratedCard card) => card.Operations.Any(operation =>
    {
        if (CardEffectRules.PrintedBlockValueSlot(operation) is { } blockSlot)
            return RuntimeValueAtOne(OperationRuntimeSpecCompiler.GetOrCompile(operation), blockSlot, 0) >= GenerationPolicies.Current.Thresholds[1];

        var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
        var defensiveUtility = spec.Opcode == "gain_block"
            || spec.Opcode == "apply_power" && spec.Variant == "plating"
            || operation.Template == "I:DrawAndBlockIfSkill"
            || OrbSlotCatalog.ResolveOutput(operation.OrbOutputId, operation.Template)?.Id == "frost"
            || operation.Template is "NCR:Summon" or "NCR:SummonX";
        return defensiveUtility && EffectBalanceModel.EstimatedEffectValue(operation) >= GenerationPolicies.Current.Thresholds[3];
    });

    public static bool IsHighResourceCard(GeneratedCard card) =>
        GenerationPolicies.Current.Get(PolicyKind.StarterResources) is { } settings
        && (card.Cost > settings[1] || card.StarCost > 0 || card.HasStarCostX);

    public static bool ConsumesStars(GeneratedCard card) => card.StarCost > 0 || card.HasStarCostX;

    public static bool ProducesStars(GeneratedCard card) => card.Operations.Any(CardEffectRules.IsStarGainOperation);

    private static int RuntimeValueAtOne(OperationRuntimeSpec spec, string slotId, int fallback)
    {
        var slot = spec.Values.FirstOrDefault(value => value.Id == slotId);
        if (slot is null) return fallback;
        return Math.Max(0, slot.Source == "fixed" ? slot.BaseValue + slot.Offset : 1 + slot.Offset);
    }
}
