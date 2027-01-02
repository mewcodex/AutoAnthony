using System.Text.RegularExpressions;

using static ChaosCardGenerator.GenerationParameters;

namespace ChaosCardGenerator;

/// <summary>
/// Common defensive cards should supply a usable current-turn foundation. Occurrence corrections follow the
/// native component prior; allocation preferences only redistribute the existing whole-card budget. Summon
/// retains its native per-point valuation and does not receive the immediate Block allocation premium.
/// </summary>
internal static class DefenseGenerationTuning
{
    internal static double OccurrenceMultiplier(IEnumerable<ComponentAtom> family, GeneratedRarity rarity,
        GeneratedCharacter character, bool ultimateChaos)
    {
        if (rarity != GeneratedRarity.Common) return 1d;
        var atoms = family as ComponentAtom[] ?? family.ToArray();
        if (atoms.Any(atom => OperationRuntimeSpecCompiler.GetOrCompile(atom) is
                { Opcode: "gain_block", Variant: "immediate" }))
            // These three pools have a larger observed coverage deficit after native-prior acceptance.
            // Recover it through direct Block rather than cheaper or larger Summon/Orb numbers.
            return ultimateChaos ? Factor("CoreRates") : character switch
            {
                GeneratedCharacter.Defect => Factor("CoreRates", 1),
                GeneratedCharacter.Ironclad or GeneratedCharacter.Necrobinder => Factor("CoreRates", 2),
                _ => Factor("CoreRates", 3)
            };
        return atoms.Any(atom => atom.Template is "NCR:Summon" or "NCR:SummonX") ? Factor("CoreRates", 4) : 1d;
    }

    internal static double AllocationMultiplier(ComponentAtom atom, GeneratedRarity rarity,
        GeneratedCardType type, IReadOnlyList<GeneratorOperation> previous) =>
        rarity == GeneratedRarity.Common && type != GeneratedCardType.Power
        && OperationRuntimeSpecCompiler.GetOrCompile(atom) is { Opcode: "gain_block", Variant: "immediate" }
        && EffectBalanceModel.LinkedTrigger(previous) is null
            ? Factor("CoreShare") : 1d;

    // Random Orb substitution dilutes native Frost generators with four other output types. Recover part of
    // that lost defensive coverage without changing Orb values or granting additional Channel counts.
    internal static int FrostOutputWeightPercent(GeneratedRarity rarity) =>
        rarity == GeneratedRarity.Common ? Param("CoreShare", 1) : 100;
}

internal static class LongDurationStatusVariant
{
    internal const string Flag = "fixed_99_enemy_status";
    // Conditional roll on a scarce, non-repeating status candidate, not a per-card probability.
    // Budget checks still affect the final pool incidence.
    internal static double CandidateChance => Factor("Status99");
    // STS1 Terror: one-Energy Uncommon with Exhaust. Use the same full-shell valuation as other scarce effects.
    internal static int VulnerableValue => Param("FixedStatus"); // 1,400 * 1.45
    internal static int WeakValue => Param("FixedStatus", 1);

    internal static bool IsEligible(OperationRuntimeSpec spec) =>
        spec.Variant is "vulnerable" or "weak"
        && spec.Target is "selected_enemy" or "all_enemies" or "random_enemy"
        && spec.Values.Any(value => value.Explicit && value.Source == "fixed")
        && spec.Values.All(value => value.Source == "fixed")
        && spec.Trigger is null && spec.Condition is null;

    internal static bool HasValidOwners(IReadOnlyList<GeneratorOperation> operations)
    {
        for (var index = 0; index < operations.Count; index++)
        {
            if (!OperationRuntimeSpecCompiler.GetOrCompile(operations[index]).Flags.Contains(Flag)) continue;
            var seen = new HashSet<int>();
            var cursor = index;
            while (operations[cursor].Parameters.TryGetValue("triggerIndex", out var parent))
            {
                if (parent < 0 || parent >= cursor || !seen.Add(parent)
                    || CardEffectRules.IsRepeatedTriggerOrCondition(operations[parent])) return false;
                cursor = parent;
            }
        }
        return true;
    }

    internal static void Validate()
    {
        var spec = new OperationRuntimeSpec(1, "apply_power", "vulnerable", "selected_enemy", "none", "none",
            "any", [Flag, "vulnerable_reference", "apply_status_reference"],
            [new RuntimeValueSlot("amount", 99, Upgradable: false)]);
        var op = new GeneratorOperation("T:Apply", OperationScope.SingleEnemyOnly, string.Empty,
            new Dictionary<string, int>(), RequiresSingleTarget: true, RuntimeSpec: spec);
        var atom = new ComponentAtom(op.Template, op.Scope, string.Empty, true, CardReferenceRequirement.None)
            { RuntimeSpec = spec };
        if (EffectBalanceModel.EstimatedEffectValue(atom) != VulnerableValue
            || OperationRuntimeSpecCompiler.TryReplaceFixedValue(op, "amount", 4, out _)
            || !IsEligible(spec) || !HasValidOwners([op]))
            throw new InvalidOperationException("Fixed-99 status valuation/value domain regression.");
        var repeated = CardTinkeringApi.GetComponentPrototypes().Select(p => p.Operation)
            .First(candidate => candidate.RuntimeSpec?.Trigger?.Kind == "card_played");
        var linked = op with { Parameters = new Dictionary<string, int> { ["triggerIndex"] = 0 } };
        if (HasValidOwners([repeated, linked]))
            throw new InvalidOperationException("Repeated 99-stack payoff was accepted.");
        var weak = atom with { RuntimeSpec = spec with
        {
            Variant = "weak", Flags = [Flag, "weak_reference", "apply_status_reference"]
        } };
        if (EffectBalanceModel.EstimatedEffectValue(weak) != WeakValue)
            throw new InvalidOperationException("Fixed-99 Weak valuation regression.");
        var weakOperation = op with { RuntimeSpec = weak.RuntimeSpec };
        var ordinary = atom with { RuntimeSpec = spec with
        {
            Flags = ["vulnerable_reference", "apply_status_reference"],
            Values = [new RuntimeValueSlot("amount", 2)]
        } };
        if (!CardEffectRules.IsRestrictedEffect(atom) || !CardEffectRules.IsRestrictedEffect(op)
            || !CardEffectRules.IsRestrictedEffect(weak) || !CardEffectRules.IsRestrictedEffect(weakOperation)
            || !CardEffectRules.IsPersistentPowerFoundation(op)
            || CardEffectRules.IsRestrictedEffect(ordinary))
            throw new InvalidOperationException("Fixed-99 statuses must require Power/Exhaust, including older snapshots; ordinary statuses must not.");
    }
}

/// <summary>
/// Central policy layer for percentage adjustments used while selecting effect atoms. The assembler supplies
/// native-frequency and value-fit weights; this type supplies the reusable gameplay biases. Keeping the two
/// separate prevents every balance pass from adding another independent multiplier to the assembly loop.
/// </summary>
internal static class EffectSelectionTuning
{

    private static int BasicDownsideWeightPercent => Param("NativeCategory");
    // In the native Necrobinder pool, direct Block plus Summon occupies substantially more family mass than direct
    // Block alone. The native-frequency policy applies one shared target-rate factor, preserving their internal
    // ratio while bringing their combined mass close to the former Block mass and making room for damage payoffs.
    internal static int NecrobinderBlockAndSummonWeightPercent => Param("NativeCategory", 1);
    private static int NativeDamageCategoryWeightPercent => Param("NativeCategory", 2);
    private static int NativeBlockOrSummonCategoryWeightPercent => Param("NativeCategory", 3);
    private static int SilentBlockOrSummonCategoryWeightPercent => Param("NativeCategory", 4);
    private static int NativeNextTurnCategoryWeightPercent => Param("NativeCategory", 5);

    /// <summary>
    /// The native prior is measured before assembly, while the occurrence audit observes accepted cards. A small
    /// set of families has a stable, cross-pool acceptance bias caused by target/host constraints: free-standing
    /// random/all-enemy effects are accepted too readily, whereas repeat modifiers and Whenever Drawn clauses
    /// lose more candidate assemblies than their source prior predicts. Keep those corrections in one table so
    /// they cannot accumulate as unrelated selection multipliers. Values are deliberately soft and preserve a
    /// non-zero reconstruction path for every source component.
    /// </summary>
    internal static int NativeFinalOccurrenceCalibrationWeight(IEnumerable<ComponentAtom> family)
    {
        var atoms = family as ComponentAtom[] ?? family.ToArray();
        if (atoms.Length == 0) return 100;
        return Average(atoms, atom => atom.Template switch
        {
            "N:RandomD" => Param("NativeCombat"),
            "D:EvokeRightmostOrb" => Param("NativeCombat", 1),
            "N:AllD" => Param("NativeCombat", 2),
            "N:AllPoison" or "NCR:ApplyDoomAll" => Param("NativeCombat", 3),
            "N:Heal" or "N_HEAL" => Param("NativeCombat", 4),
            "N:RetaliateDamage" => Param("NativeCombat", 5),
            // Uproar's draw-pile autoplay effect loses many otherwise valid assemblies to its Attack-only
            // execution/choice-context constraints. Accepted-card audits remained below its native occurrence
            // after the first correction, so compensate here at the existing post-assembly calibration boundary.
            "D:AutoPlayRandomAttackFromDraw" => Param("NativeCombat", 6),
            // Body Slam now uses prerequisite-aware selection and sole-upgrade planning; retire its earlier
            // workaround multiplier rather than stacking it on top of those repaired paths.
            "M:value" => Param("NativeAction"),
            // Restore the explicitly requested roughly double-native permanent Focus incidence. This changes
            // only sampling; permanent Focus valuation and numeric budgets remain untouched.
            "D:GainFocus" => Param("NativeAction", 1),
            "M:repeat" or "R:WheneverDrawn" => Param("NativeAction", 2),
            "CL:ReturnThisToHand" => Param("NativeAction", 3),
            // Residual accepted-card corrections after prerequisite/upgrade fixes. These are sampling factors,
            // never discounts to the effect price; explicit rare mechanics retain their separate scarcity rules.
            "C:grantNextAttack" => Param("NativeAction", 4),
            "I:AddExhaustedAttackDamage" or "I:IncreaseDamageThisCombat"
                or "C:ifLastDrawnSkill" or "D:IfEnemyIntendsAttack" => Param("NativeAction", 5),
            // Previously rejected local-card references now assemble normally. Normalize their restored
            // accepted-card incidence instead of retaining the accidental ~2x native rate.
            "I:ProxyAtomic_WhiteNoise" or "CL:ProxyAtomic_Discovery" or "CL:ProxyAtomic_Splash" => Param("NativeSpecial"),
            "I:DrawWithRetain" => Param("NativeSpecial", 1),
            "CL:ProxyAtomic_HiddenGem" => Param("NativeSpecial", 2),
            _ when OperationRuntimeSpecCompiler.GetOrCompile(atom).Flags.Contains("plating_reference") => Param("NativeSpecial", 3),
            _ => 100
        });
    }

    // Accepted-incidence recovery for the explicitly reviewed <0.3x tail (0.3.129).
    // Scarce effects aim at ~0.5x native; ordinary effects at ~0.8x. These are sampling corrections,
    // not price discounts. Shared families must also apply the correction at variant selection.
    internal static int LowOccurrenceRecoveryWeight(ComponentAtom atom, GeneratedCharacter character,
        bool unifiedChaos)
    {
        if (atom.Template == "A:rule")
            return OperationRuntimeSpecCompiler.GetOrCompile(atom).Variant switch
            {
                "skills_cost_zero" => Param("RareRecovery"),
                "retain_block_between_turns" => Param("RareRecovery", 1),
                _ => 100
            };
        return atom.Template switch
        {
            "I:FreeHandThisTurn" => Param("RareRecovery", 2),
            "C:ifTargetPoisoned" => Param("RareRecovery", 3),
            "NCR:IncreaseThisCardDamageRun" => Param("RareRecovery", 4),
            "D:LoseOrbSlots" => Param("RareRecovery", 5),
            "C:ifFatal" when !unifiedChaos && character == GeneratedCharacter.Regent => Param("RareRecovery", 6),
            _ => 100
        };
    }

