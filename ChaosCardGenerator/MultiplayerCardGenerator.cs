namespace ChaosCardGenerator;

internal static class MultiplayerCardGenerator
{
    private enum Variant { SharedCreation, PassAfterPlay, TeamPower }

    private static readonly string[] CombatPayoffs = ["T:D", "N:AllD", "N:RandomD", "N:B", "N:Draw"];
    private static readonly string[] PlayerPayoffs = ["N:B", "N:Draw", "N:Dex", "N:Thorns"];
    private static readonly Lazy<GeneratorOperation[]> AllAtoms = new(() =>
        Enum.GetValues<GeneratedCharacter>().SelectMany(role => CharacterComponentCatalogs.Get(role).Atoms)
            .Select(CreateOperation).ToArray());

    internal static GeneratedCard[] Generate(GeneratedCharacter character, int seed, bool chaos, bool balanced,
        bool randomized, bool ancientFuel, IReadOnlyList<GeneratedCard> ordinaryCards)
    {
        var random = new Random(seed);
        var catalog = CharacterComponentCatalogs.Get(character, chaos);
        var nativeNames = catalog.Recipes.Select(recipe => (recipe.ChineseTitle, recipe.EnglishTitle));
        var names = ordinaryCards.Where(card => card.Name is not null)
            .Select(card => (card.Name!.Chinese, card.Name.English)).Concat(nativeNames).ToArray();
        var usedChinese = names.Select(name => name.Item1).ToHashSet(StringComparer.Ordinal);
        var usedEnglish = names.Select(name => name.Item2).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var signatures = new HashSet<string>(StringComparer.Ordinal);
        var poolUnique = new HashSet<string>(StringComparer.Ordinal);
        var cards = new List<GeneratedCard>();
        var variants = Enum.GetValues<Variant>().OrderBy(_ => random.Next()).ToArray();
        var rarities = MultiplayerCardOperations.Rarities(character);
        var allAtoms = AllAtoms.Value;
        var roleAtoms = catalog.Atoms.Select(CreateOperation).ToArray();
        GeneratorOperation[] ForTemplates(IEnumerable<string> templates) => templates
            .SelectMany(template => allAtoms.Where(operation => operation.Template == template).Take(2)).ToArray();
        var combatPayoffs = ForTemplates(CombatPayoffs);
        var playerPayoffs = ForTemplates(PlayerPayoffs);
        var powerPayoffs = playerPayoffs.Concat(ForTemplates(["N:AllD", "N:RandomD"])).ToArray();
        var damagePayoffs = combatPayoffs.Where(CardEffectRules.IsEnemyDamage).ToArray();
        // Shared copies and The Ball-style combat damage growth are multiplayer building blocks for every color.
        // Other derivatives are drawn from the role's ordinary catalog, which already handles Ultimate Chaos.
        var creations = roleAtoms.Where(operation => MultiplayerCardOperations.CanCreateForTeam(operation)
                && CardEffectRules.IsBeneficialEffect(operation))
            .Concat(allAtoms.Where(operation => CardEffectRules.IsCopyThisCardToDiscard(operation)
                && !CardEffectRules.IsZeroCostCopyThisCardToDiscard(operation)).Take(1))
            .DistinctBy(operation => operation.Template).Select(BindDerivative).ToArray();
        var growth = ForTemplates(["I:IncreaseDamageThisCombat"])[0];
        var triggers = roleAtoms.Where(MultiplayerCardOperations.CanArmForTeam)
            .Concat(allAtoms.Where(operation => operation.Template is "A:turnStart" or "A:whenCardPlayed"))
            .DistinctBy(operation => operation.RuntimeSpec!.Trigger!.Kind).ToArray();
        var partyTriggers = triggers.Where(MultiplayerCardOperations.CanListenToParty).ToArray();

        for (var slot = 0; slot < rarities.Length; slot++)
        {
            var variant = variants[slot % variants.Length];
            for (var attempt = 0; ; attempt++)
            {
                if (attempt == 200)
                    throw new InvalidOperationException($"Could not fit multiplayer slot {character}/{slot} ({variant}).");
                var cost = random.Next(4) == 0 ? 2 : 1;
                GeneratorOperation[] operations;
                switch (variant)
                {
                    case Variant.SharedCreation:
                        var creation = Choose(creations, random);
                        operations = [Choose(combatPayoffs, random),
                            MultiplayerCardOperations.WithFlag(creation, MultiplayerCardOperations.AllPlayers)];
                        break;
                    case Variant.PassAfterPlay:
                        var host = Choose(damagePayoffs, random);
                        var destination = random.Next(3) switch
                        {
                            0 => MultiplayerCardOperations.PassToDraw,
                            1 => MultiplayerCardOperations.PassToHand,
                            _ => MultiplayerCardOperations.PassToDiscard
                        };
                        operations = [host, MultiplayerCardOperations.WithFlag(growth, destination)];
                        break;
                    default:
                        var observeParty = random.Next(2) == 0;
                        var trigger = Choose(observeParty ? partyTriggers : triggers, random);
                        var payoffs = observeParty ? powerPayoffs : playerPayoffs;
                        var payoff = Choose(trigger.RuntimeSpec!.Trigger!.Kind is "turn_end" or "card_drawn"
                            ? payoffs.Where(operation => operation.Template != "N:Draw").ToArray()
                            : payoffs, random);
                        operations =
                        [
                            observeParty ? MultiplayerCardOperations.WithFlag(trigger, MultiplayerCardOperations.PartyEvents) : trigger,
                            (observeParty ? payoff : MultiplayerCardOperations.WithFlag(payoff, MultiplayerCardOperations.PartyRewards))
                                with { Parameters = new Dictionary<string, int> { ["triggerIndex"] = 0 } }
                        ];
                        break;
                }
                var rarity = rarities[slot];
                var type = variant == Variant.TeamPower ? GeneratedCardType.Power
                    : CardEffectRules.HasAttackClassifyingDamage(operations) ? GeneratedCardType.Attack
                    : GeneratedCardType.Skill;
                var target = operations.Any(CardEffectRules.RequiresSingleEnemyTarget)
                    ? TargetMode.SingleEnemy : TargetMode.Other;
                var tags = GeneratedCardTagPolicy.NormalizeOperationDerivedTags([], operations);
                if (!CardEffectRules.ClampNumericSelfCostReductionAmounts(cost, operations)) continue;
                if (!ComponentAssemblyGenerator.ApplyWholeCardBudgetEnvelope(operations, rarity, cost, type,
                        tags, hasPrintedResourceCost: true, balanced, character, chaos, baseEnergyCost: cost))
                    continue;
                var card = new GeneratedCard(cost, type, target, rarity,
                    CardDescriptionRenderer.Render(operations), tags, operations,
                    EnglishDescription: EnglishCardDescriptionRenderer.Render(operations), Character: character,
                    UnifiedChaos: chaos);
                var keys = operations.Select(ComponentPolicy.PoolUniqueKey).OfType<string>().ToArray();
                var identity = GeneratedCardEffectIdentity.TemplateSignature(card);
                if (keys.Any(poolUnique.Contains) || signatures.Contains(identity)) continue;
                try
                {
                    var upgrade = CardUpgradeGenerator.Generate(card, random, chaos);
                    if (upgrade.Effects.Count == 0) continue;
                    card = Finish(card with { Upgrade = upgrade }, catalog, random, usedChinese, usedEnglish);
                    CardTemplateValidator.Validate(card);
                }
                catch (InvalidOperationException) { continue; }
                signatures.Add(identity);
                poolUnique.UnionWith(keys);
                usedChinese.Add(card.Name!.Chinese);
                usedEnglish.Add(card.Name.English);
                cards.Add(card);
                break;
            }
        }

        if (!randomized) return cards.ToArray();
        var randomizer = new RandomCardGenerator(character, random.Next(), chaos, ancientFuel, balancedValues: balanced);
        return cards.Select(randomizer.RandomizeMultiplayerCard).ToArray();
    }

