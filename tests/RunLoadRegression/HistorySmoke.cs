using System.IO.Compression;
using System.Text.Json.Nodes;
using AutoAnthony;
using ChaosCardGenerator;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

internal static class HistorySmoke
{
    internal static void Verify(SceneTree tree)
    {
        var pools = ChaosRunDefinitions.GetAllCards();
        var originalState = (ChaosRunDefinitions.IsRunActive, ChaosRunDefinitions.ActiveSeed,
            ChaosRunDefinitions.AncientFuelActive, ChaosRunDefinitions.ActiveNumericRandomMode);
        var canonical = (ChaosCardModel)ChaosCardRegistry.Canonical(GeneratedCharacter.Regent, 0);
        var canonicalDefinition = canonical.Definition;
        var cardsTable = LocManager.Instance.GetTable("cards");
        var templateKey = canonical.Id.Entry + ".description";
        var liveRaw = cardsTable.HasEntry(templateKey) ? cardsTable.GetRawText(templateKey) : null;
        var liveTitle = cardsTable.GetRawText(canonical.Id.Entry + ".title");
        var history = NRunHistory.Create() ?? throw new InvalidOperationException("History scene not available.");
        tree.Root.AddChild(history);
        try
        {
            var deck = history.GetNode<NDeckHistory>("%DeckHistory");
            var lookup = AccessTools.Field(typeof(NDeckHistory), "_allCards");
            List<CardModel> Show(RunHistory value)
            {
                AccessTools.Method(typeof(NRunHistory), "DisplayRun").Invoke(history, [value]);
                return (List<CardModel>)lookup.GetValue(deck)!;
            }

            var unsupported = ChaosCardRegistry.Canonical(GeneratedCharacter.Regent, 1).Id;
            var sharp = ModelDb.Enchantment<Sharp>().Id;
            var saved = new SerializableCard
            {
                Id = canonical.Id,
                CurrentUpgradeLevel = 1,
                Enchantment = new SerializableEnchantment { Id = sharp, Amount = 2 },
                FloorAddedToDeck = 3
            };
            var vanilla = new SerializableCard { Id = ModelDb.Card<StrikeRegent>().Id };
            var pageA = Page("AA_HISTORY_ALPHA", saved, vanilla, unsupported,
                Modifier(pools, "AA_HISTORY_ALPHA", canonical.Id, "Historical Alpha", 1, 2, 9, ancient: true));
            var pageB = Page("AA_HISTORY_BETA", saved, vanilla, unsupported,
                Modifier(pools, "AA_HISTORY_BETA", canonical.Id, "Historical Beta", 2, -1, 19, ancient: false));

            var cards = Show(pageA);
            var alpha = (ChaosCardModel)cards[0];
            CheckMissingAndVanilla(cards, vanilla.Id!);
            var alphaText = CheckCard(alpha, "Historical Alpha", 1, 2, 9, ancient: true, sharp);
            var rawAlpha = alpha.Description;
            AccessTools.Method(typeof(NRunHistory), "OnSubmenuHidden").Invoke(history, []);
            var playerIcon = AccessTools.Field(typeof(NRunHistory), "_selectedPlayerIcon").GetValue(history);
            AccessTools.Method(typeof(NRunHistory), "SelectPlayer").Invoke(history, [playerIcon]);
            CheckCard((ChaosCardModel)cards[0], "Historical Alpha", 1, 2, 9, ancient: true, sharp);
            var cardsB = Show(pageB);
            CheckMissingAndVanilla(cardsB, vanilla.Id!);
            CheckCard((ChaosCardModel)cardsB[0], "Historical Beta", 2, -1, 19, ancient: false, sharp);
            var legacy = Page("AA_HISTORY_LEGACY", saved, vanilla, unsupported,
                Modifier(pools, "AA_HISTORY_LEGACY", canonical.Id, "Historical Legacy", 2, -1, 19, ancient: false,
                    legacy: true));
            CheckCard((ChaosCardModel)Show(legacy)[0], "Historical Legacy", 2, -1, 19, ancient: false, sharp);

            var corrupt = Modifier(pools, "AA_HISTORY_CORRUPT", canonical.Id, "Historical Invalid", 1, 2, 9, ancient: true);
            corrupt.Props!.strings![0] = new SavedProperties.SavedProperty<string>("PoolSnapshot", "AA1:not valid base64");
            foreach (var missing in new[]
                     {
                         Page("AA_HISTORY_CORRUPT", saved, vanilla, unsupported, corrupt),
                         Page("AA_HISTORY_NONE", saved, vanilla, unsupported, modifier: null)
                     })
            {
                var missingCards = Show(missing);
                if (missingCards[0] is not DeprecatedCard)
                    throw new InvalidOperationException("A missing snapshot inherited the previous history page.");
                CheckMissingAndVanilla(missingCards, vanilla.Id!);
            }
            history.OnSubmenuClosed();
            var scope = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.Patches.RunHistoryCards", true)!;
            if (AccessTools.Method(scope, "PageFor").Invoke(null, [deck]) is not null)
                throw new InvalidOperationException("A closed history submenu retained the page snapshot.");
            if (!ReferenceEquals(SaveUtil.CardOrDeprecated(canonical.Id), canonical)
                || !ReferenceEquals(canonical.Definition, canonicalDefinition)
                || pools.Any(pair => !ReferenceEquals(pair.Value, ChaosRunDefinitions.GetCards(pair.Key)))
                || originalState != (ChaosRunDefinitions.IsRunActive, ChaosRunDefinitions.ActiveSeed,
                    ChaosRunDefinitions.AncientFuelActive, ChaosRunDefinitions.ActiveNumericRandomMode)
                || liveRaw != (cardsTable.HasEntry(templateKey) ? cardsTable.GetRawText(templateKey) : null)
                || liveTitle != cardsTable.GetRawText(canonical.Id.Entry + ".title"))
                throw new InvalidOperationException("Browsing history changed live pool or localization state.");
            if (alpha.GetDescriptionForPile(PileType.Deck) != alphaText || !rawAlpha.GetRawText().Contains(FuelName(ancient: true)))
                throw new InvalidOperationException("A previously materialized history card lost its definition after navigation.");
            GD.Print("AA_SMOKE_HISTORY_PASS shared slot across sparse and legacy pages, rejected and absent snapshots, stored art, native upgrade/enchantment, and unchanged live state");
        }
        finally
        {
            history.QueueFree();
        }
    }

