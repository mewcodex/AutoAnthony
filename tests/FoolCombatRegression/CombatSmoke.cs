using Godot;
using HarmonyLib;
using AutoAnthony;
using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.FoolArrows;
using MegaCrit.Sts2.Core.Entities.Orbs;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;
using GTag = ChaosCardGenerator.CardTag;
using NPlayerHand = MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand;

[ModInitializer(nameof(Init))]
public static partial class CombatSmoke
{
    private static bool _started;
    private static Player _owner = null!;
    private static readonly ThrowingPlayerChoiceContext Context = new();
    private static readonly IComponentCatalog Catalog = CharacterComponentCatalogs.Get(GeneratedCharacter.Fool);
    public static void Init()
    {
        if (!OS.GetUserDataDir().Contains("AutoAnthonyV113Smoke-20261112"))
            throw new InvalidOperationException("An isolated test profile is required.");
        new Harmony("autoanthony.fool.combat-regression").Patch(
            AccessTools.Method(typeof(NMainMenu), nameof(NMainMenu._Ready)),
            postfix: new HarmonyMethod(typeof(CombatSmoke), nameof(Ready)));
        new Harmony("autoanthony.fool.combat-regression.ftue").Patch(
            AccessTools.Method(typeof(SaveManager), nameof(SaveManager.SeenFtue)),
            prefix: new HarmonyMethod(typeof(CombatSmoke), nameof(SkipTutorial)));
    }
    private static bool SkipTutorial(ref bool __result) { __result = true; return false; }
    private static void Ready(NMainMenu __instance)
    {
        if (_started) return;
        _started = true;
        _ = Run(__instance.GetTree());
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        GD.Print("AA_FOOL_COMBAT_PASS " + message);
    }
    private static GeneratorOperation Op(string template, int? amount = null, int? owner = null, int? melodyMask = null)
    {
        var atom = Catalog.Atoms.FirstOrDefault(atom => atom.Template == template)
            ?? Enum.GetValues<GeneratedCharacter>().SelectMany(character => CharacterComponentCatalogs.Get(character).Atoms)
                .FirstOrDefault(atom => atom.Template == template);
        if (atom is null)
        {
            var (text, scope) = template switch
            {
                "F:ExhaustShoot" => ("消耗本场战斗中所有尚未消耗的发射牌。", OperationScope.NonTargeted),
                "F:CreateTheShot" => ("将一张全力射击加入手牌。其基础伤害为刚才消耗的牌数量的10倍。", OperationScope.NonTargeted),
                "F:NextCardFree" => ("你接下来打出的1张牌耗能为0[E]。", OperationScope.NonTargeted),
                "F:IfKi" => ("如果你拥有叽旋律，", OperationScope.ConditionalTrigger),
                "F:UntilNonMinionDies" => ("在本回合中，下次有非爪牙敌人死亡时，", OperationScope.ConditionalTrigger),
                "F:MelodyReplay" => ("本回合你打出的下1张“哇”、“啾”或“叽”牌会被额外打出一次。", OperationScope.NonTargeted),
                "F:ReplayWahCho" => ("本回合你打出的下1张“哇”或“啾”牌会被额外打出一次。", OperationScope.NonTargeted),
                "F:UpgradeRandomHand" => ("升级手牌中的1张随机牌。", OperationScope.NonTargeted),
                _ => throw new InvalidOperationException("Missing test component: " + template)
            };
            var localized = (OperationLocalizedText?)AccessTools.Method(typeof(ChaosCardModel).Assembly
                .GetType("ChaosCardGenerator.FoolComponentDefinitions", true), "Localized").Invoke(null, [template]);
            atom = new ComponentAtom(template, scope, text, false, CardReferenceRequirement.None) { LocalizedText = localized };
        }
        // Legacy per-turn replays also carry a melody slot, even though only persistent replays
        // are offered by the current catalog. Apply the same selection to both kinds of fixture.
        if (melodyMask is { } mask) atom = FoolMelodySubset.WithMask(atom, mask);
        var operation = new GeneratorOperation(template, atom.Scope, atom.ChineseText, new Dictionary<string, int>(),
            RequiresSingleTarget: atom.RequiresSingleTarget, RuntimeSpec: atom.RuntimeSpec, LocalizedText: atom.LocalizedText);
        var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
        if (amount is not null)
        {
            var first = spec.Values.First(value => value.Explicit);
            spec = spec with { Values = spec.Values.Select(value => value.Id == first.Id ? value with { BaseValue = amount.Value } : value).ToArray() };
        }
        return operation with { RuntimeSpec = spec,
            Parameters = owner is null ? [] : new Dictionary<string, int> { ["triggerIndex"] = owner.Value } };
    }
    private static async Task<ChaosCardModel> Card(GeneratorOperation[] operations, GTag[]? tags = null,
        GeneratedCardType type = GeneratedCardType.Skill, int cost = 1)
    {
        var definition = new GeneratedCard(cost, type, TargetMode.Other, GeneratedRarity.Rare,
            CardDescriptionRenderer.Render(operations), tags ?? [], operations,
            new("回归测试", "Regression Test", []), EnglishDescription: EnglishCardDescriptionRenderer.Render(operations),
            Character: GeneratedCharacter.Fool);
        var card = AutoAnthonyFreeformCardApi.CreateForCombat(_owner, definition);
        await CardPileCmd.AddGeneratedCardToCombat(card, PileType.Hand, _owner);
        return card;
    }
    private static async Task Play(CardModel card) => await CardCmd.AutoPlay(Context, card,
        _owner.Creature.CombatState!.HittableEnemies.First(), skipCardPileVisuals: false).WaitAsync(TimeSpan.FromSeconds(20));

    private static async Task CheckNestedAutoplaySelection(SceneTree tree)
    {
        for (var i = 0; i < 100 && _owner.PlayerCombatState!.Phase != PlayerTurnPhase.Play; i++)
            await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
        Check(_owner.PlayerCombatState!.Phase == PlayerTurnPhase.Play, "the opening draw finished before autoplay setup");
        await CardPileCmd.RemoveFromCombat(_owner.PlayerCombatState.AllCards.ToArray(), skipVisuals: true);
        var combat = _owner.Creature.CombatState!;
        var first = combat.CreateCard<DefendFool>(_owner);
        var second = combat.CreateCard<DefendFool>(_owner);
        await CardPileCmd.AddGeneratedCardToCombat(first, PileType.Hand, _owner);
        await CardPileCmd.AddGeneratedCardToCombat(second, PileType.Hand, _owner);
        var upgrade = await Card([Op("I:Upgrade"), Op("N:B", 3)]);
        await CardPileCmd.Add(upgrade, PileType.Draw, CardPilePosition.Top);
        var outer = await Card([Op("I:PlayTopCardAndExhaust"), Op("N:B", 4)]);
        var block = _owner.Creature.Block;
        await Play(outer);
        Check(upgrade.Pile?.Type == PileType.Exhaust && outer.Pile?.Type == PileType.Discard
            && _owner.Creature.Block - block == 7, $"both nested and outer cards finish and leave Play "
                + $"(inner={upgrade.Pile?.Type}, outer={outer.Pile?.Type}, block={_owner.Creature.Block - block})");
        Check(first.IsUpgraded != second.IsUpgraded, "nested autoplay without a choice context upgrades exactly one hand card");

        var scriptedTarget = combat.CreateCard<DefendFool>(_owner);
        await CardPileCmd.AddGeneratedCardToCombat(scriptedTarget, PileType.Hand, _owner);
        var scripted = new FixedHandSelector(scriptedTarget);
        using (RunManager.Instance.CardSelectorStack.PushSelector(_owner, scripted))
            await Play(await Card([Op("I:Upgrade")]));
        Check(scripted.Calls == 1 && scriptedTarget.IsUpgraded && first.IsUpgraded != second.IsUpgraded,
            "noninteractive play still honors a registered native player-specific selector");

        var marked = await Card([Op("N:B", 2)]);
        await CardPileCmd.Add(marked, PileType.Draw, CardPilePosition.Top);
        marked.ExhaustOnNextPlay = true;
        var executor = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.ChaosOperationExecutor", true)!;
        await ((Task)AccessTools.Method(executor, "AutoPlayFromDrawPileSequentially").Invoke(null,
            [Context, _owner, 1, CardPilePosition.Top, false])!).WaitAsync(TimeSpan.FromSeconds(20));
        Check(marked.Pile?.Type == PileType.Exhaust && !marked.ExhaustOnNextPlay,
            "ordinary draw-pile autoplay preserves and consumes an existing Exhaust-on-next-play mark");
    }

    private static async Task CheckCheapestAutoplay()
    {
        var combat = _owner.Creature.CombatState!;
        var bane = combat.CreateCard<AscendersBane>(_owner);
        var defend = combat.CreateCard<DefendFool>(_owner);
        var whirlwind = combat.CreateCard<Whirlwind>(_owner);
        foreach (var candidate in new CardModel[] { bane, defend, whirlwind })
            await CardPileCmd.AddGeneratedCardToCombat(candidate, PileType.Hand, _owner);
        var creator = await Card([Op("F:CreateJoy", 1)]);
        creator.EnergyCost.SetUntilPlayed(0);
        await Play(await Card([Op("A:turnEnd"), Op("F:PlayCheapest", 2, 0)], type: GeneratedCardType.Power));
        var power = _owner.Creature.GetPower<ChaosCompositePower>()!;
        var history = CombatManager.Instance.History;
        history.Clear();

        await power.AfterAutoPostPlayPhaseEntered(Context, _owner);
        var played = history.CardPlaysFinished.Select(entry => entry.CardPlay.Card).ToArray();
        Check(played.Length == 2 && played[0] == creator && played[1] is Joy,
            "cheapest autoplay uses current costs and rechecks the hand after creating a cheaper card");
        Check(bane.Pile?.Type == PileType.Hand && defend.Pile?.Type == PileType.Hand
              && whirlwind.Pile?.Type == PileType.Hand,
            "Ascender's Bane stays in hand and X-cost ranks behind fixed costs");

        // Joy can reshuffle and draw the Skill that created it.
        var hand = PileType.Hand.GetPile(_owner);
        await CardPileCmd.RemoveFromCombat(hand.Cards.Where(candidate => candidate != bane).ToArray(), skipVisuals: true);
        Check(hand.Cards.SequenceEqual(new CardModel[] { bane }), "only Ascender's Bane remains in the hand");
        history.Clear();
        await power.AfterAutoPostPlayPhaseEntered(Context, _owner);
        Check(!history.CardPlaysFinished.Any() && bane.Pile?.Type == PileType.Hand,
            "cheapest autoplay leaves a hand of only Unplayable cards untouched");
    }

