using Godot;
using HarmonyLib;
using ChaosCardGenerator;
using AutoAnthony.Multiplayer;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.ValueProps;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace AutoAnthony.Patches;

internal static class StartupDevelopmentAudit
{
    internal static void CheckConfiguration()
    {
        try
        {
            ChaosModSettings.AuditCompatibility();
            SurpriseModeUi.AuditTextMasking();
            PoolGenerationPolicy.Validate();
            ChaosOperationExecutor.AuditDerivativeProducerCoverage();
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Startup configuration self-audit failed without blocking startup: {exception}");
        }
    }

    internal static void Run()
    {
        DumpExternalNameCatalogIfRequested();
        LogDistributionAuditIfRequested();
        RunExternalStressAuditIfRequested();
        OptionalActSelectionFrameworkCompatibility.LogStatus();

        if (!string.Equals(System.Environment.GetEnvironmentVariable("AUTOANTHONY_STARTUP_AUDIT"), "1",
                StringComparison.Ordinal))
            return;
        HistorySnapshotOptimizer.AuditIsolation();
        ChaosRunDefinitions.AuditPortraitSourceCompatibility();
        AuditAncientFuel();
        AuditAncientRelicCardRouting();
        AuditLibraryCards();
        AuditPowerDescriptionProjection();
        AuditRestoredDefinitionCache();
        AuditCombatUpgradeOperations();
        AuditGeneratedCardAfflictions();
        MultiplayerGenerationModePatch.AuditPreparationProtocol();
        const string numericRandomMultiplayerSeed = "AUTOANTHONY_NUMERIC_RANDOM_MULTIPLAYER_AUDIT";
        ChaosRunDefinitions.ActivateForStartupAudit(
            [GeneratedCharacter.Ironclad, GeneratedCharacter.Regent],
            numericRandomMultiplayerSeed, randomizeNumericValues: true);
        ChaosPoolSnapshot.AuditAuthoritativeMultiplayerRoundTrip(
            [GeneratedCharacter.Ironclad, GeneratedCharacter.Regent], numericRandomMultiplayerSeed,
            ChaosRunDefinitions.GetAllCards());
        Log.Info("[AutoAnthony] Numeric-random authoritative multiplayer snapshot audit passed.");
        ChaosRunDefinitions.ActivateForStartupAudit(
            [GeneratedCharacter.Ironclad, GeneratedCharacter.Silent, GeneratedCharacter.Defect,
                GeneratedCharacter.Necrobinder, GeneratedCharacter.Regent],
            "AUTOANTHONY_FULL_STARTUP_AUDIT");
        AuditRunReplacement(auditPoolQuotas: true);
        AuditExternalCatalogs();
        ChaosDerivativeResolver.AuditEnchantmentCompatibility();
        AuditEnergyIconTemplates();
        ChaosPoolSnapshot.AuditRoundTrip([GeneratedCharacter.Ironclad, GeneratedCharacter.Silent],
            "IRONCLAD_CHAOS_LIBRARY_PREVIEW", ChaosRunDefinitions.GetAllCards());
        AuditExecutionRouting();
        Audit(GeneratedCharacter.Ironclad);
        Audit(GeneratedCharacter.Silent);
        Audit(GeneratedCharacter.Defect);
        Audit(GeneratedCharacter.Necrobinder);
        Audit(GeneratedCharacter.Regent);
        Audit(GeneratedCharacter.Colorless);
        Log.Info("[AutoAnthony] Full startup audit passed for all character and Colorless pools.");
    }

    private static void AuditAncientFuel()
    {
        var fuel = ModelDb.Card<Fuel>();
        var ancientFuel = ModelDb.Card<AncientFuel>();
        var failures = new List<string>();
        if (ancientFuel.Type != CardType.Skill) failures.Add($"type={ancientFuel.Type}");
        if (ancientFuel.Rarity != CardRarity.Token) failures.Add($"rarity={ancientFuel.Rarity}");
        if (ancientFuel.TargetType != TargetType.Self) failures.Add($"target={ancientFuel.TargetType}");
        if (!ancientFuel.ShouldShowInCardLibrary) failures.Add("library=false");
        if (ancientFuel.Pool is not TokenCardPool) failures.Add($"pool={ancientFuel.Pool.GetType().Name}");
        if (fuel.Pool is not TokenCardPool) failures.Add($"fuelPool={fuel.Pool.GetType().Name}");
        if (!ModelDb.AllCards.Contains(ancientFuel)) failures.Add("missingFromModelDbAllCards");
        if (!ancientFuel.Pool.AllCards.Contains(ancientFuel)) failures.Add("missingFromTokenPool");
        if (!ancientFuel.Keywords.Contains(CardKeyword.Exhaust)) failures.Add("missingExhaust");
        if (ancientFuel.DynamicVars.Energy.IntValue != 1) failures.Add($"energy={ancientFuel.DynamicVars.Energy.IntValue}");
        if (ancientFuel.DynamicVars.Cards.IntValue != 1) failures.Add($"cards={ancientFuel.DynamicVars.Cards.IntValue}");
        if (ancientFuel.PortraitPath != fuel.PortraitPath) failures.Add("portraitMismatch");
        if (failures.Count > 0)
            throw new InvalidOperationException(
                $"Ancient Fuel canonical model audit failed: {string.Join(", ", failures)}.");
        var upgraded = ancientFuel.ToMutable();
        CardCmd.Upgrade(upgraded);
        if (upgraded.DynamicVars.Energy.IntValue != 1 || upgraded.DynamicVars.Cards.IntValue != 2)
            throw new InvalidOperationException("Ancient Fuel upgrade audit failed.");

        const int sampleSize = 10_000;
        var hits = Enumerable.Range(0, sampleSize)
            .Count(index => ChaosRunDefinitions.ShouldUseAncientFuel($"ANCIENT_FUEL_AUDIT_{index}"));
        if (hits is < 850 or > 1_150)
            throw new InvalidOperationException($"Ancient Fuel 10% seed distribution audit failed: {hits}/{sampleSize}.");
    }

    private static void AuditGeneratedCardAfflictions()
    {
        var player = Player.CreateForNewRun<Ironclad>(UnlockState.all, ulong.MaxValue - 147);
        player.ResetCombatState();
        var combatState = new CombatState();
        combatState.AddPlayer(player);

        foreach (var character in Enum.GetValues<GeneratedCharacter>())
        {
            foreach (var canonical in Enumerable.Range(0, ChaosRunDefinitions.CountFor(character))
                         .Select(slot => ChaosCardRegistry.Canonical(character, slot)))
            {
                var card = (ChaosCardModel)combatState.CreateCard(canonical, player);
                player.PlayerCombatState!.DrawPile.AddInternal(card, silent: true);
                AuditAffliction<Hexed>(card, 2);
                AuditAffliction<Bound>(card, 3);
                player.PlayerCombatState.DrawPile.RemoveInternal(card, silent: true);
            }
        }

        var recoveryProbe = (ChaosCardModel)combatState.CreateCard(
            ChaosCardRegistry.Canonical(GeneratedCharacter.Ironclad, 0), player);
        player.PlayerCombatState!.DrawPile.AddInternal(recoveryProbe, silent: true);
        ChaosAfflictionCompatibility.Audit(recoveryProbe);
        player.PlayerCombatState.DrawPile.RemoveInternal(recoveryProbe, silent: true);

        Log.Info("[AutoAnthony] Generated-card Hexed/Bound affliction lifecycle audit passed.");
    }

    private static void AuditAffliction<T>(ChaosCardModel card, int amount) where T : AfflictionModel
    {
        var affliction = ModelDb.Affliction<T>().ToMutable();
        card.AfflictInternal(affliction, amount);
        if (card.Affliction is not T || card.Affliction.Amount != amount)
            throw new InvalidOperationException($"{card.Id} failed to apply {typeof(T).Name}.");
        _ = card.GetDescriptionForPile(PileType.Draw);
        _ = card.HoverTips.ToArray();
        var clone = card.CreateClone();
        if (clone.Affliction is not T || clone.Affliction.Amount != amount)
            throw new InvalidOperationException($"{card.Id} failed to clone {typeof(T).Name}.");
        // Afflictions are combat-only models and the base game deliberately does not put them in SerializableCard;
        // multiplayer references the already-subscribed combat card instead. Clone coverage is the relevant model
        // compatibility check here.
        card.ClearAfflictionInternal();
        if (card.Affliction is not null)
            throw new InvalidOperationException($"{card.Id} failed to clear {typeof(T).Name}.");
    }

    private static void AuditAncientRelicCardRouting()
    {
        // The Ancient-event page reads canonical relic descriptions before it creates player-owned option copies.
        // Keep this in the production startup audit so an Owner access from a description patch cannot regress into
        // a CanonicalModelException that only appears when the player reaches Orobas/Darv.
        foreach (var relic in new RelicModel[] { ModelDb.Relic<ArchaicTooth>(), ModelDb.Relic<DustyTome>() })
        {
            var description = relic.DynamicDescription.GetFormattedText();
            var eventDescription = relic.DynamicEventDescription.GetFormattedText();
            if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(eventDescription))
                throw new InvalidOperationException($"{relic.Id} canonical description audit failed.");
        }