    /// <summary>
    /// Resource-positive feedback loops become degenerate much sooner than ordinary numeric payoffs. Keep them
    /// reachable for native reconstruction, but make Energy/Star refunds exceptional behind repeatable triggers.
    /// </summary>
    internal static int TriggeredResourceGainWeight(IEnumerable<ComponentAtom> family,
        IReadOnlyList<GeneratorOperation> previous)
    {
        if (!family.Any(atom => CardEffectRules.IsEnergyGainOperation(atom)
                || CardEffectRules.IsStarGainOperation(atom)))
            return 100;
        return EffectBalanceModel.HighFrequencyLinkedTrigger(previous) is { } trigger
            ? EffectBalanceModel.RelativeTriggerFrequency(trigger) switch
            {
                >= 2.5d => Param("TriggerResource"),
                >= 1.5d => Param("TriggerResource", 1),
                _ => Param("TriggerResource", 2)
            }
            : 100;
    }

    /// <summary>
    /// Creating or transforming cards changes hand/deck size and can recursively feed other generated-card
    /// triggers. It therefore receives a separate, strong occurrence penalty in high-frequency payoff contexts.
    /// </summary>
    internal static int TriggeredCardCreationWeight(IEnumerable<ComponentAtom> family,
        IReadOnlyList<GeneratorOperation> previous)
    {
        if (!family.Any(CardEffectRules.IsCardCreationOrTransformation)) return 100;
        return EffectBalanceModel.HighFrequencyLinkedTrigger(previous) is { } trigger
            ? EffectBalanceModel.RelativeTriggerFrequency(trigger) switch
            {
                >= 2.5d => Param("TriggerCreation"),
                >= 1.5d => Param("TriggerCreation", 1),
                _ => Param("TriggerCreation", 2)
            }
            : 100;
    }

    /// <summary>
    /// Permanent stat losses stay legal after repeatable triggers, but repeated permanent penalties are unusually
    /// punishing. Keep a small assembly path rather than turning this into a hard incompatibility; ordinary
    /// downside pricing still compensates the cards that pass this weight gate.
    /// </summary>
    internal static int TriggeredPermanentDownsideWeight(IEnumerable<ComponentAtom> family,
        IReadOnlyList<GeneratorOperation> previous)
    {
        if (!family.Any(CardEffectRules.IsPermanentNegativeEffect)) return 100;
        return EffectBalanceModel.HighFrequencyLinkedTrigger(previous) is { } trigger
            ? EffectBalanceModel.RelativeTriggerFrequency(trigger) switch
            {
                >= 2.5d => Param("TriggerDown"),
                >= 1.5d => Param("TriggerDown", 1),
                _ => Param("TriggerDown", 2)
            }
            : 100;
    }

    /// <summary>
    /// A replay count cannot be fractionally scaled like damage or Block. Keep every assembly reachable, but make
    /// replay payoffs behind frequent repeatable triggers proportionally rare instead of allowing an unscaled
    /// full-card replay after every ordinary card play.
    /// </summary>
    internal static int TriggeredReplayWeight(IEnumerable<ComponentAtom> family,
        IReadOnlyList<GeneratorOperation> previous)
    {
        if (!family.Any(EffectBalanceModel.IsReplayOrRepeatedPlayEffect)) return 100;
        var trigger = EffectBalanceModel.LinkedTrigger(previous);
        if (trigger is null) return 100;
        return EffectBalanceModel.RelativeTriggerFrequency(trigger) switch
        {
            >= 2.5d => Param("TriggerReplay"),
            >= 1.5d => Param("TriggerReplay", 1),
            >= 1d => Param("TriggerReplay", 2),
            >= 0.7d => Param("TriggerReplay", 3),
            _ => Param("TriggerReplay", 4)
        };
    }

    /// <summary>
    /// Power cards should spend most of their text budget on effects that justify remaining in play. A payoff
    /// linked to a persistent Power trigger is part of that foundation and remains unpenalized; unrelated immediate
    /// or turn-limited auxiliaries stay possible but occur substantially less often.
    /// </summary>
    internal static int PowerAuxiliaryWeight(IEnumerable<ComponentAtom> family, GeneratedCardType type,
        IReadOnlyList<GeneratorOperation> previous)
    {
        if (type != GeneratedCardType.Power) return 100;
        var atoms = family as ComponentAtom[] ?? family.ToArray();
        // Energy already uses the global EnergyGain prior plus the repeated-trigger resource prior. Applying the
        // generic Power auxiliary penalty here made an unlinked Energy line pay a third occurrence penalty.
        if (atoms.Any(CardEffectRules.IsEnergyGainOperation)) return 100;
        if (atoms.Any(CardEffectRules.IsPersistentPowerFoundation)) return 100;
        if (EffectBalanceModel.LinkedTrigger(previous) is { Scope: OperationScope.AbilityTrigger }) return 100;
        if (previous.LastOrDefault() is { } dependency
            && CardEffectRules.IsDependencyPrefix(dependency)
            && dependency.Parameters.TryGetValue("triggerIndex", out var owner)
            && owner >= 0 && owner < previous.Count
            && previous[owner].Scope == OperationScope.AbilityTrigger)
            return 100;
        // Any auxiliary that does not belong to the persistent Power foundation uses the same low weight. An
        // ordinary immediate Damage/Block/Draw line should not be more common than an explicitly turn-limited one.
        return Param("PowerBases");
    }

    /// <summary>
    /// Caltrops-style Thorns is a legal standalone Power foundation in far more generated shells than in the
    /// native Silent pool. The native-frequency controller corrects most acceptance bias; this residual inverse
    /// calibration keeps the finished rate near the source rate instead of four times above it.
    /// </summary>
    internal static int PowerFoundationAcceptanceWeight(IEnumerable<ComponentAtom> family,
        GeneratedCardType type, IReadOnlyList<GeneratorOperation> previous) =>
        type == GeneratedCardType.Power
        && EffectBalanceModel.LinkedTrigger(previous) is null
        && family.Any(atom => atom.Template == "N:Thorns")
            ? Param("PowerBases", 1)
            : 100;

    /// <summary>
    /// A Power may begin with Damage/Block solely to anchor a restricted run-persistent growth operation on the
    /// following slot. The growth operation is then effectively forced, so tuning its own candidate weight cannot
    /// control final frequency. Calibrate the responsible first-slot anchor instead.
    /// </summary>
    internal static int RestrictedRunGrowthAnchorWeight(IEnumerable<ComponentAtom> family, GeneratedCardType type,
        IReadOnlyList<GeneratorOperation> previous, GeneratedCharacter character, bool ultimateChaos)
    {
        if (ultimateChaos || type != GeneratedCardType.Power || previous.Count != 0) return 100;
        var atoms = family as ComponentAtom[] ?? family.ToArray();
        if (character == GeneratedCharacter.Defect && atoms.Any(atom => atom.Template == "N:B")) return Param("PowerBases", 2);
        if (character == GeneratedCharacter.Necrobinder && atoms.Any(CardEffectRules.IsEnemyDamage)) return Param("PowerBases", 3);
        return 100;
    }

    /// <summary>
    /// Growth cannot be selected until its Block host already exists. Correct that conditional assembly loss
    /// at the companion choice, leaving the native rarity prior and finalized-pool feedback in control.
    /// </summary>
    internal static int RunBlockGrowthCompanionWeight(IEnumerable<ComponentAtom> family,
        IReadOnlyList<GeneratorOperation> previous) =>
        previous.Any(operation => operation.Template == "N:B")
        && !previous.Any(operation => operation.Template == "D:IncreaseThisCardBlockRun")
        && family.Any(atom => atom.Template == "D:IncreaseThisCardBlockRun")
            ? Param("Companions") : 100;

    internal static long ApplyAtomAdjustments(long weight, ComponentAtom atom, GeneratedRarity rarity,
        bool forcedSpecialX, GeneratedCardType type, GeneratedCharacter? character = null)
    {
        var specialXDraw = forcedSpecialX && type != GeneratedCardType.Power
            && CardEffectRules.IsCardDrawEffect(atom)
                ? Param("XChance", 1)
                : 100;
        weight = PercentWeight.Apply(weight, specialXDraw);
        weight = PercentWeight.Apply(weight, BasicRareEffectWeight(atom, rarity));
        weight = PercentWeight.Apply(weight, ExhaustSelectionWeight(atom, rarity, character));
        return PercentWeight.Apply(weight, DownsideRarityWeight(atom, rarity));
    }

    internal static int ExhaustSelectionWeight(ComponentAtom atom, GeneratedRarity rarity,
        GeneratedCharacter? character = null)
    {
        var spec = OperationRuntimeSpecCompiler.GetOrCompile(atom);
        var lifecycle = spec.Trigger?.Kind?.Contains("self_in_exhaust", StringComparison.Ordinal) == true
            || spec.Condition?.Kind == "exhaust_pile_minimum";
        var related = lifecycle || spec.Opcode == "exhaust_card" || spec.SourceZone == "exhaust"
            || spec.Trigger?.Kind?.Contains("exhaust", StringComparison.Ordinal) == true
            || spec.Variant.Contains("exhaust", StringComparison.Ordinal);
        var weight = (rarity == GeneratedRarity.Basic && related ? Param("ExhaustBias") : 100) * (lifecycle ? Param("ExhaustBias", 1) : 100) / 100;
        // Reduce active Exhaust actions, not their reward triggers or required Exhaust keywords.
        return character == GeneratedCharacter.Ironclad && CardEffectRules.IsExhaustAction(spec)
            ? Math.Max(1, weight * Param("ExhaustBias", 2) / 100) : weight;
    }

    internal static int SmallExhaustCounterWeight(ComponentAtom atom, IReadOnlyList<GeneratorOperation> previous)
    {
        if (!CardEffectRules.IsForEachExhaustTrigger(atom)) return 100;
        var payment = previous.LastOrDefault(op => CardEffectRules.IsCompatiblePriorExhaust(op, atom));
        if (payment is null) return 100;
        var spec = OperationRuntimeSpecCompiler.GetOrCompile(payment);
        if (spec.Variant == "all" || payment.Template == "D:ExhaustAllStatuses") return 100;
        var count = OperationRuntimeSpecCompiler.StaticLiteralValue(payment, "count", 1);
        return count <= 1 ? Param("ExhaustBias", 3) : count <= 2 ? Param("ExhaustBias", 4) : Param("ExhaustBias", 5);
    }

    // Apply the reviewed scarcity tiers to starters only. Other rarities retain the native-frequency policy.
    // Also use this in mixed-family variant selection, where an ordinary sibling must not bypass scarcity.
    internal static int BasicRareEffectWeight(ComponentAtom atom, GeneratedRarity rarity) =>
        rarity == GeneratedRarity.Basic
            ? ComponentAssemblyGenerator.ExplicitRareOperationRarityWeight(atom, rarity)
            : 100;

    internal static int RepeatedFamilyWeightBasisPoints(IEnumerable<ComponentAtom> family,
        IReadOnlyList<GeneratorOperation> previous, GenerationPolicies? policies = null)
    {
        var templates = family.Select(atom => atom.Template).ToHashSet(StringComparer.Ordinal);
        var repeats = previous.Count(operation => templates.Contains(operation.Template));
        var percent = (policies ?? GenerationPolicies.Default).Get(PolicyKind.FamilyWeight)?[0] ?? 100;
        var basisPoints = 10_000;
        for (var i = 0; i < repeats; i++)
            basisPoints = Math.Max(1, (basisPoints * percent + 50) / 100);
        return basisPoints;
    }

    /// <summary>
    /// Restore some of the native occurrence prior lost when a payoff requires an existing anchor or trigger.
    /// Compatible alternatives remain available.
    /// </summary>
    internal static int NativeCompanionWeight(IEnumerable<ComponentAtom> family,
        IReadOnlyList<GeneratorOperation> previous)
    {
        if (previous.LastOrDefault() is not { } trigger) return 100;
        if (previous.Any(operation => operation.Template == "F:Aim"))
        {
            if (trigger.Template == "F:NextShotKills" && family.Any(atom => atom.Template == "F:IncreaseAimRun"))
                return Param("Companions", 1);
            if (!previous.Any(operation => operation.Template == "F:NextShotKills")
                && family.Any(atom => atom.Template == "F:NextShotKills"))
                return Param("Companions", 2);
        }
        var expectedReplay = CardEffectRules.IsExhaustPileTurnEndTrigger(trigger)
            ? "I:PlayThisCard"
            : CardEffectRules.IsExhaustPileTurnStartTrigger(trigger)
                ? "R:PlayThisCard"
                : null;
        return expectedReplay is not null && family.Any(atom => atom.Template == expectedReplay) ? Param("Companions", 3) : 100;
    }