    private static async Task CheckNestedAttackOrdinals(SceneTree tree)
    {
        for (var i = 0; i < 100 && _owner.PlayerCombatState!.Phase != PlayerTurnPhase.Play; i++)
            await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
        Check(_owner.PlayerCombatState!.Phase == PlayerTurnPhase.Play, "the native play phase is ready");
        await Play(await Card([Op("CL:WheneverAttackPlayed"), Op("I:PlayTopCardAndExhaust", owner: 0)],
            type: GeneratedCardType.Power));
        await Play(await Card([Op("A:firstCardPlayedEachTurn"), Op("N:B", 3, 0),
            Op("A:whenNthAttackPlayed", 2), Op("N:B", 5, 2)], type: GeneratedCardType.Power));

        var inner = await Card([Op("T:D", 3)], type: GeneratedCardType.Attack);
        var outer = await Card([Op("T:D", 4)], type: GeneratedCardType.Attack);
        await CardPileCmd.Add(inner, PileType.Draw, CardPilePosition.Top);
        var blockBefore = _owner.Creature.Block;
        CombatManager.Instance.History.Clear();
        await Play(outer);
        var order = CombatManager.Instance.History.CardPlaysFinished.Select(entry => entry.CardPlay.Card).ToArray();
        Check(order.SequenceEqual(new CardModel[] { outer, inner }) && inner.Pile?.Type == PileType.Exhaust,
            "the native after-play hook completes an additional Attack while the first callback is suspended");
        Check(_owner.Creature.Block - blockBefore == 8,
            $"the first and second actual Attack each trigger once (Block gained: {_owner.Creature.Block - blockBefore})");
    }

    private static async Task CheckTurnStartPhases(SceneTree tree)
    {
        var combat = _owner.PlayerCombatState!;
        for (var i = 0; i < 100 && combat.Phase != PlayerTurnPhase.Play; i++)
            await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
        Check(combat.Phase == PlayerTurnPhase.Play, "the initial play phase is ready");
        var power = await Card([
            Op("A:turnStart"), Op("N:B", 3, 0),
            Op("A:turnStart"), Op("F:IfArrow", owner: 2), Op("I:Upgrade", owner: 3),
            Op("A:turnStart"), Op("N:B", 7, 5), Op("CL:PlayTopDrawCard", owner: 5)
        ], type: GeneratedCardType.Power);
        await Play(power);

        var state = _owner.Creature.CombatState!;
        var selected = state.CreateCard<DefendFool>(_owner);
        await CardPileCmd.AddGeneratedCardToCombat(selected, PileType.Draw, _owner);
        for (var index = 0; index < 4; index++)
            await CardPileCmd.AddGeneratedCardToCombat(state.CreateCard<DefendFool>(_owner), PileType.Draw, _owner);
        var autoplay = await Card([Op("N:B", 11)]);
        await CardPileCmd.Add(autoplay, PileType.Draw, CardPilePosition.Bottom);

        var blockAtChoice = -1m;
        var choicePhase = PlayerTurnPhase.Play;
        var selector = new FixedHandSelector(selected, () =>
        {
            blockAtChoice = _owner.Creature.Block;
            choicePhase = combat.Phase;
        });
        var previousTurn = combat.TurnNumber;
        var registeredCards = (ICollection<CardModel>)AccessTools.Field(typeof(CombatState), "_allCards").GetValue(state)!;
        var registeredCount = registeredCards.Count;
        using (RunManager.Instance.CardSelectorStack.PushSelector(_owner, selector))
        {
            PlayerCmd.EndTurn(_owner, canBackOut: false);
            for (var index = 0; index < 250 && (combat.TurnNumber <= previousTurn || combat.Phase != PlayerTurnPhase.Play); index++)
                await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
        }
        Check(combat.TurnNumber > previousTurn && combat.Phase == PlayerTurnPhase.Play, "the next native turn reaches Play");
        Check(selector.Calls == 1 && selected.IsUpgraded && choicePhase == PlayerTurnPhase.Start,
            "a nested choice resolves once through the native player-setup hook");
        Check(blockAtChoice == 0, $"the independent side-start Block waits through player setup (Block at choice: {blockAtChoice})");
        Check(_owner.Creature.Block == 21 && autoplay.Pile?.Type == PileType.Discard,
            "side-start Block and Mayhem's linked effects each resolve once before Play");
        Check(registeredCards.Count == registeredCount,
            "all temporary turn-start sources are released after the selector and autoplay finish");
    }

    private static async Task CheckTemporaryEffectCards(SceneTree tree)
    {
        for (var index = 0; index < 100 && _owner.PlayerCombatState!.Phase != PlayerTurnPhase.Play; index++)
            await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
        Check(_owner.PlayerCombatState!.Phase == PlayerTurnPhase.Play, "the native play phase is ready");
        var combat = _owner.Creature.CombatState!;
        var powerCard = await Card([Op("A:whenSkillPlayed"), Op("N:AllD", 3, 0)], type: GeneratedCardType.Power);
        await Play(powerCard);
        var history = CombatManager.Instance.History;
        history.Clear();
        for (var index = 0; index < 3; index++) await Play(await Card([Op("N:B", 2)]));
        var proxies = history.Entries.OfType<DamageReceivedEntry>()
            .Select(entry => entry.CardSource).OfType<ChaosCardModel>().Distinct().ToArray();
        Check(proxies.Length == 3 && proxies.All(card => card.Generated.Type == GeneratedCardType.Power),
            "each of three native Skill plays records a Power damage source");
        Check(proxies.All(card => !combat.ContainsCard(card) && ReferenceEquals(card.Owner, _owner))
              && combat.ContainsCard(powerCard), "temporary sources leave the combat registry while history keeps their owner");
        foreach (var power in _owner.Creature.Powers.OfType<ChaosCompositePower>().ToArray()) await PowerCmd.Remove(power);

        var returning = combat.CreateCard<DefendFool>(_owner);
        returning.AddKeyword(CardKeyword.Ethereal);
        await CardPileCmd.AddGeneratedCardToCombat(returning, PileType.Exhaust, _owner);
        var legacy = await Card([Op("I:ProxyAtomic_Eidolon")]);
        var registeredCards = (ICollection<CardModel>)AccessTools.Field(typeof(CombatState), "_allCards").GetValue(combat)!;
        var before = registeredCards.Count;
        var executor = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.ChaosOperationExecutor", true)!;
        var stateType = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.ChaosExecutionState", true)!;
        var execute = AccessTools.Method(executor, "ExecuteOriginalOperation");
        var initialization = AccessTools.Method(typeof(CardModel), nameof(CardModel.AfterCreated));
        var reject = AccessTools.Method(typeof(CombatSmoke), nameof(RejectLegacyProxyInitialization));
        var harmony = new Harmony("autoanthony.native-proxy-test");
        harmony.Patch(initialization, prefix: new HarmonyMethod(reject));
        try
        {
            var play = new CardPlay { Card = legacy, Player = _owner, Target = null, ResultPile = PileType.Discard,
                Resources = default, IsAutoPlay = false, PlayIndex = 0, PlayCount = 1 };
            try
            {
                await (Task)execute.Invoke(null, [legacy, 0, Context, play, Activator.CreateInstance(stateType),
                    legacy.Generated.Operations[0]])!;
                throw new InvalidOperationException("The fixture did not interrupt native proxy creation.");
            }
            catch (RejectedLegacyProxy)
            {
                Check(registeredCards.Count == before && returning.Pile?.Type == PileType.Exhaust,
                    "a native proxy initialization error releases the staged card before autoplay starts");
            }
        }
        finally { harmony.Unpatch(initialization, reject); }
        await Play(legacy);
        Check(returning.Pile?.Type == PileType.Discard && registeredCards.Count == before,
            "the legacy native proxy resolves its autoplay and releases only the temporary source");
    }

    private static void RejectLegacyProxyInitialization(CardModel __instance)
    {
        if (__instance is Eidolon) throw new RejectedLegacyProxy();
    }

    private sealed class RejectedLegacyProxy : Exception;

    private static int _derivativesUntilFailure;

    private static async Task CheckDerivativeLifetime(SceneTree tree)
    {
        for (var i = 0; i < 100 && _owner.PlayerCombatState!.Phase != PlayerTurnPhase.Play; i++)
            await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
        Check(_owner.PlayerCombatState!.Phase == PlayerTurnPhase.Play, "the native play phase is ready");
        var combat = _owner.Creature.CombatState!;
        var first = combat.CreateCard<Dazed>(_owner);
        var second = combat.CreateCard<Burn>(_owner);
        await CardPileCmd.AddGeneratedCardsToCombat([first, second], PileType.Hand, _owner);
        var transform = await Card([Op("D:TransformStatusesToFuel")]);
        var registered = (ICollection<CardModel>)AccessTools.Field(typeof(CombatState), "_allCards").GetValue(combat)!;
        var before = registered.Count;
        var assembly = typeof(ChaosCardModel).Assembly;
        var executor = assembly.GetType("AutoAnthony.ChaosOperationExecutor", true)!;
        var stateType = assembly.GetType("AutoAnthony.ChaosExecutionState", true)!;
        var execute = AccessTools.Method(executor, "ExecuteDefectOperation");
        var play = new CardPlay { Card = transform, Player = _owner, Target = null, ResultPile = PileType.Discard,
            Resources = default, IsAutoPlay = false, PlayIndex = 0, PlayCount = 1 };
        Task Transform() => (Task)execute.Invoke(null, [transform, 0, Context, play,
            Activator.CreateInstance(stateType), transform.Generated.Operations[0], 1])!;

        var initialization = AccessTools.Method(typeof(CardModel), nameof(CardModel.AfterCreated));
        var reject = AccessTools.Method(typeof(CombatSmoke), nameof(RejectSecondDerivative));
        var harmony = new Harmony("autoanthony.derivative-lifetime-test");
        _derivativesUntilFailure = 2;
        harmony.Patch(initialization, prefix: new HarmonyMethod(reject));
        try
        {
            try
            {
                await Transform();
                throw new InvalidOperationException("The fixture did not interrupt the second replacement.");
            }
            catch (RejectedDerivative)
            {
                Check(registered.Count == before && first.Pile?.Type == PileType.Hand && second.Pile?.Type == PileType.Hand,
                    $"staging failure releases both replacements and preserves both originals (registry delta {registered.Count - before})");
            }
        }
        finally { harmony.Unpatch(initialization, reject); }

        await Transform();
        // Native transforms retain the originals for combat history and mark them removed from state.
        var replacements = PileType.Hand.GetPile(_owner).Cards.Where(candidate => candidate is Fuel or AncientFuel).ToArray();
        Check(registered.Count == before + 2 && first.HasBeenRemovedFromState && second.HasBeenRemovedFromState
              && replacements.Length == 2 && replacements.All(combat.ContainsCard),
            "successful retry replaces both originals in their hand and combat scope");
    }