    private static void CheckMissingAndVanilla(List<CardModel> cards, ModelId vanilla)
    {
        if (cards.Count != 3 || cards[1] is not DeprecatedCard || cards[2].Id != vanilla)
            throw new InvalidOperationException("The history placeholder or native card did not resolve correctly.");
    }

    private static string CheckCard(ChaosCardModel card, string name, int energy, int stars, int damage,
        bool ancient, ModelId sharp)
    {
        var suffix = ancient ? "alpha" : "beta";
        var text = card.GetDescriptionForPile(PileType.Deck);
        if (card.Title != name + "+" || card.EnergyCost.GetWithModifiers(CostModifiers.None) != energy || card.BaseStarCost != stars
            || card.Definition.PortraitVariantId != suffix || !card.IsUpgraded || card.Enchantment?.Id != sharp
            || card.Enchantment.Amount != 2 || OperationRuntimeSpecCompiler.FixedValue(card.Generated.Operations[0], "damage") != damage
            || !card.DynamicVars.TryGetValue("Damage0", out var damageVar) || damageVar.BaseValue != damage + 2
            || text.Contains(":diff()") || !text.Contains(FuelName(ancient))
            || text.Contains(FuelName(ancient: true)) != ancient)
            throw new InvalidOperationException($"The history card did not use its saved definition: {name}, "
                + $"displayed={card.Title}, energy={card.EnergyCost.GetWithModifiers(CostModifiers.None)}, "
                + $"stars={card.BaseStarCost}, portrait={card.Definition.PortraitVariantId}, text={text}");
        if (!card.HoverTips.OfType<CardHoverTip>().Any(tip => ancient ? tip.Card is AncientFuel : tip.Card is Fuel)
            || card.HoverTips.Any(tip => tip.Id.Contains("NUMERIC_RANDOM_MODE_HOVER_TITLE")) != ancient)
            throw new InvalidOperationException("Historical fuel or generation-mode hover tip used live flags.");
        return text;
    }