        foreach (var character in new[]
                 {
                     GeneratedCharacter.Ironclad, GeneratedCharacter.Silent, GeneratedCharacter.Defect,
                     GeneratedCharacter.Necrobinder, GeneratedCharacter.Regent, GeneratedCharacter.Fool
                 })
        {
            var firstAncientSlot = ChaosRunDefinitions.CountFor(character) - ChaosRunDefinitions.AncientCount;
            var firstCard = ChaosCardRegistry.Canonical(character, firstAncientSlot);
            var secondCard = ChaosCardRegistry.Canonical(character, firstAncientSlot + 1);
            var first = firstCard.Id;
            var second = secondCard.Id;
            if (!ChaosAncientRelics.IsStoredGeneratedCard(first)
                || !ChaosAncientRelics.IsStoredGeneratedCard(second)
                || first == second)
                throw new InvalidOperationException($"Generated Ancient relic routing audit failed for {character}.");

            var originalToothCard = ChaosAncientRelics.OriginalAncientCanonical(character, 0);
            var originalTomeCard = ChaosAncientRelics.OriginalAncientCanonical(character, 1);
            var transcendenceIds = ArchaicTooth.TranscendenceCards.Select(card => card.Id).ToHashSet();
            if (originalToothCard.Rarity != CardRarity.Ancient
                || originalTomeCard.Rarity != CardRarity.Ancient
                || originalToothCard.Id == originalTomeCard.Id
                || !transcendenceIds.Contains(originalToothCard.Id)
                || transcendenceIds.Contains(originalTomeCard.Id))
                throw new InvalidOperationException($"Vanilla Ancient relic routing audit failed for {character}.");

            // Orobas asks Archaic Tooth to prepare its referenced card while generating the third relic option.
            // Materialize the final option-tip sequence here to ensure that path stays independent of generated
            // card secondary hover-tip construction.
            var archaicTooth = (ArchaicTooth)ModelDb.Relic<ArchaicTooth>().ToMutable();
            ChaosAncientRelics.BindArchaicToothCard(archaicTooth, firstCard);
            var toothTips = archaicTooth.HoverTipsExcludingRelic.ToArray();
            if (archaicTooth.StarterCard?.Id != first || archaicTooth.AncientCard?.Id != first
                || toothTips.Length != 1)
                throw new InvalidOperationException($"Archaic Tooth generated-card preview audit failed for {character}.");

            // Dusty Tome resolves the referenced card and builds its upgraded preview before the relic receives an
            // owner. Exercise that exact setup path for every character so a malformed generated Ancient cannot
            // silently break Darv's option construction.
            var dustyTome = (DustyTome)ModelDb.Relic<DustyTome>().ToMutable();
            ChaosAncientRelics.BindDustyTomeCard(dustyTome, secondCard);
            var dustyTips = dustyTome.HoverTipsExcludingRelic.ToArray();
            if (dustyTome.AncientCard != second || dustyTips.Length != 1)
                throw new InvalidOperationException($"Dusty Tome generated-card preview audit failed for {character}.");
            if (dustyTips[0] is not MegaCrit.Sts2.Core.HoverTips.CardHoverTip
                { Card: ChaosCardModel frozenPreview }
                || !frozenPreview.HasFreeformDefinition
                || ChaosCardGenerator.GeneratedCardEffectIdentity.Signature(frozenPreview.Generated)
                    != ChaosCardGenerator.GeneratedCardEffectIdentity.Signature(
                        ((ChaosCardModel)secondCard).Generated))
                throw new InvalidOperationException(
                    $"Dusty Tome did not freeze the generated Ancient definition shown for {character}.");

            var upgradedReward = secondCard.ToMutable();
            CardCmd.Upgrade(upgradedReward);
            if (!upgradedReward.IsUpgraded)
                throw new InvalidOperationException($"Dusty Tome generated-card upgrade audit failed for {character}.");
        }
        if (ChaosAncientRelics.IsStoredGeneratedCard(ModelDb.Card<MeteorShower>().Id))
            throw new InvalidOperationException("Vanilla Meteor Shower was mistaken for a stored generated Ancient card.");
    }

    private static void AuditPowerDescriptionProjection()
    {
        static GeneratorOperation Structured(GeneratorOperation operation) => operation with
        {
            RuntimeSpec = OperationRuntimeSpecCompiler.CompileLegacy(operation)
        };

        var descriptionProbe = new GeneratorOperation[]
        {
            Structured(new("N:B", OperationScope.NonTargeted, "获得8点格挡。",
                new Dictionary<string, int> { ["block"] = 8 })),
            Structured(new("A:turnStart", OperationScope.AbilityTrigger, "在你的回合开始时，",
                new Dictionary<string, int>())),
            Structured(new("N:RandomD", OperationScope.NonTargeted, "对一名随机敌人造成X+1点伤害。",
                new Dictionary<string, int> { ["damage"] = 1, ["triggerIndex"] = 1 }))
        };
        var filteredProbe = ChaosCompositePower.DescriptionOperations(descriptionProbe);
        if (filteredProbe.Count != 2 || filteredProbe.Any(operation => operation.Template == "N:B")
            || filteredProbe[1].Parameters.GetValueOrDefault("triggerIndex", -1) != 0)
            throw new InvalidOperationException("AutoAnthony Power operation filtering audit failed.");
        if (ChaosCompositePower.ResolvePrintedX("X点伤害；X+1次。", 3) != "3点伤害；4次。")
            throw new InvalidOperationException("AutoAnthony resolved Power X-value audit failed.");
        if (ChaosOperationVariables.ReplaceInitialValue(descriptionProbe[0], 13).ChineseText
                != "获得13点格挡。")
            throw new InvalidOperationException("AutoAnthony captured Power value replacement audit failed.");
        var drawAndBlock = Structured(new GeneratorOperation("I:DrawAndBlockIfSkill", OperationScope.NonTargeted,
            "抽2张牌。如果抽到的是技能牌，获得7点格挡。", new Dictionary<string, int>()));
        if (ChaosOperationVariables.ReplaceInitialValue(drawAndBlock, 11).ChineseText
                != "抽2张牌。如果抽到的是技能牌，获得11点格挡。")
            throw new InvalidOperationException("AutoAnthony secondary captured Power value replacement audit failed.");
        if (ChaosOperationExecutor.DamagePropsForCardEffect(CardType.Power) != ValueProp.Unpowered
            || ChaosOperationExecutor.BlockPropsForCardEffect(CardType.Power) != ValueProp.Unpowered
            || ChaosOperationExecutor.DamagePropsForCardEffect(CardType.Attack) != ValueProp.Move
            || ChaosOperationExecutor.BlockPropsForCardEffect(CardType.Skill) != ValueProp.Move
            || !ChaosOperationExecutor.DamagePropsForCardEffect(CardType.Attack,
                isTriggered: true, usePoweredCardDamage: false).HasFlag(ValueProp.Unpowered))
            throw new InvalidOperationException("AutoAnthony Power damage/Block value-prop routing audit failed.");
        var rollingTrigger = new GeneratorOperation("A:turnStart", OperationScope.AbilityTrigger,
            string.Empty, new Dictionary<string, int>());
        var rollingDamage = new GeneratorOperation("N:AllD", OperationScope.NonTargeted,
            string.Empty, new Dictionary<string, int> { ["triggerIndex"] = 0 });
        var rollingGrowth = new GeneratorOperation("CL:IncreaseRollingDamage", OperationScope.Modifier,
            string.Empty, new Dictionary<string, int> { ["triggerIndex"] = 0 });
        var rollingOperations = new[] { rollingTrigger, rollingDamage, rollingGrowth };
        var detachedGrowth = rollingGrowth with { Parameters = new Dictionary<string, int>() };
        var repeatAttacks = new GeneratorOperation("M:RepeatPerAttackThisTurn", OperationScope.Modifier,
            string.Empty, new Dictionary<string, int> { ["triggerIndex"] = 0 });
        if (ChaosOperationExecutor.RollingGrowthOwner([rollingTrigger, rollingDamage, detachedGrowth], 2) != 0
            || ChaosOperationExecutor.RollingGrowthDamageIndex([rollingTrigger, rollingDamage, detachedGrowth], 2) != 1
            || !ChaosOperationExecutor.DamageModifierSharesResolution([rollingTrigger, rollingDamage, repeatAttacks], 2, 1)
            || ChaosOperationExecutor.DamageModifierSharesResolution(
                [rollingTrigger, rollingDamage with { Parameters = new Dictionary<string, int>() }, repeatAttacks], 2, 1)
            || ChaosOperationExecutor.SelectionCountForEffect(new GeneratorOperation("I:ProxyAtomic_Begone",
                OperationScope.Independent, string.Empty, new Dictionary<string, int>()), 3) != 3)
            throw new InvalidOperationException("Derivative batch selection / scoped damage growth audit failed.");
        if (ChaosOperationExecutor.RollingGrowthDamageIndex(rollingOperations, 2) != 1
            || ChaosOperationExecutor.RollingGrowthOwner(rollingOperations, 2) != 0
            || ChaosOperationExecutor.RollingGrowthDamageIndex([rollingTrigger, rollingDamage], 1) != -1
            || ChaosCompositePower.AdvanceRollingDamage(5, 5) != 10
            || ChaosCompositePower.AdvanceRollingDamage(10, 5) != 15)
            throw new InvalidOperationException("AutoAnthony Rolling Boulder accumulated-damage routing audit failed.");
        var enchantedShiv = Structured(new GeneratorOperation("N:CreateInkShiv", OperationScope.NonTargeted,
            "将2张墨影小刀加入手牌。", new Dictionary<string, int>(), DerivativeId: "shiv",
            DerivativeEnchantmentId: "inky"));
        var styledChinese = ChaosTextFormatter.Format(ChaosDerivativeTextStyle.Apply(
            enchantedShiv.ChineseText, [enchantedShiv], chinese: true), chinese: true);
        var styledEnglish = ChaosTextFormatter.Format(ChaosDerivativeTextStyle.Apply(
            "Add 2 Inky Shivs to your hand.", [enchantedShiv], chinese: false), chinese: false);
        if (!styledChinese.Contains("[purple]墨影[/purple][gold]小刀[/gold]", StringComparison.Ordinal)
            || !styledEnglish.Contains("[purple]Inky[/purple] [gold]Shivs[/gold]", StringComparison.Ordinal)
            || styledChinese.Contains("[gold][gold]", StringComparison.Ordinal)
            || styledEnglish.Contains("[gold][gold]", StringComparison.Ordinal))
            throw new InvalidOperationException("AutoAnthony derivative/enchantment description colors are invalid.");
        var currentTurnAttack = Structured(new GeneratorOperation("C:untilTurnEnd", OperationScope.ConditionalTrigger,
            "本回合每当你打出一张攻击牌时，", new Dictionary<string, int>()));
        var currentTurnDefense = Structured(new GeneratorOperation("C:untilTurnEnd", OperationScope.ConditionalTrigger,
            "本回合每当你受到一次攻击时，", new Dictionary<string, int>()));
        var combatLongTrigger = Structured(new GeneratorOperation("A:turnStart", OperationScope.AbilityTrigger,
            "在你的回合开始时，", new Dictionary<string, int>()));
        if (ChaosCompositePower.TurnLimitedTriggerExpired(currentTurnAttack, false, false)
            || !ChaosCompositePower.TurnLimitedTriggerExpired(currentTurnAttack, true, false)
            || ChaosCompositePower.TurnLimitedTriggerExpired(currentTurnDefense, true, false)
            || !ChaosCompositePower.TurnLimitedTriggerExpired(currentTurnDefense, false, true)
            || ChaosCompositePower.TurnLimitedTriggerExpired(combatLongTrigger, true, true))
            throw new InvalidOperationException("AutoAnthony mixed-duration Power expiration audit failed.");
        var choiceProbe = new GeneratorOperation[]
        {
            Structured(new("NCR:WheneverCardPlayedThisTurn", OperationScope.AbilityTrigger,
                "本回合每当你打出一张牌时，", new Dictionary<string, int>())),
            Structured(new("N_SELECT_HAND_CARD", OperationScope.NonTargeted, "选择手牌中的一张牌。",
                new Dictionary<string, int> { ["slotIndex"] = 1 })),
            Structured(new("R:PlaySelectedSkillMultipleTimes", OperationScope.NonTargeted,
                "选择手牌中的一张技能牌，将其打出5次。",
                new Dictionary<string, int> { ["triggerIndex"] = 0 }, "card1"))
        };
        if (ChaosOperationExecutor.CardSelectorForSlot(choiceProbe, "card1")?.Template != "N_SELECT_HAND_CARD"
            || ChaosOperationExecutor.CardSelectorForSlot(choiceProbe, "eventCard") is not null)
            throw new InvalidOperationException("AutoAnthony triggered card-choice slot routing audit failed.");

        var repeatedOrbHoverProbe = new GeneratorOperation[]
        {
            Structured(new("D:ChannelLightning", OperationScope.NonTargeted,
                "生成3个闪电充能球。", new Dictionary<string, int>())),
            Structured(new("A:turnStart", OperationScope.AbilityTrigger,
                "在你的回合开始时。", new Dictionary<string, int>())),
            Structured(new("D:ChannelLightning", OperationScope.NonTargeted,
                "生成3个闪电充能球。", new Dictionary<string, int> { ["triggerIndex"] = 1 }))
        };
        if (ChaosOrbResolver.HoverTips(repeatedOrbHoverProbe).Count() != 1)
            throw new InvalidOperationException(
                "Immediate and turn-start references to the same Orb must share one bounded hover tip.");


        // A trigger Power executes through a detached shared-slot proxy. Full-shell sources (native decomposition,
        // freeform definitions or an editor identity) may legitimately differ from that slot in cost/type/target.
        // Exercise the restore path before the expensive pool audits so the former AfterOrbEvoked exception cannot
        // hide behind an unrelated later generation failure.
        var capturedProxy = (ChaosCardModel)ChaosCardRegistry
            .Canonical(GeneratedCharacter.Defect, 0).ToMutable();
        var capturedShell = capturedProxy.Generated with
        {
            Cost = capturedProxy.Generated.Cost == 0 ? 1 : 0
        };
        capturedProxy.ApplyCapturedDefinition(capturedShell);
        if (capturedProxy.Generated.Cost != capturedShell.Cost
            || capturedProxy.EffectiveDefinitionPayload != CardTinkeringApi.SerializeCard(capturedShell)
            || GeneratedCardEffectIdentity.Signature(capturedProxy.Generated)
               != GeneratedCardEffectIdentity.Signature(capturedShell))
            throw new InvalidOperationException(
                "Composite-Power detached proxy did not restore a captured full-shell definition.");
    }

    private static void AuditRestoredDefinitionCache()
    {
        // Reproduce the real load order for an editor/freeform card: ModelDb first clones a canonical chaos slot
        // whose DynamicVars may already be materialized, then SavedProperties assigns the replacement definition.
        // AfterDeserialized must discard the slot cache and rebuild it from that saved definition.
        var host = (ChaosCardModel)ChaosCardRegistry.Canonical(GeneratedCharacter.Defect, 0);
        _ = host.DynamicVars;
        var sourceRecipe = CharacterComponentCatalogs.Get(GeneratedCharacter.Defect).Recipes
            .Single(recipe => recipe.Id == "CreativeAi");
        var restoredOperations = sourceRecipe.Atoms.Select((atom, index) => new GeneratorOperation(
            atom.Template, atom.Scope,
            atom.LocalizedText?.RenderChinese(atom.RuntimeSpec
                ?? throw new InvalidOperationException("Creative AI audit component has no RuntimeSpec."))
            ?? throw new InvalidOperationException("Creative AI audit component has no localized text."),
            sourceRecipe.TriggerOwners[index] < 0
                ? new Dictionary<string, int>()
                : new Dictionary<string, int> { ["triggerIndex"] = sourceRecipe.TriggerOwners[index] },
            RequiresSingleTarget: atom.RequiresSingleTarget,
            RuntimeSpec: atom.RuntimeSpec,
            LocalizedText: atom.LocalizedText,
            LocalizationId: atom.SemanticId)).ToArray();
        var restoredDefinition = host.Generated with
        {
            Cost = 1,
            Type = GeneratedCardType.Power,
            Target = TargetMode.Other,
            Operations = restoredOperations,
            Upgrade = null
        };
        var payload = CardTinkeringApi.SerializeCard(restoredDefinition);
        var save = new SerializableCard
        {
            Id = host.Id,
            Props = new SavedProperties
            {
                strings =
                [
                    new SavedProperties.SavedProperty<string>(
                        nameof(ChaosCardModel.FreeformDefinitionPayload), payload)
                ]
            }
        };
        var restoredFreeform = (ChaosCardModel)CardModel.FromSerializable(save);
        if (restoredFreeform.EffectiveDefinitionPayload != payload
            || !restoredFreeform.DynamicVars.TryGetValue("Amount1", out var restoredAmount)
            || restoredAmount.BaseValue != 1)
            throw new InvalidOperationException(
                "A loaded freeform definition retained the canonical slot's DynamicVar cache.");

        var template = ChaosRuntimeDescriptionRenderer.Render(restoredFreeform, chinese: true);
        if (!template.Contains("{Amount1:diff()}", StringComparison.Ordinal))
            throw new InvalidOperationException(
                "A loaded freeform definition did not bind its restored amount slot into card text.");
        const string auditDescriptionId = "AUTO_ANTHONY_FREEFORM_LOAD_AUDIT.description";
        LocManager.Instance.GetTable("cards").MergeWith(new Dictionary<string, string>
        {
            [auditDescriptionId] = template
        });
        var formatted = new LocString("cards", auditDescriptionId);
        restoredFreeform.DynamicVars.AddTo(formatted);
        formatted.Add("InCombat", false);
        formatted.Add(new IfUpgradedVar(UpgradeDisplay.Normal));
        formatted.Add("energyPrefix", "defect");
        formatted.Add("singleStarIcon", "[img]res://images/packed/sprite_fonts/star_icon.png[/img]");
        var formattedText = formatted.GetFormattedText();
        if (formattedText.Contains("{Amount1", StringComparison.Ordinal)
            || !formattedText.Contains("1", StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"A loaded freeform definition left its amount unresolved: {formattedText}");
        Log.Info("[AutoAnthony] Saved freeform definition cache rebuild audit passed.");
    }

    private static void AuditLibraryCards()
    {
        var allCards = ModelDb.AllCards.ToHashSet();
        var generated = ChaosRunDefinitions.SupportedPools
            .SelectMany(character => ChaosCardRegistry.TypesFor(character)
                .Select(type => (Character: character,
                    Card: ModelDb.GetById<CardModel>(ModelDb.GetId(type)))))
            .ToArray();
        var missing = generated
            .Where(entry => !allCards.Contains(entry.Card))
            .Select(entry => entry.Card.Id.ToString())
            .ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException(
                $"Generated card-library registration audit failed: {string.Join(", ", missing.Take(8))}");

        foreach (var (character, card) in generated)
        {
            var validPool = character switch
            {
                GeneratedCharacter.Ironclad => card.Pool is ChaosIroncladCardPool,
                GeneratedCharacter.Silent => card.Pool is ChaosSilentCardPool,
                GeneratedCharacter.Defect => card.Pool is ChaosDefectCardPool,
                GeneratedCharacter.Necrobinder => card.Pool is ChaosNecrobinderCardPool,
                GeneratedCharacter.Regent => card.Pool is ChaosRegentCardPool,
                GeneratedCharacter.Fool => card.Pool is ChaosFoolCardPool,
                GeneratedCharacter.Colorless => card.Pool is ColorlessCardPool,
                _ => false
            };
            if (!validPool)
                throw new InvalidOperationException(
                    $"Generated card-library pool audit failed: {card.Id} resolved to {card.Pool.GetType().Name}.");
        }

        var generatedAncients = generated.Select(entry => entry.Card)
            .Where(card => ChaosCardLibraryRules.IsAncientTabCard(card, replaceCharacterAncients: true)).ToArray();
        var vanillaAncients = new CardPoolModel[]
            {
                ModelDb.CardPool<IroncladCardPool>(), ModelDb.CardPool<SilentCardPool>(),
                ModelDb.CardPool<DefectCardPool>(), ModelDb.CardPool<NecrobinderCardPool>(),
                ModelDb.CardPool<RegentCardPool>(), ModelDb.CardPool<FoolCardPool>()
            }
            .SelectMany(pool => pool.AllCards)
            .Where(card => card.Rarity == CardRarity.Ancient).ToArray();
        var eventAncients = ModelDb.CardPool<EventCardPool>().AllCards
            .Where(card => card.Rarity == CardRarity.Ancient).ToArray();
        if (generatedAncients.Length != ChaosRunDefinitions.AncientCount * 6
            || vanillaAncients.Length != ChaosRunDefinitions.AncientCount * 6
            || vanillaAncients.Any(card => ChaosCardLibraryRules.IsAncientTabCard(card, replaceCharacterAncients: true))
            || generatedAncients.Any(card => ChaosCardLibraryRules.IsAncientTabCard(card, replaceCharacterAncients: false))
            || vanillaAncients.Any(card => !ChaosCardLibraryRules.IsAncientTabCard(card, replaceCharacterAncients: false))
            || eventAncients.Length == 0
            || eventAncients.Any(card => !ChaosCardLibraryRules.IsAncientTabCard(card, replaceCharacterAncients: true))
            || eventAncients.Any(card => !ChaosCardLibraryRules.IsAncientTabCard(card, replaceCharacterAncients: false))
            || !ChaosCardLibraryRules.IsAncientTabCard(ModelDb.Card<Apparition>(), replaceCharacterAncients: true))
            throw new InvalidOperationException("Generated Ancient card-library filter audit failed.");
    }

    private static void AuditEnergyIconTemplates()
    {
        static GeneratorOperation Structured(GeneratorOperation operation) => operation with
        {
            RuntimeSpec = OperationRuntimeSpecCompiler.CompileLegacy(operation)
        };

        var templates = new[]
        {
            "N:E", "N:NextTurnEnergy", "D:GainEnergy", "D:NextTurnEnergy",
            "NCR:GainEnergy", "NCR:NextTurnEnergy", "R:GainEnergy"
        };
        foreach (var template in templates)
        {
            var operation = Structured(new GeneratorOperation(template, OperationScope.NonTargeted,
                template.Contains("NextTurn", StringComparison.Ordinal)
                    ? "在下个回合获得2点能量。"
                    : "获得2点能量。",
                new Dictionary<string, int>()));
            var chinese = ChaosOperationVariables.InsertToken(operation, 0, operation.ChineseText, chinese: true);
            var englishSource = template.Contains("NextTurn", StringComparison.Ordinal)
                ? "Next turn, gain 2 Energy."
                : "Gain 2 Energy.";
            var english = ChaosOperationVariables.InsertToken(operation, 0, englishSource, chinese: false);
            if (ChaosOperationVariables.Name(operation, 0) != "Energy0"
                || !chinese.Contains("{Energy0:energyIcons()}", StringComparison.Ordinal)
                || !english.Contains("{Energy0:energyIcons()}", StringComparison.Ordinal))
                throw new InvalidOperationException($"AutoAnthony energy icon formatter audit failed for {template}.");
        }

        var spent = Structured(new GeneratorOperation("A:whenEnergySpent", OperationScope.AbilityTrigger,
            "你每花费4点能量。", new Dictionary<string, int>()));
        var spentChinese = ChaosOperationVariables.InsertToken(spent, 0, spent.ChineseText, chinese: true);
        var spentEnglish = ChaosOperationVariables.InsertToken(spent, 0, "Every 4 Energy you spend.", chinese: false);
        if (!spentChinese.Contains("{energyPrefix:energyIcons(4)}", StringComparison.Ordinal)
            || spentChinese.Contains("点能量", StringComparison.Ordinal)
            || !spentEnglish.Contains("{energyPrefix:energyIcons(4)}", StringComparison.Ordinal)
            || spentEnglish.Contains(" Energy", StringComparison.Ordinal))
            throw new InvalidOperationException("Orbit Energy-spent trigger icon formatter audit failed.");

        var helixSpent = Structured(new GeneratorOperation("D:ForEachEnergySpentThisTurn",
            OperationScope.ConditionalTrigger, "在本回合中，此牌以外每使用了1点能量，",
            new Dictionary<string, int>()));
        var helixChinese = ChaosOperationVariables.InsertToken(helixSpent, 0,
            helixSpent.ChineseText, chinese: true);
        var helixEnglish = ChaosOperationVariables.InsertToken(helixSpent, 0,
            "For every 1 Energy spent this turn except on this card,", chinese: false);
        if (!helixChinese.Contains("{energyPrefix:energyIcons(1)}", StringComparison.Ordinal)
            || helixChinese.Contains("点能量", StringComparison.Ordinal)
            || !helixEnglish.Contains("{energyPrefix:energyIcons(1)}", StringComparison.Ordinal)
            || helixEnglish.Contains(" Energy", StringComparison.Ordinal))
            throw new InvalidOperationException("Helix Drill Energy-spent formatter audit failed.");
    }

    private static void AuditExecutionRouting()
    {
        static GeneratorOperation Structured(GeneratorOperation probe) => probe with
        {
            RuntimeSpec = OperationRuntimeSpecCompiler.CompileLegacy(probe)
        };

        static GeneratorOperation StructuredProbe(string template, OperationScope scope, string chinese,
            IReadOnlyDictionary<string, int>? parameters = null)
        {
            var probe = new GeneratorOperation(template, scope, chinese,
                parameters ?? new Dictionary<string, int>());
            return Structured(probe);
        }

        AuditRuntimeSpecs();
        var fatalUnblockedDamage = Structured(new GeneratorOperation("CL:DieOnUnblockedAttack",
            OperationScope.AbilityRule, "受到未被格挡的攻击伤害时，立即死亡。", new Dictionary<string, int>()));
        var immediateAbilityRule = Structured(new GeneratorOperation("A:ProxyAtomic_Buffer",
            OperationScope.AbilityRule, "阻止下一次生命损伤。", new Dictionary<string, int>()));
        var retainWholeHandRule = Structured(new GeneratorOperation("A:ruleRetainHand",
            OperationScope.AbilityRule, "在你的回合结束时，不再丢弃你的手牌。", new Dictionary<string, int>()));
        if (!ChaosOperationExecutor.RequiresCompositePower(fatalUnblockedDamage)
            || !ChaosOperationExecutor.RequiresCompositePower(retainWholeHandRule)
            || ChaosOperationExecutor.RequiresCompositePower(immediateAbilityRule))
            throw new InvalidOperationException(
                "The Gambit persistent-rule Power arming audit failed.");
        var exhaustedAtTurnEnd = StructuredProbe("C:AtTurnEndIfInExhaust",
            OperationScope.ConditionalTrigger, "在你的回合结束时，如果这张牌在你的消耗牌堆中，");
        var whenThisCardExhausted = StructuredProbe("C:whenThisCardExhausted",
            OperationScope.ConditionalTrigger, "当这张牌被消耗时，");
        if (ChaosOperationExecutor.RequiresCompositePower(exhaustedAtTurnEnd)
            || ChaosOperationExecutor.RequiresCompositePower(whenThisCardExhausted)
            || !CardEffectRules.IsExhaustPileTurnEndTrigger(exhaustedAtTurnEnd)
            || !CardEffectRules.IsSelfExhaustEventTrigger(whenThisCardExhausted))
            throw new InvalidOperationException(
                "Self-card Exhaust lifecycle triggers were incorrectly duplicated as owner Powers.");
        SnapshotModifierUiFilter.Audit();
        if (!ChaosOperationExecutor.TriggeredDamageUsesPoweredAttack(sourceIsInCombatPile: true)
            || ChaosOperationExecutor.TriggeredDamageUsesPoweredAttack(sourceIsInCombatPile: false)
            || ChaosOperationExecutor.TriggeredDamageUsesPoweredAttack(
                sourceIsInCombatPile: true, sourceType: CardType.Power))
            throw new InvalidOperationException(
                "Triggered damage no longer distinguishes live Attack/Skill cards from unpowered Power effects.");
        var numericProxyTemplates = Enum.GetValues<GeneratedCharacter>()
            .SelectMany(character => CharacterComponentCatalogs.Get(character).Recipes)
            .SelectMany(recipe => recipe.Atoms)
            .Where(atom => atom.Template.Contains(":Proxy", StringComparison.Ordinal)
                && OperationRuntimeSpecCompiler.ExplicitFixedValueSlots(atom).Count > 0)
            .Select(atom => atom.Template)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var uninterpretedNumericProxies = numericProxyTemplates
            .Where(template => !ChaosOperationExecutor.InterpretsGeneratedProxyValues(template)).ToArray();
        if (uninterpretedNumericProxies.Length > 0)
            throw new InvalidOperationException("Numeric original-card proxies still use native fixed values: "
                                                + string.Join(", ", uninterpretedNumericProxies));
        var orbit = RequireSingle(CharacterComponentCatalogs.Get(GeneratedCharacter.Regent).Recipes,
            recipe => recipe.Id == "Orbit", "Regent/Orbit recipe");
        if (orbit.Atoms.Count != 2 || orbit.Atoms[0].Template != "A:whenEnergySpent"
            || orbit.Atoms[1].Template != "R:GainEnergy" || orbit.TriggerOwners[1] != 0
            || CardEffectRules.TriggerSupportsChoiceContext(new GeneratorOperation(orbit.Atoms[0].Template,
                orbit.Atoms[0].Scope, orbit.Atoms[0].ChineseText, new Dictionary<string, int>(),
                RuntimeSpec: OperationRuntimeSpecCompiler.GetOrCompile(orbit.Atoms[0]))))
            throw new InvalidOperationException("Orbit component decomposition/routing audit failed.");

        var dominate = RequireSingle(CharacterComponentCatalogs.Get(GeneratedCharacter.Ironclad).Recipes,
            recipe => recipe.Id == "Dominate", "Ironclad/Dominate recipe");
        var strength = RequireSingle(dominate.Atoms,
            atom => atom.ChineseText.Contains("易伤", StringComparison.Ordinal)
                    && atom.ChineseText.Contains("力量", StringComparison.Ordinal),
            "Ironclad/Dominate vulnerable-Strength atom");
        if (strength.Template != "N:StrengthPerTargetVulnerable" || !strength.RequiresSingleTarget
            || !ChaosOperationExecutor.IsTargetVulnerableStrength(
                new GeneratorOperation(strength.Template, strength.Scope, strength.ChineseText,
                    new Dictionary<string, int>(), RequiresSingleTarget: true,
                    RuntimeSpec: OperationRuntimeSpecCompiler.GetOrCompile(strength))))
            throw new InvalidOperationException("Dominate target-scaled Strength routing audit failed.");

        var ashenStrike = RequireSingle(CharacterComponentCatalogs.Get(GeneratedCharacter.Ironclad).Recipes,
            recipe => recipe.Id == "AshenStrike", "Ironclad/AshenStrike recipe");
        var exhaustModifier = RequireSingle(ashenStrike.Atoms,
            atom => atom.Scope == OperationScope.Modifier, "Ironclad/AshenStrike modifier atom");
        var legacyStyledModifier = Structured(new GeneratorOperation("M:base", OperationScope.Modifier,
            "你的消耗牌堆中每有1张牌，伤害增加3点。", new Dictionary<string, int>()));
        if (exhaustModifier.Template != "M:DamagePerExhaustCard"
            || !ChaosOperationExecutor.IsExhaustPileDamageModifier(
                new GeneratorOperation(exhaustModifier.Template, exhaustModifier.Scope, exhaustModifier.ChineseText,
                    new Dictionary<string, int>(),
                    RuntimeSpec: OperationRuntimeSpecCompiler.GetOrCompile(exhaustModifier)))
            || !ChaosOperationExecutor.IsExhaustPileDamageModifier(legacyStyledModifier)
            || !ChaosOperationVariables.TryGetInitialValue(legacyStyledModifier, out var modifierAmount)
            || modifierAmount != 3)
            throw new InvalidOperationException("Exhaust-pile damage modifier routing audit failed.");

        var currentCharacterCard = Structured(new GeneratorOperation("N:CreateCurrentCharacterCardInHand",
            OperationScope.NonTargeted, "将一张当前角色的随机牌加入手牌。", new Dictionary<string, int>()));
        var upgradedCurrentCharacterCard = currentCharacterCard with
        {
            ChineseText = CardUpgradeGenerator.UpgradeRandomGenerationChinese(currentCharacterCard.ChineseText)
        };
        var legacyCurrentCharacterCard = currentCharacterCard with { Template = "N:Create" };
        if (!ChaosOperationExecutor.IsCurrentCharacterRandomCardGeneration(currentCharacterCard)
            || !ChaosOperationExecutor.IsCurrentCharacterRandomCardGeneration(upgradedCurrentCharacterCard)
            || !ChaosOperationExecutor.IsCurrentCharacterRandomCardGeneration(legacyCurrentCharacterCard))
            throw new InvalidOperationException("Current-character random-card generation routing audit failed.");

        var autoplay = Structured(new GeneratorOperation("I:PlayTopCardAndExhaust", OperationScope.Independent,
            "打出抽牌堆顶部的牌并将其消耗。", new Dictionary<string, int> { ["triggerIndex"] = 0 }));
        if (!ChaosCompositePower.TurnStartOperationNeedsChoiceContext(autoplay))
            throw new InvalidOperationException("Turn-start autoplay choice-context audit failed.");
        var nextTurnTrigger = Structured(new GeneratorOperation("R:NextTurn", OperationScope.ConditionalTrigger,
            "在你的下个回合开始时，", new Dictionary<string, int>()));
        var repeatedNextTurnTrigger = Structured(new GeneratorOperation("D:NextTurnsStart",
            OperationScope.ConditionalTrigger, "在接下来的2个回合开始时，",
            new Dictionary<string, int> { ["duration"] = 2 }));
        var linkedAutoplay = autoplay with
        {
            Parameters = new Dictionary<string, int> { ["triggerIndex"] = 0 }
        };
        var linkedBlock = Structured(new GeneratorOperation("N:B", OperationScope.NonTargeted,
            "获得5点格挡。", new Dictionary<string, int> { ["triggerIndex"] = 0 }));
        var nestedAutoplayTemplates = new[]
        {
            "I:PlayTopCardAndExhaust", "I:PlayTopXCards", "CL:PlayTopDrawCard",
            "D:AutoPlayRandomAttackFromDraw", "I:AutoPlayRandomAttackFromHand", "I:PlayAtRandomEnemy",
            "I:PlayThisCard", "R:PlayThisCard", "D:ReplayEventCard",
            "CL:ProxyAtomic_Catastrophe", "CL:ProxyAtomic_BeatDown"
        };
        if (!ChaosCompositePower.StartTriggerNeedsPlayerChoice([nextTurnTrigger, linkedAutoplay],
                ["next_turn_start"])
            || !ChaosCompositePower.StartTriggerNeedsPlayerChoice([repeatedNextTurnTrigger, linkedAutoplay],
                ["next_turns_start"])
            || ChaosCompositePower.StartTriggerNeedsPlayerChoice([nextTurnTrigger, linkedBlock],
                ["next_turn_start"])
            || nestedAutoplayTemplates.Any(template =>
                !ChaosCompositePower.TurnStartOperationNeedsChoiceContext(Structured(new GeneratorOperation(
                    template, OperationScope.Independent, template,
                    new Dictionary<string, int> { ["triggerIndex"] = 0 })))))
            throw new InvalidOperationException("Delayed turn-start PlayerChoiceContext routing audit failed.");
        if (ChaosOperationExecutor.RandomDrawAutoplayLimit(2) != 2
            || ChaosOperationExecutor.RandomDrawAutoplayLimit(0) != 0)
            throw new InvalidOperationException("Random draw-pile Attack autoplay ignores its printed amount.");
        if (ChaosOperationExecutor.RandomHandAutoplayLimit(2) != 2
            || ChaosOperationExecutor.RandomHandAutoplayLimit(0) != 0)
            throw new InvalidOperationException("Random hand Attack autoplay ignores its printed amount.");
        if (ChaosOperationExecutor.FillHandTargetCount(returnsThisToHand: false) != CardPile.MaxCardsInHand
            || ChaosOperationExecutor.FillHandTargetCount(returnsThisToHand: true) != CardPile.MaxCardsInHand - 1)
            throw new InvalidOperationException("Fill-hand effects do not reserve a slot for a card that returns itself to hand.");
        if (ChaosOperationExecutor.ExecutableOrbRepeatCount(3) != 3
            || ChaosOperationExecutor.ExecutableOrbRepeatCount(0) != 0
            || ChaosOperationExecutor.ExecutableOrbRepeatCount(-1) != 0)
            throw new InvalidOperationException("X-scaled orb operations do not treat zero payment as a no-op.");
        var partialXDamage = new OperationRuntimeSpec(OperationRuntimeSpec.CurrentSchemaVersion,
            "deal_damage", "random", "random_enemy", "none", "none", "any", [],
            [new RuntimeValueSlot("damage", 5), new RuntimeValueSlot("hits", 0, "energy_x")]);
        var upgradedPartialXDamage = OperationRuntimeSpecCompiler.ApplyUpgradeDelta(
            partialXDamage, "hits", 1);
        if (ChaosOperationExecutor.ResolvedRuntimeSpecValue(upgradedPartialXDamage,
                "damage", 0, 0, 0, 0) != 5
            || ChaosOperationExecutor.ResolvedRuntimeSpecValue(upgradedPartialXDamage,
                "hits", 0, 0, 0, 0) != 1)
            throw new InvalidOperationException(
                "A partial X+1 upgrade at zero payment no longer preserves fixed damage and one execution.");
        var fixedLeftmostEvoke = Structured(new GeneratorOperation("D:EvokeLeftmostOrb",
            OperationScope.NonTargeted, "激发最左侧的充能球。", new Dictionary<string, int>()));
        var numericRightmostEvoke = Structured(new GeneratorOperation("D:EvokeRightmostOrb",
            OperationScope.NonTargeted, "激发最右侧的充能球2次。", new Dictionary<string, int>()));
        if (ChaosOperationExecutor.OrbEvokeRepeatCount(fixedLeftmostEvoke, 0) != 1
            || ChaosOperationExecutor.OrbEvokeRepeatCount(numericRightmostEvoke, 2) != 2
            || ChaosOperationExecutor.OrbEvokeRepeatCount(numericRightmostEvoke, 0) != 0)
            throw new InvalidOperationException("Fixed leftmost Orb evoke was confused with a zero-count numeric evoke.");
        if (!ChaosOperationExecutor.ExhaustedCardMatchesTrigger("for_each_exhausted_status", CardType.Status)
            || ChaosOperationExecutor.ExhaustedCardMatchesTrigger("for_each_exhausted_status", CardType.Skill)
            || ChaosOperationExecutor.ExhaustedCardMatchesTrigger("for_each_exhausted_non_attack", CardType.Attack)
            || !ChaosOperationExecutor.ExhaustedCardMatchesTrigger("for_each_exhausted_non_attack", CardType.Status)
            || !ChaosOperationExecutor.ExhaustedCardMatchesTrigger("for_each_exhausted_card", CardType.Attack))
            throw new InvalidOperationException("Exhaust-count triggers no longer filter their actual exhausted card types.");
        var dazedDiscard = Structured(new GeneratorOperation("D:CreateDazedInDiscard", OperationScope.NonTargeted,
            "将一张晕眩加入弃牌堆。", new Dictionary<string, int>(), DerivativeId: "dazed"));
        var woundDiscard = Structured(new GeneratorOperation("D:CreateTwoWoundsInDiscard", OperationScope.NonTargeted,
            "将2张伤口加入弃牌堆。", new Dictionary<string, int>(), DerivativeId: "wound"));
        var slimeDiscard = Structured(new GeneratorOperation("D:CreateSlimeInDiscard", OperationScope.NonTargeted,
            "将一张黏液加入弃牌堆。", new Dictionary<string, int>(), DerivativeId: "slimed"));
        var burnDiscard = Structured(new GeneratorOperation("D:CreateBurnInDiscard", OperationScope.NonTargeted,
            "将一张灼伤加入弃牌堆。", new Dictionary<string, int>(), DerivativeId: "burn"));
        var debrisHand = Structured(new GeneratorOperation("R:AddDebrisToHand", OperationScope.NonTargeted,
            "将一张碎屑加入手牌。", new Dictionary<string, int>(), DerivativeId: "debris"));
        var randomColorless = Structured(new GeneratorOperation("R:AddRandomColorlessToHand",
            OperationScope.NonTargeted, "将一张随机无色牌加入手牌。", new Dictionary<string, int>()));
        var starXCreation = new GeneratorOperation("R:AddDebrisToHand", OperationScope.NonTargeted,
            "将X张碎屑加入手牌。", new Dictionary<string, int>(), DerivativeId: "debris",
            RuntimeSpec: new OperationRuntimeSpec(OperationRuntimeSpec.CurrentSchemaVersion,
                "create_card", "derivative", "self", "none", "hand", "any",
                ["count_unit_reference"],
                [new RuntimeValueSlot("amount", 0, "star_x", 0, true, true)]));
        var transformTwo = Structured(new GeneratorOperation("CL:TransformSelectedHandCards",
            OperationScope.NonTargeted, "变化手牌中的2张牌。", new Dictionary<string, int>()));
        var repeatSelectedSkill = Structured(new GeneratorOperation("R:PlaySelectedSkillMultipleTimes",
            OperationScope.NonTargeted, "选择一张技能牌，将其打出3次。", new Dictionary<string, int>()));
        var repeatSelectedSkillSpec = OperationRuntimeSpecCompiler.RequireStructured(repeatSelectedSkill);
        var repeatSelectedSkillX = repeatSelectedSkill with
        {
            RuntimeSpec = OperationRuntimeSpecCompiler.ConvertFixedValuesToSpecialX(
                repeatSelectedSkillSpec, [repeatSelectedSkillSpec.Values.Single().Id])
        };
        var quasarChoice = Structured(new GeneratorOperation("I:ProxyAtomic_Quasar",
            OperationScope.Independent, "从3张随机无色牌中选择1张加入你的手牌。",
            new Dictionary<string, int>()));
        var stratagemChoice = Structured(new GeneratorOperation("CL:ChooseDrawCardToHand",
            OperationScope.Independent, "从抽牌堆中选择一张牌加入你的手牌。",
            new Dictionary<string, int>()));
        var quasarChoiceSpec = OperationRuntimeSpecCompiler.RequireStructured(quasarChoice);
        var stratagemChoiceSpec = OperationRuntimeSpecCompiler.RequireStructured(stratagemChoice);
        if (ChaosOperationExecutor.ExecutableDerivativeDiscardCount(dazedDiscard, 0) != 1
            || ChaosOperationExecutor.ExecutableDerivativeDiscardCount(woundDiscard, 0) != 2
            || ChaosOperationExecutor.ExecutableDerivativeDiscardCount(slimeDiscard, 0) != 1
            || ChaosOperationExecutor.ExecutableDerivativeDiscardCount(burnDiscard, 0) != 1
            || ChaosOperationExecutor.ExecutableOperationCount(debrisHand, 0) != 1
            || ChaosOperationExecutor.ExecutableOperationCount(randomColorless, 0) != 1
            || ChaosOperationExecutor.ExecutableOperationCount(starXCreation, 0) != 0
            || ChaosOperationExecutor.SelectionCountForEffect(transformTwo, 2) != 2
            || ChaosOperationExecutor.SelectionCountForEffect(repeatSelectedSkill, 3) != 1
            || ChaosOperationExecutor.SelectionCountForEffect(stratagemChoice, 0) != 1
            || !ChaosOperationExecutor.SkipsCardSelectionAtZero(repeatSelectedSkillX, 0)
            || ChaosOperationExecutor.SkipsCardSelectionAtZero(repeatSelectedSkillX, 1)
            || ChaosOperationExecutor.SkipsCardSelectionAtZero(repeatSelectedSkill, 0)
            || ChaosOperationExecutor.TransformProxySelectionCount(0) != 1
            || ChaosOperationExecutor.TransformProxySelectionCount(2) != 2
            || ChaosOperationExecutor.TransformProxySelectionCount(3) != 3
            || ChaosOperationExecutor.DoomThresholdMultiplier(8, 9) != 0
            || ChaosOperationExecutor.DoomThresholdMultiplier(9, 9) != 1
            || ChaosOperationExecutor.DoomThresholdMultiplier(19, 9) != 2
            || ChaosOperationExecutor.DependencyScaledDamageBonus(5, 10) != 50
            || ChaosOperationExecutor.DependencyScaledDamageBonus(5, 11) != 55
            || ChaosOperationExecutor.ExecutableGeneratedCardCount(-1) != 0
            || ChaosOperationExecutor.GeneratedCardChoiceCandidateCount(0) != 0
            || ChaosOperationExecutor.GeneratedCardChoiceCandidateCount(4) != 4
            || ChaosOperationExecutor.GeneratedCardChoiceCandidateCount(9) != 4
            || !ChaosOperationExecutor.InterpretsGeneratedProxyValues(quasarChoice.Template)
            || quasarChoiceSpec is not { Opcode: "choose_generated_card", Variant: "random_colorless" }
            || OperationRuntimeSpecCompiler.FixedValue(quasarChoice, "choices") != 3
            || stratagemChoiceSpec is not
                { Opcode: "move_card", Variant: "selected", SourceZone: "draw", DestinationZone: "hand" }
            || ChaosOperationExecutor.GeneratedCardChoiceCandidateCount(
                OperationRuntimeSpecCompiler.FixedValue(quasarChoice, "choices")) != 3
            || ChaosOperationExecutor.HasGeneratedCardChoiceCandidates(0, 0)
            || ChaosOperationExecutor.HasGeneratedCardChoiceCandidates(2, 0)
            || !ChaosOperationExecutor.HasGeneratedCardChoiceCandidates(2, 2))
            throw new InvalidOperationException(
                "Generated-card counts, dependency multipliers, or empty generated-choice guards failed their runtime audit.");
        var conditionResults = new Dictionary<int, bool>();
        var conditionEvaluations = 0;
        var conditionState = true;
        if (!ChaosOperationExecutor.EvaluateConditionOnce(conditionResults, 3, () =>
            {
                conditionEvaluations++;
                return conditionState;
            }))
            throw new InvalidOperationException("Conditional payoff snapshot audit failed its initial match.");
        conditionState = false;
        if (!ChaosOperationExecutor.EvaluateConditionOnce(conditionResults, 3, () =>
            {
                conditionEvaluations++;
                return conditionState;
            }) || conditionEvaluations != 1)
            throw new InvalidOperationException(
                "One conditional resolution was re-evaluated after an earlier payoff mutated combat state.");
        var firstCardTrigger = StructuredProbe("A:firstCardPlayedEachTurn", OperationScope.AbilityTrigger,
            "每回合中，当你打出第一张牌时，");
        var replayPayoff = StructuredProbe("D:ReplayEventCard", OperationScope.NonTargeted,
            "重放该牌。", new Dictionary<string, int> { ["triggerIndex"] = 0 });
        var orbPayoff = StructuredProbe("D:ChannelRandom", OperationScope.NonTargeted,
            "生成3个随机充能球。", new Dictionary<string, int> { ["triggerIndex"] = 0 });
        if (!ChaosCompositePower.HasTriggerWithLinkedEffect([firstCardTrigger, replayPayoff],
                "first_card_played_each_turn", "D:ReplayEventCard")
            || ChaosCompositePower.HasTriggerWithLinkedEffect([firstCardTrigger, orbPayoff],
                "first_card_played_each_turn", "D:ReplayEventCard"))
            throw new InvalidOperationException("First-card trigger incorrectly inherits Echo Form replay without its linked payoff.");
        if (ChaosCompositePower.LinkedEffectAmount([firstCardTrigger, replayPayoff],
                "D:ReplayEventCard",
                operation => OperationRuntimeSpecCompiler.RequireStructured(operation).Trigger?.Kind
                    == "first_card_played_each_turn",
                index => index == 1 ? 5 : 1) != 5
            || ChaosCompositePower.LinkedEffectAmount([firstCardTrigger, orbPayoff],
                "D:ReplayEventCard",
                operation => OperationRuntimeSpecCompiler.RequireStructured(operation).Trigger?.Kind
                    == "first_card_played_each_turn") != 0)
            throw new InvalidOperationException("Echo Form replay amount no longer follows its structured payoff value.");
        if (!ChaosCompositePower.IsFirstCardPlayThisTurn(1)
            || ChaosCompositePower.IsFirstCardPlayThisTurn(0)
            || ChaosCompositePower.IsFirstCardPlayThisTurn(2))
            throw new InvalidOperationException("Composable first-card triggers no longer dispatch exactly once each turn.");
        if (!ChaosCompositePower.ShouldFireOwnerTurnHpLoss(true, -1m, true)
            || ChaosCompositePower.ShouldFireOwnerTurnHpLoss(true, -1m, false)
            || ChaosCompositePower.ShouldFireOwnerTurnHpLoss(false, -1m, true)
            || ChaosCompositePower.ShouldFireOwnerTurnHpLoss(true, 1m, true))
            throw new InvalidOperationException("Owner HP-loss-during-turn triggers escaped their owner-turn boundary.");
        var restrictedHealing = StructuredProbe("N:Heal", OperationScope.NonTargeted,
            "回复5点生命。", new Dictionary<string, int>());
        if (ChaosOperationExecutor.CanBeRandomlyGeneratedInCombat([restrictedHealing])
            || !ChaosOperationExecutor.CanBeRandomlyGeneratedInCombat([orbPayoff]))
            throw new InvalidOperationException(
                "Random combat-card generation no longer excludes generated run-persistent rewards.");
        var activeTriggerProbe = new HashSet<int>();
        if (!ChaosCompositePower.TryEnterTrigger(activeTriggerProbe, 7, 0)
            || ChaosCompositePower.TryEnterTrigger(activeTriggerProbe, 7, 1)
            || !ChaosCompositePower.TryEnterTrigger(activeTriggerProbe, 8, 63)
            || ChaosCompositePower.TryEnterTrigger(activeTriggerProbe, 9, 64))
            throw new InvalidOperationException("Composite-Power trigger recursion guards no longer suppress re-entry or bound cross-trigger cycles.");
        var limiterCounts = new Dictionary<int, int>();
        long limiterEpoch = -1;
        var firstTimepoint = ChaosAbilityTriggerLimiter.BeginTimepoint();
        for (var activation = 0; activation < ChaosAbilityTriggerLimiter.MaximumActivationsPerEffect; activation++)
            if (!ChaosAbilityTriggerLimiter.TryConsume(4, firstTimepoint, ref limiterEpoch, limiterCounts))
                throw new InvalidOperationException("Composite-Power timepoint limiter rejected a legal activation.");
        if (ChaosAbilityTriggerLimiter.TryConsume(4, firstTimepoint, ref limiterEpoch, limiterCounts)
            || !ChaosAbilityTriggerLimiter.TryConsume(5, firstTimepoint, ref limiterEpoch, limiterCounts)
            || !ChaosAbilityTriggerLimiter.TryConsume(4, ChaosAbilityTriggerLimiter.BeginTimepoint(),
                ref limiterEpoch, limiterCounts))
            throw new InvalidOperationException("Composite-Power timepoint limiter no longer caps each effect independently or resets at a new timepoint.");
        var triggeredSelectedExhaust = Structured(new GeneratorOperation("N:Exhaust", OperationScope.NonTargeted,
            "消耗手牌中的2张牌。", new Dictionary<string, int> { ["triggerIndex"] = 0 }));
        var turnStartTrigger = Structured(new GeneratorOperation("A:turnStart", OperationScope.AbilityTrigger,
            "在你的回合开始时，", new Dictionary<string, int>()));
        if (!CardEffectRules.OperationNeedsChoiceContext(triggeredSelectedExhaust)
            || !CardEffectRules.TriggerSupportsChoiceContext(turnStartTrigger))
            throw new InvalidOperationException(
                "Triggered selected exhaust no longer routes through a real player-choice context.");
        var fixedValueLifecycleTemplates = new[]
        {
            "D:CostDownWhenStatusGenerated", "D:EvokeAllTwice", "D:CreateTwoWoundsInDiscard",
            "NCR:CostDownPerVoidPlayed", "NCR:CostDownWhenCreatureDies"
        };
        if (fixedValueLifecycleTemplates.Any(template => Enum.GetValues<GeneratedCharacter>()
                .SelectMany(character => CharacterComponentCatalogs.Get(character).Atoms)
                .Where(atom => atom.Template == template)
                .Any(atom => OperationRuntimeSpecCompiler.ExplicitFixedValueSlots(atom).Count == 0)))
            throw new InvalidOperationException("Generated-value lifecycle routing audit lost an explicit numeric slot.");
        var plainX = OperationRuntimeSpecCompiler.CompileLegacy(new GeneratorOperation("I:ProxyAtomic_MultiCast",
            OperationScope.Independent, "激发你最右侧的充能球X次。", new Dictionary<string, int>()));
        var plusOneX = OperationRuntimeSpecCompiler.CompileLegacy(new GeneratorOperation("I:ProxyAtomic_MultiCast",
            OperationScope.Independent, "激发你最右侧的充能球X+1次。", new Dictionary<string, int>()));
        var plainXValue = RequireSingle(plainX.Values, _ => true, "MultiCast X value slot");
        var plusOneXValue = RequireSingle(plusOneX.Values, _ => true, "MultiCast X+1 value slot");
        if (plainXValue.Source != "energy_x" || plainXValue.Offset != 0
            || plusOneXValue.Source != "energy_x" || plusOneXValue.Offset != 1)
            throw new InvalidOperationException("Direct MultiCast structured execution does not preserve paid X and X+1 upgrades.");
        if (ChaosOperationExecutor.HandExhaustSelectionCount(2, 5) != 2
            || ChaosOperationExecutor.HandExhaustSelectionCount(3, 2) != 2
            || ChaosOperationExecutor.HandExhaustSelectionCount(0, 5) != 1
            || ChaosOperationExecutor.HandExhaustSelectionCount(2, 0) != 0)
            throw new InvalidOperationException("Hand-exhaust selection ignores its printed amount or available hand size.");
        if (!ChaosOperationExecutor.RequiresOriginalOperationRoute("A:VoidFormFirstCardsFree")
            || !ChaosOperationExecutor.RequiresOriginalOperationRoute("A:ProxyAtomic_VoidForm")
            || ChaosOperationExecutor.RequiresOriginalOperationRoute("N:B"))
            throw new InvalidOperationException("Generated-value original-operation routing lost the split Void Form rule.");
        var resolvedEmptySelection = new ChaosExecutionState();
        resolvedEmptySelection.CardSelections["card1"] = Array.Empty<CardModel>();
        var selectedExhaustProbe = triggeredSelectedExhaust with { CardTargetSlot = "card1" };
        if (ChaosOperationExecutor.ResolvedCardSelection(selectedExhaustProbe, resolvedEmptySelection) is not
            { Count: 0 }
            || ChaosOperationExecutor.ResolvedCardSelection(selectedExhaustProbe, new ChaosExecutionState())
                is not null)
            throw new InvalidOperationException(
                "Resolved empty hand selections can no longer suppress a duplicate consumer prompt.");
        if (ChaosOperationExecutor.ClampedSelectionBounds(2, 2, 5) != (2, 2)
            || ChaosOperationExecutor.ClampedSelectionBounds(3, 3, 2) != (2, 2)
            || ChaosOperationExecutor.ClampedSelectionBounds(0, 3, 2) != (0, 2))
            throw new InvalidOperationException("Hand-card selectors do not preserve printed exact/up-to counts.");
        var completedSelection = ChaosOperationExecutor.CompleteMandatorySelection(
            new[] { 1, 2, 3 }, new[] { 2 }, 2, 2);
        var optionalSelection = ChaosOperationExecutor.CompleteMandatorySelection(
            new[] { 1, 2, 3 }, Array.Empty<int>(), 0, 3);
        if (!completedSelection.SequenceEqual(new[] { 2, 1 }) || optionalSelection.Count != 0)
            throw new InvalidOperationException("Mandatory multi-card selection can still under-resolve its printed count.");
        if (!ChaosOperationExecutor.RecoveryRequiresCreation(matchingCount: 0, recoverableCount: 0)
            || ChaosOperationExecutor.RecoveryRequiresCreation(matchingCount: 1, recoverableCount: 0)
            || ChaosOperationExecutor.RecoveryRequiresCreation(matchingCount: 1, recoverableCount: 1))
            throw new InvalidOperationException("Slotted derivative recovery does not create a missing first copy safely.");
        var ghostSeedMarkerProbe = new SerializableCard();
        GhostSeedEtherealPersistence.WriteMarker(ghostSeedMarkerProbe);
        if (!GhostSeedEtherealPersistence.HasMarker(ghostSeedMarkerProbe))
            throw new InvalidOperationException("Ghost Seed Ethereal marker does not survive card serialization.");
        var selfStrengthLoss = OperationRuntimeSpecCompiler.CompileLegacy(new GeneratorOperation(
            "NCR:LoseStrength", OperationScope.NonTargeted, "失去2点力量。", new Dictionary<string, int>()));
        if (ChaosOperationExecutor.StructuredSelfPowerRoute(selfStrengthLoss) != "strength_loss")
            throw new InvalidOperationException(
                "Self Strength loss can be misrouted to an absent enemy target from a card-drawn trigger.");
        var temporarySelfStrength = new OperationRuntimeSpec(OperationRuntimeSpec.CurrentSchemaVersion,
            "apply_power", "strength_this_turn", "self", "none", "none", "none",
            Array.Empty<string>(), Array.Empty<RuntimeValueSlot>());
        if (ChaosOperationExecutor.StructuredSelfPowerRoute(temporarySelfStrength) != "strength_this_turn")
            throw new InvalidOperationException("Temporary self Strength can be misrouted as permanent Strength.");
        var unroutedSelfPowers = Enum.GetValues<GeneratedCharacter>()
            .SelectMany(character => CharacterComponentCatalogs.Get(character).Atoms)
            .Select(OperationRuntimeSpecCompiler.GetOrCompile)
            .Where(spec => spec is { Opcode: "apply_power", Target: "self" })
            .Where(spec => ChaosOperationExecutor.StructuredSelfPowerRoute(spec) is null)
            .Select(spec => spec.Variant)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(variant => variant, StringComparer.Ordinal)
            .ToArray();
        if (unroutedSelfPowers.Length > 0)
            throw new InvalidOperationException(
                $"Structured self Power routes are missing: {string.Join(", ", unroutedSelfPowers)}.");
        var firstAttackTrigger = StructuredProbe("A:when", OperationScope.AbilityTrigger,
            "每回合中，当你打出第1张攻击牌时。");
        if (!ChaosCompositePower.IsNthAttackPlayedThisTurnTrigger(firstAttackTrigger)
            || ChaosCompositePower.NthAttackPlayedThisTurnThreshold(firstAttackTrigger) != 1)
            throw new InvalidOperationException("Nth-Attack trigger ignores its generated threshold.");

        var colorless = CharacterComponentCatalogs.Get(GeneratedCharacter.Colorless);
        var goldAxe = RequireSingle(colorless.Recipes, recipe => recipe.Id == "GoldAxe",
            "Colorless/GoldAxe recipe");
        if (goldAxe.Atoms.Count != 1
            || goldAxe.Atoms[0].Template != "CL:DamageEqualCardsPlayedCombat"
            || OperationRuntimeSpecCompiler.GetOrCompile(goldAxe.Atoms[0]) is not
                { Opcode: "deal_damage", Variant: "cards_played_combat", Target: "selected_enemy", Values.Count: 0 })
            throw new InvalidOperationException("Gold Axe dynamic single-hit damage routing audit failed.");
        var mindBlast = RequireSingle(colorless.Recipes, recipe => recipe.Id == "MindBlast",
            "Colorless/MindBlast recipe");
        if (mindBlast.Atoms.Count != 2
            || !ChaosOperationExecutor.IsExternallyScaledDamageDependency(
                new GeneratorOperation(mindBlast.Atoms[0].Template, mindBlast.Atoms[0].Scope,
                    string.Empty, new Dictionary<string, int>(),
                    RuntimeSpec: OperationRuntimeSpecCompiler.GetOrCompile(mindBlast.Atoms[0])))
            || mindBlast.Atoms[1].Template != "T:D"
            || ChaosCardModel.ExternalDamageBonusKey(2) != -3
            || ChaosCardModel.ExternalDamageBonusIndex(-3) != 2)
            throw new InvalidOperationException("Mind Blast damage multiplier/powered-flat routing audit failed.");

        var beatDownRecipe = RequireSingle(colorless.Recipes, recipe => recipe.Id == "BeatDown",
            "Colorless/BeatDown recipe");
        var beatDown = RequireSingle(beatDownRecipe.Atoms, _ => true, "Colorless/BeatDown atom");
        if (!ChaosOperationExecutor.IsDirectDiscardAttackAutoplay(
                new GeneratorOperation(beatDown.Template, beatDown.Scope, beatDown.ChineseText,
                    new Dictionary<string, int>())))
            throw new InvalidOperationException("Beat Down discard-pile autoplay routing audit failed.");

        var corruption = RequireSingle(CharacterComponentCatalogs.Get(GeneratedCharacter.Ironclad).Recipes,
            recipe => recipe.Id == "Corruption", "Ironclad/Corruption recipe");
        var skillPlayed = RequireSingle(corruption.Atoms,
            atom => atom.ChineseText.Contains("打出一张技能牌", StringComparison.Ordinal),
            "Ironclad/Corruption skill-played trigger atom");
        if (skillPlayed.Template != "A:whenSkillPlayed" || skillPlayed.Scope != OperationScope.AbilityTrigger)
            throw new InvalidOperationException("Skill-played Power trigger routing audit failed.");

        var falseDefense = new GeneratedCard(0, GeneratedCardType.Skill, TargetMode.Other,
            GeneratedRarity.Basic, "你在接下来的2回合内无法再从卡牌中获得格挡。",
            Array.Empty<ChaosCardGenerator.CardTag>(),
            [new GeneratorOperation("CL:NoBlockFromCards", OperationScope.Independent,
                "你在接下来的2回合内无法再从卡牌中获得格挡。", new Dictionary<string, int>())]);
        var trueDefense = falseDefense with
        {
            ChineseDescription = "获得5点格挡。",
            Operations = [new GeneratorOperation("N:B", OperationScope.NonTargeted,
                "获得5点格挡。", new Dictionary<string, int>())]
        };
        var weakDefense = trueDefense with
        {
            Operations = [new GeneratorOperation("N:B", OperationScope.NonTargeted,
                "获得3点格挡。", new Dictionary<string, int>())]
        };
        var weakDamage = trueDefense with
        {
            Type = GeneratedCardType.Attack,
            Operations = [new GeneratorOperation("T:D", OperationScope.SingleEnemyOnly,
                "造成3点伤害。", new Dictionary<string, int>(), RequiresSingleTarget: true)]
        };
        var multiHitDamage = weakDamage with
        {
            Operations = [new GeneratorOperation("N:RandomD", OperationScope.NonTargeted,
                "随机对敌人造成2点伤害2次。", new Dictionary<string, int>())]
        };
        if (ChaosRunDefinitions.CountsAsStartingDefense(falseDefense)
            || ChaosRunDefinitions.CountsAsStartingDefense(weakDefense)
            || !ChaosRunDefinitions.CountsAsStartingDefense(trueDefense)
            || ChaosRunDefinitions.CountsAsStartingDamage(weakDamage)
            || !ChaosRunDefinitions.CountsAsStartingDamage(multiHitDamage))
            throw new InvalidOperationException(
                "Starting-deck combat coverage must require at least four total Damage/Block and ignore negative Block wording.");
    }

    private static T RequireSingle<T>(IEnumerable<T> source, Func<T, bool> predicate, string label)
    {
        var matches = source.Where(predicate).Take(3).ToArray();
        return matches.Length == 1
            ? matches[0]
            : throw new InvalidOperationException(
                $"Execution routing audit expected exactly one {label}, found "
                + (matches.Length == 3 ? "at least 3" : matches.Length.ToString()) + ".");
    }

    private static void AuditRuntimeSpecs()
    {
        CatalogRuntimeSpecRegistry.ValidateCoverage();
        OperationRuntimeSpecCompiler.ValidateStructuredLocalizationIndependence();
    }

    private static void AuditCombatUpgradeOperations()
    {
        var catalogs = new[]
        {
            CharacterComponentCatalogs.Get(GeneratedCharacter.Ironclad),
            CharacterComponentCatalogs.Get(GeneratedCharacter.Silent),
            CharacterComponentCatalogs.Get(GeneratedCharacter.Defect),
            CharacterComponentCatalogs.Get(GeneratedCharacter.Necrobinder),
            CharacterComponentCatalogs.Get(GeneratedCharacter.Regent),
            CharacterComponentCatalogs.Get(GeneratedCharacter.Colorless)
        };
        var upgradeAtoms = catalogs.SelectMany(catalog => catalog.Recipes)
            .SelectMany(recipe => recipe.Atoms)
            .Where(atom => atom.ChineseText.Contains("升级", StringComparison.Ordinal))
            .ToArray();
        var templates = upgradeAtoms.Select(atom => atom.Template).ToHashSet(StringComparer.Ordinal);
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "I:Upgrade", "I:UpgradeThatCard", "NCR:UpgradeRandomDiscardCards"
        };
        if (upgradeAtoms.Length != 3 || !templates.SetEquals(expected))
            throw new InvalidOperationException("Combat card-upgrade component catalog changed without a routing audit: "
                                                + string.Join(", ", upgradeAtoms.Select(atom => atom.Template)));

        var handUpgrade = new GeneratorOperation("I:Upgrade", OperationScope.Independent,
            "升级手牌中的一张牌。", new Dictionary<string, int>());
        var movedUpgrade = new GeneratorOperation("I:UpgradeThatCard", OperationScope.Independent,
            "升级该牌。", new Dictionary<string, int>());
        var discardUpgrade = new GeneratorOperation("NCR:UpgradeRandomDiscardCards", OperationScope.NonTargeted,
            "随机升级弃牌堆中的2张牌。", new Dictionary<string, int>());
        if (!upgradeAtoms.All(atom => CardEffectRules.IsExistingCombatCardUpgrade(new GeneratorOperation(
                atom.Template, atom.Scope, atom.ChineseText, new Dictionary<string, int>())))
            || !CardEffectRules.OperationNeedsChoiceContext(handUpgrade)
            || CardEffectRules.OperationNeedsChoiceContext(movedUpgrade)
            || CardEffectRules.OperationNeedsChoiceContext(discardUpgrade))
            throw new InvalidOperationException("Combat card-upgrade choice-context routing audit failed.");
    }

    private static void AuditRunReplacement(bool auditPoolQuotas)
    {
        if (SeedBeforeLoadPatch.RequiresGeneratedPoolActivation(null, containsGeneratedCards: false)
            || SeedBeforeLoadPatch.RequiresGeneratedPoolActivation("   ", containsGeneratedCards: false)
            || !SeedBeforeLoadPatch.RequiresGeneratedPoolActivation(null, containsGeneratedCards: true)
            || !SeedBeforeLoadPatch.RequiresGeneratedPoolActivation("AA1:test", containsGeneratedCards: false))
            throw new InvalidOperationException("Vanilla/legacy generated-save activation audit failed.");
        var standaloneFreeform = new SerializableCard
        {
            Props = new SavedProperties
            {
                strings =
                [
                    new SavedProperties.SavedProperty<string>(
                        nameof(ChaosCardModel.FreeformDefinitionPayload), "FREEFORM_AUDIT")
                ]
            }
        };
        if (!SeedBeforeLoadPatch.IsStandaloneFreeformCard(standaloneFreeform)
            || SeedBeforeLoadPatch.IsStandaloneFreeformCard(new SerializableCard()))
            throw new InvalidOperationException("Standalone component-card save routing audit failed.");

        var cases = new (GeneratedCharacter Generated, CharacterModel Character, Type PoolType, int Basics)[]
        {
            (GeneratedCharacter.Ironclad, ModelDb.Character<Ironclad>(), typeof(ChaosIroncladCardPool), ChaosRunDefinitions.BasicCount),
            (GeneratedCharacter.Silent, ModelDb.Character<Silent>(), typeof(ChaosSilentCardPool), ChaosRunDefinitions.SilentBasicCount),
            (GeneratedCharacter.Defect, ModelDb.Character<Defect>(), typeof(ChaosDefectCardPool), ChaosRunDefinitions.BasicCount),
            (GeneratedCharacter.Necrobinder, ModelDb.Character<Necrobinder>(), typeof(ChaosNecrobinderCardPool), ChaosRunDefinitions.BasicCount),
            (GeneratedCharacter.Regent, ModelDb.Character<Regent>(), typeof(ChaosRegentCardPool), ChaosRunDefinitions.BasicCount),
            (GeneratedCharacter.Fool, ModelDb.Character<Fool>(), typeof(ChaosFoolCardPool), ChaosRunDefinitions.BasicCount)
        };
        foreach (var entry in cases)
        {
            ChaosRunDefinitions.SelectActiveCharactersForStartupAudit([entry.Generated]);
            var deck = entry.Character.StartingDeck.ToArray();
            if (entry.Character.CardPool.GetType() != entry.PoolType
                || deck.Length != entry.Basics
                || deck.Any(card => card is not ChaosCardModel))
                throw new InvalidOperationException($"{entry.Generated} run-pool/starting-deck replacement audit failed.");
            if (auditPoolQuotas)
            {
                var generatedPool = ChaosRunDefinitions.GetCards(entry.Generated)
                    .Select(definition => definition.Card).ToArray();
                var ordinaryX = generatedPool.Count(SpecialXCardConverter.IsOrdinaryX);
                var specialX = generatedPool.Count(SpecialXCardConverter.IsSpecial);
                if (ordinaryX > 2 || specialX is < 1 or > 2 || ordinaryX + specialX < 2)
                    throw new InvalidOperationException(
                        $"{entry.Generated} X-cost quota audit failed: ordinary={ordinaryX}, special={specialX}.");
            }
        }
        ChaosRunDefinitions.SelectActiveCharactersForStartupAudit([GeneratedCharacter.Ironclad],
            replaceStartingCards: false);
        var originalStartingDeck = ModelDb.Character<Ironclad>().StartingDeck.ToArray();
        var mixedPool = ModelDb.Character<Ironclad>().CardPool.AllCards.ToArray();
        if (originalStartingDeck.Length == 0 || originalStartingDeck.Any(card => card is ChaosCardModel)
            || mixedPool.Where(card => card.Rarity == CardRarity.Basic).Any(card => card is ChaosCardModel)
            || mixedPool.Where(card => card.Rarity != CardRarity.Basic).Any(card => card is not ChaosCardModel))
            throw new InvalidOperationException("Disabled starting-card replacement did not preserve the original Basic cards and starting deck.");
        if (ChaosBasicCardAncientRelics.IsActive)
            throw new InvalidOperationException("Basic Strike/Defend relic overrides stayed active with the original starting deck.");
        var spiralBasicProbe = ChaosCardRegistry.Canonical(GeneratedCharacter.Ironclad, 0);
        if (!SpiralChaosEligibilityPatch.EligibilityTags(spiralBasicProbe).SequenceEqual(spiralBasicProbe.Tags))
            throw new InvalidOperationException("Spiral eligibility changed with original starting cards enabled.");

        ChaosRunDefinitions.SelectActiveCharactersForStartupAudit([GeneratedCharacter.Ironclad],
            replaceStartingCards: true, preserveOriginalCards: true);
        var preservedPool = ModelDb.Character<Ironclad>().CardPool.AllCards.ToArray();
        foreach (var basic in preservedPool.OfType<ChaosCardModel>().Where(card => card.Rarity == CardRarity.Basic))
            if (!ModelDb.Enchantment<MegaCrit.Sts2.Core.Models.Enchantments.Spiral>().CanEnchant(basic))
                throw new InvalidOperationException("Spiral rejected a generated Basic card without an enchantment.");
        var expectedIroncladMultiplayer = ChaosRunDefinitions
            .OriginalCardsForPreservedPool(GeneratedCharacter.Ironclad)
            .Count(card => card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly);
        var expectedColorlessMultiplayer = ChaosRunDefinitions
            .OriginalCardsForPreservedPool(GeneratedCharacter.Colorless)
            .Count(card => card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly);
        var preservedColorlessPool = ModelDb.CardPool<ColorlessCardPool>().AllCards.ToArray();
        if (preservedPool.Any(card => card is ChaosCardModel && card.Rarity == CardRarity.Ancient)
            || preservedPool.Count(card => card is not ChaosCardModel && card.Rarity == CardRarity.Ancient)
                != ChaosRunDefinitions.AncientCount
            || preservedPool.Where(card => card.Rarity == CardRarity.Basic).Any(card => card is not ChaosCardModel)
            || expectedIroncladMultiplayer == 0
            || preservedPool.Count(card => card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly)
                != expectedIroncladMultiplayer
            || expectedColorlessMultiplayer == 0
            || preservedColorlessPool.Count(card =>
                    card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly)
                != expectedColorlessMultiplayer
            || !ChaosBasicCardAncientRelics.IsActive
            || ChaosRunDefinitions.GenerationCountFor(GeneratedCharacter.Ironclad)
                != ChaosRunDefinitions.CountFor(GeneratedCharacter.Ironclad) - ChaosRunDefinitions.AncientCount)
            throw new InvalidOperationException(
                "Preserved-original pool did not retain the complete vanilla pool, including multiplayer cards, "
                + "while replacing generated Ancients and retaining generated Basics.");

        ChaosRunDefinitions.SelectActiveCharactersForStartupAudit(
            [GeneratedCharacter.Ironclad, GeneratedCharacter.Silent]);
        var ironcladDeck = ModelDb.Character<Ironclad>().StartingDeck.ToArray();
        var silentDeck = ModelDb.Character<Silent>().StartingDeck.ToArray();
        var inactiveDeck = ModelDb.Character<Defect>().StartingDeck.ToArray();
        if (ironcladDeck.Any(card => card is not ChaosCardModel)
            || silentDeck.Any(card => card is not ChaosCardModel)
            || inactiveDeck.Any(card => card is ChaosCardModel)
            || !ChaosRunDefinitions.ActiveCharacters.SequenceEqual(
                new[] { GeneratedCharacter.Ironclad, GeneratedCharacter.Silent }.OrderBy(character => character)))
            throw new InvalidOperationException("Multiplayer active-character/starting-deck replacement audit failed.");
        var canonicalizedResumeSave = new SerializableRun { Modifiers = [] };
        SaveGeneratedPoolPatch.AttachSnapshot(canonicalizedResumeSave);
        var firstResumePayload = ChaosPoolSnapshot.ReadFrom(canonicalizedResumeSave);
        SaveGeneratedPoolPatch.AttachSnapshot(canonicalizedResumeSave);
        if (string.IsNullOrWhiteSpace(firstResumePayload)
            || !string.Equals(firstResumePayload, ChaosPoolSnapshot.ReadFrom(canonicalizedResumeSave),
                StringComparison.Ordinal)
            || canonicalizedResumeSave.Modifiers.Count(modifier =>
                modifier.Id == ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id) != 1)
            throw new InvalidOperationException("Canonicalized multiplayer save snapshot reattachment audit failed.");
        foreach (var entry in cases)
            if (entry.Character.CardPool.GetType() != entry.PoolType)
                throw new InvalidOperationException($"Non-current {entry.Generated} pool was not replaced during a chaos run.");
        var colorless = ModelDb.CardPool<ColorlessCardPool>().AllCards.ToArray();
        if (colorless.Length != ChaosRunDefinitions.ColorlessCount
            || colorless.Any(card => card is not ChaosColorlessCardModel)
            || colorless.Any(card => card.GetType().Name == "Fasten"))
            throw new InvalidOperationException("Colorless run-pool replacement audit failed.");
        var basicCardRelics = new RelicModel[]
        {
            ModelDb.Relic<NeowsTalisman>().ToMutable(),
            ModelDb.Relic<LeafyPoultice>().ToMutable(),
            ModelDb.Relic<LargeCapsule>().ToMutable(),
            ModelDb.Relic<GhostSeed>().ToMutable(),
            ModelDb.Relic<PandorasBox>().ToMutable(),
            ModelDb.Relic<NutritiousSoup>().ToMutable(),
            ModelDb.Relic<PaelsClaw>().ToMutable()
        };
        foreach (var relic in basicCardRelics)
        {
            var description = relic.DynamicDescription.GetFormattedText();
            var eventDescription = relic.DynamicEventDescription.GetFormattedText();
            if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(eventDescription)
                || description.Contains('{') || eventDescription.Contains('{'))
                throw new InvalidOperationException($"{relic.Id} chaos relic-description audit failed.");
        }
        var tooltipRelics = basicCardRelics
            .Where(relic => relic is GhostSeed or PandorasBox or NutritiousSoup or PaelsClaw);
        if (tooltipRelics.Any(relic => !relic.HoverTipsExcludingRelic.Any()))
            throw new InvalidOperationException("Restored generated-card relic hover-tip audit failed.");
        var restoredRelics = new RelicModel[]
        {
            ModelDb.Relic<GhostSeed>(),
            ModelDb.Relic<PandorasBox>(),
            ModelDb.Relic<PaelsClaw>(),
            ModelDb.Relic<NutritiousSoup>()
        };
        if (restoredRelics.Any(relic => !relic.IsAllowed(NullRunState.Instance))
            || !ModelDb.Relic<StrikeDummy>().IsAllowed(NullRunState.Instance))
            throw new InvalidOperationException("Restored generated-card relic availability audit failed.");
        if (!MassiveScrollChaosAvailability.ShouldSuppress(runActive: true, preserveOriginalCards: false)
            || MassiveScrollChaosAvailability.ShouldSuppress(runActive: true, preserveOriginalCards: true)
            || MassiveScrollChaosAvailability.ShouldSuppress(runActive: false, preserveOriginalCards: false))
            throw new InvalidOperationException("Massive Scroll generated-pool availability audit failed.");
        if (!ModelDb.AncientEvent<Pael>().AllPossibleOptions.Any(option => option.Relic is PaelsClaw)
            || !ModelDb.AncientEvent<Tezcatara>().AllPossibleOptions.Any(option => option.Relic is NutritiousSoup))
            throw new InvalidOperationException("Restored generated-card Ancient relic-option audit failed.");
    }

    private static void AuditExternalCatalogs()
    {
        var characters = new[] { GeneratedCharacter.Defect, GeneratedCharacter.Necrobinder, GeneratedCharacter.Regent, GeneratedCharacter.Colorless };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var character in characters)
        {
            var catalog = CharacterComponentCatalogs.Get(character);
            CardNameGenerator.ValidateCatalog(catalog);
            var assembler = new ComponentAssemblyGenerator(new Random(20260820), character);
            var unreachable = catalog.Recipes.Where(recipe => !assembler.CanAssemble(recipe)).Select(recipe => recipe.Id).ToArray();
            if (unreachable.Length > 0)
                throw new InvalidOperationException($"{character} original-card assembly audit failed: {string.Join(", ", unreachable)}");
            var wholeCardProxies = catalog.AtomKeys.Where(key => key.Contains(":Proxy", StringComparison.Ordinal)
                && !key.Contains("ProxyAtomic_", StringComparison.Ordinal)
                && !key.Contains("ProxyDamage_Atomic_", StringComparison.Ordinal)).ToArray();
            if (wholeCardProxies.Length > 0)
                throw new InvalidOperationException($"{character} still contains non-atomic whole-card proxies: {string.Join(", ", wholeCardProxies)}");
            foreach (var key in catalog.AtomKeys.Where(key => key.Contains(":Proxy", StringComparison.Ordinal)))
                if (!seen.Add(key))
                    throw new InvalidOperationException($"Character-specific operation leaked across catalogs: {key}");
        }

        var regent = CharacterComponentCatalogs.Get(GeneratedCharacter.Regent).Recipes;
        var noStars = regent.Count(recipe => recipe.StarCost < 0 && !recipe.HasStarCostX);
        var starX = regent.Count(recipe => recipe.HasStarCostX);
        var fixedStars = regent.Count(recipe => recipe.StarCost > 0);
        if (noStars != 64 || starX != 1 || fixedStars != 21)
            throw new InvalidOperationException($"Regent star-cost distribution audit failed: none={noStars}, X={starX}, fixed={fixedStars}.");
    }

    private static void RunExternalStressAuditIfRequested()
    {
        if (!string.Equals(System.Environment.GetEnvironmentVariable("AUTOANTHONY_STRESS_AUDIT"), "1", StringComparison.Ordinal)) return;
        var characters = new[] { GeneratedCharacter.Defect, GeneratedCharacter.Necrobinder, GeneratedCharacter.Regent, GeneratedCharacter.Colorless };
        foreach (var character in characters)
        {
            RandomCardGenerator? generator = null;
            for (var index = 0; index < 10_000; index++)
            {
                if (index % 90 == 0)
                    generator = new RandomCardGenerator(character, 20260820 + (int)character * 997 + index);
                var card = generator!.Generate();
                CardTemplateValidator.Validate(card);
                if (card.Character != character)
                    throw new InvalidOperationException($"{character} stress audit generated a {card.Character} card.");
                var forbiddenPrefixes = character switch
                {
                    GeneratedCharacter.Defect => new[] { "NCR:", "R:" },
                    GeneratedCharacter.Necrobinder => new[] { "D:", "R:" },
                    GeneratedCharacter.Regent => new[] { "D:", "NCR:" },
                    GeneratedCharacter.Colorless => new[] { "D:", "NCR:", "R:" },
                    _ => Array.Empty<string>()
                };
                if (card.Operations.Any(operation => forbiddenPrefixes.Any(prefix =>
                        operation.Template.StartsWith(prefix, StringComparison.Ordinal))))
                    throw new InvalidOperationException($"{character} stress audit found a leaked character operation.");
            }
            Log.Info($"[AutoAnthony] {character} 10,000-card generation stress audit passed.");
        }
    }

    private static void DumpExternalNameCatalogIfRequested()
    {
        if (!string.Equals(System.Environment.GetEnvironmentVariable("AUTOANTHONY_DUMP_NAMES"), "1", StringComparison.Ordinal)) return;
        foreach (var character in new[] { GeneratedCharacter.Defect, GeneratedCharacter.Necrobinder, GeneratedCharacter.Regent, GeneratedCharacter.Colorless })
            foreach (var recipe in CharacterComponentCatalogs.Get(character).Recipes)
                Log.Info($"[AutoAnthonyName] {character}|{recipe.Id}|{recipe.ChineseTitle}|{recipe.EnglishTitle}");
    }

    private static void LogDistributionAuditIfRequested()
    {
        if (!string.Equals(System.Environment.GetEnvironmentVariable("AUTOANTHONY_DISTRIBUTION_AUDIT"), "1", StringComparison.Ordinal)) return;
        var characters = new[]
        {
            GeneratedCharacter.Silent, GeneratedCharacter.Defect,
            GeneratedCharacter.Necrobinder, GeneratedCharacter.Regent
            , GeneratedCharacter.Colorless
        };
        foreach (var character in characters)
        {
            var catalog = CharacterComponentCatalogs.Get(character);
            var rarities = character == GeneratedCharacter.Colorless
                ? new[] { GeneratedRarity.Uncommon, GeneratedRarity.Rare }
                : Enum.GetValues<GeneratedRarity>();
            foreach (var rarity in rarities)
            {
                RandomCardGenerator? generator = null;
                var cards = Enumerable.Range(0, 500).Select(index =>
                {
                    if (index % 90 == 0)
                        generator = new RandomCardGenerator(character,
                            20260820 + (int)character * 997 + (int)rarity * 10_000 + index);
                    return generator!.Generate(rarity);
                }).ToArray();
                var fixedCosts = cards.Where(card => card.Cost >= 0).Select(card => card.Cost).ToArray();
                var effects = cards.Select(card => card.Operations.Count(operation =>
                    !operation.Template.StartsWith("N_SELECT_", StringComparison.Ordinal))).ToArray();
                var source = catalog.Recipes.Where(recipe => recipe.OriginalRarity == rarity).ToArray();
                Log.Info($"[AutoAnthonyDistribution] {character}/{rarity}: "
                    + $"cost={fixedCosts.Average():0.00}, zero={cards.Count(card => card.Cost == 0) / 5d:0.0}%, "
                    + $"effects={effects.Average():0.00}; sourceCost={source.Where(recipe => recipe.Cost >= 0).Average(recipe => recipe.Cost):0.00}, "
                    + $"sourceEffects={source.Average(recipe => recipe.Atoms.Count):0.00}");
            }
        }
    }

    private static void Audit(GeneratedCharacter character)
    {
        ChaosStatPreview.Audit();
        var definitions = ChaosRunDefinitions.GetCards(character);
        DerivativePoolConstraintResolver.Audit(definitions.Select(definition => definition.Card).ToArray());
        if (character != GeneratedCharacter.Colorless)
        {
            var startingCards = definitions.Take(10).Select(definition => definition.Card).ToArray();
            var damageCoverage = startingCards.Count(ChaosRunDefinitions.CountsAsStartingDamage);
            var defenseCoverage = startingCards.Count(ChaosRunDefinitions.CountsAsStartingDefense);
            var highResourceCards = startingCards.Count(StartingPoolConstraintResolver.IsHighResourceCard);
            if (damageCoverage < 4 || defenseCoverage < 4)
                throw new InvalidOperationException($"{character} starting coverage audit failed: damage={damageCoverage}, defense={defenseCoverage}.");
            if (highResourceCards > StartingPoolConstraintResolver.MaximumHighResourceCards)
                throw new InvalidOperationException($"{character} starting resource audit failed: highResource={highResourceCards}.");
        }
        var generatedChineseNames = definitions.Select(definition => definition.Card.Name!.Chinese).ToArray();
        var generatedEnglishNames = definitions.Select(definition => definition.Card.Name!.English).ToArray();
        if (generatedChineseNames.Distinct(StringComparer.Ordinal).Count() != generatedChineseNames.Length
            || generatedEnglishNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != generatedEnglishNames.Length)
            throw new InvalidOperationException($"{character} generated duplicate card names within one pool.");
        var catalog = CharacterComponentCatalogs.Get(character);
        var originalChineseNames = catalog.Recipes.Select(recipe => recipe.ChineseTitle).ToHashSet(StringComparer.Ordinal);
        var originalEnglishNames = catalog.Recipes.Where(recipe => !string.IsNullOrWhiteSpace(recipe.EnglishTitle))
            .Select(recipe => recipe.EnglishTitle).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (generatedChineseNames.Any(originalChineseNames.Contains) || generatedEnglishNames.Any(originalEnglishNames.Contains))
            throw new InvalidOperationException($"{character} generated a card name identical to an original card.");

        var cards = Enumerable.Range(0, ChaosRunDefinitions.CountFor(character)).Select(slot => ChaosCardRegistry.Canonical(character, slot)).ToArray();
        var counts = cards.GroupBy(card => card.Rarity).ToDictionary(group => group.Key, group => group.Count());
        var valid = character == GeneratedCharacter.Colorless
            ? cards.Length == ChaosRunDefinitions.ColorlessCount
                && counts.GetValueOrDefault(CardRarity.Uncommon) == ChaosRunDefinitions.ColorlessUncommonCount
                && counts.GetValueOrDefault(CardRarity.Rare) == ChaosRunDefinitions.ColorlessRareCount
            : cards.Length == ChaosRunDefinitions.CountFor(character)
            && counts.GetValueOrDefault(MegaCrit.Sts2.Core.Entities.Cards.CardRarity.Basic) == ChaosRunDefinitions.BasicCountFor(character)
            && counts.GetValueOrDefault(MegaCrit.Sts2.Core.Entities.Cards.CardRarity.Common) == 20
            && counts.GetValueOrDefault(MegaCrit.Sts2.Core.Entities.Cards.CardRarity.Uncommon) == 35
            && counts.GetValueOrDefault(MegaCrit.Sts2.Core.Entities.Cards.CardRarity.Rare) == 25
            && counts.GetValueOrDefault(MegaCrit.Sts2.Core.Entities.Cards.CardRarity.Ancient) == 2;
        if (!valid) throw new InvalidOperationException($"AutoAnthony {character} card slot rarity audit failed.");
        // This checks cross-color priority, per-pool uniqueness, and the two-way same-color Ancient assignment
        // once for the complete pool instead of rebuilding the source-art index for every individual card.
        ChaosRunDefinitions.AuditPortraitSelections(character, definitions);
        foreach (var canonical in cards)
        {
            var mutable = (ChaosCardModel)canonical.ToMutable();
            CardTemplateValidator.Validate(mutable.Generated,
                allowRandomizedNumericValues: ChaosRunDefinitions.ActiveNumericRandomMode);
            if (mutable.Generated.Operations.Any(operation => operation.Template.Any(character => character > 127)))
                throw new InvalidOperationException($"AutoAnthony operation ID is not ASCII-only for {canonical.Id}.");
            // Validate the actual SmartFormat template without calling GetDescriptionForPile: at this point custom
            // cards have not yet been attached to their pool, so EnergyIconHelper cannot be used safely.
            var chinese = LocManager.Instance.Language is "zhs" or "zht";
            var styledChinese = ChaosRuntimeDescriptionRenderer.Render(mutable, chinese: true);
            CardTextStyle.ValidateRenderedChinese(styledChinese);
            var styledEnglish = ChaosRuntimeDescriptionRenderer.Render(mutable, chinese: false);
            EnglishCardDescriptionRenderer.ValidateRenderedEnglish(styledEnglish);
            foreach (var derivativeUpgrade in mutable.Generated.Upgrade?.Effects.Where(effect =>
                         effect.Kind == CardUpgradeKind.UpgradeDerivative && effect.OperationIndex is not null)
                     ?? Enumerable.Empty<CardUpgradeEffect>())
            {
                var operation = mutable.Generated.Operations[derivativeUpgrade.OperationIndex!.Value];
                if (!DerivativeSlotCatalog.SupportsUpgrade(operation.Template, operation.DerivativeId))
                    continue;
                var derivativeName = DerivativeSlotCatalog.ChineseCardName(operation);
                if (!styledChinese.Contains("{IfUpgraded:show:", StringComparison.Ordinal)
                    || !styledChinese.Contains(derivativeName + "+", StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"AutoAnthony derivative upgrade preview audit failed for {canonical.Id}: {styledChinese}");
            }
            if (mutable.Generated.Operations.Any(operation => operation.Template.StartsWith("N_SELECT_", StringComparison.Ordinal))
                && (styledChinese.Split('\n').Any(line => line is "选择你手牌中的一张牌。" or "选择你手牌中的一张攻击牌。")
                    || styledEnglish.Split('\n').Any(line => line is "Choose a card in your Hand." or "Choose an Attack in your Hand.")))
                throw new InvalidOperationException($"AutoAnthony internal card-slot selector leaked into card text for {canonical.Id}.");
            if (System.Text.RegularExpressions.Regex.IsMatch(styledChinese, @"(?m)^虚无(?:。|$)")
                || styledChinese.Contains("你的格挡不会在回合开始时移除", StringComparison.Ordinal)
                || styledChinese.Contains("获得等同于目标易伤层数的力量", StringComparison.Ordinal)
                || styledChinese.Contains("当此牌被消耗时", StringComparison.Ordinal))
                throw new InvalidOperationException($"AutoAnthony Chinese text style audit failed for {canonical.Id}: {styledChinese}");
            var descriptionTemplate = ChaosRuntimeDescriptionCache.GetFormatted(mutable, chinese);
            if (!ReferenceEquals(descriptionTemplate, ChaosRuntimeDescriptionCache.GetFormatted(mutable, chinese)))
                throw new InvalidOperationException($"AutoAnthony description-template cache missed for {canonical.Id}.");
            if (mutable.Generated.Operations.Any(CardEffectRules.IsEnergyGainOperation)
                && !descriptionTemplate.Contains(":energyIcons()}", StringComparison.Ordinal))
                throw new InvalidOperationException($"AutoAnthony energy icon template audit failed for {canonical.Id}.");
            for (var operationIndex = 0; operationIndex < mutable.Generated.Operations.Count; operationIndex++)
            {
                var operation = mutable.Generated.Operations[operationIndex];
                if (!CardEffectRules.IsEnemyDamage(operation)
                    || operation.Template.Contains(":Proxy", StringComparison.Ordinal)
                       && operation.Template != "T:ProxyDamage_Atomic_Poke"
                    || !ChaosOperationVariables.TryGetInitialValue(operation, out _))
                    continue;
                var variableName = ChaosOperationVariables.Name(operation, operationIndex);
                var expectsOstyDealer = operation.Template is "NCR:OstyDamage" or "NCR:OstyAllDamage"
                    or "T:ProxyDamage_Atomic_Poke";
                if (!mutable.DynamicVars.TryGetValue(variableName, out var variable)
                    || expectsOstyDealer && variable is not OstyDamageVar
                    || !expectsOstyDealer && variable is not DamageVar
                    || !descriptionTemplate.Contains("{" + variableName + ":", StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"AutoAnthony damage variable binding audit failed for {canonical.Id}/{operation.Template}: "
                        + $"slot={variableName}; variable={variable?.GetType().Name ?? "missing"}; "
                        + $"template={descriptionTemplate.Replace('\n', '|')}.");
            }
            ChaosRuntimeDescriptionCache.InstallIfChanged(
                LocManager.Instance.GetTable("cards"), canonical.Id.Entry + ".description", descriptionTemplate);
            var formatProbe = new LocString("cards", canonical.Id.Entry + ".description");
            mutable.DynamicVars.AddTo(formatProbe);
            // The normal CardModel formatting path always supplies this selector. Keep it true here so startup
            // audits parse and resolve the combat-only statistical-preview branch as well as the ordinary text.
            formatProbe.Add("InCombat", true);
            formatProbe.Add(new IfUpgradedVar(UpgradeDisplay.Normal));
            var energyPrefix = character.ToString().ToLowerInvariant();
            formatProbe.Add("energyPrefix", energyPrefix);
            formatProbe.Add("singleStarIcon", "[img]res://images/packed/sprite_fonts/star_icon.png[/img]");
            foreach (var energyVar in mutable.DynamicVars.Values.OfType<EnergyVar>())
                energyVar.ColorPrefix = energyPrefix;
            var formattedProbe = formatProbe.GetFormattedText();
            if (System.Text.RegularExpressions.Regex.IsMatch(formattedProbe,
                    @"\{(?:Calculated(?:Block|Damage|Hits|Cards|Focus|Channels|Strength)|Damage|Block|Energy|HpLoss|Amount)\d+"))
                throw new InvalidOperationException($"AutoAnthony unresolved dynamic variable for {canonical.Id}: {formattedProbe}");
            // Materialize every generated hover tip while ModelDb and localization are live. This catches invalid
            // derivative/orb/power mappings at startup instead of waiting for the player to hover that exact card.
            _ = mutable.HoverTips.ToArray();
            mutable.ExtraDamage = 7;
            mutable.ExtraBlock = 6;
            var restored = (ChaosCardModel)CardModel.FromSerializable(mutable.ToSerializable());
            if (restored.ExtraDamage != 7 || restored.ExtraBlock != 6)
                throw new InvalidOperationException($"AutoAnthony card save round-trip audit failed for {canonical.Id}.");
        }
        if (character == GeneratedCharacter.Necrobinder)
        {
            var deckVersion = (ChaosCardModel)cards[0].ToMutable();
            var combatVersion = (ChaosCardModel)cards[0].ToMutable();
            combatVersion.DeckVersion = deckVersion;
            ChaosOperationExecutor.IncreaseCardDamageForRun(combatVersion, 8);
            if (combatVersion.ExtraDamage != 8 || deckVersion.ExtraDamage != 8)
                throw new InvalidOperationException("Run-persistent card damage did not propagate to the deck version.");
        }
        if (character == GeneratedCharacter.Defect)
        {
            var deckVersion = (ChaosCardModel)cards[0].ToMutable();
            var combatVersion = (ChaosCardModel)cards[0].ToMutable();
            combatVersion.DeckVersion = deckVersion;
            ChaosOperationExecutor.IncreaseCardBlockForRun(combatVersion, 5);
            if (combatVersion.ExtraBlock != 5 || deckVersion.ExtraBlock != 5)
                throw new InvalidOperationException("Run-persistent card Block did not propagate to the deck version.");
        }
        var powerSource = cards.Cast<ChaosCardModel>().FirstOrDefault(candidate =>
            ChaosCompositePower.DescriptionOperations(candidate.Generated.Operations).Count > 0);
        if (powerSource is null) return;
        var previewPower = (ChaosCompositePower)ModelDb.Power<ChaosCompositePower>().ToMutable();
        previewPower.Configure(character, powerSource.Definition.Slot, false, false,
            resolvedEnergyXValue: 3, resolvedStarXValue: 3);
        var formattedPowerDescription = previewPower.Description.GetFormattedText();
        if (string.IsNullOrWhiteSpace(formattedPowerDescription)
            || formattedPowerDescription.Contains("{description}", StringComparison.Ordinal))
            throw new InvalidOperationException("AutoAnthony power description formatting audit failed.");
        if (!ResourceLoader.Exists(previewPower.Definition.PowerIconPath)
            || !ResourceLoader.Exists(previewPower.Definition.PowerBigIconPath))
            throw new InvalidOperationException("AutoAnthony power icon audit failed.");

        var tinkeredTriggerSource = cards.Cast<ChaosCardModel>().FirstOrDefault(candidate =>
            candidate.Generated.Operations.Any(operation =>
                operation.Scope is OperationScope.AbilityTrigger or OperationScope.ConditionalTrigger
                && ChaosOperationExecutor.RequiresCompositePower(operation)));
        if (tinkeredTriggerSource is null) return;
        var tinkeredPayload = CardTinkeringApi.SerializeCard(tinkeredTriggerSource.Generated);
        var tinkeredPower = (ChaosCompositePower)ModelDb.Power<ChaosCompositePower>().ToMutable();
        tinkeredPower.ConfigureTinkered(character, tinkeredTriggerSource.Definition.Slot,
            tinkeredTriggerSource.IsUpgraded, permanent: true, specialXValue: 0,
            resolvedEnergyXValue: 0, resolvedStarXValue: 0, capturedOperationValues: [],
            sourceTargetCombatId: null, profileId: tinkeredTriggerSource.RuntimeProfileId,
            sourceTinkeredDefinitionPayload: tinkeredPayload, sourceDeckIndex: -1);
        if (tinkeredPower.SourceTinkeredDefinitionPayload != tinkeredPayload
            || GeneratedCardEffectIdentity.Signature(tinkeredPower.Definition.Card)
                != GeneratedCardEffectIdentity.Signature(tinkeredTriggerSource.Generated))
            throw new InvalidOperationException("Card Tinkering composite-Power definition round-trip audit failed.");
        var tinkeredTriggerIndex = tinkeredPower.Definition.Card.Operations.ToList().FindIndex(operation =>
            operation.Scope is OperationScope.AbilityTrigger or OperationScope.ConditionalTrigger
            && ChaosOperationExecutor.RequiresCompositePower(operation));
        var tinkeredTimepoint = ChaosAbilityTriggerLimiter.BeginTimepoint();
        for (var activation = 0; activation < ChaosAbilityTriggerLimiter.MaximumActivationsPerEffect; activation++)
            if (!tinkeredPower.TryConsumeTimepointTrigger(tinkeredTriggerIndex, tinkeredTimepoint))
                throw new InvalidOperationException("Card Tinkering ability limiter rejected a legal activation.");
        if (tinkeredPower.TryConsumeTimepointTrigger(tinkeredTriggerIndex, tinkeredTimepoint)
            || !tinkeredPower.TryConsumeTimepointTrigger(tinkeredTriggerIndex,
                ChaosAbilityTriggerLimiter.BeginTimepoint()))
            throw new InvalidOperationException("Card Tinkering ability limiter did not cap or reset correctly.");
    }
}