    internal static int RepeatedVariantWeight(ComponentAtom atom, IReadOnlyList<GeneratorOperation> previous,
        GenerationPolicies? policies = null)
    {
        // Shared templates can contain different effects (T:Apply includes Vulnerable, Weak and enemy Strength).
        // Only the same normalized numeric field is a repeated variant.
        var repeats = CardEffectRules.FieldOccurrenceCount(previous, atom);
        return repeats == 0 ? 100 : (policies ?? GenerationPolicies.Default).Get(PolicyKind.VariantWeight)?[Math.Min(2, repeats - 1)] ?? 100;
    }

    /// <summary>
    /// A Power that creates another copy of itself is a durable engine rather than ordinary card movement.
    /// Keep a non-zero reconstruction path at every rarity, but concentrate the already-small chance in the
    /// upper rarities where the whole-card budget can pay its large intrinsic value.
    /// </summary>
    internal static int CopyThisCardPowerWeight(ComponentAtom atom, GeneratedRarity rarity,
        GeneratedCardType cardType)
    {
        if (cardType != GeneratedCardType.Power || !CardEffectRules.IsCopyThisCardToDiscard(atom)) return 100;
        return rarity switch
        {
            GeneratedRarity.Basic => Param("PowerCopy"),
            GeneratedRarity.Common => Param("PowerCopy", 1),
            GeneratedRarity.Uncommon => Param("PowerCopy", 2),
            GeneratedRarity.Rare or GeneratedRarity.Ancient => Param("PowerCopy", 3),
            _ => 100
        };
    }

    internal static int DownsideRarityWeight(ComponentAtom atom, GeneratedRarity rarity)
    {
        if (!CardEffectRules.IsNegativeEffect(atom)) return 100;
        return rarity switch
        {
            // Starting cards should mostly teach the character's positive fundamentals. Downsides remain possible
            // for native reconstruction, but are deliberately concentrated above Basic rarity.
            GeneratedRarity.Basic => BasicDownsideWeightPercent,
            GeneratedRarity.Ancient => Param("NegativeRare"),
            _ => 100
        };
    }

    internal static int BasicDownsideVariantWeight(ComponentAtom atom, GeneratedRarity rarity) =>
        rarity == GeneratedRarity.Basic && CardEffectRules.IsNegativeEffect(atom)
            ? BasicDownsideWeightPercent
            : 100;

    internal static int NegativeKeywordRarityWeight(CardTag tag, GeneratedRarity rarity)
    {
        if (tag is not (CardTag.Exhaust or CardTag.Ethereal)) return 100;
        return rarity switch
        {
            GeneratedRarity.Basic => BasicDownsideWeightPercent,
            GeneratedRarity.Ancient => Param("NegativeRare", 1),
            _ => 100
        };
    }

    /// <summary>
    /// Ultimate Chaos deliberately shares one component pool across every character. Osty-dependent clauses are
    /// unusually self-reinforcing inside that larger pool, so temper their family prior without suppressing Summon:
    /// Summon remains the support operation that makes the surviving Osty clauses usable. Normal Necrobinder pools
    /// retain their native distribution, and the positive floor keeps every original assembly reachable.
    /// </summary>
    internal static int UltimateOstyFamilyWeight(IEnumerable<ComponentAtom> family, bool ultimateChaos) =>
        OstyFamilyWeight(family, GenerationStyle.For(ultimateChaos).OstyPercent);

    internal static int OstyFamilyWeight(IEnumerable<ComponentAtom> family, int percent)
    {
        if (percent == 100) return 100;
        var atoms = family as ComponentAtom[] ?? family.ToArray();
        if (atoms.Length == 0) return 100;
        return Average(atoms, atom => IsOstyDependent(atom) ? percent : 100);
    }

    internal static int NecrobinderBlockAndSummonWeight(IEnumerable<ComponentAtom> family,
        GeneratedCharacter character, bool ultimateChaos)
    {
        if (ultimateChaos || character != GeneratedCharacter.Necrobinder) return 100;
        var atoms = family as ComponentAtom[] ?? family.ToArray();
        return atoms.Any(atom =>
        {
            var spec = OperationRuntimeSpecCompiler.GetOrCompile(atom);
            return spec.Flags.Contains("block_reference")
                || spec.Opcode == "gain_block"
                || atom.Template is "NCR:Summon" or "NCR:SummonX";
        })
            ? NecrobinderBlockAndSummonWeightPercent
            : 100;
    }

    /// <summary>
    /// Family-level source priors are measured before assembly. Legality and whole-card acceptance used to leave
    /// direct Damage, Block/Summon and delayed clauses roughly 10-40% above their native final-card occurrence
    /// rates (while the earlier Necrobinder support adjustment overshot in the opposite direction). Apply one
    /// small, shared post-prior calibration per category; delayed operations take precedence so a next-turn Block
    /// line is not penalized twice. Regent's delayed rate already matches its native pool and remains unchanged.
    /// </summary>
    internal static int NativeCategoryWeight(IEnumerable<ComponentAtom> family,
        GeneratedCharacter character, bool ultimateChaos)
    {
        var atoms = family as ComponentAtom[] ?? family.ToArray();
        if (atoms.Length == 0) return 100;
        if (atoms.Any(CardEffectRules.IsDelayedEffect))
            return !ultimateChaos && character == GeneratedCharacter.Regent
                ? 100 : NativeNextTurnCategoryWeightPercent;
        if (atoms.Any(IsBlockOrSummon))
            return !ultimateChaos && character == GeneratedCharacter.Silent
                ? SilentBlockOrSummonCategoryWeightPercent
                : NativeBlockOrSummonCategoryWeightPercent;
        if (atoms.Any(CardEffectRules.IsEnemyDamage)) return NativeDamageCategoryWeightPercent;
        return 100;
    }

    private static bool IsBlockOrSummon(ComponentAtom atom)
    {
        var spec = OperationRuntimeSpecCompiler.GetOrCompile(atom);
        return spec.Opcode == "gain_block" || spec.Flags.Contains("block_reference")
            || spec.Flags.Contains("summon_reference");
    }

    internal static bool IsOstyDependent(ComponentAtom atom) =>
        atom.Template.Contains("Osty", StringComparison.Ordinal)
        || atom.Template == "A:ProxyAtomic_Calcify";

    internal static int PayoffBudgetBonus(IReadOnlyList<GeneratorOperation> operations)
    {
        if (operations.LastOrDefault() is not { } last) return 0;
        if (DifficultConditionTier(last) is var directTier and > 0
            && (CardEffectRules.TriggerNeedsLinkedEffect(last) || CardEffectRules.IsDependencyPrefix(last)))
            return directTier switch { >= 4 => 2, >= 3 => 1, _ => 0 };
        if (!last.Parameters.TryGetValue("triggerIndex", out var triggerIndex)
            || triggerIndex < 0 || triggerIndex >= operations.Count)
            return 0;
        var linkedCount = operations.Count(operation =>
            operation.Parameters.GetValueOrDefault("triggerIndex", -1) == triggerIndex);
        if (linkedCount >= Param("TriggerExtra")) return 0;
        return DifficultConditionTier(operations[triggerIndex]) switch { >= 4 => 2, >= 3 => 1, _ => 0 };
    }

    internal static bool DifficultConditionAwaitsPayoff(IReadOnlyList<GeneratorOperation> operations)
    {
        if (operations.LastOrDefault() is not { } last) return false;
        if (CardEffectRules.TriggerNeedsLinkedEffect(last) && DifficultConditionTier(last) >= 2)
            return true;
        if (!last.Parameters.TryGetValue("triggerIndex", out var triggerIndex)
            || triggerIndex < 0 || triggerIndex >= operations.Count
            || DifficultConditionTier(operations[triggerIndex]) < 2)
            return false;
        return operations.Count(operation =>
            operation.Parameters.GetValueOrDefault("triggerIndex", -1) == triggerIndex) < Param("TriggerExtra");
    }

    internal static int DifficultConditionTier(ComponentAtom atom) =>
        DifficultConditionTier(atom.Template, OperationRuntimeSpecCompiler.GetOrCompile(atom));

    internal static int DifficultConditionTier(GeneratorOperation operation) =>
        DifficultConditionTier(operation.Template, OperationRuntimeSpecCompiler.GetOrCompile(operation));

    private static int DifficultConditionTier(string template, OperationRuntimeSpec spec)
    {
        if (template is "A:whenEnergyCostAtLeast" or "NCR:WheneverHighCostCardPlayed"
            && spec.Values.FirstOrDefault(value => value.Id == "threshold")?.BaseValue >= 3)
            return Param("Difficulty");
        if (template == "C:playableIfDrawPileEmpty") return Param("Difficulty", 1);
        if (template == "CL:IfHandEmpty"
            || template == "R:IfCardsPlayedAtLeastThisTurn"
            || template == "R:AtTurnEndWhenTopOfDraw"
            || spec.Flags.Contains("difficult_condition_tier_3"))
            return Param("Difficulty", 2);
        if (template is "C:ifTargetPoisoned" or "C:ifLastDrawnSkill" or "CL:IfNoAttacksInHand"
                or "D:IfHasFrost" or "R:IfEnergyXAtLeast"
            || spec.Flags.Contains("difficult_condition_tier_2"))
            return Param("Difficulty", 3);
        return template is "D:IfEnemyIntendsAttack" or "D:IfCardsPlayedBelow" ? Param("Difficulty", 4) : 0;
    }

    private static int Average(IEnumerable<ComponentAtom> atoms, Func<ComponentAtom, int> selector)
    {
        var total = 0;
        var count = 0;
        foreach (var atom in atoms)
        {
            total += selector(atom);
            count++;
        }
        return count == 0 ? 100 : Math.Max(1, total / count);
    }

}

/// <summary>Shared numeric sampling policy. Mechanism-specific bounds live here instead of in the assembly loop.</summary>
internal static class NumericGenerationTuning
{
    internal const int MaximumPercentageDamageReduction = 95;
    internal const int MaximumCardActionCount = 10;

    internal static int OriginalValueChance(ComponentAtom atom, int benefitLines) => atom.Template switch
    {
        "NCR:OstyDamage" or "NCR:OstyAllDamage" => Param("OriginalValue"),
        "NCR:ApplyDoom" or "NCR:ApplyDoomAll" => Param("OriginalValue", 1),
        // Terraforming's native 7 Vigor remains reconstructible, but it is an outlier rather than the center of
        // the recombined scalar distribution. Most Vigor instances use the temporary-Strength-sized budget.
        "N:Vigor" or "R:GainVigor" or "CL:GainVigor" => Param("OriginalValue", 2),
        "A:whenEnergyCostAtLeast" or "NCR:WheneverHighCostCardPlayed"
            or "NCR:IncreaseAllCardCostsThisTurn" or "D:IncreaseThisCardCost" => 0,
        _ when CardEffectRules.IsRandomCardGeneration(atom) => Param("OriginalValue", 3),
        _ when CardEffectRules.IsEnergyGainOperation(atom) => Param("OriginalValue", 4),
        _ => benefitLines switch { 1 => Param("OriginalLines"), 2 => Param("OriginalLines", 1), 3 => Param("OriginalLines", 2), _ => Param("OriginalLines", 3) }
    };

    internal static int SampleAroundCenter(Random random, int center, int payoffScale)
    {
        var span = center <= 2 && payoffScale < 80 ? 0 : center switch
        {
            >= 30 => Param("SamplingSpan"),
            >= 20 => Param("SamplingSpan", 1),
            >= 14 => Param("SamplingSpan", 2),
            >= 10 => Param("SamplingSpan", 3),
            >= 5 => Param("SamplingSpan", 4),
            >= 3 => Param("SamplingSpan", 5),
            _ => Param("SamplingSpan", 6)
        };
        var minimum = Math.Max(1, center - span);
        var maximum = Math.Max(minimum, center + span);
        var roll = random.Next(100);
        return Band(roll, "SampleShape") switch
        {
            0 => minimum,
            1 => maximum,
            2 => random.Next(minimum, maximum + 1),
            _ => (random.Next(minimum, maximum + 1) + random.Next(minimum, maximum + 1) + 1) / 2
        };
    }

    internal static int AdjustSampledValue(Random random, ComponentAtom atom, int slot, int value)
    {
        if (slot == 0 && atom.Template is "N:CreateShiv" or "N:CreateInkShiv")
            value = SampleShivProducerCount(random, atom.Template, value);
        if (slot == 0 && CardEffectRules.IsEnemyStrengthGain(atom))
            value = ThinEnemyStrengthGainTail(value, random.Next(100));
        if (slot == 0 && value >= 3 && atom.Template is "D:LoseFocus" or "D:LoseTemporaryFocus")
            value = ThinFocusLossTail(value, atom.Template == "D:LoseFocus", random.Next(100));
        if (slot == 0 && CardEffectRules.IsStarGainOperation(atom) && value > 1 && random.Next(100) < Param("ThinTail"))
            value--;
        if (slot == 0
            && atom.Template is "N:Draw" or "I:DrawWithRetain" or "I:DrawAndBlockIfSkill"
            && value >= 4)
            // Four-card draw remains reachable, especially for pure two-cost cards whose final floor restores it,
            // but ordinary multi-effect cards should overwhelmingly stop at three.
            value = random.Next(100) < Param("ThinTail", 1) ? 3 : 4;
        return value;
    }