    private static GeneratedCard Finish(GeneratedCard card, IComponentCatalog catalog, Random random,
        ISet<string> usedChinese, ISet<string> usedEnglish)
    {
        var name = CardNameGenerator.FindAvailableName(catalog, card, random, usedChinese, usedEnglish);
        return OperationRuntimeSpecCompiler.Attach(FoolMelodyNames.ApplyNameTags(card with { Name = name }));
    }

    private static GeneratorOperation BindDerivative(GeneratorOperation operation)
    {
        if (DerivativeSlotCatalog.Source(operation.Template) is not { } derivative
            || operation.LocalizedText is not { } localized) return operation;
        var spec = OperationRuntimeSpecCompiler.WithDerivativeReference(operation.RuntimeSpec!, derivative.Id);
        var sourceEnglish = EnglishCardDescriptionRenderer.OperationTextCore(operation);
        var slotted = operation with
        {
            DerivativeId = derivative.Id,
            DerivativeEnchantmentId = DerivativeSlotCatalog.ResolveEnchantment(null, null, operation.Template)?.Id,
            RuntimeSpec = spec
        };
        var bound = DerivativeSlotCatalog.BindSourceLocalizedText(slotted, localized, sourceEnglish, spec);
        return slotted with { ChineseText = bound.RenderChinese(spec), LocalizedText = bound };
    }

    private static GeneratorOperation CreateOperation(ComponentAtom atom) =>
        new(atom.Template, atom.Scope, atom.ChineseText, new Dictionary<string, int>(),
            atom.CardReference == CardReferenceRequirement.ThisCard ? "thisCard" : null,
            atom.RequiresSingleTarget, RuntimeSpec: OperationRuntimeSpecCompiler.GetOrCompile(atom),
            LocalizedText: atom.LocalizedText,
            LocalizationId: ComponentLocalizationApi.TryGet(atom.SemanticId, out _) ? atom.SemanticId : null);

    private static T Choose<T>(IReadOnlyList<T> entries, Random random) => entries[random.Next(entries.Count)];
}
