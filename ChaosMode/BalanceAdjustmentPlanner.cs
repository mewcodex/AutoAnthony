using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using GeneratorCardTag = ChaosCardGenerator.CardTag;

using static ChaosCardGenerator.GenerationParameters;

namespace AutoAnthony;

internal static class BalanceAdjustmentPlanner
{
    private static int MaximumPlans => Param("ChangeCount", 1);
    private static int MinimumPlans => Param("ChangeCount");
    private static double ExpandedLowerFactor => Factor("ChangeRange");
    private static double ExpandedUpperFactor => Factor("ChangeRange", 1);

    internal static IReadOnlyList<BalanceAdjustmentPlan> CreatePlans(BalanceAdjustmentModifier modifier,
        IReadOnlyList<Player> players, int seed)
    {
        var run = GenerationRuleSettings.ForRun(ChaosRunDefinitions.CurrentOptions);
        using var global = new GenerationPolicies.Scope(new GenerationPolicies(run.Policies!, run.Components!, null));
        var random = new Random(seed);
        var desired = random.Next(MinimumPlans, MaximumPlans + 1);
        // Preserve multiplicity: if three players jointly own four copies of a card, that identity receives four
        // tickets. Stable player/card ordering makes this selection identical on every multiplayer peer.
        var owned = players.OrderBy(player => player.NetId)
            .SelectMany(player => player.Deck.Cards.OfType<ChaosCardModel>()
                .Where(modifier.IsAdjustablePoolRepresentative)
                .Select((card, index) => (Card: card, Index: index)))
            .OrderBy(entry => entry.Card.Owner.NetId)
            .ThenBy(entry => entry.Card.Id.Entry, StringComparer.Ordinal)
            .ThenBy(entry => entry.Card.BalancePoolEntryId, StringComparer.Ordinal)
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Card)
            .ToList();
        Shuffle(owned, random);
        var plans = new List<BalanceAdjustmentPlan>(desired);
        try
        {
            while (owned.Count > 0 && plans.Count < desired)
            {
                var card = owned[0];
                owned.RemoveAt(0);
                if (!TryCreateOwnedCardPlan(modifier, card, random, out var plan)) continue;
                plans.Add(plan);
                // Multiplicity affects the next selection, but a global pool entry only changes once per batch.
                owned.RemoveAll(candidate => SamePoolIdentity(card, candidate));
            }
            return plans;
        }
        catch
        {
            foreach (var plan in plans) plan.ReleasePreview();
            throw;
        }
    }

    private static bool SamePoolIdentity(ChaosCardModel left, ChaosCardModel right) =>
        left.BalancePoolEntryId.Length > 0 || right.BalancePoolEntryId.Length > 0
            ? left.BalancePoolEntryId.Length > 0 && left.BalancePoolEntryId == right.BalancePoolEntryId
            : left.Id == right.Id;

    private static bool TryCreateOwnedCardPlan(BalanceAdjustmentModifier modifier, ChaosCardModel source, Random random,
        out BalanceAdjustmentPlan plan)
    {
        plan = null!;
        using var scope = new GenerationPolicies.Scope(Rules(source).Policies);
        var order = WeightedChangeOrder(source, random);
        foreach (var kind in order)
        {
            if (kind == ChangeKind.Rework)
            {
                if (TryCreateReworkPlan(modifier, source, random, out plan)) return true;
                continue;
            }
            if (kind == ChangeKind.Addition)
            {
                if (TryCreateAddedCardPlan(modifier, source.Owner, source, random, out plan)) return true;
                continue;
            }
            if (kind == ChangeKind.Removal)
            {
                if (TryCreateRemovalPlan(modifier, source, out plan)) return true;
                continue;
            }
            if (!TryCreateDefinition(source, random, kind, out var adjusted, out var localizationKey)) continue;
            var portraitPath = source.EffectivePortraitDefinition.PortraitPath;
            var before = (ChaosCardModel)source.ClonePreservingMutability();
            var after = (ChaosCardModel)source.ClonePreservingMutability();
            after.ApplyFreeformDefinition(adjusted);
            after.FreeformPortraitPath = portraitPath;
            plan = new BalanceAdjustmentPlan(before, after, localizationKey,
                () => modifier.ApplyDefinitionChange(source, adjusted, portraitPath));
            return true;
        }
        return false;
    }

    private static ChangeKind[] WeightedChangeOrder(ChaosCardModel source, Random random)
    {
        var firstRoll = random.Next(1000);
        var first = firstRoll < Param("ChangeWeights") ? ChangeKind.Cost
            : firstRoll < Param("ChangeWeights", 1) ? source.IsTransformable ? ChangeKind.Rework : ChangeKind.Numeric
            : firstRoll < Param("ChangeWeights", 2) ? ChangeKind.Addition
            : firstRoll < Param("ChangeWeights", 3) ? ChangeKind.Removal
            : firstRoll < Param("ChangeWeights", 4) ? ChangeKind.Exhaust
            : firstRoll < Param("ChangeWeights", 5) ? ChangeKind.PromoteUpgrade
            : firstRoll < Param("ChangeWeights", 6) ? ChangeKind.DemoteBase
            : ChangeKind.Numeric;
        // Cost and structural changes are genuinely rare outcomes, not generic fallbacks for a card whose scalar
        // fields were awkward to edit. Rework, addition and removal each occupy the same nominal 6% band.
        var remaining = new[]
        {
            ChangeKind.Numeric, ChangeKind.Exhaust, ChangeKind.PromoteUpgrade, ChangeKind.DemoteBase
        }.Where((kind, index) => kind != first && On("ChangeFallback", index)).ToList();
        Shuffle(remaining, random);
        return [first, .. remaining];
    }

    private static GenerationExclusions Rules(ChaosCardModel source) =>
        string.IsNullOrEmpty(source.RuntimeProfileId)
            ? GenerationRuleSettings.ForRun(ChaosRunDefinitions.CurrentOptions).RulesFor(source.Generated.Character)
            : GenerationExclusions.Default;

    private static bool TryCreateDefinition(ChaosCardModel source, Random random, ChangeKind kind,
        out GeneratedCard adjusted, out string localizationKey)
    {
        adjusted = source.Generated;
        localizationKey = string.Empty;
        var success = kind switch
        {
            ChangeKind.Numeric => TryNumericChange(source.Generated, random, out adjusted),
            ChangeKind.PromoteUpgrade => TryPromoteUpgrade(source, random, out adjusted),
            ChangeKind.DemoteBase => TryDemoteBase(source, random, out adjusted),
            ChangeKind.Exhaust => TryToggleExhaust(source.Generated, out adjusted),
            ChangeKind.Cost => TryChangeCost(source.Generated, random, out adjusted),
            _ => false
        };
        if (!success || !WithinExpandedEnvelope(adjusted)) return false;
        try
        {
            var validation = CardTinkeringApi.ValidateForRules(adjusted, adjusted.Operations, Rules(source));
            if (!validation.IsValid) return false;
            if (string.IsNullOrEmpty(source.RuntimeProfileId))
                CardTemplateValidator.ValidateForGeneration(adjusted, Rules(source), allowRandomizedNumericValues: true);
        }
        catch
        {
            return false;
        }
        localizationKey = kind switch
        {
            ChangeKind.Numeric => "AUTO_ANTHONY_BALANCE_ADJUSTMENT_NUMERIC",
            ChangeKind.PromoteUpgrade => "AUTO_ANTHONY_BALANCE_ADJUSTMENT_UPGRADE_PROMOTED",
            ChangeKind.DemoteBase => "AUTO_ANTHONY_BALANCE_ADJUSTMENT_UPGRADE_DEMOTED",
            ChangeKind.Exhaust when adjusted.Tags.Contains(GeneratorCardTag.Exhaust) =>
                "AUTO_ANTHONY_BALANCE_ADJUSTMENT_EXHAUST_ADDED",
            ChangeKind.Exhaust => "AUTO_ANTHONY_BALANCE_ADJUSTMENT_EXHAUST_REMOVED",
            ChangeKind.Cost => "AUTO_ANTHONY_BALANCE_ADJUSTMENT_COST",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
        return true;
    }

    private static bool TryNumericChange(GeneratedCard card, Random random, out GeneratedCard adjusted)
    {
        adjusted = card;
        var analysis = CardTinkeringApi.Analyze(card,
            new CardTinkeringEvaluationOptions(BalancedValues(), null));
        var candidates = card.Operations.SelectMany((operation, index) =>
                CardTinkeringApi.GetEditableValues(operation)
                    .Where(value => !value.IsXOffset && value.Value > 0 && value.Maximum > value.Minimum)
                    .Select(value => (Index: index, Value: value,
                        Negative: index < analysis.Components.Count && analysis.Components[index].IsNegative)))
            .ToList();
        Shuffle(candidates, random);
        foreach (var candidate in candidates)
        {
            var current = candidate.Value.Value;
            var step = NumericStep(current);
            // Increasing a reward is a buff, while decreasing a negative amount is a buff. Keep the bias modest:
            // replacement is neutral and Exhaust toggles are classified by their actual direction below, so the
            // combined adjustment population remains varied rather than becoming a stream of upgrades.
            var strengtheningDirection = candidate.Negative ? -1 : 1;
            var preferredDirection = PreferStrengthening(random)
                ? strengtheningDirection
                : -strengtheningDirection;
            var directions = new[] { preferredDirection, -preferredDirection };
            foreach (var direction in directions)
            {
                var next = Math.Clamp(current + direction * step,
                    Math.Max(1, candidate.Value.Minimum), candidate.Value.Maximum);
                if (next == current || !CardTinkeringApi.TrySetEditableValue(
                        card.Operations[candidate.Index], candidate.Value.Id, next, out var operation)) continue;
                var operations = card.Operations.ToArray();
                operations[candidate.Index] = operation;
                try
                {
                    adjusted = Rebuild(card, operations);
                    if (GeneratedCardEffectIdentity.Signature(adjusted)
                        != GeneratedCardEffectIdentity.Signature(card)) return true;
                }
                catch
                {
                    // Try another safe scalar slot.
                }
            }
        }
        return false;
    }

    private static int NumericStep(int value) => value switch
    {
        >= 80 => Param("ChangeMagnitude"),
        >= 35 => Param("ChangeMagnitude", 1),
        >= 18 => Param("ChangeMagnitude", 2),
        >= 8 => Param("ChangeMagnitude", 3),
        _ => Param("ChangeMagnitude", 4)
    };

    private static bool TryPromoteUpgrade(ChaosCardModel source, Random random, out GeneratedCard adjusted)
    {
        adjusted = source.Generated;
        var card = source.Generated;
        if (source.IsUpgraded || card.Upgrade is not { } upgrade) return false;
        try
        {
            var operations = CardUpgradeGenerator.ApplyEffectsToOperations(card.Operations, upgrade.Effects);
            var tags = card.Tags.Concat(upgrade.AddedKeywords)
                .Except(upgrade.RemovedKeywords ?? []).Distinct().ToArray();
            var custom = (card.CustomKeywords ?? []).Concat(upgrade.AddedCustomKeywords ?? [])
                .Except(upgrade.RemovedCustomKeywords ?? [], StringComparer.Ordinal).Distinct().ToArray();
            var promoted = card with
            {
                Cost = CardUpgradeGenerator.UpgradedEnergyCost(card),
                StarCost = CardUpgradeGenerator.UpgradedStarCost(card),
                Tags = tags,
                CustomKeywords = custom,
                Operations = operations,
                Upgrade = null
            };
            promoted = Rebuild(promoted, operations);
            var replacementUpgrade = CardUpgradeGenerator.GenerateForRules(GenerationPolicies.Current, promoted, random, card.UnifiedChaos, null, null);
            adjusted = promoted with { Upgrade = replacementUpgrade };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDemoteBase(ChaosCardModel source, Random random, out GeneratedCard adjusted)
    {
        adjusted = source.Generated;
        if (source.IsUpgraded) return false;
        var card = source.Generated;
        var analysis = CardTinkeringApi.Analyze(card,
            new CardTinkeringEvaluationOptions(BalancedValues(), null));
        var candidates = card.Operations.SelectMany((operation, index) =>
                CardTinkeringApi.GetEditableValues(operation)
                    .Where(value => !value.IsXOffset && value.Value > 1)
                    .Select(value => (Index: index, Value: value,
                        Negative: analysis.Components[index].IsNegative)))
            .Where(candidate => !candidate.Negative).ToList();
        Shuffle(candidates, random);
        foreach (var candidate in candidates)
        {
            var delta = Math.Min(NumericStep(candidate.Value.Value), candidate.Value.Value - 1);
            if (delta <= 0 || !CardTinkeringApi.TrySetEditableValue(card.Operations[candidate.Index],
                    candidate.Value.Id, candidate.Value.Value - delta, out var lowered)) continue;
            var operations = card.Operations.ToArray();
            operations[candidate.Index] = lowered;
            try
            {
                var baseCard = Rebuild(card with { Upgrade = null }, operations);
                var effect = new CardUpgradeEffect(CardUpgradeKind.IncreaseNumber, candidate.Index, delta,
                    candidate.Value.Id);
                var upgradedOperations = CardUpgradeGenerator.ApplyEffectsToOperations(operations, [effect]);
                var plan = new CardUpgradePlan(baseCard.Cost, [effect],
                    CardDescriptionRenderer.Render(upgradedOperations), [],
                    EnglishCardDescriptionRenderer.Render(upgradedOperations), [], baseCard.StarCost);
                adjusted = baseCard with { Upgrade = plan };
                return true;
            }
            catch
            {
                // Try another numeric reward.
            }
        }
        return false;
    }

    private static bool TryToggleExhaust(GeneratedCard card, out GeneratedCard adjusted)
    {
        adjusted = card;
        if (card.Type == GeneratedCardType.Power) return false;
        var hasExhaust = card.Tags.Contains(GeneratorCardTag.Exhaust);
        var tags = hasExhaust
            ? card.Tags.Where(tag => tag != GeneratorCardTag.Exhaust).ToArray()
            : card.Tags.Append(GeneratorCardTag.Exhaust).Distinct().ToArray();
        var upgrade = card.Upgrade;
        if (hasExhaust && upgrade is not null)
            upgrade = upgrade with
            {
                Effects = upgrade.Effects.Where(effect => effect.Kind != CardUpgradeKind.RemoveExhaust).ToArray(),
                RemovedKeywords = (upgrade.RemovedKeywords ?? []).Where(tag => tag != GeneratorCardTag.Exhaust).ToArray()
            };
        adjusted = card with { Tags = tags, Upgrade = upgrade };
        return true;
    }

    private static bool TryChangeCost(GeneratedCard card, Random random, out GeneratedCard adjusted)
    {
        adjusted = card;
        if (card.Cost < 0 || card.HasStarCostX || card.Tags.Contains(GeneratorCardTag.Sly)) return false;
        var direction = card.Cost == 0 ? 1 : card.Cost == 4 ? -1 : PreferStrengthening(random) ? -1 : 1;
        var cost = Math.Clamp(card.Cost + direction, 0, 4);
        if (cost == card.Cost) return false;
        var upgrade = card.Upgrade;
        if (upgrade is not null && upgrade.UpgradedCost >= 0)
            upgrade = upgrade with { UpgradedCost = Math.Clamp(upgrade.UpgradedCost + direction, 0, 4) };
        adjusted = card with { Cost = cost, Upgrade = upgrade };
        return true;
    }

    private static bool TryCreateReworkPlan(BalanceAdjustmentModifier modifier, ChaosCardModel source, Random random,
        out BalanceAdjustmentPlan plan)
    {
        plan = null!;
        if (!source.IsTransformable) return false;
        var candidates = new List<(GeneratedCard Card, long Weight)>();
        for (var attempt = 0; attempt < Param("ChangeTries"); attempt++)
        {
            try
            {
                var generated = NewGenerator(source, random.Next()).Generate(source.Generated.Rarity);
                if (GeneratedCardEffectIdentity.Signature(generated)
                        == GeneratedCardEffectIdentity.Signature(source.Generated)
                    || generated.Operations.Any(operation =>
                        ComponentPolicy.Multiplicity(operation) == ComponentMultiplicity.UniquePerPool)
                    || source.IsUpgraded && generated.Upgrade is null
                    || WithRetainedName(source.Generated, generated, string.IsNullOrEmpty(source.RuntimeProfileId))
                        is not { } retained) continue;
                candidates.Add((retained, ReworkIdentityWeight(source, generated, random)));
            }
            catch
            {
                // Try another complete generated shell.
            }
        }
        if (candidates.Count == 0) return false;

        foreach (var candidate in WeightedCandidateOrder(candidates, random))
        {
            try
            {
                // Name and portrait are the card's identity. Rework everything else while retaining the exact
                // current card instance so upgrade level, enchantment and other persistent per-card state survive.
                var portrait = source.EffectivePortraitDefinition.PortraitPath;
                var before = (ChaosCardModel)source.ClonePreservingMutability();
                var after = (ChaosCardModel)source.ClonePreservingMutability();
                after.ApplyFreeformDefinition(candidate);
                after.FreeformPortraitPath = portrait;
                plan = new BalanceAdjustmentPlan(before, after, "AUTO_ANTHONY_BALANCE_ADJUSTMENT_REPLACED",
                    () => modifier.ApplyDefinitionChange(source, candidate, portrait));
                return true;
            }
            catch (Exception exception)
            {
                Log.Warn($"[AutoAnthony] Could not build a rework balance adjustment: {exception.Message}");
            }
        }
        return false;
    }

    private static GeneratedCard? WithRetainedName(GeneratedCard source, GeneratedCard candidate, bool builtIn)
    {
        if (source.Name is not { } name) return candidate;
        if (builtIn && (!CardNameGenerator.NameRespectsStrikeRule(name, candidate.Tags.Contains(GeneratorCardTag.Strike),
                           candidate.Type)
                        || !CardNameGenerator.NameRespectsHangRule(name, CardEffectRules.IsHangDamageFamily(candidate.Operations))
                        || !CardNameGenerator.NameFitsCardType(name, candidate.Type)
                        || source.Operations.Any(FoolComponentRules.IsShootModifier)
                           != candidate.Operations.Any(FoolComponentRules.IsShootModifier))) return null;

        var retained = candidate with { Name = name };
        var withMelodies = builtIn ? FoolMelodyNames.ApplyPoolNameTags(retained) : FoolMelodyNames.ApplyNameTags(retained);
        return retained.Tags.SequenceEqual(withMelodies.Tags) || WithinExpandedEnvelope(withMelodies) ? withMelodies : null;
    }

    private static long ReworkIdentityWeight(ChaosCardModel source, GeneratedCard generated, Random random)
    {
        var score = 0;
        var sourceIds = source.Generated.Name?.SourceCardIds ?? [];
        var generatedIds = generated.Name?.SourceCardIds ?? [];
        score += sourceIds.Intersect(generatedIds, StringComparer.Ordinal).Count() * Param("ChangeStyle");
        if (source.Generated.Type == generated.Type) score += 2;
        if (source.Generated.Cost == generated.Cost && source.Generated.StarCost == generated.StarCost) score++;
        try
        {
            var identitySeed = random.Next();
            // These weights choose a gameplay definition. Per-peer portrait variants and external editor
            // providers are used for display, so only the stable built-in identity may influence selection.
            if (ExternalComponentCharacterApi.TryGetProfileId(source, out var profileId)
                && profileId == ComponentProfileRequest.BuiltInId(generated.Character))
            {
                var relatedIdentity = ChaosRunDefinitions.RerollEditorIdentity(generated, identitySeed,
                    includePortraitVariants: false);
                var portrait = source.EffectivePortraitDefinition;
                if (!string.IsNullOrWhiteSpace(portrait.PortraitSourceId)
                    && string.Equals(portrait.PortraitSourceId, relatedIdentity.PortraitSourceId,
                        StringComparison.OrdinalIgnoreCase)) score += 12;
                else if (string.Equals(portrait.PortraitPath, relatedIdentity.PortraitPath,
                             StringComparison.OrdinalIgnoreCase)) score += 8;
                score += sourceIds.Intersect(relatedIdentity.Name.SourceCardIds, StringComparer.Ordinal).Count() * Param("ChangeStyle", 1);
            }
        }
        catch
        {
            // A native portrait source may be missing. The name, type and printed cost still anchor the rework.
        }
        return 1L + (long)score * score;
    }

    private static IEnumerable<GeneratedCard> WeightedCandidateOrder(
        IReadOnlyList<(GeneratedCard Card, long Weight)> source, Random random)
    {
        var remaining = source.ToList();
        while (remaining.Count > 0)
        {
            var total = remaining.Sum(candidate => candidate.Weight);
            var roll = random.NextInt64(total);
            var selected = 0;
            for (; selected < remaining.Count - 1; selected++)
            {
                if (roll < remaining[selected].Weight) break;
                roll -= remaining[selected].Weight;
            }
            var candidate = remaining[selected];
            remaining.RemoveAt(selected);
            yield return candidate.Card;
        }
    }

    private static bool TryCreateRemovalPlan(BalanceAdjustmentModifier modifier, ChaosCardModel source,
        out BalanceAdjustmentPlan plan)
    {
        plan = null!;
        if (!source.IsRemovable) return false;
        try
        {
            var before = (ChaosCardModel)source.ClonePreservingMutability();
            var placeholder = source.Owner.RunState.CreateCard(ModelDb.Card<DeprecatedCard>(), source.Owner);
            plan = new BalanceAdjustmentPlan(before, placeholder,
                "AUTO_ANTHONY_BALANCE_ADJUSTMENT_REMOVED",
                () => modifier.ApplyRemoval(source));
            return true;
        }
        catch (Exception exception)
        {
            Log.Warn($"[AutoAnthony] Could not build a removal balance adjustment: {exception.Message}");
            return false;
        }
    }

    private static bool TryCreateAddedCardPlan(BalanceAdjustmentModifier modifier, Player player,
        ChaosCardModel artSource, Random random,
        out BalanceAdjustmentPlan plan)
    {
        plan = null!;
        for (var attempt = 0; attempt < Param("ChangeTries", 1); attempt++)
        {
            try
            {
                var rarity = attempt < Param("ChangeTries", 2) ? artSource.Generated.Rarity
                    : (GeneratedRarity)((int)GeneratedRarity.Common + WeightedIndex(random, "ChangeRarity"));
                var generated = NewGenerator(artSource, random.Next()).Generate(rarity);
                if (CardTinkeringApi.IsVariableX(generated)
                    || generated.Operations.Any(operation =>
                        ComponentPolicy.Multiplicity(operation) == ComponentMultiplicity.UniquePerPool)) continue;
                var outlier = CreateOutlier(generated, random);
                if (outlier is null) continue;
                ExternalComponentCharacterApi.TryGetProfileId(artSource, out var profileId);
                var poolEntryId = modifier.CreatePoolEntryId(outlier, random.Next());
                var card = AutoAnthonyFreeformCardApi.CreateForDeck(player, profileId, outlier,
                    artSource.EffectivePortraitDefinition.PortraitPath);
                card.BalancePoolEntryId = poolEntryId;
                plan = new BalanceAdjustmentPlan(null, card, "AUTO_ANTHONY_BALANCE_ADJUSTMENT_ADDED",
                    () => modifier.ApplyAddition(card, profileId, poolEntryId));
                return true;
            }
            catch
            {
                // Retry with another complete generated shell.
            }
        }
        return false;
    }

    private static GeneratedCard? CreateOutlier(GeneratedCard card, Random random)
    {
        var bounds = Bounds(card);
        if (bounds is null || bounds.Value.Minimum <= 0 || !double.IsFinite(bounds.Value.Maximum)) return null;
        var high = random.Next(100) < Param("ChangeHigh");
        var target = high
            ? bounds.Value.Maximum * (Factor("ChangeScale") + random.NextDouble() * Factor("ChangeScale", 1))
            : bounds.Value.Minimum * (Factor("ChangeScale", 2) + random.NextDouble() * Factor("ChangeScale", 3));
        var current = card;
        for (var attempt = 0; attempt < Param("ChangeTries", 3); attempt++)
        {
            var analysis = CardTinkeringApi.Analyze(current,
                new CardTinkeringEvaluationOptions(BalancedValues(), null));
            if (high
                    ? analysis.Budget.NetValue > bounds.Value.Maximum
                      && analysis.Budget.NetValue <= bounds.Value.Maximum * Factor("ChangeBand")
                    : analysis.Budget.NetValue >= bounds.Value.Minimum * Factor("ChangeBand", 1)
                      && analysis.Budget.NetValue < bounds.Value.Minimum)
                return current;
            var scale = Math.Clamp(target / Math.Max(1d, analysis.Budget.NetValue), Factor("ChangeStep"), Factor("ChangeStep", 1));
            if (!TryScalePositiveValues(current, analysis, scale, out current)) return null;
        }
        return null;
    }

    private static bool TryScalePositiveValues(GeneratedCard card, CardTinkeringCardAnalysis analysis,
        double scale, out GeneratedCard adjusted)
    {
        adjusted = card;
        var operations = card.Operations.ToArray();
        var changed = false;
        foreach (var component in analysis.Components.Where(component => !component.IsNegative
                                                                        && !component.IsTrigger
                                                                        && component.AtomicValue > 0d))
        foreach (var value in CardTinkeringApi.GetEditableValues(operations[component.OperationIndex])
                     .Where(value => !value.IsXOffset && value.Value > 0))
        {
            var scaled = Math.Clamp((int)Math.Round(value.Value * scale, MidpointRounding.AwayFromZero),
                Math.Max(1, value.Minimum), value.Maximum);
            if (scaled == value.Value || !CardTinkeringApi.TrySetEditableValue(
                    operations[component.OperationIndex], value.Id, scaled, out var operation)) continue;
            operations[component.OperationIndex] = operation;
            changed = true;
        }
        if (!changed) return false;
        adjusted = Rebuild(card, operations);
        return true;
    }

    private static GeneratedCard Rebuild(GeneratedCard card, IReadOnlyList<GeneratorOperation> operations) =>
        CardTinkeringApi.RebuildForRules(card, operations,
            GenerationPolicies.Current == GenerationPolicies.Default ? GenerationExclusions.Default
                : GenerationRuleSettings.ForRun(ChaosRunDefinitions.CurrentOptions).RulesFor(card.Character),
            card.Upgrade?.Effects.Where(effect => effect.OperationIndex is not null).ToArray());

    private static bool WithinExpandedEnvelope(GeneratedCard card)
    {
        if (CardTinkeringApi.IsVariableX(card))
            return VariableXCardBalance.GenerationCheckpoints.All(x => WithinExpandedEnvelopeAtX(card, x));
        var analysis = CardTinkeringApi.Analyze(card,
            new CardTinkeringEvaluationOptions(BalancedValues(), null));
        var bounds = Bounds(card);
        return bounds is not null
               && analysis.Budget.NetValue >= bounds.Value.Minimum * ExpandedLowerFactor
               && analysis.Budget.NetValue <= bounds.Value.Maximum * ExpandedUpperFactor;
    }

    private static bool WithinExpandedEnvelopeAtX(GeneratedCard card, int x)
    {
        var analysis = CardTinkeringApi.AnalyzeAtX(card, x, BalancedValues());
        var materialized = VariableXCardBalance.MaterializeOperations(card.Operations, x);
        var projected = card with
        {
            Cost = card.Cost < 0 ? x : card.Cost,
            StarCost = card.HasStarCostX ? x : card.StarCost,
            HasStarCostX = false,
            Operations = materialized
        };
        var bounds = Bounds(projected);
        return bounds is not null
               && analysis.Budget.NetValue >= bounds.Value.Minimum * ExpandedLowerFactor
               && analysis.Budget.NetValue <= bounds.Value.Maximum * ExpandedUpperFactor;
    }

    private static (double Minimum, double Maximum)? Bounds(GeneratedCard card)
    {
        var analysis = CardTinkeringApi.Analyze(card,
            new CardTinkeringEvaluationOptions(BalancedValues(), null));
        if (double.IsNaN(analysis.Budget.EffectiveCost)) return null;
        var powerFactor = ComponentAssemblyGenerator.PowerOneShotBudgetFactorForTinkering(
            card.Operations, card.Type);
        var bounds = ComponentAssemblyGenerator.WholeCardBudgetBounds(card.Rarity,
            analysis.Budget.EffectiveCost, Math.Max(1, analysis.Budget.PositiveRewardFields),
            powerFactor: powerFactor, balancedValues: BalancedValues(), character: card.Character);
        return (bounds.Minimum, analysis.Budget.OrdinaryUpperBound);
    }

    private static RandomCardGenerator NewGenerator(GeneratedCharacter character, int seed)
    {
        var options = ChaosRunDefinitions.CurrentOptions;
        var preset = GenerationRuleSettings.ForRun(options);
        var rules = preset.RulesFor(character);
        return new(new ComponentProfileRequest(character, options.UltimateChaos), rules, seed,
            false, false, BalancedValues(), false, preset.Profile(character));
    }

    private static RandomCardGenerator NewGenerator(ChaosCardModel source, int seed)
    {
        if (!ExternalComponentCharacterApi.TryGetProfileId(source, out var profileId)
            || !ComponentApi.TryGetProfileRequest(profileId,
                ChaosRunDefinitions.ActiveUltimateChaos, out var request))
            return NewGenerator(source.Generated.Character, seed);
        return new RandomCardGenerator(request, seed, balancedValues: BalancedValues(),
            randomizeNumericValues: false);
    }

    private static bool BalancedValues() => !ChaosRunDefinitions.IsRunActive
                                           || ChaosRunDefinitions.ActiveNumericBalanceOptimization;

    private static bool PreferStrengthening(Random random) => random.NextDouble() < 0.56d;

    private static void Shuffle<T>(IList<T> list, Random random)
    {
        for (var index = list.Count - 1; index > 0; index--)
        {
            var other = random.Next(index + 1);
            (list[index], list[other]) = (list[other], list[index]);
        }
    }

    private enum ChangeKind
    {
        Numeric, PromoteUpgrade, DemoteBase, Exhaust, Cost, Rework, Addition, Removal
    }
}