    internal static int ThinFocusLossTail(int sampledValue, bool permanent, int percentileRoll)
    {
        // Focus loss is avoidable in orb-free decks. Thin the upper tail without removing native high rolls
        // or changing one-/two-stack payments; permanent losses warrant the stronger correction.
        return sampledValue >= 3 && percentileRoll < (permanent ? Param("ThinTail", 2) : Param("ThinTail", 3))
            ? sampledValue - 1 : sampledValue;
    }

    internal static int ThinEnemyStrengthGainTail(int sampledValue, int percentileRoll)
    {
        if (sampledValue <= 1) return 1;
        // Giving Strength to the selected enemy is usually printed at one in the native pool. Preserve a small
        // two-stack tail for randomized combinations, but never generate three or more stacks.
        return percentileRoll < Param("ThinTail", 4) ? 1 : 2;
    }

    internal static int SampleMandatoryHandExhaustCount(Random random)
    {
        // Every native player-selected mandatory Exhaust removes exactly one card. Unlike "up to", requiring two
        // or more targets can make the card unusable and is no longer a legal generated component.
        _ = random;
        return 1;
    }

    internal static int SampleMandatoryDiscardCount(Random random)
    {
        // Ordinary discard is still a downside/requirement, but no longer buys positive card budget. Keep one
        // overwhelmingly dominant, two uncommon, and preserve only a very small higher-count tail.
        var roll = random.Next(10_000);
        return Band(roll, "DiscardRoll") + 1;
    }

    /// <summary>
    /// Ironclad's eight native self-HP payments are 1/1/1/1/2/2/3/6. Preserve their roughly two-HP mean without
    /// copying the sparse sample's artificial jump from 5 to 6: one remains dominant, while 3/4/5/6 form a
    /// smoothly decaying 13%/6%/3.5%/1.5% tail. Six HP is uncommon but remains a real high-roll payment.
    /// Repeated trigger payments are fixed at one, matching Crimson Mantle and Inferno and preventing a harmless
    /// scalar randomizer from turning a per-turn cost into an accidental death sentence.
    /// </summary>
    internal static int SampleSelfHpLoss(Random random, IReadOnlyList<GeneratorOperation> previous)
    {
        if (EffectBalanceModel.LinkedTrigger(previous) is { } trigger
            && EffectBalanceModel.HasRepeatedOrMultiplicativePayoff(trigger))
            return 1;

        var roll = random.Next(10_000);
        return Band(roll, "LossRoll") + 1;
    }

    internal static int ClampSampledValue(ComponentAtom atom, int slot, int value,
        IReadOnlyList<GeneratorOperation> previous, GeneratedCharacter? character = null,
        bool ultimateChaos = false)
    {
        var fixedSlot = OperationRuntimeSpecCompiler.ExplicitFixedValueSlots(atom).ElementAtOrDefault(slot);
        if (fixedSlot is not null)
            value = ClampUniversalFixedValue(atom.Template, OperationRuntimeSpecCompiler.GetOrCompile(atom),
                fixedSlot.Id, value);
        if (slot == 0 && DurationOnlyStackCap(atom.Template,
                OperationRuntimeSpecCompiler.GetOrCompile(atom), character, ultimateChaos) is { } cap)
            return Math.Clamp(value, 1, cap);
        if (slot == 0 && atom.Template is "N:Draw" or "I:DrawAndBlockIfSkill" or "I:DrawWithRetain")
            return Math.Clamp(value, 1, EffectBalanceModel.IsRebootDraw(atom, previous)
                ? MaximumCardActionCount : Param("SampleCaps"));
        // Normal rolls stay near the native three choices. Upgrades and Numeric Random mode can exceed
        // four within the general card-count bound, and use the combat selection grid at runtime.
        if (slot == 0 && atom.Template is "CL:ProxyAtomic_Discovery" or "I:ProxyAtomic_Quasar"
                or "CL:ProxyAtomic_Splash" or "CL:ChooseFromRandomDrawCards")
            return Math.Clamp(value, 1, Param("SampleCaps", 1));
        if (slot == 0 && atom.Template == "R:PlaySelectedSkillMultipleTimes")
            return Math.Clamp(value, 1, Param("SampleCaps", 2));
        if (slot == 0 && atom.Template == "A:VoidFormFirstCardsFree")
            return Math.Clamp(value, 1, Param("SampleCaps", 3));
        if (slot > 0 && atom.Template is "N:AllD" or "N:RandomD" or "N:RandomPoison")
            return Math.Clamp(value, 1, Param("SampleCaps", 4));
        if (slot == 0 && CardEffectRules.IsEnergyGainOperation(atom))
            return Math.Clamp(value, 1, Param("SampleCaps", 5));
        if (slot == 0 && atom.Template is "N:Vigor" or "R:GainVigor" or "CL:GainVigor")
            // Recombined values stay close to temporary Strength. Terraforming's exact native 7 remains reachable
            // through the deliberately small preserve-original branch above, which returns before this clamp.
            return Math.Clamp(value, 1, Param("SampleCaps", 6));
        if (slot == 0 && OperationRuntimeSpecCompiler.GetOrCompile(atom).Flags.Contains("plating_reference"))
            // Plating is a decaying persistent Block source. One or two stacks are both text-heavy and too small to
            // support a generated card line; every native direct grant starts at four or more. Keep a slightly wider
            // reconstruction space than native while rejecting non-functional low rolls.
            return Math.Max(Param("PlatingMin"), value);
        if (slot == 0 && CardEffectRules.IsDirectOrbChannel(atom))
        {
            var maximum = previous.LastOrDefault()?.Template == "D:ForEachEnemy" ? Param("OrbCaps") : Param("OrbCaps", 1);
            return Math.Clamp(value, 1, maximum);
        }
        if (slot == 0 && atom.Template == "D:LoseOrbSlots")
            return Math.Clamp(value, 1, Param("OrbCaps", 2));
        if (slot == 0 && atom.Template == "D:GainOrbSlots")
            return Param("OrbCaps", 3);
        if (slot == 0 && CardEffectRules.IsPositivePermanentStatGain(atom))
            return Math.Clamp(value, 1, Param("StatCaps"));
        if (slot == 0 && CardEffectRules.IsEnemyStrengthGain(atom))
            return Math.Clamp(value, 1, Param("StatCaps", 1));
        if (slot == 0 && CardEffectRules.IsPermanentStrengthOrDexterityChange(atom))
            return Math.Clamp(value, 1, Param("StatCaps", 2));
        if (slot == 0 && CardEffectRules.IsEnemyStrengthReduction(atom)
            && OperationRuntimeSpecCompiler.GetOrCompile(atom).Flags.Contains("this_turn_reference"))
            return Math.Clamp(value, 1,
                OperationRuntimeSpecCompiler.GetOrCompile(atom).Flags.Contains("all_enemies_reference") ? Param("StatCaps", 3) : Param("StatCaps", 4));
        if (slot == 0 && atom.Template == "NCR:BlockTripleOstyMaxHp")
            return Math.Clamp(value, 1, Param("StatCaps", 5));
        if (slot == 0 && atom.Template is "A:whenEnergyCostAtLeast" or "NCR:WheneverHighCostCardPlayed"
                or "NCR:IncreaseAllCardCostsThisTurn")
            return Math.Clamp(value, 1, Param("StatCaps", 6));
        return value;
    }

    /// <summary>
    /// Final bounds that describe engine/UI-safe value domains rather than the ordinary balance profile. These
    /// limits therefore apply to balanced generation, Numeric Random mode, whole-card rescaling and upgrades.
    /// They are intentionally structural: localized prose is never inspected here.
    /// </summary>
    internal static int ClampUniversalFixedValue(string template, OperationRuntimeSpec spec, string slotId,
        int value)
    {
        if (IsCompactHandTokenCount(template, spec, slotId)) return Math.Min(3, value);
        if (slotId == "percentage"
            && spec.Trigger?.Kind == "vulnerable_enemy_damage_reduction")
            return Math.Min(MaximumPercentageDamageReduction, value);
        if (IsCardActionCountSlot(template, spec, slotId))
            return Math.Min(MaximumCardActionCount, value);
        return value;
    }

    internal static int ClampUniversalFixedValue(GeneratorOperation operation, string slotId, int value) =>
        ClampUniversalFixedValue(operation.Template, OperationRuntimeSpecCompiler.GetOrCompile(operation),
            slotId, value);

    internal static int? UniversalFixedValueCap(GeneratorOperation operation, string slotId)
    {
        var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
        if (IsCompactHandTokenCount(operation.Template, spec, slotId)) return 3;
        if (slotId == "percentage"
            && spec.Trigger?.Kind == "vulnerable_enemy_damage_reduction")
            return MaximumPercentageDamageReduction;
        return IsCardActionCountSlot(operation.Template, spec, slotId)
            ? MaximumCardActionCount
            : null;
    }

    private static bool IsCardActionCountSlot(string template, OperationRuntimeSpec spec, string slotId)
    {
        if (spec.Opcode == "draw_cards") return slotId == "draw";
        if (spec.Opcode == "draw_and_discard") return slotId == "draw";
        if (spec.Opcode is "create_card" or "create_copy" or "exhaust_card" or "discard_card"
                or "move_card")
            return slotId is "amount" or "count";
        if (spec.Opcode == "choose_generated_card") return slotId is "choices" or "picks";
        if (DerivativeSlotCatalog.IsProducer(template)) return slotId is "amount" or "count";
        if (CardEffectRules.IsRandomCardGenerationBySpec(template, spec))
            return slotId is "amount" or "count";

        // These reviewed compound/native actions still use template opcodes, but their variable is likewise a
        // number of cards acted upon. Keep this small compatibility list here until those operations migrate to
        // the generic card-action opcodes above.
        return slotId is "amount" or "count" or "draw" or "choices" or "picks"
            && template is
                "CL:TransformSelectedHandCards" or "CL:ExhaustUpToHandCards"
                or "CL:ChooseFromRandomDrawCards" or "CL:ProxyAtomic_Discovery"
                or "CL:ProxyAtomic_Splash" or "I:ProxyAtomic_Quasar"
                or "CL:ProxyAtomic_BeatDown" or "CL:ProxyAtomic_Catastrophe"
                or "D:AutoPlayRandomAttackFromDraw" or "I:AutoPlayRandomAttackFromHand"
                or "I:PlayTopXCards" or "R:PlaySelectedSkillMultipleTimes"
                or "I:CopySelectedCardNextTurn" or "I:ProxyAtomic_ForegoneConclusion"
                or "I:ProxyAtomic_Dredge" or "I:ProxyAtomic_Charge"
                or "N:NextTurnDraw" or "I:DrawWithRetain" or "NCR:UpgradeRandomDiscardCards"
                or "I:ReplayNextSkills" or "C:grantNextAttacksThisTurn"
                or "A:VoidFormFirstCardsFree";
    }

    /// <summary>
    /// Vulnerable, Weak and Intangible mostly convert their stack count into duration. Very large generated values
    /// consume text/budget without producing a proportionate tactical difference. Ironclad and Ultimate Chaos get
    /// a wider Vulnerable cap because several Ironclad mechanics explicitly profit from accumulated Vulnerable.
    /// </summary>
    private static int? DurationOnlyStackCap(string template, OperationRuntimeSpec spec,
        GeneratedCharacter? character,
        bool ultimateChaos)
    {
        if (spec.Flags.Contains(LongDurationStatusVariant.Flag)) return 99;
        if (spec.Flags.Any(flag => flag is "uses_energy_x" or "uses_star_x")
            || spec.Values.Any(value => value.Source is "energy_x" or "star_x" or "special_x")) return null;
        if (spec.Flags.Contains("vulnerable_reference")
            && (spec.Flags.Contains("apply_status_reference")
                || template is "N:AllVulnerable" or "R:ApplyVulnerableAll"
                    or "NCR:ApplyVulnerableAll" or "CL:ApplyVulnerableAll"))
            return ultimateChaos || character == GeneratedCharacter.Ironclad ? Param("DurationMax") : Param("DurationMax", 1);
        if (spec.Flags.Contains("weak_reference")
            && (spec.Flags.Contains("apply_status_reference")
                || template is "R:ApplyWeakAll" or "NCR:ApplyWeakAll" or "CL:ApplyWeakAll" or "N:AllWeak"))
            return Param("DurationMax", 2);
        if (template == "N:Intangible" || spec.Flags.Contains("intangible_reference"))
            return Param("DurationMax", 3);
        if (template == "CL:NoBlockFromCards")
            return Param("DurationMax", 4);
        if (template == "NCR:DoubleVulnerableWeak")
            return Param("DurationMax", 5);
        return null;
    }