    private static string FuelName(bool ancient)
    {
        var chinese = LocManager.Instance.Language is "zhs" or "zht";
        return ancient ? (chinese ? "先古燃料" : "Ancient Fuel") : (chinese ? "燃料" : "Fuel");
    }

    private static RunHistory Page(string seed, SerializableCard saved, SerializableCard vanilla, ModelId unsupported,
        SerializableModifier? modifier) => new()
    {
        Seed = seed,
        WasAbandoned = true,
        Players = [new RunHistoryPlayer
        {
            Character = ModelDb.Character<Regent>().Id, Id = PlatformUtil.GetLocalPlayerId(default),
            Deck = [saved, new SerializableCard { Id = unsupported }, vanilla]
        }],
        Modifiers = modifier is null ? [] : [modifier]
    };

    private static SerializableModifier Modifier(
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools, string seed,
        ModelId id, string name, int cost, int stars, int damage, bool ancient, bool legacy = false)
    {
        var baseDefinition = pools[GeneratedCharacter.Regent][0];
        GeneratorOperation FromCatalog(GeneratedCharacter character, string template)
        {
            var atom = CharacterComponentCatalogs.Get(character).Atoms.First(value => value.Template == template);
            return new GeneratorOperation(template, atom.Scope, atom.ChineseText, new Dictionary<string, int>(),
                RequiresSingleTarget: atom.RequiresSingleTarget, RuntimeSpec: OperationRuntimeSpecCompiler.GetOrCompile(atom),
                LocalizedText: atom.LocalizedText);
        }
        var damageOperation = FromCatalog(GeneratedCharacter.Ironclad, "T:D");
        if (!OperationRuntimeSpecCompiler.TryReplacePrimaryExplicitFixedValue(damageOperation, damage, out damageOperation))
            throw new InvalidOperationException("History fixture missing damage.");
        var fuel = FromCatalog(GeneratedCharacter.Defect, "D:TransformStatusesToFuel") with { DerivativeId = "fuel" };
        var operations = new[] { damageOperation, fuel };
        var upgrade = new CardUpgradePlan(cost, [new(CardUpgradeKind.IncreaseNumber, 0, 2, "damage")], "", [], "");
        var card = new GeneratedCard(cost, GeneratedCardType.Attack, TargetMode.SingleEnemy, baseDefinition.Card.Rarity,
            CardDescriptionRenderer.Render(operations), [], operations, new GeneratedCardName(name, name, []),
            upgrade, EnglishCardDescriptionRenderer.Render(operations), GeneratedCharacter.Regent, stars);
        var sparse = new Dictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>>
        {
            [GeneratedCharacter.Regent] = [baseDefinition with
            {
                Card = card, RuntimeSpecs = operations.Select(OperationRuntimeSpecCompiler.RequireStructured).ToArray(),
                UpgradeValueSlots = ["damage"], PortraitVariantId = ancient ? "alpha" : "beta"
            }]
        };
        var modifier = ChaosPoolSnapshot.ToHistorySerializableModifier([GeneratedCharacter.Regent], seed, sparse, [id], out var count);
        if (modifier is null || count != 1) throw new InvalidOperationException("History fixture is not a one-card compact snapshot.");
        var encoded = modifier.Props!.strings![0].value;
        using var compressed = new MemoryStream(Convert.FromBase64String(encoded[4..]));
        using var input = new GZipStream(compressed, CompressionMode.Decompress);
        var snapshot = JsonNode.Parse(input)!.AsObject();
        snapshot["ancientFuel"] = ancient;
        snapshot["numericRandomMode"] = ancient;
        if (legacy)
        {
            snapshot["schema"] = 5;
            var savedCard = snapshot["pools"]![0]!["cards"]![0]!.AsObject();
            savedCard.Remove("runtimeSpecs");
            savedCard.Remove("upgradeValueSlots");
        }
        using var output = new MemoryStream();
        using (var zipped = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            System.Text.Json.JsonSerializer.Serialize(zipped, snapshot);
        modifier.Props.strings[0] = new SavedProperties.SavedProperty<string>("PoolSnapshot", "AA1:" + Convert.ToBase64String(output.ToArray()));
        return modifier;
    }
}