    private static void RejectSecondDerivative(CardModel __instance)
    {
        if (__instance is Fuel or AncientFuel && --_derivativesUntilFailure == 0) throw new RejectedDerivative();
    }

    private sealed class RejectedDerivative : Exception;

    private sealed class FixedHandSelector(CardModel target, Action? onChoose = null) : ICardSelector
    {
        public int Calls { get; private set; }

        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            Calls++;
            onChoose?.Invoke();
            return Task.FromResult<IEnumerable<CardModel>>([options.Single(option => ReferenceEquals(option, target))]);
        }

        public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options,
            IReadOnlyList<CardRewardAlternative> alternatives) => throw new NotSupportedException();
    }

    private static async Task CheckSelectionRoomTeardown(SceneTree tree)
    {
        foreach (var fromPile in new[] { true, false })
        {
            for (var i = 0; i < 100 && _owner.PlayerCombatState!.Phase != PlayerTurnPhase.Play; i++)
                await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
            Check(_owner.PlayerCombatState!.Phase == PlayerTurnPhase.Play, "the opening draw finished before selection setup");
            await CardPileCmd.RemoveFromCombat(_owner.PlayerCombatState.AllCards.ToArray(), skipVisuals: true);

            var originalCombat = _owner.Creature.CombatState!;
            var originalId = CombatManager.Instance.CurrentCombatId;
            var first = originalCombat.CreateCard<DefendFool>(_owner);
            var second = originalCombat.CreateCard<DefendFool>(_owner);
            var source = fromPile ? PileType.Discard : PileType.Hand;
            await CardPileCmd.AddGeneratedCardsToCombat([first, second], source, _owner);
            var chooser = await Card([Op(fromPile ? "N:MoveDiscardCardToHand" : "I:Upgrade"), Op("N:B", 13)]);
            var pending = CardCmd.AutoPlay(new BlockingPlayerChoiceContext(), chooser, null);
            bool IsSelecting() => fromPile
                ? NOverlayStack.Instance?.Peek() is NCombatPileCardSelectScreen
                : NPlayerHand.Instance?.IsInCardSelection == true;
            for (var i = 0; i < 100 && !IsSelecting() && !pending.IsCompleted; i++)
                await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
            Check(IsSelecting() && !pending.IsCompleted, $"{source} opened a real native selection window");

            await RunManager.Instance.EnterRoomDebug(RoomType.Monster,
                model: ModelDb.Encounter<CultistsNormal>().ToMutable(), showTransition: false)
                .WaitAsync(TimeSpan.FromSeconds(30));
            await pending.WaitAsync(TimeSpan.FromSeconds(15));
            Check(CombatManager.Instance.CurrentCombatId != originalId && !IsSelecting(),
                $"{source} selection task settled on room teardown and its window closed");
            Check(_owner.Creature.Block == 0 && !first.IsUpgraded && !second.IsUpgraded
                && !_owner.PlayerCombatState!.AllCards.Contains(first) && !_owner.PlayerCombatState.AllCards.Contains(second),
                $"{source} selection did not apply its old card or later Block to the new combat");
        }
    }

    private static async Task CheckPriorHitCount()
    {
        var target = _owner.Creature.CombatState!.HittableEnemies.First();
        await Play(await Card([Op("T:D", 2)], type: GeneratedCardType.Attack));
        await Play(await Card([Op("T:D", 2)], type: GeneratedCardType.Attack));
        var before = target.CurrentHp;
        var scaled = await Card([Op("T:D", 2), Op("R:ForEachPriorAttackHitOnTarget"), Op("T:D", 3)],
            type: GeneratedCardType.Attack);
        Check(CardEffectRules.IsLegalDependencyPayoff(scaled.Generated.Operations[1], scaled.Generated.Operations[2]),
            "the prior-hit fixture has a legal Damage payoff");
        await Play(scaled);
        Check(before - target.CurrentHp == 8,
            "the prior-hit effect uses two earlier hits and excludes the 2 damage from its own play");
    }

    private static async Task CheckOrbReservation()
    {
        await OrbCmd.AddSlots(_owner, 3);
        for (var i = 0; i < 3; i++) await OrbCmd.Channel<LightningOrb>(Context, _owner);
        var queue = _owner.PlayerCombatState!.OrbQueue;
        Check(queue.Orbs.Count == queue.Capacity && queue.Capacity == 3, "orb reservation fixture begins with a full queue");
        var lightningOnEvoke = await Card([Op("A:whenLightningEvoked"), Op("D:ChannelLightning", 2, 0)],
            type: GeneratedCardType.Power);
        var frostOnEvoke = await Card([Op("A:whenLightningEvoked"), Op("D:ChannelFrost", 1, 0)],
            type: GeneratedCardType.Power);
        await Play(lightningOnEvoke);
        await Play(frostOnEvoke);
        Check(_owner.Creature.Powers.OfType<ChaosCompositePower>().Count() == 2, "both nested Orb powers are active");

        var startingHp = _owner.Creature.CombatState!.HittableEnemies.Sum(enemy => enemy.CurrentHp);
        var outerOrb = ModelDb.Orb<FrostOrb>().ToMutable();
        await OrbCmd.Channel(Context, outerOrb, _owner).WaitAsync(TimeSpan.FromSeconds(45));
        Check(queue.Orbs.Count == queue.Capacity && ReferenceEquals(queue.Orbs.Last(), outerOrb),
            "native Channel enqueues its own Orb after nested triggers on a full queue");
        Check(startingHp - _owner.Creature.CombatState.HittableEnemies.Sum(enemy => enemy.CurrentHp) > 8,
            "nested Lightning evokes resolved during native Channel");

        var assembly = typeof(ChaosCardModel).Assembly;
        var context = assembly.GetType("AutoAnthony.ChaosOrbChannelContext", true)!;
        var resolver = assembly.GetType("AutoAnthony.ChaosOrbResolver", true)!;
        await CheckOrbScopeIsolation(context, outerOrb);
        var before = queue.Orbs.ToArray();
        var reservation = AccessTools.Method(context, "Push").Invoke(null, [queue, outerOrb, true]);
        try
        {
            await (Task)AccessTools.Method(resolver, "Channel").Invoke(null,
                [Context, _owner, Op("D:ChannelLightning"), 0])!;
            Check(queue.Orbs.SequenceEqual(before), "zero-count Channel leaves the existing reservation and queue unchanged");
        }
        finally
        {
            AccessTools.Method(context, "RestoreCaller").Invoke(null, [reservation]);
        }
    }

    private static async Task CheckOrbScopeIsolation(Type context, OrbModel frost)
    {
        var firstQueue = new OrbQueue(null!);
        var otherQueue = new OrbQueue(null!);
        var lightning = ModelDb.Orb<LightningOrb>();
        var push = AccessTools.Method(context, "Push");
        var restore = AccessTools.Method(context, "RestoreCaller");
        var reservations = AccessTools.Method(context, "ReservedVacancies");
        var pending = AccessTools.Method(context, "PendingForEnqueue");
        var outer = push.Invoke(null, [firstQueue, lightning, true]);
        try
        {
            var nested = push.Invoke(null, [otherQueue, frost, false]);
            try
            {
                Check((int)reservations.Invoke(null, [firstQueue])! == 1
                    && (int)reservations.Invoke(null, [otherQueue])! == 0
                    && pending.Invoke(null, [firstQueue, lightning]) is null,
                    "nested Orb reservation stays on its own queue");
                var complete = AccessTools.Method(context, "Complete");
                await (Task)complete.Invoke(null, [Task.CompletedTask, nested])!;
                Check((int)reservations.Invoke(null, [firstQueue])! == 0,
                    "a completed Orb scope cannot consume an outer reservation");
            }
            finally
            {
                restore.Invoke(null, [nested]);
            }
            Check(ReferenceEquals(pending.Invoke(null, [firstQueue, lightning]), outer)
                && pending.Invoke(null, [otherQueue, lightning]) is null
                && pending.Invoke(null, [firstQueue, frost]) is null,
                "only the corresponding native Orb enqueue can close its reservation");
        }
        finally
        {
            restore.Invoke(null, [outer]);
        }
    }

    private static async Task CheckFatal()
    {
            var fatal = (ChaosCardModel)await Card([Op("T:D", 12), Op("C:ifFatal"),
                Op("N:AllD", 23, 1), Op("CL:IncreaseRollingDamage", 33, 1)], type: GeneratedCardType.Attack);
            var target = _owner.Creature.CombatState!.HittableEnemies.First();
            var other = _owner.Creature.CombatState.HittableEnemies.Last();
            Check(target != other, "Fatal fixture has a surviving enemy");
            var hp = other.CurrentHp;
            await Play(fatal);
            Check(other.CurrentHp == hp && (int)AccessTools.Method(typeof(ChaosCardModel), "OperationDamageBonus").Invoke(fatal, [2])! == 0,
                "Fatal area damage and growth do not run without a kill");
            await CardPileCmd.Add(fatal, PileType.Hand);
            target.SetCurrentHpInternal(1);
            await Play(fatal);
            Check(hp - other.CurrentHp == 23, "Fatal executes area damage after selected enemy dies");
            Check((int)AccessTools.Method(typeof(ChaosCardModel), "OperationDamageBonus").Invoke(fatal, [2])! == 33, "Fatal grows only its area damage after resolving");
    }
    private static async Task CheckShootGeneration()
    {
        var hand = PileType.Hand.GetPile(_owner);
        var pool = _owner.Character.CardPool.GetUnlockedCards(_owner.UnlockState,
            _owner.RunState.CardMultiplayerConstraint).ToArray();
        foreach (var candidate in pool.Where(candidate => candidate.Tags.Contains(
                     MegaCrit.Sts2.Core.Entities.Cards.CardTag.Shoot)))
        {
            Check(candidate is not ChaosCardModel generated || generated.Generated.Operations.Any(FoolComponentRules.IsShootModifier),
                "Shoot candidate has a real Shoot operation: " + candidate.Id);
            var clone = _owner.Creature.CombatState!.CreateCard(candidate, _owner);
            Check(clone.Tags.Contains(MegaCrit.Sts2.Core.Entities.Cards.CardTag.Shoot)
                && (clone is not ChaosCardModel created || created.Generated.Operations.Any(FoolComponentRules.IsShootModifier)),
                "Shoot candidate retains its effect when created: " + candidate.Id);
            await CardPileCmd.Add(clone, PileType.Discard);
            await CardPileCmd.RemoveFromCombat(clone, skipVisuals: true);
        }
        for (var native = 0; native < 2; native++)
        {
            CardModel source = native == 0 ? await Card([Op("F:RandomShootFree", 2)])
                : _owner.Creature.CombatState!.CreateCard(ModelDb.Card<BlotOutTheSky>(), _owner);
            if (source.Pile is null) await CardPileCmd.AddGeneratedCardToCombat(source, PileType.Hand, _owner);
            for (var sample = 0; sample < 12; sample++)
            {
                if (source.Pile != hand) await CardPileCmd.Add(source, PileType.Hand);
                var before = hand.Cards.ToHashSet();
                await Play(source);
                var added = hand.Cards.Where(candidate => !before.Contains(candidate)).ToArray();
                Check(added.Length == (native == 0 ? 2 : 1), "Shoot generator produced requested count");
                foreach (var created in added)
                {
                    Check(created.Tags.Contains(MegaCrit.Sts2.Core.Entities.Cards.CardTag.Shoot)
                        && (created is not ChaosCardModel chaos || chaos.Generated.Operations.Any(FoolComponentRules.IsShootModifier)),
                        "Generated Shoot card really shoots: " + created.Id);
                    var description = created.GetDescriptionForPile(PileType.Hand);
                    Check(description.Contains("发射", StringComparison.Ordinal)
                        || description.Contains("Shoot", StringComparison.OrdinalIgnoreCase),
                        "Generated Shoot card describes its shot: " + created.Id + " " + description);
                }
                await CardPileCmd.RemoveFromCombat(added);
            }
        }
    }
    private static async Task CheckGeneratedChoices(SceneTree tree)
    {
        var hand = PileType.Hand.GetPile(_owner);
        var chooser = await Card([Op("I:ProxyAtomic_Quasar", 4)]);
        chooser.ApplyFreeformDefinition(chooser.Generated with { Upgrade = new CardUpgradePlan(1,
            [new(CardUpgradeKind.IncreaseNumber, 0, 2, ValueSlotId: "choices")], "", [], "") });
        CardCmd.Upgrade(chooser);
        Check(chooser.GetDescriptionForPile(PileType.Hand).Contains('6'), "upgraded card advertises six choices");

        var playing = CardCmd.AutoPlay(new BlockingPlayerChoiceContext(), chooser, null);
        for (var frame = 0; frame < 120 && NOverlayStack.Instance?.Peek() is not NSimpleCardSelectScreen
             && !playing.IsCompleted; frame++)
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        var screen = NOverlayStack.Instance?.Peek() as NSimpleCardSelectScreen
            ?? throw new InvalidOperationException("six generated choices did not open the native grid");
        var grid = screen.GetNode<NCardGrid>("%CardGrid");
        Check(grid.SortedCards.Count == 6, $"native grid received six generated cards (actual {grid.SortedCards.Count})");
        var sixth = grid.SortedCards[5];
        var holder = grid.CurrentlyDisplayedCardHolders.Single(candidate => ReferenceEquals(candidate.CardModel, sixth));
        grid.EmitSignal(NCardGrid.SignalName.HolderPressed, holder);
        var confirm = screen.GetNode<NClickableControl>("%Confirm");
        confirm.EmitSignal(NClickableControl.SignalName.Released, confirm);
        await playing.WaitAsync(TimeSpan.FromSeconds(15));
        Check(hand.Cards.SequenceEqual([sixth]), "selecting the sixth candidate adds only that card to the hand");

        var generatedSelector = new LastChoiceSelector(10);
        using (RunManager.Instance.CardSelectorStack.UseSelector(_owner, generatedSelector))
            await Play(await Card([Op("I:ProxyAtomic_Quasar", 10)]));
        Check(generatedSelector.Selected is { } generated && hand.Cards.Contains(generated),
            "ten generated candidates also work in noninteractive triggers");

        var drawCards = Enumerable.Range(0, 7).Select(_ => _owner.Creature.CombatState!.CreateCard<DefendFool>(_owner)).ToArray();
        await CardPileCmd.AddGeneratedCardsToCombat(drawCards, PileType.Draw, _owner);
        var drawSelector = new LastChoiceSelector(7);
        using (RunManager.Instance.CardSelectorStack.UseSelector(_owner, drawSelector))
            await Play(await Card([Op("CL:ChooseFromRandomDrawCards", 9)]));
        Check(drawSelector.Selected is { } drawn && drawCards.Contains(drawn) && hand.Cards.Contains(drawn),
            "draw-pile selection offers all seven existing cards when nine were requested");
    }

    private sealed class LastChoiceSelector(int expectedCount) : ICardSelector
    {
        public CardModel? Selected { get; private set; }

        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            var candidates = options.ToArray();
            Check(candidates.Length == expectedCount && maxSelect == 1,
                $"selector received {expectedCount} candidates for one choice (actual {candidates.Length})");
            return Task.FromResult<IEnumerable<CardModel>>([Selected = candidates[^1]]);
        }

        public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options,
            IReadOnlyList<CardRewardAlternative> alternatives) => throw new NotSupportedException();
    }

    private static async Task CheckV114Effects()
    {
        var selector = new MegaCrit.Sts2.Core.TestSupport.TestCardSelector();
        using var selection = RunManager.Instance.CardSelectorStack.UseSelector(_owner, selector);
        var hand = PileType.Hand.GetPile(_owner);
        // Hand model cleanup must also remove its live holders before exercising native visuals.
        await CardPileCmd.RemoveFromCombat(hand.Cards.ToArray());
        foreach (var power in _owner.Creature.Powers.ToArray()) await PowerCmd.Remove(power);
        CombatManager.Instance.History.Clear();
        var transform = await Card([Op("F:TransformHandToTheShot", 2)]);
        var first = await Card([Op("N:B", 4)]);
        var second = await Card([Op("N:B", 5)]);
        selector.PrepareToSelect(new CardModel[] { first, second });
        await Play(transform);
        Check(hand.Cards.Count == 2 && hand.Cards.All(candidate => candidate is TheShot
            && candidate.DynamicVars.Damage.BaseValue == 20), "v114 Florescence transforms the requested hand cards");
        await CardPileCmd.RemoveFromCombat(hand.Cards.ToArray());
        transform = await Card([Op("F:TransformHandToTheShot", 1)]);
        transform.ApplyFreeformDefinition(transform.Generated with { Upgrade = new CardUpgradePlan(1,
            [new(CardUpgradeKind.UpgradeReferencedCards, 0)], "", [], "") });
        CardCmd.Upgrade(transform);
        first = await Card([Op("N:B", 4)]);
        selector.PrepareToSelect(new CardModel[] { first });
        await Play(transform);
        Check(hand.Cards.Single() is TheShot upgraded && upgraded.IsUpgraded
            && upgraded.DynamicVars.Damage.BaseValue == 25, "v114 Florescence upgrades the transformed Shot and its preview reference");
        await CardPileCmd.RemoveFromCombat(hand.Cards.ToArray());
        var growth = await Card([Op("N:B", 8), Op("F:TransformSadnessToCopy", 1)]);
        await CardPileCmd.AddGeneratedCardToCombat(_owner.Creature.CombatState!.CreateCard<Sadness>(_owner), PileType.Hand, _owner);
        await Play(growth);
        Check(hand.Cards.Single() is ChaosCardModel copy && !ReferenceEquals(copy, growth)
            && copy.Generated.Operations.Any(operation => operation.Template == "F:TransformSadnessToCopy"),
            "v114 Growth transforms Sadness into a real copy of its source");
        await CardPileCmd.RemoveFromCombat(hand.Cards.ToArray());
        var upgradeTarget = _owner.Creature.CombatState!.CreateCard<DefendFool>(_owner);
        await CardPileCmd.AddGeneratedCardToCombat(upgradeTarget, PileType.Hand, _owner);
        await Play(await Card([Op("F:OnKiGained"), Op("F:UpgradeRandomHand", 1, 0)], type: GeneratedCardType.Power));
        var ki = _owner.Creature.CombatState!.CreateCard<KiHop>(_owner);
        await CardPileCmd.AddGeneratedCardToCombat(ki, PileType.Hand, _owner);
        await Play(ki);
        Check(upgradeTarget.IsUpgraded, "v114 Tune upgrades a hand card on the first Ki Melody");
        await Play(await Card([Op("F:NextCardFree", 2)]));
        var freeTarget = await Card([Op("N:B", 4)], cost: 2);
        Check(freeTarget.EnergyCost.GetWithModifiers(CostModifiers.All) == 0,
            "legacy FreeCard still reduces the next card's cost under v114");
        await Play(freeTarget);
        Check(_owner.Creature.GetPower<ChaosNextCardsFreePower>()?.Amount == 1,
            "legacy FreeCard consumes exactly one stack per card");
        foreach (var power in _owner.Creature.Powers.ToArray()) await PowerCmd.Remove(power);
    }

    private static async Task CheckV115Melodies(SceneTree tree)
    {
        Check(AutoAnthonyNativeCardApi.CanMaterializeExact(ModelDb.Card<SteadyCadence>())
              && AutoAnthonyNativeCardApi.CanMaterializeExact(ModelDb.Card<DefendFool>()),
            "both updated and unchanged v115 cards are editable");
        await Play(await Card([Op("F:OnKiGained"), Op("N:B", 2, 0),
            Op("F:OnAllMelodies"), Op("N:B", 3, 2)], type: GeneratedCardType.Power));
        var initial = _owner.Creature.Block;
        var tags = new[] { GTag.Wah, GTag.Cho, GTag.Ki };
        await Play(await Card([Op("N:B", 1)], tags));
        Check(MelodyCmd.MelodyCount(_owner) == 3 && _owner.Creature.Block - initial == 6,
            "collecting the three melodies triggers the Ki and completion effects once");

        var cadence = await NativeRecipe<SteadyCadence>();
        await Play(cadence);
        Check(MelodyCmd.MelodyCount(_owner) == 0 && cadence.Pile?.Type == PileType.Exhaust,
            "the rebuilt Steady Cadence clears held melodies and Exhausts");
        await Play(await Card([Op("N:B", 1)], tags));
        await Play(await Card([Op("N:B", 1)], tags));
        Check(_owner.Creature.Block - initial == 13, "rebuilding melodies pays once again in the same turn");

        await Play(await NativeRecipe<Lullaby>());
        var blockBefore = _owner.Creature.Block;
        await Play(await Card([Op("N:B", 1)]));
        Check(_owner.Creature.Block - blockBefore == 1, "Lullaby does not pay for a completion before it was armed");
        var shield = await NativeRecipe<HarmonicShield>(upgrade: true);
        await Play(shield);
        var shieldBlocks = CombatManager.Instance.History.Entries.OfType<BlockGainedEntry>()
            .Where(entry => entry.CardPlay?.Card == shield).Select(entry => entry.Amount).ToArray();
        Check(shieldBlocks.SequenceEqual(new[] { 7, 7, 7, 7 }),
            "Harmonic Shield resolves four separate upgraded Block applications with three melodies");

        await Play(await NativeRecipe<Tune>(upgrade: true));
        await Play(await NativeRecipe<ViolentChord>(upgrade: true));
        var enemy = _owner.Creature.CombatState!.HittableEnemies.First();
        var hpBeforeMelody = enemy.CurrentHp;
        await Play(await Card([Op("N:B", 1)], tags));
        Check(!_owner.Creature.HasPower<AimPower>() && enemy.CurrentHp == hpBeforeMelody,
            "Tune and Violent Chord ignore already held melodies");
        await Play(await NativeRecipe<SteadyCadence>(upgrade: true));
        var hpTotal = _owner.Creature.CombatState.HittableEnemies.Sum(creature => creature.CurrentHp);
        await Play(await Card([Op("N:B", 1)], tags));
        Check(_owner.Creature.GetPower<AimPower>()?.Amount == 11
              && hpTotal - _owner.Creature.CombatState.HittableEnemies.Sum(creature => creature.CurrentHp) == 9,
            "regaining melodies fires upgraded Tune and hits exactly one enemy with upgraded Violent Chord");
        foreach (var power in _owner.Creature.Powers.ToArray()) await PowerCmd.Remove(power);

        await Play(await NativeRecipe<KiVerse>(upgrade: true));
        await Play(await Card([Op("F:ReplayWahCho", 1)]));
        var replays = _owner.Creature.GetPowerInstances<ChaosMelodyReplayPower>().ToArray();
        Check(replays.Length == 2, "v114 turn-limited and v115 persistent replay do not stack together");
        var player = _owner.PlayerCombatState!;
        var previousTurn = player.TurnNumber;
        PlayerCmd.EndTurn(_owner, canBackOut: false);
        for (var frame = 0; frame < 250 && (player.TurnNumber <= previousTurn || player.Phase != PlayerTurnPhase.Play); frame++)
            await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
        Check(player.TurnNumber > previousTurn && player.Phase == PlayerTurnPhase.Play && MelodyCmd.MelodyCount(_owner) == 0,
            "the new turn clears held melodies through the native combat lifecycle");
        var persistentReplay = _owner.Creature.GetPowerInstances<ChaosMelodyReplayPower>().Single();
        Check(persistentReplay.Amount == 2 && !persistentReplay.Description.GetFormattedText().Contains("this turn"),
            "upgraded Ki Verse retains two charges across the turn boundary");
        var replayBlock = _owner.Creature.Block;
        await Play(await Card([Op("N:B", 1)], [GTag.Wah]));
        Check(_owner.Creature.Block - replayBlock == 2 && persistentReplay.Amount == 1,
            "a later matching play repeats once and spends exactly one persistent charge");
        var shotVulnerability = await PowerCmd.Apply<ChaosShotVulnerablePower>(Context, enemy, 50, _owner.Creature, null);
        Check(shotVulnerability is not null && shotVulnerability.ModifyDamageMultiplicative(enemy, 10,
                MegaCrit.Sts2.Core.ValueProps.ValueProp.Move | MegaCrit.Sts2.Core.ValueProps.ValueProp.FromArrow,
                _owner.Creature, null, null) == 1.5m, "generated Shot vulnerability applies the printed multiplier");
        await shotVulnerability!.AfterSideTurnEnd(Context, CombatSide.Player, [_owner.Creature]);
        Check(enemy.GetPower<ChaosShotVulnerablePower>() is null,
            "generated full-turn Shot vulnerability expires at the end of the turn");

        var combat = _owner.Creature.CombatState!;
        await Play(await NativeRecipe<DislikeYou>());
        var startingHp = enemy.CurrentHp;
        await Play(await NativeRecipe<TwinShot>());
        Check(startingHp - enemy.CurrentHp == 24 && !enemy.HasPower<DislikeYouPower>(),
            "next-Shot vulnerability buffs both hits and is consumed by one Shot");

        await Play(await NativeRecipe<Yah>());
        var energy = _owner.PlayerCombatState!.Energy;
        for (var i = 0; i < 2; i++)
        {
            await ArrowCmd.DislodgeArrow(enemy, _owner, Context, null);
            if (i == 0) await Play(await NativeRecipe<TwinShot>());
        }
        Check(_owner.PlayerCombatState.Energy == energy + 2,
            "Yah pays twice for two dislodged Arrows in the same turn");

        var first = combat.CreateCard<DefendFool>(_owner);
        var second = combat.CreateCard<DefendFool>(_owner);
        var selector = new TestCardSelector();
        await CardPileCmd.AddGeneratedCardToCombat(first, PileType.Hand, _owner);
        await CardPileCmd.AddGeneratedCardToCombat(second, PileType.Hand, _owner);
        selector.PrepareToSelect(new CardModel[] { first, second });
        using (RunManager.Instance.CardSelectorStack.UseSelector(_owner, selector))
            await Play(await NativeRecipe<SculptingStrike>(upgrade: true));
        Check(first.Keywords.Contains(CardKeyword.Ethereal) && second.Keywords.Contains(CardKeyword.Ethereal),
            "upgraded Sculpting Strike applies Ethereal to both selected cards");

        var missed = await NativeRecipe<ShowOff>();
        await Play(missed);
        await Play(await NativeRecipe<TwinShot>());
        Check(missed.ExtraAim == 0, "a nonlethal next Shot spends Show Off without growing Aim");
        await ArrowCmd.DislodgeArrow(enemy, _owner, Context, null);
        var lethal = await NativeRecipe<ShowOff>(upgrade: true);
        await Play(lethal);
        Check(lethal.ExtraAim == 0, "Show Off does not grow until its Shot kills");
        enemy.SetCurrentHpInternal(1);
        await Play(await NativeRecipe<TwinShot>());
        Check(lethal.ExtraAim == 4 && missed.ExtraAim == 0,
            "the next lethal Shot grants the printed upgrade exactly once");
    }

    private static async Task<ChaosCardModel> NativeRecipe<T>(bool upgrade = false) where T : CardModel
    {
        if (!AutoAnthonyNativeCardApi.TryCreateDefinition(ModelDb.Card<T>(), out _, out var definition))
            throw new InvalidOperationException("Missing executable v115 recipe: " + typeof(T).Name);
        var card = AutoAnthonyFreeformCardApi.CreateForCombat(_owner, definition);
        if (upgrade) CardCmd.Upgrade(card);
        await CardPileCmd.AddGeneratedCardToCombat(card, PileType.Hand, _owner);
        return card;
    }

    private static async Task CheckDiscardReturnThresholds()
    {
        var failures = new List<string>();
        void Expect(bool condition, string message)
        {
            if (condition) Check(true, message);
            else failures.Add(message);
        }

        async Task PlayManual(CardModel card)
        {
            var (energy, stars) = await card.SpendResources();
            await card.OnPlayWrapper(Context, null, isAutoPlay: false, new ResourceInfo
            {
                EnergySpent = energy, EnergyValue = energy, StarsSpent = stars, StarValue = stars
            }).WaitAsync(TimeSpan.FromSeconds(20));
        }

        var player = _owner.PlayerCombatState!;
        var costlyReturn = await Card([Op("N:B", 3), Op("NCR:WheneverHighCostCardPlayed", 3),
            Op("NCR:ReturnFromDiscardOnHighCostPlay")], cost: 0);
        await PlayManual(costlyReturn);
        Expect(costlyReturn.Pile?.Type == PileType.Discard, "a normally played card reaches Discard");
        var twoCost = await Card([Op("N:B", 1)], cost: 2);
        await PlayManual(twoCost);
        Expect(costlyReturn.Pile?.Type == PileType.Discard, "a 3-energy return gate ignores a 2-energy play");
        // Reset the fixture pile when verifying the later boundary against the unpatched release.
        if (costlyReturn.Pile?.Type != PileType.Discard)
            await CardPileCmd.Add(costlyReturn, PileType.Discard);
        var threeCost = await Card([Op("N:B", 1)], cost: 3);
        await PlayerCmd.SetEnergy(threeCost.EnergyCost.GetAmountToSpend(), _owner);
        await PlayManual(threeCost);
        Expect(costlyReturn.Pile?.Type == PileType.Hand, "a 3-energy return gate triggers at 3");

        var oneCostReturn = await Card([Op("N:B", 3), Op("NCR:WheneverHighCostCardPlayed", 1),
            Op("NCR:ReturnFromDiscardOnHighCostPlay")], cost: 0);
        await Play(oneCostReturn);
        await Play(await Card([Op("N:B", 1)], cost: 1));
        Expect(oneCostReturn.Pile?.Type == PileType.Hand, "a 1-energy return gate triggers at 1");

        CombatManager.Instance.History.Clear();
        await Play(await Card([Op("N:B", 1)], cost: 0));
        var selfReturn = await Card([Op("N:B", 3), Op("R:ReturnAfterSkillsPlayed", 2)], cost: 1);
        await Play(selfReturn);
        Expect(selfReturn.Pile?.Type == PileType.Discard,
            "a Skill that completes its own count reaches Discard before it can qualify for a later return");
        var drawPileCard = await Card([Op("N:B", 3), Op("R:ReturnAfterSkillsPlayed", 2)]);
        await CardPileCmd.Add(drawPileCard, PileType.Draw);
        var exhaustedCard = await Card([Op("N:B", 3), Op("R:ReturnAfterSkillsPlayed", 2)], [GTag.Exhaust]);
        await Play(exhaustedCard);
        Expect(drawPileCard.Pile?.Type == PileType.Draw && exhaustedCard.Pile?.Type == PileType.Exhaust,
            "a nonmatching count leaves the Draw and Exhaust piles untouched");
        await Play(await Card([Op("N:B", 1)], cost: 0));
        Expect(selfReturn.Pile?.Type == PileType.Hand, "the same Skill returns from Discard on the next matching count");
        Expect(drawPileCard.Pile?.Type == PileType.Hand && exhaustedCard.Pile?.Type == PileType.Hand,
            "Make It So also returns from Draw and Exhaust on the matching count");
        await CardPileCmd.Add(costlyReturn, PileType.Draw);
        await Play(await Card([Op("N:B", 1)], cost: 3));
        Expect(costlyReturn.Pile?.Type == PileType.Draw,
            "Right Hand Hand still requires the host to be in Discard");
        var overflowReturn = await Card([Op("N:B", 1), Op("R:ReturnAfterSkillsPlayed", 2)]);
        await CardPileCmd.Add(overflowReturn, PileType.Draw);
        var sixthSkill = await Card([Op("N:B", 1)], cost: 0);
        await CardPileCmd.Add(sixthSkill, PileType.Draw);
        while (player.Hand.Cards.Count < CardPile.MaxCardsInHand)
            await CardPileCmd.AddGeneratedCardToCombat(_owner.Creature.CombatState!.CreateCard<DefendFool>(_owner),
                PileType.Hand, _owner);
        await Play(sixthSkill);
        Expect(overflowReturn.Pile?.Type == PileType.Discard && player.Hand.Cards.Count == CardPile.MaxCardsInHand,
            "a full hand sends the returning card to Discard as in vanilla");
        Expect(player.PlayPile.Cards.Count == 0, "all completed plays leave the Play pile");

        if (failures.Count != 0) throw new InvalidOperationException(string.Join(System.Environment.NewLine, failures));
    }

    private static void CheckV115Settings(string mode, Type settings)
    {
        var storage = ModStorage.For("AutoAnthony");
        var snapshot = AutoAnthonySettingsApi.Current;
        Check(snapshot.UltimateChaos && snapshot.NumericBalanceOptimization && snapshot.SurpriseModeLite,
            "legacy aliases and enabled settings were loaded");
        Check(snapshot.ShowCardInternalIds == (mode == "migrate"), "settings read from the expected location");
        var before = storage.ReadText("settings.json");
        Check(before is not null, "normalized settings exist in ModStorage");
        var legacyPath = Path.Combine(OS.GetUserDataDir(), "AutoAnthony", "settings.json");
        var legacy = File.ReadAllText(legacyPath);
        Check(legacy.Contains("\"showCardIds\":true", StringComparison.Ordinal), "the old file remains available");
        if (mode == "migrate")
        {
            AccessTools.PropertySetter(settings, "ShowCardInternalIds").Invoke(null, [false]);
            Check(!AutoAnthonySettingsApi.Current.ShowCardInternalIds && storage.ReadText("settings.json") != before,
                "changing a setting writes to ModStorage");
            Check(File.ReadAllText(legacyPath) == legacy, "saving does not overwrite the legacy file");
        }
        GD.Print("AA_V115_SETTINGS_COMPLETE " + mode);
    }

    private static async Task CheckReworkedFoolEffects()
    {
        await Play(await Card([Op("F:ReplayWahCho", 1)]));
        var block = _owner.Creature.Block;
        var ki = await Card([Op("N:B", 3)], [GTag.Ki]);
        await Play(ki);
        Check(_owner.Creature.Block - block == 3 && _owner.Creature.GetPower<ChaosMelodyReplayPower>()?.Amount == 1,
            "v114 Ki Verse does not replay a Ki-only card");
        block = _owner.Creature.Block;
        await Play(await Card([Op("N:B", 3)], [GTag.Cho]));
        Check(_owner.Creature.Block - block == 6 && _owner.Creature.GetPower<ChaosMelodyReplayPower>() is null,
            "v114 Ki Verse replays a Cho card and consumes the stack");

        await Play(await Card([Op("F:MelodyReplay", 1)]));
        block = _owner.Creature.Block;
        await Play(await Card([Op("N:B", 3)], [GTag.Ki]));
        Check(_owner.Creature.Block - block == 6, "legacy melody replay still includes Ki");

        // One Ki, one Cho, one dual-tag card, and the Wah-only card doing the damage.
        await Card([Op("N:B", 3)], [GTag.Cho, GTag.Ki]);
        await CardPileCmd.RemoveFromCombat(ki, skipVisuals: true);
        var enemies = _owner.Creature.CombatState!.HittableEnemies;
        var hp = enemies.Select(enemy => enemy.CurrentHp).ToArray();
        await Play(await Card([Op("N:AllD", 6), Op("F:DamagePerChoKiCard", 4)], [GTag.Wah],
            type: GeneratedCardType.Attack));
        Check(enemies.Select((enemy, index) => hp[index] - enemy.CurrentHp).All(damage => damage == 18),
            "v114 Wah Symphony counts only Cho or Ki cards and counts a dual-tag card once");

        var target = enemies.First();
        ArrowCmd.GainArrowSlot(_owner);
        await Play(await Card([Op("F:Quietus", 2)]));
        var previousHp = target.CurrentHp;
        var shot = await Card([Op("F:ShootArrow"), Op("T:D", 6)], type: GeneratedCardType.Attack);
        await Play(shot);
        Check(previousHp - target.CurrentHp == 12 && ArrowCmd.CreatureIsImpaledByPlayersArrow(target, _owner),
            "v114 Quietus doubles damage without destroying the Arrow");
        await CardPileCmd.Add(shot, PileType.Hand);
        await Play(shot);
        Check(target.GetPowerInstances<ImpaledPower>().Single(power => power.Applier == _owner.Creature).Arrows.Count == 2,
            "two Arrows are impaled in the same power");
        await Play(await Card([Op("F:IfOwnImpaled"), Op("F:Dislodge", owner: 0)]));
        Check(ArrowCmd.GetAvailableArrowCount(_owner) == 2 && !ArrowCmd.CreatureIsImpaledByPlayersArrow(target, _owner),
            "v114 Recall composition dislodges both Arrows");
    }

    private static async Task CheckMelodySubsetsAndGold()
    {
        var conditional = await Card([Op("F:IfWahCho", melodyMask: 4), Op("N:B", 3, 0)]);
        var block = _owner.Creature.Block;
        await Play(await Card([Op("N:B", 1)], [GTag.Cho]));
        await Play(conditional);
        Check(_owner.Creature.Block - block == 1, "Ki-only condition ignores a Cho Melody");
        await Play(await Card([Op("F:ReplayWahCho", 1, melodyMask: 4)]));
        await Play(await Card([Op("F:ReplayWahCho", 1, melodyMask: 4)]));
        await Play(await Card([Op("F:ReplayWahCho", 1, melodyMask: 2)]));
        var powers = _owner.Creature.GetPowerInstances<ChaosMelodyReplayPower>().ToArray();
        Check(powers.Length == 2 && powers.Any(power => power.Amount == 2),
            "Identical replay subsets stack while different subsets remain independent");
        block = _owner.Creature.Block;
        await Play(await Card([Op("N:B", 2)], [GTag.Ki]));
        await CardPileCmd.Add(conditional, PileType.Hand);
        await Play(conditional);
        Check(_owner.Creature.Block - block == 7 && powers.All(power => power.Amount == 1),
            "Only Ki replay is consumed and the Ki-only condition succeeds");

        await Play(await Card([Op("F:ReplayMelodyCards", 1, melodyMask: 4)]));
        await Play(await Card([Op("F:ReplayMelodyCards", 1, melodyMask: 4)]));
        var combined = _owner.Creature.GetPowerInstances<ChaosMelodyReplayPower>().ToArray();
        Check(combined.Length == 3 && combined.Count(power => power.Amount == 2) == 1,
            "v115 persistent Ki replays stack separately from the two legacy per-turn subsets");

        var enemies = _owner.Creature.CombatState!.HittableEnemies;
        var hp = enemies.Select(enemy => enemy.CurrentHp).ToArray();
        // There is exactly one Ki card and multiple cards with other tags.
        await Play(await Card([Op("N:AllD", 6), Op("F:DamagePerChoKiCard", 4, melodyMask: 4)], [GTag.Wah],
            type: GeneratedCardType.Attack));
        Check(enemies.Select((enemy, index) => hp[index] - enemy.CurrentHp).All(damage => damage == 10),
            "Ki-only damage count excludes cards carrying only other Melodies");

        var shinies = NativeCardDecompositionApi.Cards.Single(card => card.ClassName == "MyShinies");
        Check(NativeCardDecompositionApi.TryCreateDefinition(shinies.CatalogId, out var definition, out _),
            "My Shinies reconstructs from its independent Gold trigger, hit modifier and upgrade");
        var goldCard = await Card(definition!.Operations.ToArray(), type: GeneratedCardType.Attack);
        goldCard.ApplyFreeformDefinition(goldCard.Generated with { Upgrade = definition.Upgrade });
        var target = enemies.First();
        foreach (var (gold, hits) in new[] { (0, 1), (24, 1), (25, 2), (50, 3) })
        {
            await PlayerCmd.SetGold(gold, _owner);
            if (goldCard.Pile?.Type != PileType.Hand) await CardPileCmd.Add(goldCard, PileType.Hand);
            var before = target.CurrentHp;
            var history = CombatManager.Instance.History.Entries.Count();
            await Play(goldCard);
            var received = CombatManager.Instance.History.Entries.Skip(history).OfType<DamageReceivedEntry>()
                .Count(entry => entry.Receiver == target);
            Check(before - target.CurrentHp == 2 * hits && received == hits,
                $"My Shinies plays {hits} separate 2-damage hits at {gold} Gold");
        }
        await CardPileCmd.Add(goldCard, PileType.Hand);
        CardCmd.Upgrade(goldCard);
        var upgradedHp = target.CurrentHp;
        await Play(goldCard);
        Check(upgradedHp - target.CurrentHp == 9, "My Shinies upgrades damage per hit without changing the Gold threshold");
    }
    private static async Task CheckArrowConditions(CardModel shot, Creature target)
    {
        var conditionalBlock = await Card([Op("F:IfArrow"), Op("N:B", 3, 0)]);
        var block = _owner.Creature.Block;
        Check(_owner.PlayerCombatState!.Arrows.Count == 1 && !ArrowCmd.PlayerHasAnyArrows(_owner),
            "an Away Arrow slot is not an available Arrow");
        await Play(conditionalBlock);
        Check(_owner.Creature.Block == block, "If Arrow is false while the only Arrow is impaled");

        await Play(await Card([Op("F:IfOwnImpaled"), Op("F:Dislodge", owner: 0), Op("N:B", 3, 0)]));
        Check(_owner.Creature.Block - block == 3 && ArrowCmd.GetAvailableArrowCount(_owner) == 1,
            "own-Impaled condition keeps both payoffs after Dislodge removes the condition");
        block = _owner.Creature.Block;
        await Play(conditionalBlock);
        Check(_owner.Creature.Block - block == 3, "If Arrow becomes true after Dislodge retrieves it");

        await Play(shot);
        target.GetPowerInstances<ImpaledPower>().Single(power => power.Applier == _owner.Creature).HitCounter = 1;
        block = _owner.Creature.Block;
        await Play(await Card([Op("T:D", 1), Op("F:IfImpaled"), Op("N:B", 3, 1)], type: GeneratedCardType.Attack));
        Check(_owner.Creature.Block - block == 3 && !ArrowCmd.CreatureIsImpaledByArrow(target)
                && ArrowCmd.GetAvailableArrowCount(_owner) == 1,
            "Ki Hop-style condition remembers Impaled before the hit that retrieves the last Arrow");

        // Leave the fixture in its original one-Arrow/Away state for the following return-card checks.
        await Play(shot);
        var slot = _owner.PlayerCombatState.Arrows.Single();
        slot.Status = ArrowStatus.Away;
        try
        {
            block = _owner.Creature.Block;
            await Play(conditionalBlock);
            Check(_owner.Creature.Block == block, "an unavailable Arrow does not satisfy If Arrow");
        }
        finally { slot.Status = ArrowStatus.Away; }
    }
    private static async Task Run(SceneTree tree)
    {
        try
        {
            await tree.ToSignal(tree.CreateTimer(1), SceneTreeTimer.SignalName.Timeout);
            // v115 shows the menu before the common assets have finished loading. In particular,
            // a settings-only probe must not shut Godot down while it is still loading scripts.
            while (NAssetLoader.Instance.IsProcessing())
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            var settings = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.ChaosModSettings", true)!;
            if (System.Environment.GetEnvironmentVariable("AA_V115_SETTINGS_PROBE") is { } settingsMode)
            {
                CheckV115Settings(settingsMode, settings);
                tree.Quit(); return;
            }
            foreach (var field in new[] { "_enabled", "_addGeneratedCards", "_replaceStartingCards", "_numericBalanceOptimization" })
                AccessTools.Field(settings, field).SetValue(null, true);
            foreach (var field in new[] { "_ultimateChaos", "_numericRandomMode", "_preserveOriginalCards", "_biweeklyBalanceAdjustments" })
                AccessTools.Field(settings, field).SetValue(null, false);
            var stressSeed = System.Environment.GetEnvironmentVariable("AA_CHAOS_STRESS_SEED");
            var ultimateRegent = stressSeed is not null || System.Environment.GetEnvironmentVariable("AA_FOOL_TEST_ULT_REGENT") == "1";
            if (ultimateRegent) AccessTools.Field(settings, "_ultimateChaos").SetValue(null, true);
            if (System.Environment.GetEnvironmentVariable("AA_CHAOS_STRESS_AGGRESSIVE") == "1")
                AccessTools.Field(settings, "_numericBalanceOptimization").SetValue(null, false);
            if (stressSeed is not null) SaveManager.Instance.PrefsSave.FastMode = MegaCrit.Sts2.Core.Settings.FastModeType.Instant;
            _owner = Player.CreateForNewRun(ultimateRegent ? ModelDb.Character<Regent>() : ModelDb.Character<Fool>(), UnlockState.all, 1);
            var acts = ActModel.GetRandomList(new Rng(1, "combat"), UnlockState.all, false).ToArray();
            var generationTimer = System.Diagnostics.Stopwatch.StartNew();
            await NGame.Instance!.StartNewSingleplayerRun(_owner, true, acts, [], stressSeed ?? "AA_FOOL_COMBAT", GameMode.Standard, false);
            generationTimer.Stop();
            NModalContainer.Instance?.Clear();
            await RunManager.Instance.EnterRoomDebug(RoomType.Monster, model: ModelDb.Encounter<CultistsNormal>().ToMutable(), showTransition: false)
                .WaitAsync(TimeSpan.FromSeconds(30));
            for (var i = 0; i < 100 && !CombatManager.Instance.IsInProgress; i++)
                await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
            Check(CombatManager.Instance.IsInProgress, "entered a real combat");
            Check(_owner.PlayerCombatState!.Arrows.Count == 1, "one initial Arrow slot is available across character modes");
            for (var i = 0; i < 100 && _owner.PlayerCombatState.Phase != PlayerTurnPhase.Play; i++)
                await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
            Check(_owner.PlayerCombatState.Phase == PlayerTurnPhase.Play, "opening draw and visuals have finished");
            await CardPileCmd.RemoveFromCombat(_owner.PlayerCombatState.AllCards.ToArray());
            foreach (var enemy in _owner.Creature.CombatState!.HittableEnemies)
            {
                enemy.SetMaxHpInternal(10000); enemy.SetCurrentHpInternal(10000);
                foreach (var power in enemy.Powers.ToArray()) await PowerCmd.Remove(power);
            }
            foreach (var power in _owner.Creature.Powers.ToArray()) await PowerCmd.Remove(power);
            if (System.Environment.GetEnvironmentVariable("AA_DRAWN_SKILL_SMOKE") == "1")
            {
                await CheckDrawnSkill();
                GD.Print("AA_DRAWN_SKILL_COMPLETE");
                tree.Quit(); return;
            }
            if (stressSeed is not null)
            {
                await RunChaosStress(tree, stressSeed, generationTimer.ElapsedMilliseconds);
                GD.Print("AA_CHAOS_STRESS_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_DERIVATIVE_LIFETIME_ONLY") == "1")
            {
                await CheckDerivativeLifetime(tree);
                GD.Print("AA_DERIVATIVE_LIFETIME_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_TEMPORARY_EFFECT_CARDS") == "1")
            {
                await CheckTemporaryEffectCards(tree);
                GD.Print("AA_TEMPORARY_EFFECT_CARDS_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_TURN_START_PHASES") == "1")
            {
                await CheckTurnStartPhases(tree);
                GD.Print("AA_TURN_START_PHASES_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_NESTED_ATTACK_ORDINALS") == "1")
            {
                await CheckNestedAttackOrdinals(tree);
                GD.Print("AA_NESTED_ATTACK_ORDINALS_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_NESTED_AUTOPLAY_ONLY") == "1")
            {
                await CheckNestedAutoplaySelection(tree);
                GD.Print("AA_NESTED_AUTOPLAY_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_CHEAPEST_AUTOPLAY_ONLY") == "1")
            {
                await CheckCheapestAutoplay();
                GD.Print("AA_CHEAPEST_AUTOPLAY_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SELECTION_TEARDOWN_ONLY") == "1")
            {
                await CheckSelectionRoomTeardown(tree);
                GD.Print("AA_SELECTION_TEARDOWN_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_RELEASE_COMBAT_ONLY") == "1")
            {
                await CheckPriorHitCount();
                await CheckOrbReservation();
                GD.Print("AA_RELEASE_COMBAT_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_ORB_RESERVATION_ONLY") == "1")
            {
                await CheckOrbReservation();
                GD.Print("AA_ORB_RESERVATION_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_DISCARD_RETURN_ONLY") == "1")
            {
                await CheckDiscardReturnThresholds();
                GD.Print("AA_DISCARD_RETURN_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_V115_MELODIES_ONLY") == "1")
            {
                await CheckV115Melodies(tree);
                GD.Print("AA_V115_MELODIES_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_V114_ONLY") == "1")
            {
                await CheckV114Effects();
                GD.Print("AA_V114_COMBAT_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_FOOL_REWORK_ONLY") == "1")
            {
                await CheckReworkedFoolEffects();
                GD.Print("AA_FOOL_REWORK_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_MELODY_GOLD_ONLY") == "1")
            {
                await CheckMelodySubsetsAndGold();
                GD.Print("AA_MELODY_GOLD_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SHOOT_GENERATION_ONLY") == "1")
            {
                await CheckShootGeneration();
                GD.Print("AA_SHOOT_GENERATION_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_GENERATED_CHOICES_ONLY") == "1")
            {
                await CheckGeneratedChoices(tree);
                GD.Print("AA_GENERATED_CHOICES_COMPLETE");
                tree.Quit(); return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_FATAL_ONLY") == "1")
            {
                await CheckFatal();
                GD.Print("AA_FATAL_COMPLETE");
                tree.Quit(); return;
            }
            var target = _owner.Creature.CombatState!.HittableEnemies.First();
            var arrow = await Card([Op("F:ShootArrow"), Op("T:D", 6)], type: GeneratedCardType.Attack);
            await PowerCmd.Apply<AimPower>(Context, _owner.Creature, 4, _owner.Creature, null);
            var arrowsBefore = ArrowCmd.GetAvailableArrowCount(_owner);
            var hp = target.CurrentHp;
            await Play(arrow);
            Check(hp - target.CurrentHp == 10, "Arrow damage includes native Aim");
            Check(ArrowCmd.GetAvailableArrowCount(_owner) == arrowsBefore - 1 && ArrowCmd.CreatureIsImpaledByArrow(target),
                "one Arrow spent and target impaled");
            await PowerCmd.Remove<AimPower>(_owner.Creature);
            await CheckArrowConditions(arrow, target);

            var returning = await Card([Op("N:B", 4), Op("R:ReturnThisToHand")]);
            await Play(returning);
            Check(returning.Pile?.Type == PileType.Hand, "unconditional return resolves after play");
            var conditional = await Card([Op("F:IfArrow"), Op("R:ReturnThisToHand", owner: 0)]);
            await Play(conditional);
            Check(conditional.Pile?.Type == PileType.Discard, "false condition does not request return");
            ArrowCmd.GainArrowSlot(_owner);
            await Play(conditional);
            Check(conditional.Pile?.Type == PileType.Hand, "true condition executes its return payoff");
            var exhausted = await Card([Op("N:B", 4), Op("R:ReturnThisToHand")], [GTag.Exhaust]);
            await Play(exhausted);
            Check(exhausted.Pile?.Type == PileType.Hand, "Exhaust event completes before requested return");
            var count = PileType.Hand.GetPile(_owner).Cards.OfType<Sadness>().Count();
            await Play(await Card([Op("T:D", 10), Op("F:TransformThisToSadness")], type: GeneratedCardType.Attack));
            Check(PileType.Hand.GetPile(_owner).Cards.OfType<Sadness>().Count() == count + 1,
                "Mourning replacement returns one Sadness to hand");

            var joy = PileType.Hand.GetPile(_owner).Cards.OfType<Joy>().Count();
            await Play(await Card([Op("F:CreateJoy", 2)]));
            Check(PileType.Hand.GetPile(_owner).Cards.OfType<Joy>().Count() == joy + 2, "creates multiple Joy cards");
            await Play(await Card([Op("F:CreateSadness", 2)]));
            var sadness = PileType.Hand.GetPile(_owner).Cards.OfType<Sadness>().Count();
            var block = _owner.Creature.Block;
            await Play(await Card([Op("F:ExhaustSadness"), Op("F:ForEachSadnessExhausted"), Op("N:B", 2, 1)]));
            Check(_owner.Creature.Block - block == sadness * 2, "Sadness repeat uses the actual preceding Exhaust count");

            await Play(await Card([Op("F:CreateSadness", 2)]));
            sadness = PileType.Hand.GetPile(_owner).Cards.OfType<Sadness>().Count();
            await Play(await Card([Op("F:ExhaustSadness"), Op("F:CreateTheShot", 10)]));
            var shot = PileType.Hand.GetPile(_owner).Cards.OfType<TheShot>().Last();
            hp = target.CurrentHp;
            await Play(shot);
            Check(hp - target.CurrentHp == sadness * 10, "The Shot derives damage from its own Exhaust source");

            await Play(await Card([Op("F:OnMelodyGained"), Op("N:B", 2, 0)], type: GeneratedCardType.Power));
            block = _owner.Creature.Block;
            await Play(await Card([Op("F:Stretch", 1)], [GTag.Wah, GTag.Cho]));
            Check(_owner.Creature.Block - block == 4, "each newly gained Melody fires once");
            block = _owner.Creature.Block;
            await Play(await Card([Op("F:Stretch", 1)], [GTag.Wah]));
            Check(_owner.Creature.Block == block, "repeating a Melody does not regain it");
            await Play(await Card([Op("F:Stretch", 1)], [GTag.Ki]));
            await PowerCmd.Remove<StretchPower>(_owner.Creature);
            block = _owner.Creature.Block;
            await Play(await Card([Op("F:ForEachMelody"), Op("N:B", 2, 0)]));
            Check(_owner.Creature.Block - block == 6,
                "three Melodies repeat Block without a squared count");

            await PowerCmd.Remove<StretchPower>(_owner.Creature);
            await PowerCmd.Apply<StretchPower>(Context, _owner.Creature, 5, _owner.Creature, null);
            block = _owner.Creature.Block;
            await Play(await Card([Op("N:B", 4), Op("F:RefundStretch")]));
            Check(_owner.Creature.Block - block == 9 && _owner.Creature.GetPower<StretchPower>()?.Amount == 5,
                "Cho Ki refunds the native Stretch consumed by its Block");

            var adroitOnly = await Card([Op("F:Aim", 1)]);
            Check(!adroitOnly.GainsBlock, "Adroit fixture has no intrinsic Block effect");
            CardCmd.Enchant<Adroit>(adroitOnly, 3);
            block = _owner.Creature.Block;
            await Play(adroitOnly);
            Check(_owner.Creature.Block - block == 8 && _owner.Creature.GetPower<StretchPower>() is null,
                "v113.1 Adroit Block on a generated non-Block card consumes and gains Stretch");

            await PowerCmd.Apply<StretchPower>(Context, _owner.Creature, 5, _owner.Creature, null);
            var noBlock = await Card([Op("F:Aim", 1)]);
            var stretch = _owner.Creature.GetPower<StretchPower>()!;
            Check(stretch.ModifyBlockAdditive(_owner.Creature, 0,
                    MegaCrit.Sts2.Core.ValueProps.ValueProp.Move, noBlock, null) == 0,
                "v113.1 non-Block cards do not preview phantom Stretch Block");
            block = _owner.Creature.Block;
            await Play(noBlock);
            Check(_owner.Creature.Block == block && stretch.Amount == 5,
                "non-Block card preserves Stretch for the next Block effect");
            await PowerCmd.Remove<StretchPower>(_owner.Creature);

            await Play(await Card([Op("A:turnEnd"), Op("F:IfKi", owner: 0), Op("F:NextCardFree", 1, 1)],
                type: GeneratedCardType.Power));
            Check(_owner.Creature.GetPower<ChaosNextCardsFreePower>() is null, "nested Tune does not fire when the Power is played");
            foreach (var power in _owner.Creature.Powers.OfType<ChaosCompositePower>().ToArray())
                await power.AfterAutoPostPlayPhaseEntered(Context, _owner);
            Check(_owner.Creature.GetPower<ChaosNextCardsFreePower>()?.Amount == 1, "nested Tune checks Ki at turn end");

            var growth = await Card([Op("F:Aim", 5), Op("F:UntilNonMinionDies"), Op("F:IncreaseAimRun", 2, 1)], [GTag.Exhaust]);
            await Play(growth);
            foreach (var power in _owner.Creature.Powers.OfType<ChaosCompositePower>().ToArray())
            {
                await power.AfterDeath(Context, target, null, false, 0);
                await power.AfterDeath(Context, target, null, false, 0);
            }
            Check(growth.ExtraAim == 2, "permanent Aim reward fires only once for its eligible death gate");
            await PowerCmd.Remove<AimPower>(_owner.Creature);
            ArrowCmd.GainArrowSlot(_owner);
            _owner.PlayerCombatState!.LoseEnergy(_owner.PlayerCombatState.Energy);
            hp = target.CurrentHp;
            await Play(await Card([Op("F:ShootArrow"), Op("T:D_EnergyX", 2)], type: GeneratedCardType.Attack, cost: -1));
            Check(hp == target.CurrentHp, "X=0 Arrow attack completes without phantom damage");
            ArrowCmd.GainArrowSlot(_owner);
            _owner.PlayerCombatState.GainEnergy(3);
            hp = target.CurrentHp;
            await Play(await Card([Op("F:ShootArrow"), Op("T:D_EnergyX", 2)], type: GeneratedCardType.Attack, cost: -1));
            Check(hp - target.CurrentHp == 6, "X=3 Arrow attack resolves three hits");
            await Play(await Card([Op("F:ForEachEnergyX"), Op("F:Aim", 2, 0)], cost: -1));
            Check(_owner.Creature.GetPower<AimPower>()?.Amount == 6, "X=3 repeat applies the payoff three times");
            var handBefore = PileType.Hand.GetPile(_owner).Cards.Count;
            await Play(await Card([Op("F:RandomShootFree", 2)]));
            Check(PileType.Hand.GetPile(_owner).Cards.Count == handBefore + 2, "creates two effective-pool Shoot cards");
            handBefore = PileType.Hand.GetPile(_owner).Cards.Count;
            await Play(await Card([Op("F:RandomTarot", 2)]));
            Check(PileType.Hand.GetPile(_owner).Cards.Count == handBefore + 2, "creates two native Tarot cards");
            await CheckFatal();
            // Tune needs a fresh combat because the preceding tests already played Ki this turn.
            await RunManager.Instance.EnterRoomDebug(RoomType.Monster,
                model: ModelDb.Encounter<CultistsNormal>().ToMutable(), showTransition: false)
                .WaitAsync(TimeSpan.FromSeconds(30));
            for (var i = 0; i < 100 && _owner.PlayerCombatState!.Phase != PlayerTurnPhase.Play; i++)
                await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
            Check(_owner.PlayerCombatState!.Phase == PlayerTurnPhase.Play, "independent v114 scenario reached Play");
            await CheckV114Effects();
            GD.Print("AA_FOOL_COMBAT_COMPLETE");
            await NGame.Instance.ReturnToMainMenu();
            tree.Quit();
        }
        catch (Exception exception)
        {
            GD.PrintErr("AA_FOOL_COMBAT_FAIL " + exception);
            tree.Quit(1);
        }
    }
}