    internal static int? DurationOnlyStackCap(GeneratorOperation operation, GeneratedCharacter character,
        bool ultimateChaos) => DurationOnlyStackCap(operation.Template,
        OperationRuntimeSpecCompiler.GetOrCompile(operation), character, ultimateChaos);

    internal static int SampleEnergyGainValue(Random random, int target)
    {
        var roll = random.Next(1000);
        return target switch
        {
            <= 1 => roll < Param("EnergyLow") ? 1 : roll < Param("EnergyLow", 1) ? 2 : roll < Param("EnergyLow", 2) ? 3 : 4,
            2 => roll < Param("EnergyMid") ? 1 : roll < Param("EnergyMid", 1) ? 2 : roll < Param("EnergyMid", 2) ? 3 : 4,
            _ => roll < Param("EnergyHigh") ? 1 : roll < Param("EnergyHigh", 1) ? 2 : roll < Param("EnergyHigh", 2) ? 3 : 4
        };
    }

    internal static bool IsCompactHandTokenCount(string template, OperationRuntimeSpec spec, string slotId) =>
        slotId is "amount" or "count" && spec.Flags.Contains("compact_hand_token_reference")
        && DerivativeSlotCatalog.IsProducer(template)
        && (spec.DestinationZone == "hand" || template is "F:CreateJoy" or "F:CreateSadness");

    internal static int SampleCompactHandTokenCount(Random random)
    {
        var roll = random.Next(100);
        return roll < Param("TokenCount") ? 1 : roll < Param("TokenCount", 1) ? 2 : 3;
    }

    internal static int SampleRandomGeneratedCardCount(Random random)
    {
        var roll = random.Next(1000);
        return roll < Param("RandomCount") ? 1 : roll < Param("RandomCount", 1) ? 2 : roll < Param("RandomCount", 2) ? 3 : 4;
    }

    internal static int SampleShivProducerCount(Random random, string template, int sampled)
    {
        sampled = Math.Max(1, sampled);
        var roll = random.Next(100);
        if (template == "N:CreateInkShiv")
        {
            if (sampled <= 2) return sampled;
            if (sampled == 3) return roll < Param("ShivThin") ? 2 : 3;
            return Band(roll, "ShivSmall") + 2;
        }
        if (sampled <= 3) return sampled;
        if (sampled == 4) return roll < Param("ShivThin", 1) ? 3 : 4;
        if (sampled == 5) return Band(roll, "ShivFive") + 3;
        return Band(roll, "ShivLarge") + 3;
    }

    internal static int SampleHighCostTriggerThreshold(Random random)
    {
        var roll = random.Next(1000);
        return roll < Param("HighCost") ? 1 : roll < Param("HighCost", 1) ? 2 : 3;
    }

    internal static int SampleSkillsPerReturnThreshold(Random random)
    {
        // Center tightly on Make It So's native threshold of three: 2/3/4 remain possible, while extreme values do
        // not turn a self-return clause into either a trivial loop or dead text.
        var roll = random.Next(1000);
        return roll < Param("SkillsThreshold") ? 2 : roll < Param("SkillsThreshold", 1) ? 3 : 4;
    }

    internal static int SampleAllCardsCostIncrease(Random random)
    {
        var roll = random.Next(10_000);
        return roll < Param("AllIncrease") ? 1 : roll < Param("AllIncrease", 1) ? 2 : 3;
    }

    internal static int SampleSelfCardCostIncrease(Random random)
    {
        // Unlike a temporary all-card surcharge, this payment only matters when the same card is seen again.
        // Keep +1 dominant, retain a meaningful +2 tail, and make the highly punishing +3 exceptional.
        var roll = random.Next(10_000);
        return roll < Param("SelfIncrease") ? 1 : roll < Param("SelfIncrease", 1) ? 2 : 3;
    }

    internal static int ApplyUltimateComponentBonus(Random random, int count, bool ultimateChaos) =>
        GenerationPolicies.Default.Bonus(random, count, ultimateChaos);

    internal static int ApplyUltimateEnergyCostDiscount(Random random, int cost, bool ultimateChaos) =>
        GenerationStyle.For(ultimateChaos).Discount(random, cost);

    internal static bool SampleNonBasicStarPayment(Random random, bool usesSharedResourceShell,
        GeneratedRarity rarity, bool ultimateChaos = false)
    {
        if (!usesSharedResourceShell || rarity == GeneratedRarity.Basic) return false;
        // Regent keeps the reviewed 25% incidence. Ultimate Chaos exposes Star costs to every character while only
        // one sixth of the merged component source supplies Regent-style Star generation, so using the Regent rate
        // for all five pools floods rewards with unpayable cards. About 8.3% keeps the mechanic visible without
        // making Star payment dominate a shared pool.
        return random.Next(GenerationStyle.For(ultimateChaos).StarEvery) == 0;
    }

    internal static int SampleNonBasicFixedStarCost(Random random, int nativeCost, GeneratedRarity rarity)
    {
        if (rarity == GeneratedRarity.Basic) return nativeCost;
        // Presence is sampled once per card before assembly retries. Once selected, one shared native-tail chance
        // keeps every original high-Star card reconstructible while the rarity center supplies the requested
        // 1/2/3 median without a per-cost fit table.
        if (nativeCost > 0 && random.Next(Param("FixedStar")) == 0) return nativeCost;
        return rarity switch
        {
            GeneratedRarity.Common  => Param("FixedStar", 1),
            GeneratedRarity.Uncommon => Param("FixedStar", 2),
            GeneratedRarity.Rare or GeneratedRarity.Ancient => Param("FixedStar", 3),
            _ => 1
        };
    }

    internal static bool KeepStarXCost(Random random, bool hasStarCostX, bool ultimateChaos) =>
        !hasStarCostX || KeepStarX(random, GenerationStyle.For(ultimateChaos));

    internal static bool KeepStarX(Random random, GenerationStyle style) =>
        style.StarXDrop == 0 || random.Next(10_000) >= style.StarXDrop * 100;

    internal static int ApplyBasicStarCostTuning(Random random, int cost, GeneratedRarity rarity)
    {
        if (rarity != GeneratedRarity.Basic || cost <= 0) return cost;

        // Falling Star is the only Star-paying card in the Regent's ten-card starting deck. Component shells are
        // sampled from the four distinct Basic models, which would otherwise make roughly one quarter of the
        // generated starting pool pay Stars. Retain two Stars as the valid Basic template, but keep only 30% of
        // positive-Star Basic shells so the completed ten-card pool returns to the native ~10% incidence.
        // Preserve the previous small no-Star normalization before applying the starting-deck incidence.
        if (random.Next(10_000) < Param("StarterStar") * 100) return -1;
        return random.Next(100) < Param("StarterStar", 1) ? Param("StarterStar", 2) : -1;
    }

    internal static int ApplyUnconditionalStarGainSoftCap(Random random, int amount)
    {
        if (amount <= Param("StarCap")) return amount;
        // Unconditional reusable Star gain above three can erase most of the resource system. Keep a small native-
        // style high roll instead of a hard cap; Exhaust cards and triggered gains are handled by the caller.
        return random.Next(100) < Param("StarCap", 1) ? Param("StarCap") : amount;
    }

    internal static int ApplyUltimateValueBonus(ComponentAtom atom, int value, bool ultimateChaos) =>
        GenerationStyle.For(ultimateChaos).Reward(atom, value);

    internal static int ApplyValueBonuses(ComponentAtom atom, int value, GeneratedCharacter character,
        bool ultimateChaos) => ApplyUltimateValueBonus(atom, value, ultimateChaos);
}

/// <summary>Shared pricing rules for explicit card downsides.</summary>
internal static class NegativeEffectTuning
{
    internal static int ExactReconstructionChance => Param("NegativeRebuild");

    /// <summary>
    /// Minimum rarity scaling for additive payments. Values are the one-Energy whole-card centers relative to
    /// Common (600/1200, 1200/1200, 1400/1200, 1900/1200, 2400/1200). A downside therefore cannot buy the same
    /// absolute reward on a Basic card and an Ancient card. Individual unit prices below are normalized back to a
    /// Common anchor so native cards that supplied their calibration do not receive the rarity increase twice.
    /// </summary>
    internal static double LinearRarityMultiplier(GeneratedRarity rarity) =>
        ByRarity("RefundRarity", rarity) / 12d;

    /// <summary>
    /// Stackable payments which do not prevent this card itself from resolving buy a fixed amount of positive
    /// budget per stack.  Keeping this value additive is important: losing two Strength is exactly two copies of
    /// losing one Strength, and the same payment does not become proportionally larger merely because the card is
    /// Ancient or already expensive.  Exhaust/Ethereal, no-more-draw, killing Osty and the two extreme lifecycle
    /// downsides intentionally stay in the older nonlinear/special paths.
    /// </summary>
    internal static double LinearCompensationValue(GeneratorOperation operation,
        IReadOnlyList<GeneratorOperation>? operations = null, int operationIndex = -1)
    {
        var amount = NegativeCardPayloadCount(operation);
        var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
        ComponentValuationApi.TryGetNegativePricing(spec, out var customLinearValue, out _);
        var unitValue = customLinearValue > 0d ? customLinearValue : operation.Template switch
        {
            "F:CreateSadness" or "F:TransformThisToSadness" => Param("DiscardRefund"),
            "F:LoseAllMelodies" => Param("DiscardRefund", 1),
            // Native 1-3 HP anchors imply a modest, nearly additive premium. Repeated HP loss is multiplied by
            // its expected resolutions below rather than sent through the old nonlinear severity curve.
            // Bloodletting anchors three HP at 300 Uncommon value.
            "N:HP-" => Param("LossRefund") / 7d,
            // Temporary Focus can usually be sequenced after Orb use; permanent losses are substantially larger.
            "D:LoseTemporaryFocus" => Param("StatRefund"),
            "D:LoseFocus" => Param("StatRefund", 1),
            // Jointly reverse-fit with Intangible from Wraith Form. Repeated turn-start loss is multiplied by its
            // expected 2.4 resolutions, so one printed Dexterity loss contributes 2,760 compensation there.
            "N:LoseDex" => Param("StatRefund", 2),
            "D:LoseOrbSlots" => Param("LossRefund", 1) / 7d,
            "NCR:LoseStrength" => Param("StatRefund", 3),
            // Neurosurge's former 650-point unit price overcharged its repeated self-Doom by roughly 1.8x in the
            // native residual audit. The Rare-scaled value is now about 356 before trigger frequency.
            "NCR:ApplySelfDoom" => Param("LossRefund", 3),
            "NCR:IncreaseAllCardCostsThisTurn" => Param("LossRefund", 2) / 7d,
            "R:DiscardTopOfDraw" => Param("DiscardRefund", 2),
            // Random or automatic consumption is an additive payment. Player-selected and "up to" Exhaust is
            // controlled deck-thinning and is priced as a positive effect instead.
            "N:Exhaust" when spec is { Variant: "referenced", CardFilter: "skill" }
                || IsSkillPlayedReferencedExhaust(operation, operations) =>
                EffectBalanceModel.ReferencedSkillExhaustValuePerCard,
            "N:Exhaust" when spec.Variant is "random" or "referenced" or "top" => Param("DiscardRefund", 3),
            "I:ExhaustRandomAttack" => Param("DiscardRefund", 4),
            // Front-loaded damage can kill the buffed target before the permanent Strength matters. Keep this a
            // substantial additive payment, but do not let one stack buy an entire 1-Energy Uncommon card.
            // Fight Me supplies the cleanest native shell: its one permanent enemy Strength is worth about 1,690
            // at Uncommon, which normalizes to 1,450 before the shared rarity multiplier.
            "T:Apply" when CardEffectRules.IsEnemyStrengthGain(operation) => Param("LossRefund", 4),
            "R:AddDebrisToHand" => StatusUnitValue(operation),
            "R:FillHandWithDebris" when DerivativeSlotCatalog.ProducesCurse(operation) =>
                StatusUnitValue(operation),
            _ when DerivativeSlotCatalog.ProducesNegativeCard(operation)
                && operation.Template != "R:FillHandWithDebris" => StatusUnitValue(operation),
            _ => 0d
        };
        if (unitValue <= 0d) return 0d;

        var frequency = operations is null ? 1d
            : EffectBalanceModel.NegativeResolutionMultiplier(operation, operations, operationIndex);
        return unitValue * amount * frequency;
    }

