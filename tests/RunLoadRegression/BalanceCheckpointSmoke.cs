using AutoAnthony;
using ChaosCardGenerator;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using System.Text.Json;

internal static class BalanceCheckpointSmoke
{
    private static RewardsSet? _observedRewards;
    private static int _shownPreviews;
    private static int _portraitVariantQueries;
    private static object? _stagedPlan;
    private static bool _rejectNextRewardCopy;
    private static readonly Type OverlayType = typeof(BalanceAdjustmentModifier).Assembly
        .GetType("AutoAnthony.BalanceAdjustmentOverlay", throwOnError: true)!;

    internal static async Task Verify(SceneTree tree, Func<Task> continueRun, Func<string> poolFingerprint,
        Func<Player, string[]> projectDeck)
    {
        var hooks = new Harmony("autoanthony.tests.balance-checkpoint");
        hooks.Patch(AccessTools.Method(typeof(BalanceAdjustmentModifier),
                nameof(BalanceAdjustmentModifier.BeforeCombatRewardOffered)),
            postfix: new HarmonyMethod(typeof(BalanceCheckpointSmoke), nameof(RecordRewards)));
        hooks.Patch(AccessTools.Method(OverlayType, "PopulateCardPreviews"),
            postfix: new HarmonyMethod(typeof(BalanceCheckpointSmoke), nameof(RecordPreview)));
        var settings = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.ChaosModSettings", true)!;
        foreach (var field in new[] { "_enabled", "_addGeneratedCards", "_replaceStartingCards",
                     "_numericBalanceOptimization", "_biweeklyBalanceAdjustments" })
            AccessTools.Field(settings, field).SetValue(null, true);
        foreach (var field in new[] { "_ultimateChaos", "_numericRandomMode", "_preserveOriginalCards" })
            AccessTools.Field(settings, field).SetValue(null, false);

        var player = Player.CreateForNewRun(ModelDb.Character<Ironclad>(), UnlockState.all, 1);
        var acts = ActModel.GetRandomList(new Rng(1, "balance-checkpoint"), UnlockState.all, false).ToArray();
        var state = await NGame.Instance!.StartNewSingleplayerRun(player, true, acts, [],
            "AA_RELEASE_BALANCE_CHECKPOINT", GameMode.Standard, false);
        VerifyReworkIgnoresLocalPortraitVariants(hooks, player);
        VerifyReworkKeepsNameMechanics(player);
        VerifyAbandonedPlansReleasePreviews(hooks, Modifier(state), player);
        var next = state.CurrentMapPoint!.Children.OrderBy(point => point.coord.col).First();
        next.PointType = MapPointType.Monster;
        await RunManager.Instance.EnterMapCoord(next.coord).WaitAsync(TimeSpan.FromSeconds(30));
        await Until(tree, () => CombatManager.Instance.IsInProgress, "native combat");
        VerifyFreeformCardLifetimes(hooks, player);
        var modifier = Modifier(state);
        modifier.CompletedCombats = 1;
        var room = (CombatRoom)state.CurrentRoom!;
        await CreatureCmd.Kill(room.CombatState.HittableEnemies.ToArray(), force: true);
        await Until(tree, () => CurrentOverlay() is not null, "initial adjustment");

        var pendingSave = ReadSave();
        Check(pendingSave.PreFinishedRoom?.IsPreFinished == true && modifier.AdjustmentPending,
            "native save marks the finished combat and the pending batch");
        var originalPool = poolFingerprint();
        var originalDeck = projectDeck(player);
        var first = CurrentOverlay()!;
        Confirm(first);
        await Until(tree, () => CurrentOverlay() is { } nextOverlay && nextOverlay != first, "second adjustment");
        Check(modifier.AdjustmentPending && originalPool == poolFingerprint()
              && originalDeck.SequenceEqual(projectDeck(player)),
            "confirming just one preview leaves the pool and deck unchanged");
        NOverlayStack.Instance!.Clear();
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        Check(modifier.AdjustmentPending && modifier.ConfirmedGoldRewards == 0 && _observedRewards is null,
            "clearing an unconfirmed overlay does not apply or queue rewards");

        await NGame.Instance!.ReturnToMainMenu();
        _shownPreviews = 0;
        var load = continueRun();
        var confirmationDeadline = DateTime.UtcNow.AddSeconds(50);
        while (!load.IsCompleted)
        {
            CheckDeadline(confirmationDeadline, "load and confirm the restored batch");
            if (NGame.Instance?.Transition is { InTransition: false } && CurrentOverlay() is { } overlay)
                Confirm(overlay);
            // A rendered frame gives the real transition and UI a chance to advance.
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        await load;
        await Until(tree, () => _observedRewards is not null, "committed rewards");
        state = RunManager.Instance.DebugOnlyGetState()!;
        modifier = Modifier(state);
        var offered = _observedRewards!;
        var committedSave = ReadSave();
        Check(!modifier.AdjustmentPending && modifier.ConfirmedGoldRewards == _shownPreviews
              && _shownPreviews is >= 3 and <= 5 && offered.Rewards.OfType<GoldReward>()
                  .Count(reward => reward.Amount == 8) == _shownPreviews,
            "resuming a pending batch presents every adjustment and queues one 8-Gold reward per commit");
        Check(JsonSerializer.Serialize(pendingSave.Players[0].Rng) == JsonSerializer.Serialize(committedSave.Players[0].Rng),
            "the committed save precedes native reward RNG");
        var controlRewardCount = offered.Rewards.Count;
        await modifier.BeforeCombatRewardOffered(offered, (CombatRoom)state.CurrentRoom!);
        Check(offered.Rewards.Count == controlRewardCount, "one materialized reward set cannot receive the gold twice");
        var finalPool = poolFingerprint();
        var finalDeck = projectDeck(state.Players.Single());
        var expectedGold = modifier.ConfirmedGoldRewards;
        var rewardCards = RewardProjection(offered);

        await NGame.Instance!.ReturnToMainMenu();
        _shownPreviews = 0;
        _observedRewards = null;
        await continueRun().WaitAsync(TimeSpan.FromSeconds(30));
        await Until(tree, () => _observedRewards is not null, "restored rewards");
        state = RunManager.Instance.DebugOnlyGetState()!;
        modifier = Modifier(state);
        Check(_shownPreviews == 0 && !modifier.AdjustmentPending && expectedGold == modifier.ConfirmedGoldRewards
              && finalPool == poolFingerprint() && finalDeck.SequenceEqual(projectDeck(state.Players.Single()))
              && rewardCards.SequenceEqual(RewardProjection(_observedRewards!)),
            "reloading a committed batch restores the same deck, pool, and reward options without repeating the UI");
        VerifyAddedPoolRecovery(modifier, state.Players.Single().Deck.Cards.OfType<ChaosCardModel>().First());
        VerifyRewardReplacementFailures(hooks, modifier, state.Players.Single());

        // Old versions tracked per-player completion without storing the batch's gold count. Reloading a partial
        // acknowledgement must keep the already-saved deck/pool and must not apply a fresh batch on behalf of peers.
        modifier.AdjustmentPending = true;
        modifier.PendingCombatKey = modifier.ConfirmedRewardCombatKey;
        modifier.ProcessedPlayerIds = state.Players.Single().NetId.ToString();
        await SaveManager.Instance.SaveRun(state.CurrentRoom, saveProgress: false);
        await NGame.Instance!.ReturnToMainMenu();
        _shownPreviews = 0;
        await continueRun().WaitAsync(TimeSpan.FromSeconds(30));
        state = RunManager.Instance.DebugOnlyGetState()!;
        modifier = Modifier(state);
        Check(_shownPreviews == 0 && !modifier.AdjustmentPending && modifier.ConfirmedGoldRewards == 0
              && finalPool == poolFingerprint() && finalDeck.SequenceEqual(projectDeck(state.Players.Single())),
            "a partly acknowledged legacy batch is cleared without rerolling or changing the inherited deck");
        await VerifyDeckTransactions(modifier, state.Players.Single());
        await NGame.Instance!.ReturnToMainMenu();
        GD.Print("AA_SMOKE_BALANCE_CHECKPOINT_PASS");
    }

    private static void VerifyReworkIgnoresLocalPortraitVariants(Harmony hooks, Player player)
    {
        var assembly = typeof(ChaosCardModel).Assembly;
        var planner = assembly.GetType("AutoAnthony.BalanceAdjustmentPlanner", throwOnError: true)!;
        var rank = AccessTools.Method(planner, "ReworkIdentityWeight");
        var portraitCompatibility = assembly.GetType("AutoAnthony.ChaosPortraitCompatibility", throwOnError: true)!;
        var variants = AccessTools.Method(portraitCompatibility, "GetAvailableVariants");
        hooks.Patch(variants, prefix: new HarmonyMethod(typeof(BalanceCheckpointSmoke), nameof(RecordPortraitVariantQuery)));
        var randomArt = AccessTools.Field(typeof(ChaosRunDefinitions), "_activeRandomCardArt");
        var originalRandomArt = randomArt.GetValue(null);
        try
        {
            var source = player.Deck.Cards.OfType<ChaosCardModel>().First();
            var candidate = player.Deck.Cards.OfType<ChaosCardModel>().Last().Generated;
            randomArt.SetValue(null, false);
            var nativeRank = (long)rank.Invoke(null, [source, candidate, new System.Random(42)])!;
            _portraitVariantQueries = 0;
            randomArt.SetValue(null, true);
            var rankWithRandomArt = (long)rank.Invoke(null, [source, candidate, new System.Random(42)])!;
            Check(_portraitVariantQueries == 0 && nativeRank == rankWithRandomArt,
                "rework ranking uses stable card sources without querying this peer's optional portrait variants");
        }
        finally
        {
            randomArt.SetValue(null, originalRandomArt);
            hooks.Unpatch(variants, AccessTools.Method(typeof(BalanceCheckpointSmoke), nameof(RecordPortraitVariantQuery)));
        }
    }

    private static void RecordPortraitVariantQuery() => _portraitVariantQueries++;

    private static void VerifyReworkKeepsNameMechanics(Player player)
    {
        var planner = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.BalanceAdjustmentPlanner", throwOnError: true)!;
        var rework = AccessTools.Method(planner, "WithRetainedName");
        var basic = player.Deck.Cards.OfType<ChaosCardModel>().First().Generated;
        var form = basic with
        {
            Name = basic.Name! with { Chinese = "检查形态", English = "Example Form", SourceCardIds = [] }
        };
        Check(rework.Invoke(null, [form, basic with { Type = GeneratedCardType.Skill, Tags = [] }, true]) is null,
            "a name ending in Form cannot be retained by a non-Power rework");

        var foolCards = ChaosRunDefinitions.GetCards(GeneratedCharacter.Fool).Select(definition => definition.Card);
        var melody = new[] { ChaosCardGenerator.CardTag.Wah };
        var kept = foolCards.Select(candidate =>
        {
            var renamed = candidate with
            {
                Name = candidate.Name! with { Chinese = "哇 就绪", English = "Wah Ready", MelodyTags = melody }
            };
            var differentTags = candidate.Tags.Where(tag => tag is not (ChaosCardGenerator.CardTag.Wah
                or ChaosCardGenerator.CardTag.Cho or ChaosCardGenerator.CardTag.Ki)).Append(ChaosCardGenerator.CardTag.Cho)
                .ToArray();
            return (GeneratedCard?)rework.Invoke(null, [renamed, candidate with { Tags = differentTags }, false]);
        }).FirstOrDefault(candidate => candidate is not null);
        Check(kept?.Name?.Chinese == "哇 就绪" && kept.Tags.Contains(ChaosCardGenerator.CardTag.Wah)
            && !kept.Tags.Contains(ChaosCardGenerator.CardTag.Cho),
            "a reworked definition uses the retained name's Melody tags");
    }

    private static void VerifyAbandonedPlansReleasePreviews(Harmony hooks, BalanceAdjustmentModifier modifier,
        Player player)
    {
        var assembly = typeof(ChaosCardModel).Assembly;
        var planner = assembly.GetType("AutoAnthony.BalanceAdjustmentPlanner", throwOnError: true)!;
        var plan = assembly.GetType("AutoAnthony.BalanceAdjustmentPlan", throwOnError: true)!;
        var build = AccessTools.Method(planner, "TryCreateOwnedCardPlan");
        var prefix = AccessTools.Method(typeof(BalanceCheckpointSmoke), nameof(InterruptAfterFirstPlan));
        var preview = player.RunState.CreateCard(ModelDb.Card<DeprecatedCard>(), player);
        _stagedPlan = Activator.CreateInstance(plan, [null, preview, "probe", (Func<Task<bool>>)(() => Task.FromResult(true))]);
        hooks.Patch(build, prefix: new HarmonyMethod(prefix));
        try
        {
            _ = AccessTools.Method(planner, "CreatePlans").Invoke(null, [modifier, new[] { player }, 42]);
            throw new InvalidOperationException("The plan failure was not injected.");
        }
        catch (System.Reflection.TargetInvocationException exception) when (exception.InnerException is InterruptedPlanning)
        {
            Check(!player.RunState.ContainsCard(preview), "a failed batch planning pass releases previews already staged in the run");
        }
        finally
        {
            hooks.Unpatch(build, prefix);
            _stagedPlan = null;
            if (player.RunState.ContainsCard(preview)) player.RunState.RemoveCard(preview);
        }
    }

    private static bool InterruptAfterFirstPlan(object[] __args, ref bool __result)
    {
        if (_stagedPlan is null) throw new InterruptedPlanning();
        __args[3] = _stagedPlan;
        _stagedPlan = null;
        __result = true;
        return false;
    }

    private sealed class InterruptedPlanning : Exception;

    private static void VerifyFreeformCardLifetimes(Harmony hooks, Player player)
    {
        var run = player.RunState;
        var combat = player.Creature.CombatState!;
        var runRegistry = (ICollection<CardModel>)AccessTools.Field(typeof(RunState), "_allCards").GetValue(run)!;
        var combatRegistry = (ICollection<CardModel>)AccessTools.Field(typeof(CombatState), "_allCards").GetValue(combat)!;
        var originalCounts = (runRegistry.Count, combatRegistry.Count);
        var definition = player.Deck.Cards.OfType<ChaosCardModel>().First().Generated;
        var profile = ComponentProfileRequest.BuiltInId(definition.Character);
        var previews = Enumerable.Range(0, 12).Select(index => index % 2 == 0
            ? AutoAnthonyFreeformCardApi.CreatePreview(player, definition)
            : AutoAnthonyFreeformCardApi.CreatePreview(player, profile, definition)).ToArray();
        Check(previews.All(card => ReferenceEquals(card.Owner, player) && card.Pile is null
                                   && !run.ContainsCard(card) && !combat.ContainsCard(card))
              && previews[0].GetDescriptionForPile(PileType.Deck).Length > 0
              && originalCounts == (runRegistry.Count, combatRegistry.Count),
            "display previews retain their owner without joining either card registry");

        var configure = AccessTools.Method(typeof(ChaosCardModel), nameof(ChaosCardModel.ApplyFreeformDefinition));
        var afterCreated = AccessTools.Method(typeof(CardModel), nameof(CardModel.AfterCreated));
        var reject = AccessTools.Method(typeof(BalanceCheckpointSmoke), nameof(RejectNewHost));
        Func<ChaosCardModel>[] createRegisteredCards =
        [
            () => AutoAnthonyFreeformCardApi.CreateForDeck(player, definition),
            () => AutoAnthonyFreeformCardApi.CreateForDeck(player, profile, definition),
            () => AutoAnthonyFreeformCardApi.CreateForCombat(player, definition),
            () => AutoAnthonyFreeformCardApi.CreateForCombat(player, profile, definition)
        ];
        foreach (var failingStage in new[] { afterCreated, configure })
        {
            hooks.Patch(failingStage, prefix: new HarmonyMethod(reject));
            try
            {
                foreach (var create in createRegisteredCards)
                {
                    try
                    {
                        _ = create();
                        throw new InvalidOperationException("The card initialization fault was not injected.");
                    }
                    catch (RejectedFreeformHost) { }
                    if (originalCounts != (runRegistry.Count, combatRegistry.Count))
                        throw new InvalidOperationException($"A failed {failingStage.Name} leaked a registered card.");
                }
            }
            finally { hooks.Unpatch(failingStage, reject); }
        }
        GD.Print("AA_SMOKE_BALANCE_CHECKPOINT initialization and definition failures leave both card registries unchanged");

        var deckCard = createRegisteredCards[0]();
        var combatCard = createRegisteredCards[3]();
        Check(run.ContainsCard(deckCard) && !combat.ContainsCard(deckCard)
            && combat.ContainsCard(combatCard) && !run.ContainsCard(combatCard),
            "materialized cards still join the correct native card registry");
        run.RemoveCard(deckCard);
        combat.RemoveCard(combatCard);
    }

    private static void RejectNewHost() => throw new RejectedFreeformHost();

    private sealed class RejectedFreeformHost : Exception;

    private static async Task VerifyDeckTransactions(BalanceAdjustmentModifier modifier, Player owner)
    {
        var source = owner.Deck.Cards.OfType<ChaosCardModel>()
            .First(card => card.IsRemovable && card.BalancePoolEntryId.Length == 0);
        var remove = AccessTools.Method(typeof(BalanceAdjustmentModifier), "ApplyRemoval");
        var add = AccessTools.Method(typeof(BalanceAdjustmentModifier), "ApplyAddition");
        var originalRemovalPayload = modifier.RemovedPoolCardIds;
        var originalDeck = owner.Deck.Cards.ToArray();
        var harmony = new Harmony("autoanthony.tests.balance-prevent-add");
        var nativeAdd = AccessTools.Method(typeof(CardPileCmd), nameof(CardPileCmd.Add),
            [typeof(CardModel), typeof(PileType), typeof(CardPilePosition), typeof(AbstractModel), typeof(bool)]);
        harmony.Patch(nativeAdd, prefix: new HarmonyMethod(typeof(BalanceCheckpointSmoke), nameof(RejectPlaceholder)));
        try
        {
            var removed = await (Task<bool>)remove.Invoke(modifier, [source])!;
            Check(!removed && modifier.RemovedPoolCardIds == originalRemovalPayload
                  && originalDeck.SequenceEqual(owner.Deck.Cards),
                "a rejected placeholder leaves the original card and pool entry intact");
        }
        finally
        {
            harmony.Unpatch(nativeAdd, HarmonyPatchType.Prefix, harmony.Id);
        }

        var replaced = await (Task<bool>)remove.Invoke(modifier, [source])!;
        Check(replaced && !owner.Deck.Cards.Contains(source) && owner.Deck.Cards.OfType<DeprecatedCard>().Any()
              && owner.Deck.Cards.Count == originalDeck.Length && modifier.RemovedPoolCardIds.Contains(source.Id.Entry),
            "a committed removal replaces the deck card and retires its pool entry");

        var prototype = originalDeck.OfType<ChaosCardModel>().First(card => card.Owner is not null);
        var addition = AutoAnthonyFreeformCardApi.CreateForDeck(owner, prototype.Generated, prototype.PortraitPath);
        const string entry = "checkpoint-addition";
        var added = await (Task<bool>)add.Invoke(modifier, [addition, "", entry])!;
        Check(added && owner.Deck.Cards.Contains(addition) && modifier.AddedPoolCardsPayload.Contains(entry),
            "a successful acquisition publishes the matching added-pool entry");
        var duplicate = await (Task<bool>)add.Invoke(modifier, [addition, "", entry])!;
        Check(!duplicate && owner.Deck.Cards.Count == originalDeck.Length + 1,
            "an already registered addition cannot insert a second deck card");
    }

    private static bool RejectPlaceholder(CardModel card, ref Task<CardPileAddResult> __result)
    {
        if (card is not DeprecatedCard) return true;
        __result = Task.FromResult(new CardPileAddResult { cardAdded = card, success = false });
        return false;
    }

    private static void VerifyAddedPoolRecovery(BalanceAdjustmentModifier modifier, ChaosCardModel card)
    {
        var original = modifier.AddedPoolCardsPayload;
        try
        {
            var valid = new
            {
                entryId = "checkpoint-good",
                profileId = "",
                poolId = card.Pool.Id.ToString(),
                cardPayload = CardTinkeringApi.SerializeCard(card.Generated),
                portraitPath = card.PortraitPath
            };
            var invalid = new { entryId = "checkpoint-bad", valid.profileId, valid.poolId,
                cardPayload = "unreadable", valid.portraitPath };
            modifier.AddedPoolCardsPayload = JsonSerializer.Serialize(new[] { invalid, valid, valid });
            var decode = AccessTools.Method(typeof(BalanceAdjustmentModifier), "AddedPoolCards");
            var first = (Array)decode.Invoke(modifier, [])!;
            var second = decode.Invoke(modifier, []);
            Check(first.Length == 1 && ReferenceEquals(first, second),
                "an unreadable or duplicate pool addition does not discard its valid neighbor");
            var passesFilter = AccessTools.Method(typeof(BalanceAdjustmentModifier), "AdditionPassesFilter");
            Func<CardModel, bool> inspect = candidate => candidate is ChaosCardModel { BalancePoolEntryId: "checkpoint-good" }
                && ReferenceEquals(candidate.Owner, card.Owner) && !card.Owner.RunState.ContainsCard(candidate);
            Check((bool)passesFilter.Invoke(null, [card.Owner, first.GetValue(0), inspect])!,
                "a legacy pool addition has a detached, inspectable reward filter preview");
        }
        finally
        {
            modifier.AddedPoolCardsPayload = original;
        }
    }

    private static void VerifyRewardReplacementFailures(Harmony hooks, BalanceAdjustmentModifier modifier, Player player)
    {
        var sourceDefinition = player.Deck.Cards.OfType<ChaosCardModel>()
            .First(card => card.Type == CardType.Attack && card.IsUpgradable && card.Generated.Upgrade is not null
                           && card.Enchantment is null);
        var originals = Enumerable.Range(0, 2)
            .Select(_ => (ChaosCardModel)player.RunState.CloneCard(sourceDefinition)).ToArray();
        foreach (var card in originals)
        {
            CardCmd.Upgrade(card);
            _ = CardCmd.Enchant<Sharp>(card, 2);
        }
        Check(originals.All(card => card.IsUpgraded && card.Enchantment is Sharp),
            "reward replacement fixture starts with upgraded, enchanted options");

        var options = CardCreationOptions.ForRoom(player, RoomType.Monster);
        var alternatives = options.GetPossibleCards(player).OfType<ChaosCardModel>()
            .Where(card => card.Id != originals[0].Id && card.Type == CardType.Attack && card.IsUpgradable
                           && card.Generated.Upgrade is not null)
            .DistinctBy(card => card.Id).Take(2).Select(card => card.Id).ToHashSet();
        Check(alternatives.Count == 2, "retired reward fixture has two legal replacements");
        var previousAdded = modifier.AddedPoolCardsPayload;
        var previousRemoved = modifier.RemovedPoolCardIds;
        var copy = AccessTools.Method(typeof(BalanceAdjustmentModifier), "TryCopyRewardCardState")
            ?? AccessTools.Method(typeof(BalanceAdjustmentModifier), "CopyRewardCardState");
        var interrupt = AccessTools.Method(typeof(BalanceCheckpointSmoke), nameof(RejectOneRewardCopy));
        var registry = (ICollection<CardModel>)AccessTools.Field(typeof(RunState), "_allCards").GetValue(player.RunState)!;
        var retained = new List<CardModel>();
        hooks.Patch(copy, prefix: new HarmonyMethod(interrupt));
        try
        {
            modifier.RemovedPoolCardIds = string.Empty;
            var addition = new
            {
                entryId = "checkpoint-copy-failure",
                profileId = ComponentProfileRequest.BuiltInId(sourceDefinition.Generated.Character),
                poolId = sourceDefinition.Pool.Id.ToString(),
                cardPayload = CardTinkeringApi.SerializeCard(sourceDefinition.Generated),
                portraitPath = sourceDefinition.Definition.PortraitPath
            };
            modifier.AddedPoolCardsPayload = JsonSerializer.Serialize(new[] { addition });
            var addedOptions = options.WithFilter(card => card is ChaosCardModel { BalancePoolEntryId.Length: > 0 })
                .WithRngOverride(new Rng(41, "balance-reward-add"));
            var result = originals.Select(card => new CardCreationResult(card)).ToList();
            var count = registry.Count;
            _rejectNextRewardCopy = true;
            Check(modifier.TryModifyCardRewardOptionsLate(player, result, addedOptions)
                && ReferenceEquals(result[0].Card, originals[0])
                && result[1].Card is ChaosCardModel { BalancePoolEntryId: "checkpoint-copy-failure", IsUpgraded: true, Enchantment: Sharp }
                && registry.Count == count + 1,
                "a failed optional replacement leaves its original, releases its staged card and lets the next option proceed");
            retained.Add(result[1].Card);

            count = registry.Count;
            result = [new CardCreationResult(originals[0])];
            modifier.AddedPoolCardsPayload = JsonSerializer.Serialize(new[] { addition with
            {
                cardPayload = CardTinkeringApi.SerializeCard(sourceDefinition.Generated with { Upgrade = null })
            } });
            Check(!modifier.TryModifyCardRewardOptionsLate(player, result, addedOptions)
                && ReferenceEquals(result[0].Card, originals[0]) && registry.Count == count,
                "an optional card that cannot carry the original upgrade is discarded without changing the reward");
            modifier.AddedPoolCardsPayload = JsonSerializer.Serialize(new[] { addition with { profileId = "test.missing-role" } });
            Check(!modifier.TryModifyCardRewardOptionsLate(player, result, addedOptions)
                && ReferenceEquals(result[0].Card, originals[0]) && registry.Count == count,
                "an unavailable external profile cannot abort a filtered reward");

            modifier.AddedPoolCardsPayload = string.Empty;
            modifier.RemovedPoolCardIds = JsonSerializer.Serialize(new[] { originals[0].Id.ToString() });
            var retiredRng = new Rng(41, "balance-reward-retire");
            var retiredOptions = options.WithFilter(card => alternatives.Contains(card.Id)).WithRngOverride(retiredRng);
            result = [new CardCreationResult(originals[0])];
            count = registry.Count;
            _rejectNextRewardCopy = true;
            Check(modifier.TryModifyCardRewardOptionsLate(player, result, retiredOptions)
                && result.Count == 1 && alternatives.Contains(result[0].Card.Id)
                && result[0].Card is { IsUpgraded: true, Enchantment: Sharp } && registry.Count == count + 1
                && retiredRng.ToSerializable().counter == 1,
                "a failed retired-card replacement preserves its upgrade, enchantment, and one reward RNG draw");
            retained.Add(result[0].Card);
        }
        finally
        {
            hooks.Unpatch(copy, interrupt);
            _rejectNextRewardCopy = false;
            modifier.AddedPoolCardsPayload = previousAdded;
            modifier.RemovedPoolCardIds = previousRemoved;
            foreach (var card in originals.Concat(retained)) player.RunState.RemoveCard(card);
        }
    }

    private static void RejectOneRewardCopy()
    {
        if (!_rejectNextRewardCopy) return;
        _rejectNextRewardCopy = false;
        throw new InvalidOperationException("Injected failure while copying a reward card.");
    }

    private static SerializableRun ReadSave() => SaveManager.Instance.LoadRunSave().SaveData
        ?? throw new InvalidOperationException("No native run checkpoint was written.");

    private static BalanceAdjustmentModifier Modifier(RunState state) =>
        state.Modifiers.OfType<BalanceAdjustmentModifier>().Single();

    private static Node? CurrentOverlay() => NOverlayStack.Instance?.Peek() is Node node
        && node.GetType() == OverlayType ? node : null;

    private static void Confirm(Node overlay) =>
        ((Button)AccessTools.Field(OverlayType, "_confirm").GetValue(overlay)!).EmitSignal(Button.SignalName.Pressed);

    private static void RecordPreview() => _shownPreviews++;
    private static void RecordRewards(RewardsSet rewards) => _observedRewards = rewards;

    private static string[] RewardProjection(RewardsSet rewards) => rewards.Rewards
        .Select(reward => reward is CardReward cardReward
            ? "Cards:" + string.Join("|", cardReward.Cards.Select(card =>
                $"{card.Id}/{card.CurrentUpgradeLevel}/{card.GetDescriptionForPile(PileType.Deck)}"))
            : JsonSerializer.Serialize(reward.ToSerializable()))
        .ToArray();

    private static async Task Until(SceneTree tree, Func<bool> condition, string stage)
    {
        var deadline = DateTime.UtcNow.AddSeconds(35);
        while (!condition())
        {
            CheckDeadline(deadline, stage);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }

    private static void CheckDeadline(DateTime deadline, string stage)
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out awaiting {stage}.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        GD.Print("AA_SMOKE_BALANCE_CHECKPOINT " + description);
    }
}