    private static bool IsSkillPlayedReferencedExhaust(GeneratorOperation operation,
        IReadOnlyList<GeneratorOperation>? operations)
    {
        if (operations is null
            || !operation.Parameters.TryGetValue("triggerIndex", out var triggerIndex)
            || triggerIndex < 0 || triggerIndex >= operations.Count)
            return false;
        return OperationRuntimeSpecCompiler.GetOrCompile(operations[triggerIndex]).Trigger?.Kind == "skill_played";
    }

    internal static double TotalLinearCompensationValue(IReadOnlyList<GeneratorOperation> operations)
    {
        var total = 0d;
        for (var index = 0; index < operations.Count; index++)
            total += LinearCompensationValue(operations[index], operations, index);
        return total;
    }

    internal static double LinearCompensationValue(GeneratorOperation operation, GeneratedRarity rarity,
        IReadOnlyList<GeneratorOperation>? operations = null, int operationIndex = -1) =>
        LinearCompensationValue(operation, operations, operationIndex) * LinearRarityMultiplier(rarity);

    internal static double TotalLinearCompensationValue(IReadOnlyList<GeneratorOperation> operations,
        GeneratedRarity rarity)
    {
        var total = 0d;
        for (var index = 0; index < operations.Count; index++)
            total += LinearCompensationValue(operations[index], rarity, operations, index);
        return total;
    }

    private static double StatusUnitValue(GeneratorOperation operation)
    {
        var derivative = DerivativeSlotCatalog.Resolve(operation.DerivativeId, operation.Template);
        if (derivative is not null && DerivativeSlotCatalog.IsCurse(derivative))
            return CurseUnitValue(derivative.Id);
        return derivative?.Id switch
        {
            "dazed" => Param("StatusRefund"),
            "burn" => Param("StatusRefund", 1),
            "wound" => Param("StatusRefund", 2) / 7d,
            "slimed" => Param("StatusRefund", 3),
            "void" => Param("StatusRefund", 4),
            "debris" => Param("StatusRefund", 5),
            "sadness" => Param("StatusRefund", 6),
            _ => operation.Template switch
            {
                "D:CreateDazedInDiscard" => Param("StatusRefund", 0),
                "D:CreateBurnInDiscard" => Param("StatusRefund", 1),
                "D:CreateTwoWoundsInDiscard" => Param("StatusRefund", 2) / 7d,
                "D:CreateSlimeInDiscard" => Param("StatusRefund", 3),
                "D:CreateVoidInDiscard" => Param("StatusRefund", 4),
                "R:AddDebrisToHand" => Param("StatusRefund", 5),
                _ => 100d
            }
        };
    }

    // The status-to-curse Easter egg keeps its authored extra lines, resource discount, numeric boost and relaxed
    // upper envelope. This is the ordinary per-card downside budget layered underneath those bonuses. Values are
    // deliberately grouped by gameplay severity rather than by source operation, so fixed counts, fill-Hand
    // payloads and repeated triggers all use the same multiplication path.
    private static double CurseUnitValue(string derivativeId) => derivativeId switch
    {
        // These can disable almost an entire turn or inflict exceptional unavoidable damage.
        "curse_normality" or "curse_enthralled" or "curse_bad_luck" => Param("CurseRefund"),
        // Persistent hand pressure or scaling end-of-turn loss is still much worse than an ordinary Status.
        "curse_debt" or "curse_regret" or "curse_poor_sleep" => Param("CurseRefund", 1),
        // The remaining curses use the same budget as the harshest ordinary generated Status (Void).
        _ => Param("CurseRefund", 2)
    };

    private static int NegativeCardPayloadCount(GeneratorOperation operation)
    {
        // "Fill your Hand" has no printed numeric slot. Five cards is the shared expected payload used for
        // valuation; the actual combat count remains bounded by current hand space.
        if (operation.Template == "R:FillHandWithDebris") return 5;
        return Math.Max(1, OperationRuntimeSpecCompiler.PrimaryStaticLiteralValue(operation, 1));
    }

    /// <summary>
    /// Direct whole-card multiplier owned by one non-linear downside. Additive payments return 1 here and are
    /// priced only by LinearCompensationValue. This deliberately replaces the former severity integer and lookup
    /// table: every multiplier-style downside now exposes its actual budget factor in one place.
    /// </summary>
    internal static double BaseMultiplier(GeneratorOperation operation)
    {
        if (!CardEffectRules.IsNegativeEffect(operation)) return 1d;
        var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
        var derivative = DerivativeSlotCatalog.Resolve(operation.DerivativeId, operation.Template);
        // Preserve the small pre-existing curse Easter-egg multiplier in addition to the new per-card linear
        // downside value. Ordinary Statuses remain purely linear unless their operation owns a multiplier below.
        if (derivative is not null && DerivativeSlotCatalog.IsCurse(derivative)) return Factor("LossRatios");
        if (LinearCompensationValue(operation) > 0d) return 1d;

        var amount = Math.Max(1, OperationRuntimeSpecCompiler.PrimaryStaticLiteralValue(operation, 1));
        if (ComponentValuationApi.TryGetNegativePricing(spec, out _, out var customMultiplier)
            && customMultiplier > 1d)
            return customMultiplier;
        return operation.Template switch
        {
            "F:OnlyCardsThisTurn" => 1d + 0.72d / amount,
            "F:ExhaustShoot" => Factor("LossRatios", 1),
            // Extreme lifecycle restrictions retain their native whole-card anchors instead of receiving a
            // separate hard-coded payoff amount outside the shared budget model.
            "CL:DieOnUnblockedAttack" => Factor("LossRatios", 2),
            "CL:NoBlockFromCards" => 1d + 0.70d * amount,
            "R:FillHandWithDebris" => Factor("LossRatios", 3),

            // Raising only this card's future cost is multiplicative: the card must buy proportionally more output
            // while remaining playable. The three printed values preserve the former calibrated standalone ratios.
            "D:IncreaseThisCardCost" => amount switch { <= 1 => Factor("CostRatios"), 2 => Factor("CostRatios", 1), _ => Factor("CostRatios", 2) },
            "N:DiscardAll" => Factor("LossRatios", 4),
            // Ordinary discard has semantic costs and enables Sly, but deliberately grants no numeric budget.
            "N:Discard" => 1d,
            "N:Exhaust" when spec is { Opcode: "exhaust_card", Variant: "all", CardFilter: "any" } => Factor("HandRatios"),
            "N:Exhaust" when spec is { Opcode: "exhaust_card", Variant: "all", CardFilter: "non_attack" } => Factor("HandRatios", 1),
            "I:PreventDrawThisTurn" => Factor("HandRatios", 2),
            "D:DrawAndDiscardNonZero" => 1d, // Filtering is already included in its per-card value.
            "NCR:KillOsty" => Factor("LossRatios", 5),
            "R:EndTurn" => Factor("LossRatios", 6),
            // This modifier owns a contextual multiplier in EffectiveMultiplier: its cost depends on both the
            // printed penalty and the number/type of damage hosts it weakens.
            "M:DamageMinusPerCardInHand" => 1d,
            // A new nonlinear downside must be deliberately priced. Silently inheriting a generic multiplier
            // recreates the old severity-table problem and makes reverse-fitting impossible.
            _ => throw new InvalidOperationException(
                $"Multiplier-style downside '{operation.Template}' has no explicit multiplier.")
        };
    }

    /// <summary>A repeated downside composes its own multiplier once per expected resolution.</summary>
    internal static double EffectiveMultiplier(GeneratorOperation operation,
        IReadOnlyList<GeneratorOperation> operations, int operationIndex = -1)
    {
        var multiplier = BaseMultiplier(operation);
        if (operation.Template == "M:DamageMinusPerCardInHand" && operationIndex >= 0)
        {
            var amount = Math.Max(1, OperationRuntimeSpecCompiler.PrimaryStaticLiteralValue(operation, 1));
            var lostValue = amount * 3d * 100d
                * EffectBalanceModel.DamageModifierHostValueMultiplier(operation, operationIndex, operations);
            multiplier = 1d + lostValue / 1_500d;
        }
        if (multiplier <= 1d) return multiplier;
        var frequency = EffectBalanceModel.NegativeResolutionMultiplier(operation, operations, operationIndex);
        // Ending the turn is a single, strong lifecycle payment. When it is gated or repeated, price the complete
        // 2.00x payment by the trigger's expected resolution count instead of compounding it exponentially. This
        // also lets one-shot conditions below 100% frequency reduce the payment naturally. Turn-boundary owners
        // are rejected by CardEffectRules because ending a turn from its own start/end hook is not a usable card.
        if (operation.Template == "R:EndTurn")
        {
            return Math.Max(1d, multiplier * frequency);
        }
        return Math.Pow(multiplier, frequency);
    }

    internal static double TotalMultiplier(IReadOnlyList<GeneratorOperation> operations,
        IReadOnlyCollection<CardTag>? tags = null, bool? hasPrintedResourceCost = null,
        GeneratedCardType? cardType = null, GeneratedCharacter? character = null)
    {
        _ = character; // Character-specific downside values belong in explicit operation prices, not this combiner.
        var multiplier = 1d;
        for (var index = 0; index < operations.Count; index++)
            multiplier *= EffectiveMultiplier(operations[index], operations, index);

        // Transforming this card into Sadness consumes its original effect for the rest of the battle, just like
        // Exhaust. Sadness itself has an additional linear hand-clogging cost above. Do not pay the same one-use
        // lifecycle twice when the shell already has Exhaust or is a Power.
        if (cardType != GeneratedCardType.Power && tags?.Contains(CardTag.Exhaust) != true
            && operations.Any(operation => OperationRuntimeSpecCompiler.GetOrCompile(operation).Flags
                .Contains("single_use_transformation"))) multiplier *= Factor("TagRatios");

        if (tags is not null)
        {
            var hasExhaust = tags.Contains(CardTag.Exhaust);
            var hasEthereal = tags.Contains(CardTag.Ethereal);
            var hasEternal = tags.Contains(CardTag.Eternal);
            if (hasExhaust) multiplier *= Factor("TagRatios", 1);
            if (hasEthereal) multiplier *= Factor("TagRatios", 2);
            // Eternal does not weaken the current combat, but permanently removes one of the player's ordinary
            // deck-cleaning outs. Price that persistent deck-building liability as a small whole-card payment.
            if (hasEternal) multiplier *= Factor("TagRatios", 3);
            // Exhaust + Ethereal is worse than either lifecycle payment alone: whether played or retained, the
            // card disappears. Preserve the reviewed 2.26 combined factor as an explicit interaction multiplier.
            if (hasExhaust && hasEthereal) multiplier *= Factor("TagRatios", 4) / (Factor("TagRatios", 1) * Factor("TagRatios", 2));
        }
        return Math.Max(1d, multiplier);
    }

    internal static int CompensationPercent(double multiplier) =>
        Math.Max(100, (int)Math.Round(multiplier * 100d, MidpointRounding.AwayFromZero));

    internal static bool HasRepeatedTriggeredDownside(IReadOnlyList<GeneratorOperation> operations)
    {
        for (var index = 0; index < operations.Count; index++)
            if (EffectiveMultiplier(operations[index], operations, index)
                    > BaseMultiplier(operations[index]) + 0.0001d
                || LinearCompensationValue(operations[index], operations, index)
                    > LinearCompensationValue(operations[index]))
                return true;
        return false;
    }

    internal static int CostDiscount(double multiplier, bool hasScalablePositive, bool hasSelfCostIncrease,
        int positiveEffectCount)
    {
        var discount = multiplier >= Factor("DiscountSteps", 1) ? 2 : multiplier >= Factor("DiscountSteps") ? 1 : 0;
        if (!hasScalablePositive && multiplier > 1.0001d) discount = Math.Max(discount, 1);
        if (hasSelfCostIncrease && positiveEffectCount <= 1) discount = Math.Max(discount, 1);
        return discount;
    }
}

internal static class PercentWeight
{
    internal static long Apply(long weight, int percent) => weight * percent / 100;
}

/// <summary>
/// Shared context weights for authored Retain/Innate keywords and their upgrade candidates. Two Stars equal one
/// Energy throughout the balance model. X is assigned one reference Energy here: it is not a free fixed-cost card,
/// but it also must not receive the high-cost Retain multiplier without a printed payment.
/// </summary>
internal static class CardKeywordTuning
{
    internal static double EffectiveCost(int energyCost, int starCost, bool hasStarCostX)
    {
        var energy = energyCost < 0 ? 1d : energyCost;
        var stars = hasStarCostX ? 1d : Math.Max(0, starCost) / 2d;
        return Math.Max(0d, energy + stars);
    }

    internal static int RetainWeightPercent(int energyCost, int starCost, bool hasStarCostX)
    {
        var effectiveCost = EffectiveCost(energyCost, starCost, hasStarCostX);
        if (effectiveCost <= 0d) return On("TagRules", 1) ? 0 : 100;
        return Math.Clamp((int)Math.Round(effectiveCost * Param("RetainBase")), 1, Param("RetainBase", 1));
    }

    internal static int InnateWeightPercent(int energyCost, int starCost, bool hasStarCostX,
        GeneratedCardType type, bool hasExhaust)
    {
        // A 70% normalization keeps the pool-wide rate near its native-smoothed prior after the two stackable
        // 1.5x affinities redistribute Innate toward free cards and one-shot/Powers.
        double weight = Param("InnateBase");
        if (energyCost == 0 && starCost <= 0 && !hasStarCostX) weight *= Factor("InnateBase", 1);
        if (hasExhaust || type == GeneratedCardType.Power) weight *= Factor("InnateBase", 2);
        return (int)Math.Round(weight);
    }

    internal static void Validate()
    {
        if (RetainWeightPercent(0, -1, false) != 0
            || RetainWeightPercent(1, -1, false) != 50
            || RetainWeightPercent(2, -1, false) != 100
            || RetainWeightPercent(3, -1, false) != 150
            || RetainWeightPercent(4, -1, false) != 200
            || RetainWeightPercent(0, 1, false) != 25
            || RetainWeightPercent(0, 2, false) != 50
            || RetainWeightPercent(-1, -1, false) != 50
            || InnateWeightPercent(1, -1, false, GeneratedCardType.Skill, false) != 70
            || InnateWeightPercent(0, -1, false, GeneratedCardType.Skill, false) != 105
            || InnateWeightPercent(1, -1, false, GeneratedCardType.Power, false) != 105
            || InnateWeightPercent(0, -1, false, GeneratedCardType.Skill, true) != 158)
            throw new InvalidOperationException("保留费用权重或固有条件权重发生了意外变化。");
    }
}

internal static class BasisPointWeight
{
    internal static long Apply(long weight, int basisPoints) => weight * basisPoints / 10_000;
}

/// <summary>
/// Fixed-Energy priors expressed as data rather than character-specific switch trees. Each row is indexed by
/// printed cost 0..4. Ultimate Chaos sums the five playable-character rows exactly as before.
/// </summary>
internal static class EnergyCostTuning
{

    private static readonly GeneratedCharacter[] PlayableCharacters =
    [
        GeneratedCharacter.Ironclad, GeneratedCharacter.Silent, GeneratedCharacter.Defect,
        GeneratedCharacter.Necrobinder, GeneratedCharacter.Regent, GeneratedCharacter.Fool
    ];
    private static readonly IReadOnlyDictionary<(GeneratedCharacter, GeneratedRarity), string> Rows =
        new Dictionary<(GeneratedCharacter, GeneratedRarity), string>
        {
            [(GeneratedCharacter.Ironclad, GeneratedRarity.Common)] = "CostIroncladCommon",
            [(GeneratedCharacter.Ironclad, GeneratedRarity.Uncommon)] = "CostIroncladUncommon",
            [(GeneratedCharacter.Ironclad, GeneratedRarity.Rare)] = "CostIroncladRare",
            [(GeneratedCharacter.Ironclad, GeneratedRarity.Ancient)] = "CostIroncladAncient",
            [(GeneratedCharacter.Silent, GeneratedRarity.Common)] = "CostSilentCommon",
            [(GeneratedCharacter.Silent, GeneratedRarity.Uncommon)] = "CostSilentUncommon",
            [(GeneratedCharacter.Silent, GeneratedRarity.Rare)] = "CostSilentRare",
            [(GeneratedCharacter.Silent, GeneratedRarity.Ancient)] = "CostSilentAncient",
            [(GeneratedCharacter.Defect, GeneratedRarity.Common)] = "CostDefectCommon",
            [(GeneratedCharacter.Defect, GeneratedRarity.Uncommon)] = "CostDefectUncommon",
            [(GeneratedCharacter.Defect, GeneratedRarity.Rare)] = "CostDefectRare",
            [(GeneratedCharacter.Defect, GeneratedRarity.Ancient)] = "CostDefectAncient",
            [(GeneratedCharacter.Necrobinder, GeneratedRarity.Common)] = "CostNecrobinderCommon",
            [(GeneratedCharacter.Necrobinder, GeneratedRarity.Uncommon)] = "CostNecrobinderUncommon",
            [(GeneratedCharacter.Necrobinder, GeneratedRarity.Rare)] = "CostNecrobinderRare",
            [(GeneratedCharacter.Necrobinder, GeneratedRarity.Ancient)] = "CostNecrobinderAncient",
            [(GeneratedCharacter.Regent, GeneratedRarity.Common)] = "CostRegentCommon",
            [(GeneratedCharacter.Regent, GeneratedRarity.Uncommon)] = "CostRegentUncommon",
            [(GeneratedCharacter.Regent, GeneratedRarity.Rare)] = "CostRegentRare",
            [(GeneratedCharacter.Regent, GeneratedRarity.Ancient)] = "CostRegentAncient",
            [(GeneratedCharacter.Fool, GeneratedRarity.Common)] = "CostFoolCommon",
            [(GeneratedCharacter.Fool, GeneratedRarity.Uncommon)] = "CostFoolUncommon",
            [(GeneratedCharacter.Fool, GeneratedRarity.Rare)] = "CostFoolRare",
            [(GeneratedCharacter.Fool, GeneratedRarity.Ancient)] = "CostFoolAncient",
            [(GeneratedCharacter.Colorless, GeneratedRarity.Uncommon)] = "CostColorlessUncommon",
            [(GeneratedCharacter.Colorless, GeneratedRarity.Rare)] = "CostColorlessRare",
        };

    internal static int Weight(int cost, GeneratedRarity rarity, GeneratedCharacter character,
        bool ultimateChaos, bool hasStarPayment = false)
    {
        var native = ultimateChaos
            ? PlayableCharacters.Sum(owner => NativeWeight(cost, rarity, owner))
            : NativeWeight(cost, rarity, character);
        if (native <= 0) return 0;
        // Keep all native outcomes reachable while making 3 Energy uncommon and 4 Energy exceptional. A true
        // 0-Energy/0-Star card receives a further global suppression; a 0-Energy card that still pays Stars is not
        // free and retains the ordinary low-cost prior.
        var weighted = cost switch { >= 4 => native, 3 => native, _ => native * Param("CostBias") };
        if (cost != 0 || hasStarPayment) return weighted;
        var zeroCostPercent = rarity == GeneratedRarity.Rare
            ? Param("CostBias", 2)
            : Param("CostBias", 1);
        weighted = Math.Max(1, weighted * zeroCostPercent / 100);
        // Regent's native shell histogram contains many printed 0-Energy cards, but a substantial portion of
        // those pay Stars. Once Star payment is absent, inheriting the whole native zero-cost row produces far too
        // many genuinely free cards. Keep every native outcome reachable while separating 0/0 from 0+Stars.
        return !ultimateChaos && character == GeneratedCharacter.Regent
            ? Math.Max(1, weighted * Param("CostBias", 3) / 100)
            : weighted;
    }

    internal static int NativeWeight(int cost, GeneratedRarity rarity, GeneratedCharacter character)
    {
        if ((uint)cost >= 5) return 0;
        if (rarity == GeneratedRarity.Basic) return Param("CostBasic", cost);
        if (Rows.TryGetValue((character, rarity), out var row)) return Param(row, cost);
        // Preserve the old smoothing fallback for invalid Ironclad/Silent rarity requests.
        return character is GeneratedCharacter.Ironclad or GeneratedCharacter.Silent ? 1 : 0;
    }

    internal static void Validate()
    {
        if (NativeWeight(1, GeneratedRarity.Basic, GeneratedCharacter.Regent) != 90
            || NativeWeight(3, GeneratedRarity.Rare, GeneratedCharacter.Silent) != 7
            || NativeWeight(4, GeneratedRarity.Rare, GeneratedCharacter.Defect) != 1
            || NativeWeight(0, GeneratedRarity.Uncommon, GeneratedCharacter.Colorless) != 14
            || Weight(0, GeneratedRarity.Basic, GeneratedCharacter.Ironclad, false) != 26
            || Weight(0, GeneratedRarity.Basic, GeneratedCharacter.Ironclad, false, hasStarPayment: true) != 40
            || Weight(0, GeneratedRarity.Common, GeneratedCharacter.Regent, false) != 13
            || Weight(0, GeneratedRarity.Rare, GeneratedCharacter.Ironclad, false) != 21
            || Weight(3, GeneratedRarity.Rare, GeneratedCharacter.Ironclad, false) != 2
            || Weight(1, GeneratedRarity.Common, GeneratedCharacter.Ironclad, true)
                != PlayableCharacters.Sum(character => NativeWeight(1, GeneratedRarity.Common, character)) * 8)
            throw new InvalidOperationException("固定费用配置表或终极混乱合并规则发生了意外变化。");
    }
}

/// <summary>
/// Soft final acceptance priors for legal but strategically uninteresting cards. These do not alter component
/// reachability or hard-code individual templates: exact native assemblies retain a bypass, while ordinary random
/// assemblies keep a nonzero tail for free cards, pure draw and tiny immediate rewards.
/// </summary>
internal static class CardAcceptanceTuning
{
    internal static int TinyStandaloneRewardMaximum => Param("TinyPrune");
    internal static int TinyStandaloneRemovalChancePercent => Param("TinyPrune", 1);

    internal static bool ShouldAttemptTinyStandaloneRemoval(int amount, int percentileRoll) =>
        amount >= 1 && amount <= TinyStandaloneRewardMaximum
        && percentileRoll >= 0 && percentileRoll < TinyStandaloneRemovalChancePercent;

    /// <summary>
    /// Very small ordinary one-shot combat lines add text without providing a meaningful decision. Repeated,
    /// conditional, delayed and multi-hit lines are excluded because their printed per-resolution number is not
    /// their whole value. The assembler may remove these lines and refill the released slot from the active profile.
    /// </summary>
    internal static bool IsTinyStandaloneCombatReward(IReadOnlyList<GeneratorOperation> operations, int index)
    {
        if ((uint)index >= (uint)operations.Count) return false;
        var operation = operations[index];
        if (operation.Scope is OperationScope.AbilityTrigger or OperationScope.ConditionalTrigger
                or OperationScope.AbilityRule or OperationScope.Modifier)
            return false;
        if (operation.Parameters.TryGetValue("triggerIndex", out var triggerIndex))
        {
            if (triggerIndex < 0 || triggerIndex >= operations.Count) return false;
            var trigger = operations[triggerIndex];
            // A one-shot condition still resolves this line at most once. Repeated, persistent and delayed owners
            // deliberately keep their small per-resolution values because cadence is already part of their price.
            if (trigger.Scope == OperationScope.AbilityTrigger
                || CardEffectRules.IsDelayedEffect(trigger)
                || EffectBalanceModel.HasRepeatedOrMultiplicativePayoff(trigger))
                return false;
        }
        if (index > 0 && CardEffectRules.IsDependencyPrefix(operations[index - 1])
            && CardEffectRules.IsLegalDependencyPayoff(operations[index - 1], operation))
            return false;

        var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
        var familyMatches = spec.Opcode == "gain_block" && spec.Variant == "immediate"
            || CardEffectRules.IsEnemyDamage(operation)
            || operation.Template is "N:Vigor" or "R:GainVigor" or "CL:GainVigor" or "NCR:Summon";
        if (!familyMatches) return false;
        // Genetic Algorithm's small starting Block is the host for its run-persistent growth, not a filler line.
        if (spec.Opcode == "gain_block" && spec.Variant == "immediate"
            && operations.Any(candidate => candidate.Template == "D:IncreaseThisCardBlockRun"))
            return false;

        // A low per-hit number on a genuine multi-hit attack is intentional. Static/dynamic hit modifiers also
        // make every Damage line multi-hit, so do not prune its anchor as if it were a one-shot two-Damage rider.
        if (CardEffectRules.IsEnemyDamage(operation)
            && (CardEffectRules.IsIntrinsicMultiHitDamage(operation)
                || operations.Any(candidate => candidate.Scope == OperationScope.Modifier
                    && (OperationRuntimeSpecCompiler.GetOrCompile(candidate).Opcode == "modify_hits"
                        || OperationRuntimeSpecCompiler.GetOrCompile(candidate).Flags
                            .Contains("static_extra_damage_hits")))))
            return false;

        return OperationRuntimeSpecCompiler.TryGetPrimaryExplicitFixedValue(operation, out _, out var amount)
            && amount >= 1 && amount <= TinyStandaloneRewardMaximum;
    }

    internal static int EffectiveZeroAcceptancePercent(GeneratedCharacter character, bool ultimateChaos,
        int energyCost, int starCost, bool hasEnergyX, bool hasStarX, double effectiveCost)
    {
        if (hasEnergyX || hasStarX || double.IsNaN(effectiveCost) || effectiveCost > Factor("LowCost")) return 100;
        if (energyCost == 0 && starCost <= 0)
            return !ultimateChaos && character == GeneratedCharacter.Regent ? Param("LowCost", 2) : Param("LowCost", 1);
        // A printed paid card whose reliable refund cancels its payment is also functionally free, but retains a
        // little more representation than Regent's literal 0/0 shells.
        return Param("LowCost", 3);
    }

    internal static int MarginalPureDrawAcceptancePercent(IReadOnlyList<GeneratorOperation> operations,
        GeneratedRarity rarity, double effectiveCost)
    {
        if (rarity != GeneratedRarity.Common || effectiveCost < Factor("PureDraw") || effectiveCost > Factor("PureDraw", 1)) return 100;
        var rewards = operations.Where(operation => CardEffectRules.IsBeneficialEffect(operation)
                && operation.Scope is not (OperationScope.AbilityTrigger or OperationScope.ConditionalTrigger)
                && !CardEffectRules.IsDependencyPrefix(operation))
            .ToArray();
        if (rewards.Length != 1 || rewards[0].Template is not ("N:Draw" or "N_DRAW")
            || rewards[0].Parameters.ContainsKey("triggerIndex"))
            return 100;
        return OperationRuntimeSpecCompiler.StaticLiteralValue(rewards[0], "draw") <= Param("PureDraw", 2) ? Param("PureDraw", 3) : 100;
    }

    internal static int TinyImmediateRewardAcceptancePercent(IReadOnlyList<GeneratorOperation> operations,
        GeneratedRarity rarity)
    {
        var count = operations.Count(operation => IsTinyImmediateReward(operation)
            && !(OperationRuntimeSpecCompiler.GetOrCompile(operation) is
                    { Opcode: "gain_block", Variant: "immediate" }
                && operations.Any(candidate => candidate.Template == "D:IncreaseThisCardBlockRun")));
        if (count == 0) return 100;
        var oneLine = ByRarity("Tiny", rarity);
        return count == 1 ? oneLine : Math.Max(Param("TinyMany", 1), oneLine * Param("TinyMany") / 100);
    }

    internal static bool IsTinyImmediateReward(GeneratorOperation operation)
    {
        if (operation.Parameters.ContainsKey("triggerIndex")
            || operation.Scope is OperationScope.AbilityTrigger or OperationScope.ConditionalTrigger
                or OperationScope.AbilityRule or OperationScope.Modifier
            || !CardEffectRules.IsBeneficialEffect(operation)
            || CardEffectRules.IsEnergyGainOperation(operation)
            || CardEffectRules.IsStarGainOperation(operation)
            || CardEffectRules.IsPositivePermanentStatGain(operation))
            return false;
        var atom = new ComponentAtom(operation.Template, operation.Scope, operation.ChineseText,
            operation.RequiresSingleTarget, CardReferenceRequirement.None)
            { RuntimeSpec = OperationRuntimeSpecCompiler.GetOrCompile(operation) };
        return EffectBalanceModel.IsScalableReward(atom)
            && EffectBalanceModel.EstimatedEffectValue(operation) < 250;
    }

    internal static void Validate()
    {
        if (EffectiveZeroAcceptancePercent(GeneratedCharacter.Regent, false,
                0, 0, false, false, 0d) != 45
            || EffectiveZeroAcceptancePercent(GeneratedCharacter.Ironclad, false,
                0, -1, false, false, 0d) != 65
            || EffectiveZeroAcceptancePercent(GeneratedCharacter.Ironclad, false,
                1, -1, false, false, 0d) != 55)
            throw new InvalidOperationException("折合零费牌的软限制发生了意外变化。");

        var drawTwo = new GeneratorOperation("N:Draw", OperationScope.NonTargeted, "抽2张牌。",
            new Dictionary<string, int> { ["draw"] = 2 });
        var drawThree = drawTwo with
        {
            ChineseText = "抽3张牌。",
            Parameters = new Dictionary<string, int> { ["draw"] = 3 }
        };
        if (MarginalPureDrawAcceptancePercent([drawTwo], GeneratedRarity.Common, 1d) != 18
            || MarginalPureDrawAcceptancePercent([drawThree], GeneratedRarity.Common, 1d) != 100
            || MarginalPureDrawAcceptancePercent([drawTwo], GeneratedRarity.Uncommon, 1d) != 100)
            throw new InvalidOperationException("普通1费纯抽牌软限制发生了意外变化。");

        var blockOne = new GeneratorOperation("N:B", OperationScope.NonTargeted, "获得1点格挡。",
            new Dictionary<string, int> { ["block"] = 1 });
        var linkedBlockOne = blockOne with
        {
            Parameters = new Dictionary<string, int> { ["block"] = 1, ["triggerIndex"] = 0 }
        };
        var blockThree = blockOne with
        {
            ChineseText = "获得3点格挡。",
            Parameters = new Dictionary<string, int> { ["block"] = 3 }
        };
        if (!IsTinyImmediateReward(blockOne)
            || IsTinyImmediateReward(linkedBlockOne)
            || IsTinyImmediateReward(blockThree)
            || TinyImmediateRewardAcceptancePercent([blockOne], GeneratedRarity.Common) != 35)
            throw new InvalidOperationException("极低单项收益软限制发生了意外变化。");

        var summonTwo = new GeneratorOperation("NCR:Summon", OperationScope.NonTargeted, "召唤2。",
            new Dictionary<string, int> { ["summon"] = 2 }, RuntimeSpec: OperationRuntimeSpecCompiler.CompileLegacy(
                new GeneratorOperation("NCR:Summon", OperationScope.NonTargeted, "召唤2。",
                    new Dictionary<string, int> { ["summon"] = 2 })));
        var multiHitTwo = new GeneratorOperation("N:RandomD", OperationScope.NonTargeted,
            "随机对敌人造成2点伤害3次。", new Dictionary<string, int> { ["damage"] = 2, ["hits"] = 3 },
            RuntimeSpec: OperationRuntimeSpecCompiler.CompileLegacy(new GeneratorOperation("N:RandomD",
                OperationScope.NonTargeted, "随机对敌人造成2点伤害3次。",
                new Dictionary<string, int> { ["damage"] = 2, ["hits"] = 3 })));
        var starCount = new GeneratorOperation("R:ForEachStarCostCard", OperationScope.Modifier,
            "你的所有牌中每有一张有蓝星耗费的牌，", new Dictionary<string, int>(),
            RuntimeSpec: OperationRuntimeSpecCompiler.CompileLegacy(new GeneratorOperation(
                "R:ForEachStarCostCard", OperationScope.Modifier,
                "你的所有牌中每有一张有蓝星耗费的牌，", new Dictionary<string, int>())));
        var repeatedDamageTwo = new GeneratorOperation("T:D", OperationScope.SingleEnemyOnly, "造成2点伤害。",
            new Dictionary<string, int> { ["damage"] = 2 }, RequiresSingleTarget: true,
            RuntimeSpec: OperationRuntimeSpecCompiler.CompileLegacy(new GeneratorOperation("T:D",
                OperationScope.SingleEnemyOnly, "造成2点伤害。", new Dictionary<string, int> { ["damage"] = 2 },
                RequiresSingleTarget: true)));
        var oneShotCondition = new GeneratorOperation("C:ifTargetVulnerable", OperationScope.ConditionalTrigger,
            "如果目标敌人拥有易伤，", new Dictionary<string, int>(), RuntimeSpec:
            OperationRuntimeSpecCompiler.CompileLegacy(new GeneratorOperation("C:ifTargetVulnerable",
                OperationScope.ConditionalTrigger, "如果目标敌人拥有易伤，", new Dictionary<string, int>())));
        var tinyRemovalChecks = new[]
        {
            ShouldAttemptTinyStandaloneRemoval(1, 0),
            ShouldAttemptTinyStandaloneRemoval(2, 99),
            !ShouldAttemptTinyStandaloneRemoval(2, 100),
            !ShouldAttemptTinyStandaloneRemoval(3, 0),
            IsTinyStandaloneCombatReward([blockOne], 0),
            IsTinyStandaloneCombatReward([oneShotCondition, linkedBlockOne], 1),
            !IsTinyStandaloneCombatReward([blockThree], 0),
            IsTinyStandaloneCombatReward([summonTwo], 0),
            !IsTinyStandaloneCombatReward([multiHitTwo], 0),
            !IsTinyStandaloneCombatReward([starCount, repeatedDamageTwo], 1)
        };
        if (Array.FindIndex(tinyRemovalChecks, passed => !passed) is var failedTinyCheck
            && failedTinyCheck >= 0)
            throw new InvalidOperationException($"低数值单次战斗效果的成牌清理判定发生了意外变化（检查项 {failedTinyCheck}）。");
    }
}

/// <summary>Mode-level branches used only by numeric-aggressive generation.</summary>
internal static class AggressiveModeTuning
{
    internal static int RaisedEffectFloorChancePercent => GenerationPolicies.Default.Get(PolicyKind.AggressiveFloor)?[0] ?? 0;
    internal static int NegativeOptimizationChancePercent => Param("AggressiveBias");
    internal static int EnergyGainWeightPercent => Param("AggressiveBias", 1);

    internal static bool ShouldRaiseEffectCountFloor(bool balancedValues, int percentileRoll) =>
        !balancedValues && percentileRoll >= 0 && percentileRoll < RaisedEffectFloorChancePercent;

    internal static bool ShouldOptimizeNegatives(bool balancedValues, int percentileRoll) =>
        !balancedValues && percentileRoll >= 0 && percentileRoll < NegativeOptimizationChancePercent;

    /// <summary>
    /// Numeric-aggressive mode doubles the selection weight of ordinary Energy gain families. This changes only
    /// component occurrence odds: Star gain, sampled Energy amounts, trigger-frequency penalties, and valuation are
    /// deliberately left untouched.
    /// </summary>
    internal static int EnergyGainSelectionWeight(bool balancedValues, IEnumerable<ComponentAtom> family) =>
        !balancedValues && family.Any(CardEffectRules.IsEnergyGainOperation)
            ? EnergyGainWeightPercent
            : 100;

    internal static void Validate()
    {
        if (ShouldRaiseEffectCountFloor(true, 0)
            || !ShouldRaiseEffectCountFloor(false, 29)
            || ShouldRaiseEffectCountFloor(false, 30)
            || ShouldOptimizeNegatives(true, 0)
            || !ShouldOptimizeNegatives(false, 49)
            || ShouldOptimizeNegatives(false, 50)
            || Enumerable.Range(0, 100).Count(roll => ShouldRaiseEffectCountFloor(false, roll)) != 30
            || Enumerable.Range(0, 100).Count(roll => ShouldOptimizeNegatives(false, roll)) != 50
            || EnergyGainSelectionWeight(true,
                [new ComponentAtom("N:E", OperationScope.NonTargeted, "获得1点能量。", false,
                    CardReferenceRequirement.None)]) != 100
            || EnergyGainSelectionWeight(false,
                [new ComponentAtom("N:E", OperationScope.NonTargeted, "获得1点能量。", false,
                    CardReferenceRequirement.None)]) != EnergyGainWeightPercent
            || EnergyGainSelectionWeight(false,
                [new ComponentAtom("N:B", OperationScope.NonTargeted, "获得5点格挡。", false,
                    CardReferenceRequirement.None)]) != 100)
            throw new InvalidOperationException("数值激进模式的效果数下界、负面优化或能量组件权重发生了意外变化。");
    }
}
