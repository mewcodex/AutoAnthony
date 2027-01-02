using System.Text.RegularExpressions;
using ChaosCardGenerator;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;
using AutoAnthony.Patches;

namespace AutoAnthony;

internal sealed class ChaosExecutionState
{
    public (ICombatState? State, CombatId? Id) Combat { get; init; }
    public Dictionary<string, CardModel> CardSlots { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, IReadOnlyList<CardModel>> CardSelections { get; } = new(StringComparer.Ordinal);
    public Dictionary<int, bool> ConditionResults { get; } = [];
    public List<CardModel> ExhaustedByCard { get; } = [];
    public Dictionary<int, IReadOnlyList<CardModel>> ExhaustedByOperation { get; } = [];
    public int StretchAtPlayStart { get; init; }
    public bool ShotArrow { get; set; }
    public bool TargetWasImpaled { get; init; }
    public List<CardModel> DiscardedByCard { get; } = [];
    public Creature? Target { get; set; }
    public CardModel? EventCard { get; init; }
    public CardModel? IterationCard { get; set; }
    public CardModel? LastMovedCard { get; set; }
    public int LastExhaustedAttackDamage { get; set; }
    public bool LastAttackKilled { get; set; }
    public int LastDamageDealt { get; set; }
    public IEnumerable<CardModel> LastDrawnCards { get; set; } = [];
    public Dictionary<PowerModel, int>? TargetDebuffSnapshot { get; set; }
    public decimal EventAmount { get; init; }
    public bool IsTriggered { get; init; }
    public bool ResolvingTurnEnd { get; init; }
    public int CurrentCardEnergySpent { get; init; }
    public int? PriorAttackHitsOnTargetAtPlayStart { get; init; }
    public bool EndTurnRequested { get; set; }
    /// <summary>
    /// A lifecycle trigger fired by an Attack/Skill still in Hand/Draw/Discard/Exhaust represents that card's
    /// attack and passes through powered-damage hooks. Power-card damage follows Inferno and remains unpowered;
    /// a trigger fired by ChaosCompositePower likewise uses an unpowered detached proxy.
    /// </summary>
    public bool UsePoweredCardDamage { get; init; }
}

internal static partial class ChaosOperationExecutor
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ChaosCardModel, ChaosCompositePower>
        TriggerPowers = new();
    private static readonly System.Reflection.MethodInfo? CancelHandSelectionVisuals =
        HarmonyLib.AccessTools.Method(typeof(NPlayerHand), "CancelHandSelectionIfNecessary");

    private static readonly HashSet<string> GeneratedValueProxyTemplates = new(StringComparer.Ordinal)
    {
        "A:ProxyAtomic_Buffer", "A:ProxyAtomic_Calcify", "A:ProxyAtomic_Lethality",
        "A:ProxyAtomic_Parry", "A:ProxyAtomic_Royalties", "A:ProxyAtomic_SwordSage",
        "A:ProxyAtomic_VoidForm", "A:VoidFormFirstCardsFree",
        "CL:ProxyAtomic_BeatDown", "CL:ProxyAtomic_Catastrophe",
        "CL:ProxyAtomic_Discovery", "CL:ProxyAtomic_HiddenGem", "CL:ProxyAtomic_Splash",
        "I:ProxyAtomic_Charge", "I:ProxyAtomic_Dredge", "I:ProxyAtomic_ForegoneConclusion",
        "I:ProxyAtomic_MultiCast", "I:ProxyAtomic_Quasar", "I:ProxyAtomic_Tempest",
        "I:ProxyAtomic_Transfigure", "N:ProxyDamage_Atomic_StarX_Stardust",
        "T:ProxyDamage_Atomic_EnergyX_Eradicate",
        // Schema 1-7 snapshots can still contain Poke under its former proxy-damage identity.
        "T:ProxyDamage_Atomic_Poke"
    };

    internal static bool InterpretsGeneratedProxyValues(string template) =>
        GeneratedValueProxyTemplates.Contains(template);

    private static readonly HashSet<string> SimpleHandDerivativeProducerTemplates = new(StringComparer.Ordinal)
    {
        "N:CreateShiv",
        "N:CreateInkShiv",
        "NCR:CreateSoulInHand",
        "NCR:AddSweepingGazeToHand",
        "R:AddDebrisToHand"
    };

    private static readonly HashSet<string> RuntimeDerivativeProducerTemplates = new(StringComparer.Ordinal)
    {
        "F:CreateJoy", "F:CreateSadness", "F:TransformSadnessToJoy",
        "I:Transform",
        "N:CreateShiv",
        "N:CreateInkShiv",
        "D:CreateDazedInDiscard",
        "D:CreateTwoWoundsInDiscard",
        "D:CreateSlimeInDiscard",
        "D:CreateBurnInDiscard",
        "D:CreateVoidInDiscard",
        "D:TransformStatusesToFuel",
        "I:ProxyAtomic_Seance",
        "NCR:CreateSoulInDraw",
        "NCR:CreateSoulInDrawX",
        "NCR:CreateSoulInHand",
        "NCR:CreateSoulInDiscard",
        "NCR:AddSweepingGazeToHand",
        "R:AddDebrisToHand",
        "R:FillHandWithDebris",
        "I:ProxyAtomic_Begone",
        "I:ProxyAtomic_Charge",
        "I:ProxyAtomic_Guards"
    };

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static void AuditDerivativeProducerCoverage()
    {
        var catalog = DerivativeSlotCatalog.SlotTemplates.Where(DerivativeSlotCatalog.IsProducer)
            .ToHashSet(StringComparer.Ordinal);
        var missing = catalog.Except(RuntimeDerivativeProducerTemplates).OrderBy(template => template).ToArray();
        var stale = RuntimeDerivativeProducerTemplates.Except(catalog).OrderBy(template => template).ToArray();
        if (missing.Length > 0 || stale.Length > 0)
            throw new InvalidOperationException("Derivative producer runtime coverage mismatch. Missing: ["
                + string.Join(", ", missing) + "]; stale: [" + string.Join(", ", stale) + "].");

        var extraHitSpecs = Enum.GetValues<GeneratedCharacter>()
            .SelectMany(character => CharacterComponentCatalogs.Get(character).Atoms)
            .Where(atom => atom.Scope == OperationScope.Modifier
                && OperationRuntimeSpecCompiler.GetOrCompile(atom).Flags.Contains("static_extra_damage_hits"))
            .Select(OperationRuntimeSpecCompiler.GetOrCompile)
            .ToArray();
        if (extraHitSpecs.Length == 0 || extraHitSpecs.Any(spec => !IsFlatExtraHitModifier(spec)))
            throw new InvalidOperationException(
                "Static extra-hit modifiers must share the structured independent-hit execution path.");

        var staleDynamicHitSpec = new OperationRuntimeSpec(OperationRuntimeSpec.CurrentSchemaVersion,
            "modify_hits", "hp_loss_scaled", "selected_enemy", "none", "none", "any",
            ["static_extra_damage_hits"],
            [new RuntimeValueSlot("hits_per_hp_loss_event", 1)]);
        if (IsFlatExtraHitModifier(staleDynamicHitSpec)
            || HpLossScaledAdditionalHits(1, 3, 2) != 6)
            throw new InvalidOperationException(
                "Dynamic HP-loss hit scaling must not be routed as a static extra-hit modifier.");
    }
#endif

    public static async Task Play(ChaosCardModel card, PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        choiceContext = ChaosChoiceContext.Resolve(choiceContext, card.Owner.NetId);
        var state = new ChaosExecutionState
        {
            Combat = CaptureCombatSelection(card.Owner),
            Target = cardPlay.Target,
            StretchAtPlayStart = card.Owner.Creature.GetPower<StretchPower>()?.Amount ?? 0,
            TargetWasImpaled = cardPlay.Target is not null && ArrowCmd.CreatureIsImpaledByArrow(cardPlay.Target),
            CurrentCardEnergySpent = Math.Max(0, cardPlay.Resources.EnergySpent),
            PriorAttackHitsOnTargetAtPlayStart = cardPlay.Target is not null && NeedsPriorAttackHits(card.Generated.Operations)
                ? CountPriorAttackHits(card, cardPlay.Target) : 0
        };
        await CreatureCmd.TriggerAnim(card.Owner.Creature,
            card.Type == CardType.Power ? "PowerUp" : card.Definition.AttackAnimation,
            card.Type == CardType.Attack ? card.Owner.Character.AttackAnimDelay : card.Owner.Character.CastAnimDelay);

        var operations = card.Generated.Operations;
        if (state.Target is not null
            && operations.Any(operation => operation.Template == "NCR:CopyTargetDebuffsToOthers"))
            state.TargetDebuffSnapshot = CaptureTargetDebuffs(state.Target);
        for (var index = 0; index < operations.Count; index++)
        {
            if (!IsSameCombat(card.Owner, state.Combat)) return;
            var operation = operations[index];
            if (HasDeferredTriggerAncestor(operations, index)) continue;
            if (!ImmediateTriggerAncestorsMatch(card, index, state)) continue;
            if (operation.Template is "N_SELECT_HAND_CARD" or "N_SELECT_HAND_ATTACK")
            {
                // Selectors are metadata for the operation that owns their card slot. Resolve them immediately
                // before that operation executes, after its condition has matched. Resolving here used to prompt
                // while a Power was armed, then discard the choice before its later trigger fired.
                continue;
            }

            if (operation.Scope == OperationScope.AbilityTrigger
                || operation.Scope == OperationScope.Modifier && operation.Template is not ("CL:IncreaseRollingDamage" or "F:RefundStretch"))
                continue;
            if (operation.Scope == OperationScope.ConditionalTrigger)
            {
                if (IsFoolImmediateRepeat(operation))
                    await ExecuteFoolRepeat(card, index, choiceContext, cardPlay, state);
                else if (operation.Template is "C:forEach" or "C:forEachExhaustedCard"
                    or "C:forEachExhaustedNonAttack" or "D:ForEachExhaustedStatus")
                    await ExecuteForEach(card, index, choiceContext, cardPlay, state);
                else if (operation.Template == "C:forEachDiscarded")
                    await ExecuteForEachDiscarded(card, index, choiceContext, cardPlay, state);
                else if (operation.Template == "D:ForEachEnergySpentThisTurn")
                    await ExecuteForEnergySpentThisTurn(card, index, choiceContext, cardPlay, state);
                else
                    EvaluateConditionOnce(state.ConditionResults, index,
                        () => ConditionMatches(card, operation, state));
                continue;
            }
            if (operation.Parameters.TryGetValue("triggerIndex", out var triggerIndex))
            {
                var trigger = operations[triggerIndex];
                if (IsFoolImmediateRepeat(trigger)) continue;
                if (trigger.Template is "C:forEach" or "C:forEachExhaustedCard"
                    or "C:forEachExhaustedNonAttack" or "C:forEachDiscarded" or "D:ForEachExhaustedStatus"
                    or "D:ForEachEnergySpentThisTurn") continue;
                if (trigger.Scope == OperationScope.AbilityTrigger || IsLingeringTrigger(trigger)) continue;
                if (!EvaluateConditionOnce(state.ConditionResults, triggerIndex,
                        () => ConditionMatches(card, trigger, state))) continue;
            }
            await ExecuteWithResolvedTarget(card, index, choiceContext, cardPlay, state);
        }

        if (card.IsUpgraded && card.Generated.Upgrade is { } structuralUpgrade)
        {
            foreach (var effect in structuralUpgrade.Effects.Where(effect =>
                         effect.Kind == CardUpgradeKind.ExecuteOperationOnPlay))
            {
                if (effect.OperationIndex is not { } index || (uint)index >= (uint)operations.Count)
                    continue;
                await ExecuteWithResolvedTarget(card, index, choiceContext, cardPlay, state);
            }
        }

        if (!IsSameCombat(card.Owner, state.Combat)) return;
        if (operations.Any(RequiresCompositePower))
        {
            await ArmCompositePower(card, choiceContext, cardPlay.Target);
            if (operations.Any(operation => MultiplayerCardOperations.Has(operation,
                    MultiplayerCardOperations.TeamTrigger)))
            {
                foreach (var teammate in OtherLivingPlayers(card.Owner, state.Combat.State))
                {
                    if (!IsSameCombat(card.Owner, state.Combat)) break;
                    await ArmCompositePower(card, choiceContext, target: null, recipient: teammate);
                }
            }
            ChaosDiagnostics.Trace($"[AutoAnthony] Armed trigger effect for slot {card.Definition.Slot}: {card.DynamicTitle}");
        }

        // EndTurn is queued by Execute so all other effects and persistent Powers on this resolution finish first.
        // The same path handles direct, conditional, for-each and Power-triggered copies without firing an
        // unfulfilled linked EndTurn merely because its operation exists on the card.
        if (state.EndTurnRequested && IsSameCombat(card.Owner, state.Combat))
            RequestEndTurnDuringPlayPhase(card.Owner);
    }

    private static async Task ArmCompositePower(ChaosCardModel card, PlayerChoiceContext choiceContext,
        Creature? target, int activationRootIndex = -1, ChaosCompositePower? parent = null,
        Player? recipient = null)
    {
        var operations = card.Generated.Operations;
        recipient ??= card.Owner;
        var power = (ChaosCompositePower)ModelDb.Power<ChaosCompositePower>().ToMutable();
        power.ActivationRootIndex = activationRootIndex;
        var permanent = activationRootIndex >= 0
            ? operations[activationRootIndex].Scope == OperationScope.AbilityRule
                || OperationRuntimeSpecCompiler.RequireStructured(operations[activationRootIndex]).Trigger?.Lifetime == "combat"
            : card.Type == CardType.Power
                || operations.Any(operation => operation.Template is "CL:AfterTurns" or "CL:DieOnUnblockedAttack");
        var sourceDeckIndex = parent?.SourceDeckIndex ?? (recipient == card.Owner && card.DeckVersion is { } deckVersion
            ? card.Owner.Deck.Cards.ToList().FindIndex(candidate => ReferenceEquals(candidate, deckVersion)) : -1);
        power.ConfigureTinkered(card.Generated.Character, card.Definition.Slot, card.IsUpgraded, permanent,
            card.ResolvedSpecialXValue, card.ResolvedEnergyXValue, card.ResolvedStarXValue,
            parent?.CapturedOperationValues ?? card.CaptureOperationValuesForPower(),
            target?.CombatId ?? (parent?.SourceTargetCombatId >= 0 ? (uint)parent.SourceTargetCombatId : null),
            card.RuntimeProfileId, card.EffectiveDefinitionPayload, sourceDeckIndex);
        if (parent is not null) power.RollingDamageGrowth = parent.RollingDamageGrowth;
        // A listener installed by a delayed/event trigger is already past the originating card's OnPlay.
        // Its first real card-play event must not be discarded as the arming card's completion callback.
        if (activationRootIndex >= 0 || recipient != card.Owner) power.IgnoreArmingCardPlay = false;
        var applyingCard = parent is null ? card : parent.SourceCombatCard;
        await PowerCmd.Apply(choiceContext, power, recipient.Creature, 1m, card.Owner.Creature,
            applyingCard);
    }

    internal static Task ExecuteTriggered(ChaosCompositePower power, int triggerIndex, PlayerChoiceContext choiceContext,
        CardPlay? sourcePlay = null, CardModel? eventCard = null, Creature? eventCreature = null, decimal eventAmount = 0)
        => power.Owner.Player is { } owner
            ? ExecuteTriggeredForPlayer(power, owner, triggerIndex, choiceContext, sourcePlay, eventCard, eventCreature,
                eventAmount, onlyPartyRewards: false)
            : Task.CompletedTask;

    internal static async Task ShareTriggeredRewards(ChaosCompositePower power, int triggerIndex,
        PlayerChoiceContext choiceContext, CardPlay? sourcePlay, CardModel? eventCard, Creature? eventCreature,
        decimal eventAmount)
    {
        if (power.Owner.Player is not { } owner || power.CombatState is not { } combat) return;
        var origin = (combat, CombatManager.Instance.CurrentCombatId);
        foreach (var teammate in OtherLivingPlayers(owner, combat))
        {
            if (!IsSameCombat(owner, origin) || CombatManager.Instance.IsOverOrEnding) break;
            if (!teammate.Creature.IsAlive) continue;
            var recipientContext = ChaosChoiceContext.Resolve(choiceContext, teammate.NetId);
            using var recipientScope = ChaosChoiceContext.Enter(recipientContext);
            await ExecuteTriggeredForPlayer(power, teammate, triggerIndex, recipientContext, sourcePlay, eventCard,
                eventCreature, eventAmount, onlyPartyRewards: true);
        }
    }

    private static async Task ExecuteTriggeredForPlayer(ChaosCompositePower power, Player owner, int triggerIndex,
        PlayerChoiceContext choiceContext, CardPlay? sourcePlay, CardModel? eventCard, Creature? eventCreature,
        decimal eventAmount, bool onlyPartyRewards)
    {
        if (power.CombatState is not { } combat) return;
        var origin = (combat, CombatManager.Instance.CurrentCombatId);
        ChaosCardModel? source;
        if (string.IsNullOrEmpty(power.ProfileId))
        {
            var canonical = (ChaosCardModel)ChaosCardRegistry.Canonical(power.Character, power.Slot);
            source = (ChaosCardModel)ChaosCardMaterializer.Create(canonical, owner, combat: combat);
        }
        else if (!ExternalComponentCharacterApi.TryCreateTriggeredCard(power.ProfileId, power.Slot,
                     combat, owner, out source))
        {
            // API-v2 adapters may still intercept this method to construct their concrete card type. Reaching this
            // branch means no v3 runtime host was registered, so fail closed rather than creating the wrong
            // built-in archetype card for an external definition.
            return;
        }
        if (source is null) return;
        static bool MatchesSource(ChaosCardModel candidate, ChaosCompositePower sourcePower) =>
            candidate.Generated.Character == sourcePower.Character
            && candidate.Definition.Slot == sourcePower.Slot
            && candidate.RuntimeProfileId == sourcePower.ProfileId
            && candidate.EffectiveDefinitionPayload == sourcePower.SourceTinkeredDefinitionPayload;
        try
        {
            if (!IsSameCombat(owner, origin)) return;
            TriggerPowers.AddOrUpdate(source, power);
            var payload = power.SourceTinkeredDefinitionPayload;
            if (payload.Length > 0)
                source.ApplyCapturedDefinitionSnapshot(power.Definition.Card, payload);
            var deckVersion = onlyPartyRewards ? null : power.SourceCombatCard?.DeckVersion as ChaosCardModel;
            deckVersion ??= !onlyPartyRewards && (uint)power.SourceDeckIndex < (uint)owner.Deck.Cards.Count
                            && owner.Deck.Cards[power.SourceDeckIndex] is ChaosCardModel indexed
                            && MatchesSource(indexed, power)
                ? indexed
                : null;
            if (deckVersion is not null)
                source.DeckVersion = deckVersion;
            source.ResolvedSpecialXValue = power.SpecialXValue;
            source.SetResolvedXValues(power.ResolvedEnergyXValue, power.ResolvedStarXValue);
            if (power.SourceUpgraded && source.IsUpgradable)
            {
                CardCmd.Upgrade(source);
                if (!IsSameCombat(owner, origin)) return;
            }
            source.ApplyCapturedOperationValues(power.CapturedOperationValues);
            source.OperationDamageGrowth = power.RollingDamageGrowth;
            var sourceTarget = power.SourceTargetCombatId < 0
                ? null
                : combat.GetCreature((uint)power.SourceTargetCombatId);
            await ExecuteTriggeredEffects(source, triggerIndex, choiceContext, sourcePlay, eventCard, eventCreature,
                eventAmount, sourceTarget, onlyPartyRewards);
        }
        finally
        {
            try { FinishTemporaryCard(source, owner, combat); }
            finally { TriggerPowers.Remove(source); }
        }
    }

    private static void FinishTemporaryCard(CardModel card, Player owner, ICombatState? combat, IRunState? run = null)
    {
        // A suspended hand selection owns its holders until the source finishes. History and real clones can
        // still reference that source after the action, so release its scope entry without discarding attribution.
        try { card.InvokeExecutionFinished(); }
        finally
        {
            if (ReferenceEquals(card.Owner, owner) && card.Pile is null)
            {
                if (combat is not null) combat.RemoveCard(card);
                else run!.RemoveCard(card);
                card.Owner = owner;
            }
        }
    }

    internal static Task ExecuteTriggered(ChaosCardModel source, int triggerIndex, PlayerChoiceContext choiceContext,
        CardPlay? sourcePlay = null, CardModel? eventCard = null, Creature? eventCreature = null, decimal eventAmount = 0,
        Creature? sourceTarget = null) =>
        ExecuteTriggeredEffects(source, triggerIndex, choiceContext, sourcePlay, eventCard, eventCreature, eventAmount,
            sourceTarget, onlyPartyRewards: false);

    private static async Task ExecuteTriggeredEffects(ChaosCardModel source, int triggerIndex,
        PlayerChoiceContext choiceContext, CardPlay? sourcePlay, CardModel? eventCard, Creature? eventCreature,
        decimal eventAmount, Creature? sourceTarget, bool onlyPartyRewards)
    {
        var owner = source.Owner;
        var operations = source.Generated.Operations;
        var linkedOperations = Enumerable.Range(triggerIndex + 1, operations.Count - triggerIndex - 1)
            .Where(index => operations[index].Parameters.TryGetValue("triggerIndex", out var linked) && linked == triggerIndex)
            .Where(index => !onlyPartyRewards
                || MultiplayerCardOperations.Has(operations[index], MultiplayerCardOperations.PartyRewards))
            .ToArray();
        var unresolvedEventTargetOperations = linkedOperations
            .Where(index => !RequiresCompositePower(operations[index]))
            .Where(index => CardEffectRules.RequiresSingleEnemyTarget(operations[index]))
            .Where(index => !CardEffectRules.UsesExplicitRandomEnemyTarget(operations[index]))
            .ToArray();
        if (eventCreature is null && unresolvedEventTargetOperations.Length > 0)
        {
            // Same-turn triggered effects such as Knife Trap retain the enemy selected by their source card.
            // The detached power used to discard this identity, so an otherwise valid "against that enemy"
            // payload either selected an unrelated random enemy or failed to play cards from the Exhaust pile.
            if (sourceTarget?.IsAlive == true)
                eventCreature = sourceTarget;
        }
        if (eventCreature is null && unresolvedEventTargetOperations.Length > 0)
        {
            // Current generation rejects this structure, but older run snapshots can still contain a delayed
            // trigger linked to a single-target payoff. Those snapshots cannot reconstruct the original selected
            // enemy, so resolve one live enemy deterministically from the combat RNG instead of dropping the whole
            // trigger (the former behavior behind condition-only cards doing nothing).
            var activeCombat = source.CombatState ?? owner.Creature.CombatState;
            var enemies = activeCombat?.HittableEnemies.ToArray() ?? [];
            if (enemies.Length == 0)
            {
                Log.Warn($"[AutoAnthony] Trigger {triggerIndex} on slot {source.Definition.Slot} has no live enemy for its legacy linked target effect.");
                return;
            }
            eventCreature = owner.RunState.Rng.CombatTargets.NextItem(enemies);
            Log.Warn($"[AutoAnthony] Trigger {triggerIndex} on slot {source.Definition.Slot} used a random live enemy for a legacy unresolved linked target effect.");
        }
        var play = sourcePlay ?? new CardPlay
        {
            Card = source,
            Player = owner,
            Target = eventCreature,
            ResultPile = PileType.Discard,
            Resources = new ResourceInfo { EnergySpent = 0, EnergyValue = 0, StarsSpent = 0, StarValue = 0 },
            IsAutoPlay = true,
            PlayIndex = 0,
            PlayCount = 1
        };
        var state = new ChaosExecutionState
        {
            Combat = CaptureCombatSelection(owner),
            Target = eventCreature,
            EventCard = eventCard,
            EventAmount = eventAmount,
            IsTriggered = true,
            ResolvingTurnEnd = owner.PlayerCombatState?.Phase is PlayerTurnPhase.AutoPostPlay or PlayerTurnPhase.End
                || CardEffectRules.IsTurnEndTrigger(operations[triggerIndex]),
            UsePoweredCardDamage = TriggeredDamageUsesPoweredAttack(
                source.Pile?.IsCombatPile == true, source.Type)
        };
        if (eventCreature is not null
            && linkedOperations.Any(index => operations[index].Template == "NCR:CopyTargetDebuffsToOthers"))
            state.TargetDebuffSnapshot = CaptureTargetDebuffs(eventCreature);
        if (eventCard is not null) state.CardSlots["eventCard"] = eventCard;
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var executed = 0;
#endif
        foreach (var index in linkedOperations)
        {
            if (!IsSameCombat(owner, state.Combat)) return;
            var operation = operations[index];
            if (RequiresCompositePower(operation))
            {
                TriggerPowers.TryGetValue(source, out var parentPower);
                await ArmCompositePower(source, choiceContext, state.Target, index, parentPower);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                executed++;
#endif
                continue;
            }
            if (operation.Scope == OperationScope.ConditionalTrigger)
            {
                await ExecuteImmediateConditionChildren(source, index, choiceContext, play, state);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                executed++;
#endif
                continue;
            }
            if (operation.Scope == OperationScope.Modifier && operation.Template is not ("CL:IncreaseRollingDamage" or "F:RefundStretch")) continue;
            // Corruption-style exhaustion is implemented by ModifyCardPlayResultLocation so it happens once,
            // after all OnPlay effects have finished.
            if (operation.Template == "N:Exhaust"
                && OperationRuntimeSpecCompiler.RequireStructured(operation).Variant == "referenced") continue;
            await ExecuteWithResolvedTarget(source, index, choiceContext, play, state);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            executed++;
#endif
        }
        if (state.EndTurnRequested && IsSameCombat(owner, state.Combat))
            RequestEndTurnDuringPlayPhase(owner);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var passiveModifiers = linkedOperations.Count(index => operations[index].Scope == OperationScope.Modifier);
        if (executed == 0 && passiveModifiers == 0)
            Log.Warn($"[AutoAnthony] Trigger {triggerIndex} on slot {source.Definition.Slot} had no executable linked effects.");
        else if (ChaosDiagnostics.VerboseRuntime)
            Log.Info($"[AutoAnthony] Trigger {triggerIndex} on slot {source.Definition.Slot} executed {executed} linked effect(s).");
#endif
    }

    private static async Task ExecuteForEach(ChaosCardModel card, int triggerIndex, PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state)
    {
        var trigger = card.Generated.Operations[triggerIndex];
        var triggerKind = OperationRuntimeSpecCompiler.RequireStructured(trigger).Trigger?.Kind;
        IReadOnlyList<CardModel> items = state.ExhaustedByCard
            .Where(candidate => ExhaustedCardMatchesTrigger(triggerKind, candidate.Type)).ToList();
        foreach (var item in items)
        {
            state.IterationCard = item;
            for (var index = triggerIndex + 1; index < card.Generated.Operations.Count; index++)
            {
                var effect = card.Generated.Operations[index];
                if (!effect.Parameters.TryGetValue("triggerIndex", out var linked) || linked != triggerIndex) continue;
                if (effect.CardTargetSlot is { } slot) state.CardSlots[slot] = item;
                await ExecuteWithResolvedTarget(card, index, choiceContext, cardPlay, state);
            }
        }
        state.IterationCard = null;
    }

    internal static bool ExhaustedCardMatchesTrigger(string? triggerKind, CardType cardType) => triggerKind switch
    {
        "for_each_exhausted_non_attack" => cardType != CardType.Attack,
        "for_each_exhausted_status" => cardType == CardType.Status,
        _ => true
    };

    private static void RequestEndTurnDuringPlayPhase(Player owner)
    {
        // Damage received, deaths and several other generic event hooks can also fire during the enemy turn or
        // while the player's start/end lifecycle is still being processed. Enqueuing EndTurn there re-enters the
        // combat state machine (and can desync multiplayer). The payoff is meaningful only while cards can be
        // played, so outside PlayerTurnPhase.Play it resolves as a safe no-op after its sibling effects finish.
        if (owner.PlayerCombatState?.Phase != PlayerTurnPhase.Play)
        {
            ChaosDiagnostics.Trace($"[AutoAnthony] Ignored triggered EndTurn outside the play phase for player {owner.NetId}.");
            return;
        }
        PlayerCmd.EndTurn(owner, canBackOut: false);
    }

    private static async Task ExecuteForEachDiscarded(ChaosCardModel card, int triggerIndex, PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state)
    {
        foreach (var item in state.DiscardedByCard.ToList())
        {
            state.IterationCard = item;
            for (var index = triggerIndex + 1; index < card.Generated.Operations.Count; index++)
            {
                var effect = card.Generated.Operations[index];
                if (!effect.Parameters.TryGetValue("triggerIndex", out var linked) || linked != triggerIndex) continue;
                await ExecuteWithResolvedTarget(card, index, choiceContext, cardPlay, state);
            }
        }
        state.IterationCard = null;
    }

    private static async Task ExecuteForEnergySpentThisTurn(ChaosCardModel card, int triggerIndex,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state)
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return;
        var threshold = Math.Max(1, RuntimeSpecValue(card, triggerIndex, "threshold", 1));
        // SpendResources records the current play before OnPlay resolves. Subtract that exact payment so the
        // implementation matches the printed "except on this card" clause, including modifiers and X costs.
        var spentThisTurn = CombatManager.Instance.History.Entries.OfType<EnergySpentEntry>()
            .Where(entry => entry.Actor == card.Owner.Creature && entry.HappenedThisTurn(combatState))
            .Sum(entry => entry.Amount);
        var otherEnergySpent = Math.Max(0, spentThisTurn - Math.Max(0, cardPlay.Resources.EnergySpent));
        var resolutions = otherEnergySpent / threshold;
        for (var resolution = 0; resolution < resolutions; resolution++)
        {
            for (var index = triggerIndex + 1; index < card.Generated.Operations.Count; index++)
            {
                var effect = card.Generated.Operations[index];
                if (!effect.Parameters.TryGetValue("triggerIndex", out var linked) || linked != triggerIndex
                    || effect.Scope == OperationScope.Modifier)
                    continue;
                await ExecuteWithResolvedTarget(card, index, choiceContext, cardPlay, state);
            }
        }
    }

    private static async Task ExecuteWithResolvedTarget(ChaosCardModel card, int index,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state)
    {
        if (!IsSameCombat(card.Owner, state.Combat)) return;
        choiceContext = ChaosChoiceContext.Resolve(choiceContext, card.Owner.NetId);
        using var choiceScope = ChaosChoiceContext.Enter(choiceContext);
        var operation = card.Generated.Operations[index];
        await ResolveCardSelectionForOperation(card, index, choiceContext, state);
        if (!IsSameCombat(card.Owner, state.Combat)) return;
        var originalTarget = state.Target;
        if (CardEffectRules.UsesExplicitRandomEnemyTarget(operation))
        {
            var activeCombat = card.CombatState ?? card.Owner.Creature.CombatState;
            if (activeCombat is null) return;
            state.Target = card.Owner.RunState.Rng.CombatTargets.NextItem(activeCombat.HittableEnemies);
            if (state.Target is not null)
                ChaosDiagnostics.Trace($"[AutoAnthony] Resolved random enemy {state.Target.LogName} for operation {operation.Template} on slot {card.Definition.Slot}.");
        }
        var hands = state.ResolvingTurnEnd ? WatchTurnEndHandGains(card, operation, state.Combat.State) : null;
        try
        {
            var exhaustedBefore = state.ExhaustedByCard.Count;
            await Execute(card, index, choiceContext, cardPlay, state);
            if (state.ExhaustedByCard.Count > exhaustedBefore)
                state.ExhaustedByOperation[index] = state.ExhaustedByCard.Skip(exhaustedBefore).ToArray();
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Operation failed: card={card.Id}, slot={card.Definition.Slot}, "
                + $"index={index}, template={operation.Template}, autoplay={cardPlay.IsAutoPlay}: {exception}");
            throw;
        }
        finally
        {
            if (hands is not null)
                foreach (var hand in hands) hand.CardAdded -= RetainUntilFlush;
            state.Target = originalTarget;
        }
    }

    private static CardPile[]? WatchTurnEndHandGains(ChaosCardModel card, GeneratorOperation operation, ICombatState? combat)
    {
        var spec = OperationRuntimeSpecCompiler.RequireStructured(operation);
        if (spec.DestinationZone != "hand" && !spec.Flags.Contains("replenishes_hand")
            && !CardEffectRules.IsImmediateDrawEffect(operation)
            && operation.Template is not ("CL:ReturnThisToHand" or "F:LookChooseDiscard" or "F:CreateSadness"
                or "F:CreateTheShot" or "F:DrawShootToHand" or "F:RandomShootFree" or "R:ReturnThisToHand"
                or "D:ReturnEventCardToHand" or "F:CreateJoy" or "F:DiscardShootToHand" or "F:RandomTarot"))
            return null;
        var hands = combat is not null && MultiplayerCardOperations.Has(operation, MultiplayerCardOperations.AllPlayers)
            ? LivingPlayersIncludingOwner(card, combat).Select(p => PileType.Hand.GetPile(p)).ToArray()
            : [PileType.Hand.GetPile(card.Owner)];
        foreach (var hand in hands) hand.CardAdded += RetainUntilFlush;
        return hands;
    }

    private static void RetainUntilFlush(CardModel card) => card.GiveSingleTurnRetain();

    private static async Task ResolveCardSelectionForOperation(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, ChaosExecutionState state)
    {
        var operations = card.Generated.Operations;
        var selectedEffect = operations[operationIndex];
        if (selectedEffect.CardTargetSlot is not { } slot) return;
        if (state.CardSlots.ContainsKey(slot) || state.CardSelections.ContainsKey(slot))
        {
            // Preserve linked consumers and trigger references. Only a new hand choice owns a new selection.
            if (!StartsHandChoice(selectedEffect) || CardSelectorForSlot(operations, slot) is null) return;
            state.CardSlots.Remove(slot);
            state.CardSelections.Remove(slot);
        }

        // Special-X batch/consumer operations are genuine no-ops at X=0.  Do not reserve a hand-selection
        // transaction before discovering that the consumer has zero executions: a directly played card would
        // merely show a pointless selector, while an auto-played or network-replayed card can have no visible
        // selector to finish and remain stranded in the Play pile.  Record the empty slot exactly as a completed
        // selection so no later compatibility route can open it again.
        if (SkipsCardSelectionAtZero(selectedEffect, card.OperationAmount(operationIndex)))
        {
            state.CardSelections[slot] = Array.Empty<CardModel>();
            return;
        }

        var selector = CardSelectorForSlot(operations, slot);
        if (selector is null)
        {
            // Operations referring to the card that caused a trigger do not have a selector marker. Keep that
            // event-card route separate from explicit player-choice slots so the triggering card can never replace
            // a requested hand selection.
            if (state.EventCard is not null) state.CardSlots[slot] = state.EventCard;
            return;
        }

        Func<CardModel, bool>? filter = selectedEffect.Template == "R:PlaySelectedSkillMultipleTimes"
            ? IsSelectableSkill
            : selector.Template == "N_SELECT_HAND_ATTACK"
            ? candidate => candidate.Type == CardType.Attack
            : selectedEffect.Template is "I:ProxyAtomic_Begone" or "I:ProxyAtomic_Guards" or "CL:TransformSelectedHandCards"
                ? candidate => candidate.IsTransformable
            : selectedEffect.Template == "R:CopySelectedColorlessCard"
                ? candidate => candidate.VisualCardPool.IsColorless
            : selectedEffect.Template == "NCR:AddVoidToSelectedHandCard"
                ? candidate => !candidate.GetKeywordsWithSources(KeywordSources.Local).Contains(CardKeyword.Ethereal)
                : selectedEffect.Template == "NCR:AddRetainToSelectedHandCard"
                    ? candidate => !candidate.Keywords.Contains(CardKeyword.Retain)
                    : null;
        var prompt = selectedEffect.Template == "N:Exhaust"
            ? CardSelectorPrefs.ExhaustSelectionPrompt
            : selectedEffect.Template is "I:Upgrade" or "I:UpgradeThatCard"
                ? CardSelectorPrefs.UpgradeSelectionPrompt
            : selectedEffect.Template == "R:PlaySelectedSkillMultipleTimes"
                ? SelectionPrompt("SELECT_HAND_SKILL")
            : selectedEffect.Template == "R:CopySelectedColorlessCard"
                ? SelectionPrompt("SELECT_COLORLESS")
            : selectedEffect.Template is "R:PutSelectedHandCardsOnDraw" or "R:PutSelectedHandCardOnDraw"
                ? SelectionPrompt("HAND_TO_DRAW")
                : selectedEffect.Template == "NCR:AddVoidToSelectedHandCard"
                    ? SelectionPrompt("ADD_ETHEREAL")
                    : selectedEffect.Template == "NCR:AddRetainToSelectedHandCard"
                        ? SelectionPrompt("ADD_RETAIN")
                : SelectionPrompt(selector.Template == "N_SELECT_HAND_ATTACK"
                    ? "SELECT_HAND_ATTACK" : "SELECT_HAND_CARD");
        var requestedSelectionCount = SelectionCountForEffect(selectedEffect, card.OperationAmount(operationIndex));
        var prefs = new CardSelectorPrefs(prompt,
            selectedEffect.Template == "I:ProxyAtomic_Guards" ? 0 : requestedSelectionCount,
            requestedSelectionCount)
        {
            // Decisions Decisions explicitly permits selecting a Skill regardless of whether its ordinary cost or
            // target would make it playable from hand; AutoPlay supplies those semantics after selection.
            PretendCardsCanBePlayed = selectedEffect.Template == "R:PlaySelectedSkillMultipleTimes"
        };
        var restoreAfterSelection = selectedEffect.Template is "NCR:AddVoidToSelectedHandCard"
            or "NCR:AddRetainToSelectedHandCard" or "R:CopySelectedColorlessCard";
        var selected = (await SelectFromHandIfAny(choiceContext, card.Owner, prefs, filter, card, restoreAfterSelection)).ToArray();
        // The selector marker and its consumer are one logical operation. Record an empty result too: otherwise
        // a selected Exhaust consumer cannot distinguish "no legal selection" from "not resolved yet" and opens
        // a second, spurious selection screen.
        state.CardSelections[slot] = selected;
        if (selected.Length == 0) return;
        state.CardSlots[slot] = selected[0];
    }

    private static bool StartsHandChoice(GeneratorOperation operation) =>
        operation.Template is "CL:TransformSelectedHandCards" or "NCR:AddVoidToSelectedHandCard"
            or "CL:PutSelectedHandCardOnDrawTop" or "NCR:AddRetainToSelectedHandCard"
            or "R:CopySelectedColorlessCard" or "R:PutSelectedHandCardOnDraw" or "I:ProxyAtomic_Begone"
            or "I:ProxyAtomic_Guards" or "R:PlaySelectedSkillMultipleTimes" or "R:PutSelectedHandCardsOnDraw"
            or "D:ExhaustSelectedHandCard"
        || operation.Template == "N:Exhaust" && OperationRuntimeSpecCompiler.RequireStructured(operation).Variant == "selected";

    private static bool IsSelectableSkill(CardModel candidate) =>
        candidate.Type == CardType.Skill && !candidate.Keywords.Contains(CardKeyword.Unplayable);

    internal static GeneratorOperation? CardSelectorForSlot(IReadOnlyList<GeneratorOperation> operations,
        string slot) => operations.FirstOrDefault(candidate =>
            candidate.Template is "N_SELECT_HAND_CARD" or "N_SELECT_HAND_ATTACK"
            && candidate.Parameters.TryGetValue("slotIndex", out var slotIndex)
            && slot == $"card{slotIndex}");

    private static async Task Execute(ChaosCardModel card, int index, PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state)
    {
        // Triggered effects use a temporary source card which deliberately is not in a combat pile.
        // In v111 CardModel.CombatState is null for such cards, even though their owner is in combat.
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return;
        var operation = card.Generated.Operations[index];
        if (operation.Template == "R:EndTurn")
        {
            // Defer the lifecycle command until the enclosing direct/triggered resolution has installed every
            // other effect. This preserves Void Form and makes triggered EndTurn payoffs deterministic.
            state.EndTurnRequested = true;
            return;
        }
        var amount = card.OperationAmount(index);
        var runtimeSpec = EffectiveRuntimeSpec(card, index);
        // v0.1.99 and earlier snapshots lost Sic 'Em's printed numeric slot. Native Sic 'Em applies 3;
        // retain that value for old cards while new generated cards carry and execute their explicit number.
        if (operation.Template == "NCR:ApplyPower_SicEmPower" && amount <= 0)
            amount = 3;
        if (!DependencyConditionMatches(card, index)) return;
        var dependencyMultiplier = DependencyMultiplier(card, index, state.Target,
            state.PriorAttackHitsOnTargetAtPlayStart);
        // A multiplicative prefix with a live count of zero means its payoff does not resolve. Passing amount=0
        // into producers that defensively clamp their count to one would otherwise create a card/orb despite the
        // printed “for each” clause having no matches.
        if (dependencyMultiplier <= 0) return;
        // Count prefixes repeat Damage actions (and therefore their hit/on-hit behavior). Other numeric actions
        // still collapse to one total amount: gaining Block 2 five times is executed as gaining 10 Block.
        if (!IsRepeatedDependencyDamagePayoff(card, index))
            amount *= dependencyMultiplier;
        // Older schema-10 saves may contain the formerly captured powered flat bonus. Native Power effects such
        // as Inferno are unpowered, so never restore that obsolete Strength/Vigor contribution onto a Power.
        if (card.Type != CardType.Power)
            amount += card.CapturedExternalDamageBonus(index);

        if (MultiplayerCardOperations.Has(operation, MultiplayerCardOperations.AllPlayers)
            && (runtimeSpec.Opcode == "create_copy" || operation.Template == "NCR:CreateCopyInDiscard"))
        {
            var count = runtimeSpec.Opcode == "create_copy" ? ExecutableOperationCount(operation, amount) : 1;
            var pile = runtimeSpec.DestinationZone == "hand" ? PileType.Hand : PileType.Discard;
            var original = runtimeSpec.Variant is "referenced_card" or "referenced_attack"
                ? ReferencedCard(operation, state) : card;
            if (original is not null)
            {
                foreach (var recipient in LivingPlayersIncludingOwner(card, combatState))
                {
                    if (!IsSameCombat(card.Owner, state.Combat)) break;
                    var copies = PrepareCombatCards(combatState, recipient, count,
                        () => original.CreateCloneForPlayer(recipient));
                    UpgradeGeneratedCards(card, index, copies);
                    await AddGeneratedCardsToCombat(card, copies, pile, operation);
                }
            }
            return;
        }

        // All of these operations mean “create the slotted derivative in Hand”. Dispatch by the stable producer
        // operation rather than by the derivative's localized name/native class, so Ultimate Chaos substitutions
        // such as Minion Strike and Minion Dive Bomb use exactly the same execution path as Shivs and Souls.
        if (SimpleHandDerivativeProducerTemplates.Contains(operation.Template))
        {
            await CreateDerivatives(card, index, operation, PileType.Hand,
                ExecutableOperationCount(operation, amount));
            return;
        }

        if (RequiresOriginalOperationRoute(operation.Template))
        {
            await ExecuteOriginalOperation(card, index, choiceContext, cardPlay, state, operation);
            return;
        }

        if (operation.Template.StartsWith("F:", StringComparison.Ordinal)
            && await ExecuteFoolOperation(card, index, choiceContext, cardPlay, state, runtimeSpec, amount)) return;
        if (await TryExecuteStructuredCommon(card, index, choiceContext, cardPlay, state, runtimeSpec, amount))
            return;
        if (await TryExecuteStructuredDamage(card, index, choiceContext, cardPlay, state,
                runtimeSpec, amount, combatState))
            return;

        // Extension handlers consume the same structured opcode/variant contract as built-in routes. Built-in
        // common/damage implementations deliberately run first; an unhandled extension may still return false to
        // preserve old character/template fallback for cross-version snapshots.
        if (await ComponentRuntimeApi.TryExecute(card, index, operation, runtimeSpec, amount,
                choiceContext, cardPlay, state))
            return;

        if (operation.Template.StartsWith("CL:", StringComparison.Ordinal))
        {
            await ExecuteColorlessOperation(card, index, choiceContext, cardPlay, state, operation, amount);
            return;
        }

        if (operation.Template.StartsWith("D:", StringComparison.Ordinal))
        {
            await ExecuteDefectOperation(card, index, choiceContext, cardPlay, state, operation, amount);
            return;
        }
        if (operation.Template.StartsWith("NCR:", StringComparison.Ordinal))
        {
            await ExecuteNecrobinderOperation(card, index, choiceContext, cardPlay, state, operation, amount);
            return;
        }
        if (operation.Template.StartsWith("R:", StringComparison.Ordinal))
        {
            await ExecuteRegentOperation(card, index, choiceContext, cardPlay, state, operation, amount);
            return;
        }

        if (operation.Template == "N:Dex") { await PowerCmd.Apply<DexterityPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:Thorns") { await PowerCmd.Apply<ThornsPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:TempDex") { await PowerCmd.Apply<AnticipatePower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:Intangible") { await PowerCmd.Apply<IntangiblePower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:LoseDex") { await PowerCmd.Apply<DexterityPower>(choiceContext, card.Owner.Creature, -amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:KeepBlockNextTurn") { await PowerCmd.Apply<BlurPower>(choiceContext, card.Owner.Creature, 1m, card.Owner.Creature, card); return; }
        if (operation.Template == "N:NextTurnBlock") { await PowerCmd.Apply<BlockNextTurnPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:NextTurnEnergy") { await PowerCmd.Apply<EnergyNextTurnPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:NextTurnDraw") { await PowerCmd.Apply<DrawCardsNextTurnPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card); return; }
        // Simple slotted Hand producers are handled by the shared dispatch above.
        if (operation.Template == "N:AllPoison") { await PowerCmd.Apply<PoisonPower>(choiceContext, combatState.HittableEnemies, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:AllWeak") { await PowerCmd.Apply<WeakPower>(choiceContext, combatState.HittableEnemies, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:AllVulnerable") { await PowerCmd.Apply<VulnerablePower>(choiceContext, combatState.HittableEnemies, amount, card.Owner.Creature, card); return; }
        if (operation.Template == "N:AllTempStrengthLoss")
        {
            foreach (var enemy in combatState.HittableEnemies)
                await PowerCmd.Apply<PiercingWailPower>(choiceContext, enemy, amount, card.Owner.Creature, card);
            return;
        }
        if (operation.Template == "N:RandomPoison")
        {
            var hits = RuntimeSpecValue(card, index, "hits", 1);
            for (var hit = 0; hit < hits; hit++)
            {
                var enemy = card.Owner.RunState.Rng.CombatTargets.NextItem(combatState.HittableEnemies);
                if (enemy is not null) await PowerCmd.Apply<PoisonPower>(choiceContext, enemy, amount, card.Owner.Creature, card);
            }
            return;
        }
        if (operation.Template == "N:BlockEqualAllPoison")
        {
            var block = combatState.HittableEnemies.Sum(enemy => enemy.GetPower<PoisonPower>()?.Amount ?? 0);
            var blockProps = BlockPropsForCardEffect(card.Type, state.IsTriggered);
            await CreatureCmd.GainBlock(card.Owner.Creature, block,
                blockProps, state.IsTriggered ? null : cardPlay);
            return;
        }
        if (operation.Template is "N:Self" or "N:StrengthPerTargetVulnerable")
        {
            if (runtimeSpec!.Variant == "plating")
                await PowerCmd.Apply<PlatingPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
            else
            {
                var targetScaled = runtimeSpec.Variant == "strength_per_target_vulnerable";
                // A normal targeted play always carries CardPlay.Target. Keep it as a fallback as well as the
                // execution state's temporary target so nested execution cannot silently turn this into a no-op.
                var strengthTarget = state.Target ?? cardPlay.Target;
                if (targetScaled && strengthTarget is null)
                {
                    Log.Warn($"[AutoAnthony] Slot {card.Definition.Slot} could not gain target-scaled Strength because no enemy target was supplied.");
                    return;
                }
                var strength = targetScaled
                    ? (strengthTarget!.GetPower<VulnerablePower>()?.Amount ?? 0)
                      * ExecutableOperationCount(operation, amount)
                    : amount;
                await PowerCmd.Apply<StrengthPower>(choiceContext, card.Owner.Creature, strength, card.Owner.Creature, card);
                if (targetScaled)
                    ChaosDiagnostics.Trace($"[AutoAnthony] Slot {card.Definition.Slot} gained {strength} Strength from {strengthTarget!.LogName}'s Vulnerable.");
            }
            return;
        }
        if (operation.Template == "T:Apply")
        {
            if (state.Target is null) return;
            if (runtimeSpec!.Variant == "vulnerable_double")
            {
                var current = state.Target.GetPower<VulnerablePower>()?.Amount ?? 0;
                if (current > 0) await PowerCmd.Apply<VulnerablePower>(choiceContext, state.Target, current, card.Owner.Creature, card);
            }
            else if (runtimeSpec.Variant == "vulnerable")
                await PowerCmd.Apply<VulnerablePower>(choiceContext, state.Target, amount, card.Owner.Creature, card);
            else if (runtimeSpec.Variant == "weak")
                await PowerCmd.Apply<WeakPower>(choiceContext, state.Target, amount, card.Owner.Creature, card);
            else if (runtimeSpec.Variant is "strength_loss" or "strength_loss_this_turn")
                await PowerCmd.Apply<ManglePower>(choiceContext, state.Target, amount, card.Owner.Creature, card);
            else if (runtimeSpec.Variant == "strength_gain")
                await PowerCmd.Apply<StrengthPower>(choiceContext, state.Target, amount, card.Owner.Creature, card);
            return;
        }
        if (operation.Template == "T:Poison")
        {
            if (state.Target is not null) await PowerCmd.Apply<PoisonPower>(choiceContext, state.Target, amount, card.Owner.Creature, card);
            return;
        }
        if (operation.Template is "T:XStrengthLoss" or "T:XWeak")
        {
            if (state.Target is null) return;
            var x = RuntimeSpecValue(card, index, "amount", card.ResolveEffectEnergyXValue());
            if (operation.Template == "T:XStrengthLoss") await PowerCmd.Apply<StrengthPower>(choiceContext, state.Target, -x, card.Owner.Creature, card);
            else await PowerCmd.Apply<WeakPower>(choiceContext, state.Target, x, card.Owner.Creature, card);
            return;
        }
        if (operation.Template == "T:Strangle")
        {
            if (state.Target is not null) await PowerCmd.Apply<StranglePower>(choiceContext, state.Target, amount, card.Owner.Creature, card);
            return;
        }
        if (operation.Template == "T:RemoveBlockAndArtifact")
        {
            if (state.Target is null) return;
            await CreatureCmd.LoseBlock(choiceContext, state.Target, state.Target.Block, card.Owner.Creature);
            if (state.Target.HasPower<ArtifactPower>()) await PowerCmd.Remove<ArtifactPower>(state.Target);
            return;
        }
        if (operation.Template == "N:Exhaust") { await Exhaust(card, operation, runtimeSpec!, amount, choiceContext, state); return; }
        if (operation.Template is "N:Create" or "N:CreateCurrentCharacterCardInHand")
        {
            await CreateCard(card, index, operation, runtimeSpec!, amount, state);
            return;
        }
        if (operation.Template == "N:Move") { await MoveCard(card, operation, runtimeSpec!, choiceContext, state); return; }
        if (operation.Template == "N:RetaliateDamage")
        {
            if (state.Target is not null)
            {
                await CreatureCmd.Damage(choiceContext, state.Target, amount, ValueProp.Unpowered, card.Owner.Creature, card, cardPlay);
                ChaosDiagnostics.Trace($"[AutoAnthony] Slot {card.Definition.Slot} dealt {amount} retaliatory damage to {state.Target.LogName}.");
            }
            else
                Log.Warn($"[AutoAnthony] Slot {card.Definition.Slot} had retaliatory damage without an attacker target.");
            return;
        }

        await ExecuteIndependent(card, index, operation, amount, choiceContext, cardPlay, state);
    }

    /// <summary>
    /// Localization-independent execution for shared immediate actions. Character-prefixed templates deliberately
    /// enter this path before their legacy character switch, so identical actions cannot drift between pools.
    /// Proxy operations remain native and are filtered by the caller before reaching this method.
    /// </summary>
    private static async Task<bool> TryExecuteStructuredCommon(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state,
        OperationRuntimeSpec spec, int amount)
    {
        // Structured Target is authoritative for the recipient. Route every self Power before variants shared
        // with enemy effects: otherwise a targetless trigger can turn a valid self effect into a successful no-op,
        // or a future self temporary-Strength route can accidentally use permanent StrengthPower.
        if (await TryExecuteStructuredSelfPower(card, choiceContext, cardPlay, state, spec, amount)) return true;

        switch (spec.Opcode, spec.Variant)
        {
            case ("modify_cost", "reduce_until_played") when spec.Target == "hand_cards":
                foreach (var candidate in PileType.Hand.GetPile(card.Owner).Cards
                             .Where(candidate => spec.CardFilter != "attack" || candidate.Type == CardType.Attack))
                    if (!candidate.EnergyCost.CostsX) candidate.EnergyCost.AddUntilPlayed(-Math.Max(0, amount));
                return true;
            case ("exhaust_card", "selected") when spec.SourceZone is "draw" or "discard":
            {
                var pileType = spec.SourceZone == "draw" ? PileType.Draw : PileType.Discard;
                var count = Math.Max(1, RuntimeSpecValue(card, operationIndex, "count", amount));
                await ExhaustSelectedCombatPileCards(choiceContext, card.Owner, pileType, count);
                return true;
            }
            case ("gain_block", "immediate"):
            {
                var block = ApplyBlockModifiers(card, amount, operationIndex, state.Target);
                var blockProps = BlockPropsForCardEffect(card.Type, state.IsTriggered);
                var blockCardPlay = state.IsTriggered ? null : cardPlay;
                await CreatureCmd.GainBlock(card.Owner.Creature, block, blockProps, blockCardPlay);
                ChaosDiagnostics.Trace($"[AutoAnthony] Slot {card.Definition.Slot} gained {block} triggered Block.");
                return true;
            }
            case ("gain_block", "next_turn"):
                await PowerCmd.Apply<BlockNextTurnPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case ("draw_cards", "immediate"):
                // A dependent skill test must inspect the cards drawn by this exact operation.
                if (state.EventCard is { } exhausted && TriggerPowers.TryGetValue(card, out var power)
                    && (operationIndex + 1 >= card.Generated.Operations.Count
                        || card.Generated.Operations[operationIndex + 1].Template != "C:ifLastDrawnSkill")
                    && power.DeferEtherealDraw(exhausted, card.Owner, amount)) return true;
                state.LastDrawnCards = await CardPileCmd.Draw(choiceContext, amount, card.Owner);
                return true;
            case ("draw_cards", "next_turn"):
                await PowerCmd.Apply<DrawCardsNextTurnPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case ("create_card", "random_colorless"):
            {
                var count = ExecutableOperationCount(card.Generated.Operations[operationIndex], amount);
                if (count == 0) return true;
                var candidates = ModelDb.CardPool<ColorlessCardPool>()
                    .GetUnlockedCards(card.Owner.UnlockState, card.Owner.RunState.CardMultiplayerConstraint)
                    .Where(candidate => candidate.Id != card.Id);
                var generated = CardFactory.GetDistinctForCombat(card.Owner, candidates, count,
                    card.Owner.RunState.Rng.CombatCardGeneration).ToArray();
                UpgradeGeneratedCards(card, operationIndex, generated);
                await CardPileCmd.AddGeneratedCardsToCombat(generated, PileType.Hand, card.Owner);
                return true;
            }
            case ("gain_energy", "immediate"):
                await PlayerCmd.GainEnergy(amount, card.Owner);
                return true;
            case ("gain_energy", "next_turn"):
                await PowerCmd.Apply<EnergyNextTurnPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case ("gain_stars", "immediate"):
                await PlayerCmd.GainStars(amount, card.Owner);
                return true;
            case ("lose_hp", "immediate"):
            {
                if (spec.Target == "self")
                    await CreatureCmd.Damage(choiceContext, card.Owner.Creature, amount,
                        ValueProp.Unblockable | ValueProp.Unpowered | ValueProp.Move, card, cardPlay);
                else
                {
                    var target = state.Target ?? cardPlay.Target;
                    if (target is not null)
                        await CreatureCmd.Damage(choiceContext, target, amount,
                            ValueProp.Unblockable | ValueProp.Unpowered, card.Owner.Creature, card, cardPlay);
                }
                return true;
            }
            case ("heal", "immediate"):
                await CreatureCmd.Heal(card.Owner.Creature, amount);
                return true;
            case ("discard_card", "selected") when spec.SourceZone == "hand":
                await Discard(card, amount, choiceContext, state);
                return true;
            case ("discard_card", "all") when spec.SourceZone == "hand":
                await Discard(card, int.MaxValue, choiceContext, state);
                return true;
            case ("move_card", "selected")
                when spec.SourceZone == "discard" && spec.DestinationZone == "hand":
                await MoveSelectedDiscardCardsToHand(choiceContext, card.Owner,
                    Math.Max(1, RuntimeSpecValue(card, operationIndex, "count", amount)));
                return true;
            case ("apply_power", "retain_hand_this_turn") when spec.Target == "self":
                await PowerCmd.Apply<RetainHandPower>(choiceContext, card.Owner.Creature, 1,
                    card.Owner.Creature, card);
                return true;
            case ("apply_power", "vulnerable_double"):
            {
                var target = state.Target ?? cardPlay.Target;
                if (target is null) return true;
                var current = target.GetPower<VulnerablePower>()?.Amount ?? 0;
                if (current > 0)
                    await PowerCmd.Apply<VulnerablePower>(choiceContext, target, current,
                        card.Owner.Creature, card);
                return true;
            }
            case ("apply_power", "vulnerable"):
            case ("apply_power", "weak"):
            case ("apply_power", "strength_loss"):
            case ("apply_power", "strength_loss_this_turn"):
            case ("apply_power", "strength_gain"):
            {
                if (spec.Target == "all_enemies")
                {
                    var enemies = (card.CombatState ?? card.Owner.Creature.CombatState)?.HittableEnemies
                        ?? Array.Empty<Creature>();
                    if (spec.Variant == "vulnerable")
                        await PowerCmd.Apply<VulnerablePower>(choiceContext, enemies, amount,
                            card.Owner.Creature, card);
                    else if (spec.Variant == "weak")
                        await PowerCmd.Apply<WeakPower>(choiceContext, enemies, amount,
                            card.Owner.Creature, card);
                    else if (spec.Variant == "strength_loss_this_turn")
                        foreach (var enemy in enemies)
                            await PowerCmd.Apply<ManglePower>(choiceContext, enemy, amount,
                                card.Owner.Creature, card);
                    else if (spec.Variant == "strength_loss")
                        foreach (var enemy in enemies)
                            await PowerCmd.Apply<StrengthPower>(choiceContext, enemy, -amount,
                                card.Owner.Creature, card);
                    else
                        foreach (var enemy in enemies)
                            await PowerCmd.Apply<StrengthPower>(choiceContext, enemy, amount,
                                card.Owner.Creature, card);
                    return true;
                }
                var target = state.Target ?? cardPlay.Target;
                if (target is null) return true;
                if (spec.Variant == "vulnerable")
                    await PowerCmd.Apply<VulnerablePower>(choiceContext, target, amount,
                        card.Owner.Creature, card);
                else if (spec.Variant == "weak")
                    await PowerCmd.Apply<WeakPower>(choiceContext, target, amount,
                        card.Owner.Creature, card);
                else if (spec.Variant == "strength_loss_this_turn")
                    await PowerCmd.Apply<ManglePower>(choiceContext, target, amount,
                        card.Owner.Creature, card);
                else if (spec.Variant == "strength_loss")
                    await PowerCmd.Apply<StrengthPower>(choiceContext, target, -amount,
                        card.Owner.Creature, card);
                else
                    await PowerCmd.Apply<StrengthPower>(choiceContext, target, amount,
                        card.Owner.Creature, card);
                return true;
            }
            default:
                return false;
        }
    }

    private static async Task<bool> TryExecuteStructuredSelfPower(ChaosCardModel card,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state,
        OperationRuntimeSpec spec, int amount)
    {
        var route = StructuredSelfPowerRoute(spec);
        if (route is null) return false;
        switch (route)
        {
            case "dexterity_gain":
                await PowerCmd.Apply<DexterityPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "dexterity_loss":
                await PowerCmd.Apply<DexterityPower>(choiceContext, card.Owner.Creature, -amount,
                    card.Owner.Creature, card);
                return true;
            case "dexterity_gain_this_turn":
                await PowerCmd.Apply<AnticipatePower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "doom":
                await PowerCmd.Apply<DoomPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "focus_loss":
                await PowerCmd.Apply<FocusPower>(choiceContext, card.Owner.Creature, -amount,
                    card.Owner.Creature, card);
                return true;
            case "focus_loss_this_turn":
                await ApplyBoundPower<ChaosTemporaryFocusDownPower>(card, choiceContext, amount);
                return true;
            case "thorns":
                await PowerCmd.Apply<ThornsPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "intangible":
                await PowerCmd.Apply<IntangiblePower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "blur":
                await PowerCmd.Apply<BlurPower>(choiceContext, card.Owner.Creature, 1m,
                    card.Owner.Creature, card);
                return true;
            case "plating":
                await PowerCmd.Apply<PlatingPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "strength":
                await PowerCmd.Apply<StrengthPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "strength_this_turn":
                await PowerCmd.Apply<SetupStrikePower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "vigor":
                await PowerCmd.Apply<VigorPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "strength_loss":
                await PowerCmd.Apply<StrengthPower>(choiceContext, card.Owner.Creature, -amount,
                    card.Owner.Creature, card);
                return true;
            case "strength_loss_this_turn":
                await PowerCmd.Apply<ManglePower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return true;
            case "strength_per_target_vulnerable":
            {
                // The recipient is self, while the selected/event enemy supplies the Vulnerable count.
                var target = state.Target ?? cardPlay.Target;
                if (target is null)
                {
                    Log.Warn($"[AutoAnthony] Slot {card.Definition.Slot} could not gain target-scaled Strength because no enemy target was supplied.");
                    return true;
                }
                var strength = (target.GetPower<VulnerablePower>()?.Amount ?? 0)
                    * Math.Max(0, amount);
                await PowerCmd.Apply<StrengthPower>(choiceContext, card.Owner.Creature, strength,
                    card.Owner.Creature, card);
                ChaosDiagnostics.Trace($"[AutoAnthony] Slot {card.Definition.Slot} gained {strength} Strength from {target.LogName}'s Vulnerable.");
                return true;
            }
            default:
                return false;
        }
    }

    internal static string? StructuredSelfPowerRoute(OperationRuntimeSpec spec)
    {
        if (spec is not { Opcode: "apply_power", Target: "self" }) return null;
        return spec.Variant is "dexterity_gain" or "dexterity_loss" or "dexterity_gain_this_turn"
            or "doom" or "focus_loss" or "focus_loss_this_turn" or "thorns" or "intangible" or "blur"
            or "plating" or "strength" or "strength_this_turn" or "vigor" or "strength_loss"
            or "strength_loss_this_turn" or "strength_per_target_vulnerable"
                ? spec.Variant
                : null;
    }

    private static async Task<bool> TryExecuteStructuredDamage(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state,
        OperationRuntimeSpec spec, int amount, ICombatState combatState)
    {
        if (spec.Opcode != "deal_damage") return false;

        var baseHits = Math.Max(0, RuntimeSpecValue(card, operationIndex, "hits", 1));
        // OperationAmount is the operation's upgrade-facing primary slot, which may be `hits` for X/X+1
        // operations. Damage execution must read its own stable slot: otherwise a fixed-damage/X-hits effect
        // deals X damage, and an X+1 hits upgrade paid at X=0 still resolves with zero base damage.
        amount = RuntimeSpecValue(card, operationIndex, "damage", amount);
        if (spec.Variant == "cards_played_combat")
            amount = CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                entry.CardPlay.Player == card.Owner);
        if (spec.Variant == "selected_per_energy_spent_this_turn"
            && !(card.Generated.Operations[operationIndex].Parameters
                .TryGetValue("triggerIndex", out var linkedTriggerIndex)
                && linkedTriggerIndex >= 0 && linkedTriggerIndex < operationIndex
                && card.Generated.Operations[linkedTriggerIndex].Template == "D:ForEachEnergySpentThisTurn"
                && card.Generated.Operations[linkedTriggerIndex].Scope == OperationScope.ConditionalTrigger))
        {
            var thresholdIndex = card.Generated.Operations[operationIndex].Parameters
                .TryGetValue("triggerIndex", out var triggerIndex)
                && triggerIndex >= 0 && triggerIndex < operationIndex
                    ? triggerIndex
                    : operationIndex > 0
                      && card.Generated.Operations[operationIndex - 1].Template == "D:ForEachEnergySpentThisTurn"
                        ? operationIndex - 1
                        : -1;
            var threshold = thresholdIndex >= 0
                ? RuntimeSpecValue(card, thresholdIndex, "threshold", 2)
                : 2;
            var energySpent = CombatManager.Instance.History.Entries.OfType<EnergySpentEntry>()
                .Where(entry => entry.Actor == card.Owner.Creature && entry.HappenedThisTurn(combatState))
                .Sum(entry => entry.Amount) - Math.Max(0, cardPlay.Resources.EnergySpent);
            energySpent = Math.Max(0, energySpent);
            baseHits = energySpent / Math.Max(1, threshold);
        }
        if (spec.Variant == "selected_energy_x_threshold")
        {
            var thresholdIndex = card.Generated.Operations
                .Select((candidate, index) => (candidate, index))
                .Where(item => EffectiveRuntimeSpec(card, item.index).Condition?.Kind == "energy_x_at_least")
                .Select(item => (int?)item.index).FirstOrDefault();
            var threshold = thresholdIndex is { } linkedThresholdIndex
                ? RuntimeSpecValue(card, linkedThresholdIndex, "threshold", 0)
                : RuntimeSpecValue(card, operationIndex, "threshold", 0);
            if (threshold > 0 && baseHits >= threshold
                && (spec.Flags.Contains("legacy_inline_double_x")
                    || card.Generated.Operations.Select((candidate, index) => (candidate, index))
                        .Any(item => EffectiveRuntimeSpec(card, item.index).Variant == "r_doubleenergyx")))
                baseHits *= 2;
        }

        var (damage, hits) = DamageAndHits(card, amount, state, baseHits, operationIndex);
        if (hits == 0 && !card.Generated.Operations.Any(FoolComponentRules.IsShootModifier)) return true;
        var unpowered = card.Type == CardType.Power
                        || state.IsTriggered && !state.UsePoweredCardDamage;
        var unpoweredProps = DamagePropsForCardEffect(
            card.Type, state.IsTriggered, state.UsePoweredCardDamage);
        switch (spec.Target)
        {
            case "lowest_hp_enemy":
            case "selected_enemy":
            case "event_enemy":
            {
                var target = spec.Target == "lowest_hp_enemy"
                    ? combatState.HittableEnemies.MinBy(enemy => enemy.CurrentHp)
                    : state.Target ?? cardPlay.Target;
                if (target is null) return true;
                if (card.Generated.Operations.Any(FoolComponentRules.IsShootModifier))
                {
                    var arrowAttack = DamageCmd.Attack(damage).WithHitCount(hits).FromArrow().FromCard(card, cardPlay)
                        .Targeting(target).WithHitFx(card.Definition.HitFx);
                    state.ShotArrow = await ArrowCmd.ShootArrowAtTarget(target, card.Owner, arrowAttack, choiceContext);
                    CaptureDamageResults(state, arrowAttack.Results.SelectMany(result => result));
                    return true;
                }
                if (unpowered)
                {
                    var results = new List<DamageResult>();
                    for (var hit = 0; hit < hits; hit++)
                        results.AddRange(await CreatureCmd.Damage(choiceContext, target, damage,
                            unpoweredProps, card.Owner.Creature, card, cardPlay));
                    CaptureDamageResults(state, results);
                    return true;
                }
                var command = await DamageCmd.Attack(damage).WithHitCount(hits).FromCard(card, cardPlay)
                    .Targeting(target).WithHitFx(card.Definition.HitFx).Execute(choiceContext);
                CaptureDamageResults(state, command.Results.SelectMany(result => result));
                return true;
            }
            case "all_enemies":
            {
                if (unpowered)
                {
                    var results = new List<DamageResult>();
                    for (var hit = 0; hit < hits; hit++)
                        results.AddRange(await CreatureCmd.Damage(choiceContext, combatState.HittableEnemies, damage,
                            unpoweredProps, card.Owner.Creature, card, cardPlay));
                    CaptureDamageResults(state, results);
                    return true;
                }
                var repeatOnKill = card.Generated.Operations.Select((candidate, index) =>
                        EffectiveRuntimeSpec(card, index))
                    .Any(candidate => candidate.Opcode == "template_modifier"
                                      && candidate.Variant == "m_repeatareaonkill");
                if (repeatOnKill)
                {
                    var repeats = hits;
                    var totalDamage = 0m;
                    while (repeats-- > 0)
                    {
                        var echo = await DamageCmd.Attack(damage).FromCard(card, cardPlay)
                            .TargetingAllOpponents(combatState).WithHitFx(card.Definition.HitFx)
                            .Execute(choiceContext);
                        var results = echo.Results.SelectMany(result => result).ToArray();
                        totalDamage += results.Sum(result => result.TotalDamage + result.OverkillDamage);
                        repeats += results.Count(result => result.WasTargetKilled);
                        state.LastAttackKilled |= results.Any(result => result.WasTargetKilled);
                    }
                    state.LastDamageDealt = decimal.ToInt32(totalDamage);
                    return true;
                }
                var command = await DamageCmd.Attack(damage).WithHitCount(hits).FromCard(card, cardPlay)
                    .TargetingAllOpponents(combatState).WithHitFx(card.Definition.HitFx).Execute(choiceContext);
                CaptureDamageResults(state, command.Results.SelectMany(result => result));
                return true;
            }
            case "random_enemy":
            {
                if (unpowered)
                {
                    var results = new List<DamageResult>();
                    for (var hit = 0; hit < hits; hit++)
                    {
                        var target = card.Owner.RunState.Rng.CombatTargets.NextItem(combatState.HittableEnemies);
                        if (target is not null)
                            results.AddRange(await CreatureCmd.Damage(choiceContext, target, damage,
                                unpoweredProps, card.Owner.Creature, card, cardPlay));
                    }
                    CaptureDamageResults(state, results);
                    return true;
                }
                var command = await DamageCmd.Attack(damage).WithHitCount(hits).FromCard(card, cardPlay)
                    .TargetingRandomOpponents(combatState).WithHitFx(card.Definition.HitFx).Execute(choiceContext);
                CaptureDamageResults(state, command.Results.SelectMany(result => result));
                return true;
            }
            default:
                throw new InvalidOperationException($"Unsupported structured damage target: {spec.Target}");
        }
    }

    private static void CaptureDamageResults(ChaosExecutionState state, IEnumerable<DamageResult> results)
    {
        var materialized = results as DamageResult[] ?? results.ToArray();
        // Fatal belongs to the assembled card resolution, not merely its most recent damage field. A later area or
        // multi-effect hit that kills nothing must not erase an earlier kill before the linked Fatal payoff runs.
        state.LastAttackKilled |= materialized.Any(result => result.WasTargetKilled);
        state.LastDamageDealt = decimal.ToInt32(materialized.Sum(result =>
            result.TotalDamage + result.OverkillDamage));
    }

    internal static bool TriggeredDamageUsesPoweredAttack(bool sourceIsInCombatPile,
        CardType sourceType = CardType.Attack) => sourceType != CardType.Power && sourceIsInCombatPile;

    /// <summary>
    /// Damage printed on a Power follows Inferno: it is never an Attack and therefore ignores Strength, Vigor,
    /// Weak and Vulnerable. Detached Attack/Skill lifecycle triggers retain Move identity for history/routing but
    /// are marked Unpowered because their intrinsic value was already captured by the trigger source.
    /// </summary>
    internal static ValueProp DamagePropsForCardEffect(CardType sourceType, bool isTriggered = false,
        bool usePoweredCardDamage = true) => sourceType == CardType.Power
        ? ValueProp.Unpowered
        : isTriggered && !usePoweredCardDamage ? ValueProp.Unpowered | ValueProp.Move : ValueProp.Move;

    /// <summary>
    /// Block printed on a Power follows Crimson Mantle and ignores Dexterity and Frail. Detached triggered Block
    /// likewise executes from the captured intrinsic value instead of applying combat modifiers a second time.
    /// </summary>
    internal static ValueProp BlockPropsForCardEffect(CardType sourceType, bool isTriggered = false) =>
        sourceType == CardType.Power || isTriggered ? ValueProp.Unpowered : ValueProp.Move;

    private static async Task ExecuteColorlessOperation(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state,
        GeneratorOperation operation, int amount)
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return;
        switch (operation.Template)
        {
            case "CL:TargetLoseStrengthThisTurn":
                if (state.Target is not null)
                    await PowerCmd.Apply<DarkShacklesPower>(choiceContext, state.Target, amount,
                        card.Owner.Creature, card);
                return;
            case "CL:TransformSelectedHandCards":
            {
                var selected = SelectedCards(operation, state).ToList();
                if (selected.Count == 0 && string.IsNullOrWhiteSpace(operation.CardTargetSlot))
                    selected = (await SelectFromHandIfAny(choiceContext, card.Owner,
                        new CardSelectorPrefs(CardSelectorPrefs.TransformSelectionPrompt, amount),
                        candidate => candidate.IsTransformable, card)).ToList();
                if (selected.Count == 0) return;
                // Submit the full selection together so CardCmd can reconcile all selected hand holders.
                var results = await CardCmd.Transform(
                    selected.Select(selectedCard => new CardTransformation(selectedCard)),
                    card.Owner.RunState.Rng.CombatCardSelection,
                    TransformPreviewStyle(choiceContext));
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                var replacements = results.ToList();
                if (replacements.Count != selected.Count || replacements.Any(result => result.cardAdded.Pile?.Type != PileType.Hand))
                    Log.Error($"[AutoAnthony] Batch hand transform expected {selected.Count} replacement(s) in Hand, "
                              + $"but received {replacements.Count}: "
                              + string.Join(", ", replacements.Select(result =>
                                  $"{result.cardAdded.Id}@{result.cardAdded.Pile?.Type.ToString() ?? "no pile"}")));
#endif
                return;
            }
            case "CL:RetainHandThisTurn":
                await PowerCmd.Apply<RetainHandPower>(choiceContext, card.Owner.Creature, 1,
                    card.Owner.Creature, card);
                return;
            case "CL:GainBlockEqualDamage":
            {
                var blockProps = BlockPropsForCardEffect(card.Type, state.IsTriggered);
                await CreatureCmd.GainBlock(card.Owner.Creature, state.LastDamageDealt,
                    blockProps, state.IsTriggered ? null : cardPlay);
                return;
            }
            case "CL:AddRandomAttackToHand":
            {
                var count = ExecutableOperationCount(operation, amount);
                if (count == 0) return;
                var candidates = CurrentCharacterCards(card).Where(candidate => candidate.Type == CardType.Attack);
                var generated = GetCombatCardsWithReplacement(card.Owner, candidates, count);
                UpgradeGeneratedCards(card, operationIndex, generated);
                foreach (var created in generated)
                    await CardPileCmd.AddGeneratedCardToCombat(created, PileType.Hand, card.Owner);
                return;
            }
            case "CL:AddRandomColorlessToHand":
            {
                var count = ExecutableOperationCount(operation, amount);
                if (count == 0) return;
                var candidates = ModelDb.CardPool<ColorlessCardPool>()
                    .GetUnlockedCards(card.Owner.UnlockState, card.Owner.RunState.CardMultiplayerConstraint)
                    .Where(candidate => candidate.Id != card.Id);
                var generated = CardFactory.GetDistinctForCombat(card.Owner, candidates, count,
                    card.Owner.RunState.Rng.CombatCardGeneration).ToArray();
                UpgradeGeneratedCards(card, operationIndex, generated);
                foreach (var created in generated)
                    await CardPileCmd.AddGeneratedCardToCombat(created, PileType.Hand, card.Owner);
                return;
            }
            case "CL:AddRandomZeroCostCardsToHand":
            {
                var count = ExecutableOperationCount(operation, amount);
                if (count == 0) return;
                var candidates = CurrentCharacterCards(card)
                    .Where(candidate => candidate.EnergyCost is { Canonical: 0, CostsX: false });
                var generated = GetCombatCardsWithReplacement(card.Owner, candidates, count);
                UpgradeGeneratedCards(card, operationIndex, generated);
                foreach (var created in generated)
                    await CardPileCmd.AddGeneratedCardToCombat(created, PileType.Hand, card.Owner);
                return;
            }
            case "CL:GainGold":
                await PlayerCmd.GainGold(amount, card.Owner);
                return;
            case "CL:PlayTopDrawCard":
            {
                await CardPileCmd.AutoPlayFromDrawPile(choiceContext, card.Owner, 1,
                    CardPilePosition.Top, forceExhaust: false);
                return;
            }
            case "CL:PutEventCardOnDrawTop":
                if (ReferencedCard(operation, state) is { } cardToMove
                    && cardToMove.Pile?.Type != PileType.Draw)
                    await CardPileCmd.Add(cardToMove, PileType.Draw, CardPilePosition.Top);
                return;
            case "CL:DamageOtherEnemiesEqual":
            {
                var others = combatState.HittableEnemies.Where(enemy => enemy != state.Target).ToArray();
                if (others.Length > 0 && state.LastDamageDealt > 0)
                    await CreatureCmd.Damage(choiceContext, others, state.LastDamageDealt,
                        ValueProp.Move, card.Owner.Creature, card, cardPlay, ModifyDamageHookType.Cap);
                return;
            }
            case "CL:NoBlockFromCards":
                await PowerCmd.Apply<NoBlockPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return;
            case "CL:GainVigor":
                await PowerCmd.Apply<VigorPower>(choiceContext, card.Owner.Creature, amount,
                    card.Owner.Creature, card);
                return;
            case "CL:GainBlockEqualCurrent":
            {
                var blockProps = BlockPropsForCardEffect(card.Type, state.IsTriggered);
                await CreatureCmd.GainBlock(card.Owner.Creature, card.Owner.Creature.Block,
                    blockProps, state.IsTriggered ? null : cardPlay);
                return;
            }
            case "CL:GainNextTurnBlockEqualCurrent":
                await PowerCmd.Apply<BlockNextTurnPower>(choiceContext, card.Owner.Creature,
                    card.Owner.Creature.Block, card.Owner.Creature, card);
                return;
            case "CL:ExhaustUpToHandCards":
            {
                var selected = await SelectFromHandIfAny(choiceContext, card.Owner,
                    new CardSelectorPrefs(CardSelectorPrefs.ExhaustSelectionPrompt, 0, amount), null, card);
                foreach (var selectedCard in selected) await CardCmd.Exhaust(choiceContext, selectedCard);
                return;
            }
            case "CL:RollingAllDamage":
            {
                var (damage, hits) = DamageAndHits(card, amount, state,
                    damageOperationIndex: operationIndex);
                for (var hit = 0; hit < hits; hit++)
                    await CreatureCmd.Damage(choiceContext, combatState.HittableEnemies, damage,
                        ValueProp.Unpowered, card.Owner.Creature, card, cardPlay);
                return;
            }
            case "CL:DrawToFullHand":
                await CardPileCmd.Draw(choiceContext,
                    Math.Max(0, CardPile.MaxCardsInHand - PileType.Hand.GetPile(card.Owner).Cards.Count), card.Owner);
                return;
            case "CL:MoveSelectedSkillDrawToHand":
            case "CL:MoveSelectedAttackDrawToHand":
            {
                var type = operation.Template.EndsWith("SkillDrawToHand", StringComparison.Ordinal)
                    ? CardType.Skill : CardType.Attack;
                var selected = (await SelectFromCombatPileIfAny(choiceContext, PileType.Draw.GetPile(card.Owner),
                    card.Owner, new CardSelectorPrefs(SelectionPrompt("DISCARD_TO_HAND"), 1), candidate => candidate.Type == type)).FirstOrDefault();
                if (selected is not null) await CardPileCmd.Add(selected, PileType.Hand);
                return;
            }
            case "CL:ChooseFromRandomDrawCards":
            {
                var optionCount = GeneratedCardChoiceCandidateCount(amount);
                if (optionCount == 0) return;
                var options = PileType.Draw.GetPile(card.Owner).Cards.ToList().StableShuffle(
                    card.Owner.RunState.Rng.CombatCardSelection).Take(optionCount).ToHashSet();
                var selected = (await SelectFromCombatPileIfAny(choiceContext, PileType.Draw.GetPile(card.Owner),
                    card.Owner, new CardSelectorPrefs(SelectionPrompt("DISCARD_TO_HAND"), 1), options.Contains)).FirstOrDefault();
                if (selected is not null) await CardPileCmd.Add(selected, PileType.Hand);
                return;
            }
            case "CL:ApplyWeakAll":
                await PowerCmd.Apply<WeakPower>(choiceContext, combatState.HittableEnemies, amount,
                    card.Owner.Creature, card);
                return;
            case "CL:ApplyVulnerableAll":
                await PowerCmd.Apply<VulnerablePower>(choiceContext, combatState.HittableEnemies, amount,
                    card.Owner.Creature, card);
                return;
            case "CL:ChooseDrawCardToHand":
            {
                // Stratagem's native clause is a fixed one-card selection and intentionally has no printed numeric
                // DynamicVar. Treating OperationAmount==0 as a generated-card count used to skip the effect.
                var count = SelectionCountForEffect(operation, amount);
                var selected = await SelectFromCombatPileIfAny(choiceContext, PileType.Draw.GetPile(card.Owner),
                    card.Owner, new CardSelectorPrefs(SelectionPrompt("DISCARD_TO_HAND"), count));
                foreach (var selectedCard in selected) await CardPileCmd.Add(selectedCard, PileType.Hand);
                return;
            }
            case "CL:PutSelectedHandCardOnDrawTop":
            {
                var selected = SelectedCard(operation, state);
                if (selected is not null) await CardPileCmd.Add(selected, PileType.Draw, CardPilePosition.Top);
                return;
            }
            case "CL:ReturnThisToHand":
                // The next-turn trigger owns the timing. Executing the linked payoff here makes the reviewed
                // trigger + effect composition work independently of ChaosCardModel's legacy pile hook; the
                // hook remains as a compatibility fallback for already-saved cards authored before the split.
                // Persistent triggers execute through a detached reconstruction. Moving that model creates a
                // second copy while the real combat card remains in its pile and later returns through the fallback.
                if (LiveCombatSourceCard(card) is { } returning) await TryAddToHand(returning);
                return;
            case "CL:IncreaseRollingDamage":
                // Change the adjacent damage field only, after its action. EventAmount belongs to the event
                // (e.g. HP lost), never to the current accumulated Rolling Boulder damage.
                var damageIndex = RollingGrowthDamageIndex(card.Generated.Operations, operationIndex);
                if (damageIndex >= 0)
                {
                    if (TriggerPowers.TryGetValue(card, out var rollingPower))
                        rollingPower.IncreaseRollingDamage(damageIndex, amount);
                    else LiveCombatSourceCard(card)?.IncreaseOperationDamage(damageIndex, amount);
                }
                return;
            case "CL:AtNextTurnStart":
            case "CL:IfFatal":
            case "CL:IfNoAttacksInHand":
            case "CL:IfHandEmpty":
            case "CL:EveryCardsDrawn":
            case "CL:EveryCardsPlayedThisTurn":
            case "CL:WheneverAttackPlayed":
            case "CL:FirstAttackOrSkillEachTurn":
            case "CL:WheneverDrawPileShuffled":
            case "CL:AfterTurns":
            case "CL:DieOnUnblockedAttack":
            case "CL:ForEachCardPlayedCombat":
            case "CL:ForEachDrawPileCard":
            case "CL:BonusPerUniqueDebuff":
                return;
            default:
                throw new InvalidOperationException($"Unimplemented Colorless operation: {operation.Template}");
        }
    }

    private static async Task ExecuteRegentOperation(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state,
        GeneratorOperation operation, int amount)
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return;
        var playerCombatState = card.Owner.PlayerCombatState;
        switch (operation.Template)
        {
            case "R:Forge": await ForgeCmd.Forge(amount, card.Owner, card); return;
            case "R:ForgePerPriorHit":
            {
                if (state.Target is null) return;
                var hits = CombatManager.Instance.History.Entries.OfType<DamageReceivedEntry>().Count(entry =>
                    entry.Receiver == state.Target && entry.Dealer == card.Owner.Creature
                    && entry.Result.Props.IsPoweredAttack() && entry.HappenedThisTurn(combatState));
                // The just-completed damage operation is already present in history.
                await ForgeCmd.Forge(Math.Max(0, hits - 1) * amount, card.Owner, card);
                return;
            }
            case "R:AddDebrisToHand":
                await CreateDerivatives(card, operationIndex, operation, PileType.Hand,
                    ExecutableOperationCount(operation, amount));
                return;
            case "R:FillHandWithDebris":
            {
                var hand = PileType.Hand.GetPile(card.Owner);
                var returnsThisToHand = !card.Keywords.Contains(CardKeyword.Exhaust)
                    && card.Generated.Operations.Any(candidate => candidate.Template == "R:ReturnThisToHand");
                var targetCount = FillHandTargetCount(returnsThisToHand);
                while (hand.Cards.Count < targetCount)
                {
                    var before = hand.Cards.Count;
                    await CreateDerivatives(card, operationIndex, operation, PileType.Hand, 1);
                    // A missing/invalid derivative must not turn “fill your hand” into an infinite async loop.
                    // The runtime producer audit normally makes this impossible, but old snapshots can still
                    // contain a derivative that a newer version no longer understands.
                    if (hand.Cards.Count <= before)
                    {
                        Log.Warn($"[AutoAnthony] Fill-hand operation {operation.Template} on slot {card.Definition.Slot} produced no card; stopped at {before}/{targetCount}.");
                        break;
                    }
                }
                return;
            }
            case "R:RetainHandThisTurn":
                await PowerCmd.Apply<RetainHandPower>(choiceContext, card.Owner.Creature, 1, card.Owner.Creature, card);
                return;
            case "R:DiscardTopOfDraw":
                foreach (var candidate in PileType.Draw.GetPile(card.Owner).Cards.Take(Math.Max(1, amount)).ToList())
                    await CardPileCmd.Add(candidate, PileType.Discard);
                return;
            case "R:MoveDiscardCardToDrawTop":
            {
                var selected = (await SelectFromCombatPileIfAny(choiceContext, PileType.Discard.GetPile(card.Owner),
                    card.Owner, new CardSelectorPrefs(SelectionPrompt("DISCARD_TO_DRAW"), 1))).FirstOrDefault();
                if (selected is not null) await CardPileCmd.Add(selected, PileType.Draw, CardPilePosition.Top);
                return;
            }
            case "R:EnemiesLoseStrengthThisTurn":
                foreach (var enemy in combatState.HittableEnemies)
                    await PowerCmd.Apply<PiercingWailPower>(choiceContext, enemy, amount, card.Owner.Creature, card);
                return;
            case "R:PlaySelectedSkillMultipleTimes":
            {
                var repeats = ExecutableOperationCount(operation, amount);
                if (repeats == 0) return;
                var selected = SelectedCard(operation, state);
                if (selected is null && string.IsNullOrWhiteSpace(operation.CardTargetSlot))
                {
                    var prefs = new CardSelectorPrefs(SelectionPrompt("SELECT_HAND_SKILL"), 1)
                    {
                        PretendCardsCanBePlayed = true
                    };
                    selected = (await SelectFromHandIfAny(choiceContext, card.Owner, prefs, IsSelectableSkill, card)).FirstOrDefault();
                }
                if (selected?.Pile?.Type == PileType.Hand && IsSelectableSkill(selected))
                    for (var i = 0; i < repeats; i++) await CardCmd.AutoPlay(choiceContext, selected, null);
                return;
            }
            case "R:PutSelectedHandCardsOnDraw":
            case "R:PutSelectedHandCardOnDraw":
            {
                var count = SelectionCountForEffect(operation, amount);
                if (count == 0) return;
                var selected = SelectedCards(operation, state);
                if (selected.Count == 0 && string.IsNullOrWhiteSpace(operation.CardTargetSlot))
                    selected = (await SelectFromHandIfAny(choiceContext, card.Owner,
                        new CardSelectorPrefs(SelectionPrompt("HAND_TO_DRAW"), count), null, card)).ToArray();
                await CardPileCmd.Add(selected, PileType.Draw, CardPilePosition.Top);
                return;
            }
            case "R:CopySelectedColorlessCard":
            {
                var selected = SelectedCard(operation, state);
                if (selected is null && string.IsNullOrWhiteSpace(operation.CardTargetSlot))
                    selected = (await SelectFromHandIfAny(choiceContext, card.Owner,
                        new CardSelectorPrefs(SelectionPrompt("SELECT_COLORLESS"), 1),
                        candidate => candidate.VisualCardPool.IsColorless, card)).FirstOrDefault();
                if (selected is not null)
                    await CardPileCmd.AddGeneratedCardToCombat(selected.CreateClone(), PileType.Hand, card.Owner);
                return;
            }
            case "R:AddRandomColorlessToHand":
            {
                var count = ExecutableOperationCount(operation, amount);
                if (count == 0) return;
                var generated = CardFactory.GetDistinctForCombat(card.Owner,
                    ModelDb.CardPool<ColorlessCardPool>().GetUnlockedCards(
                        card.Owner.UnlockState, card.Owner.RunState.CardMultiplayerConstraint), count,
                    card.Owner.RunState.Rng.CombatCardGeneration).ToArray();
                UpgradeGeneratedCards(card, operationIndex, generated);
                await CardPileCmd.AddGeneratedCardsToCombat(generated, PileType.Hand, card.Owner);
                return;
            }
            case "R:ApplyWeakAll":
                await PowerCmd.Apply<WeakPower>(choiceContext, combatState.HittableEnemies, amount, card.Owner.Creature, card);
                return;
            case "R:ApplyVulnerableAll":
                await PowerCmd.Apply<VulnerablePower>(choiceContext, combatState.HittableEnemies, amount, card.Owner.Creature, card);
                return;
            case "R:GainStrengthThisTurn":
                await PowerCmd.Apply<FlexPotionPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "R:GainVigor":
                await PowerCmd.Apply<VigorPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "R:ReflectBlockedDamageThisTurn":
                await PowerCmd.Apply<ReflectPower>(choiceContext, card.Owner.Creature, 1, card.Owner.Creature, card);
                return;
            case "R:GainStrength":
                await PowerCmd.Apply<StrengthPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "R:TargetLoseStrengthThisTurn":
                if (state.Target is not null)
                    await PowerCmd.Apply<PiercingWailPower>(choiceContext, state.Target, amount, card.Owner.Creature, card);
                return;
            case "R:EnemiesLoseStrength":
                await PowerCmd.Apply<StrengthPower>(choiceContext, combatState.HittableEnemies, -amount, card.Owner.Creature, card);
                return;
            case "R:KingsSwordDoubleDamageThisTurn":
                if (state.Target is not null)
                    await PowerCmd.Apply<ConquerorPower>(choiceContext, state.Target, 1, card.Owner.Creature, card);
                return;
            case "R:KingsSwordHitsAllEnemies":
                await PowerCmd.Apply<SeekingEdgePower>(choiceContext, card.Owner.Creature, 1, card.Owner.Creature, card);
                return;
            case "R:PutKingsSwordInHand":
            {
                if (playerCombatState is null) return;
                var handSlots = AvailableHandSlots(card.Owner);
                if (handSlots == 0) return;
                var matching = playerCombatState.AllCards
                    .Where(candidate => ChaosDerivativeResolver.Matches(candidate, operation)).ToList();
                var recoverable = matching.Where(candidate => candidate.Pile?.Type != PileType.Hand)
                    .Take(handSlots).ToList();
                if (recoverable.Count > 0)
                {
                    await CardPileCmd.Add(recoverable, PileType.Hand);
                }
                else if (RecoveryRequiresCreation(matching.Count, recoverable.Count))
                {
                    // Summon Forth can assume that the Regent's unique Sovereign Blade already exists. A slotted
                    // derivative cannot: its supporting producer may not have been drawn or played yet. Treat the
                    // empty-source case as creation so replacements such as Minion Strike/Dive Bomb never become
                    // a silent no-op, while retaining the native "recover it from anywhere" behavior once a copy
                    // exists in combat.
                    await CreateDerivatives(card, operationIndex, operation, PileType.Hand, 1);
                }
                return;
            }
            // These operations are evaluated by modifiers, conditions, composite powers, or card lifecycle hooks.
            case "R:RepeatDamage": case "R:BonusPerStarCostCardInHand":
            case "R:RepeatPerSkillPlayedThisTurn": case "R:RepeatPerStarGainedThisTurn":
            case "R:BonusPerGeneratedCardThisCombat": case "R:NextTurn": case "R:IfFatal":
            case "R:AtTurnStartIfInExhaust":
            case "R:CostDownWhenDrawn": case "R:DamageUpWhenDrawn":
            case "R:ReturnAfterSkillsPlayed":
            case "R:PlayAtTurnEndIfTopOfDraw":
            case "R:DoubleEnergyX": case "R:DoubleEitherXAtThreshold":
                return;
            case "R:ReturnThisToHand": case "R:PutThisOnDraw":
            {
                var destination = operation.Template == "R:ReturnThisToHand" ? PileType.Hand : PileType.Draw;
                if (!state.IsTriggered) card.RequestPostPlayMove(destination);
                else if (LiveCombatSourceCard(card) is { } source)
                {
                    if (source.Pile?.Type == PileType.Play) source.RequestPostPlayMove(destination);
                    else if (source.Pile?.IsCombatPile == true)
                        await CardPileCmd.Add(source, destination, CardPilePosition.Top);
                }
                return;
            }
            // The trigger above is deliberately inert here. Only its explicitly linked replay operation may
            // autoplay the source card; arbitrary linked effects must never inherit native Bombardment behaviour.
            case "R:PlayThisCard":
                if (LiveCombatSourceCard(card) is { } replay) await CardCmd.AutoPlay(choiceContext, replay, null);
                return;
            default: throw new InvalidOperationException($"Unimplemented Regent operation: {operation.Template}");
        }
    }

    private static async Task ExecuteNecrobinderOperation(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state,
        GeneratorOperation operation, int amount)
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return;
        var template = operation.Template;
        if (template.StartsWith("NCR:ApplyPower_", StringComparison.Ordinal))
        {
            var typeName = template["NCR:ApplyPower_".Length..];
            var type = typeof(DoomPower).Assembly.GetType($"MegaCrit.Sts2.Core.Models.Powers.{typeName}");
            if (type is null || !typeof(PowerModel).IsAssignableFrom(type))
                throw new InvalidOperationException($"Unknown Necrobinder power operation: {typeName}");
            var power = ModelDb.DebugPower(type).ToMutable();
            ChaosPowerVisuals.Bind(power, card.Definition);
            var target = template is "NCR:ApplyPower_SicEmPower" or "NCR:ApplyPower_OblivionPower"
                ? state.Target
                : card.Owner.Creature;
            var powerAmount = ExecutableOperationCount(operation, amount);
            if (target is not null && powerAmount > 0)
                await PowerCmd.Apply(choiceContext, power, target, powerAmount, card.Owner.Creature, card);
            return;
        }

        switch (template)
        {
            case "NCR:Summon": await OstyCmd.Summon(choiceContext, card.Owner, amount, card); return;
            case "NCR:SummonX":
            {
                var summonAmount = RuntimeSpecValue(card, operationIndex, "amount", Math.Max(1, amount));
                var x = RuntimeSpecValue(card, operationIndex, "hits", card.ResolveEffectEnergyXValue());
                for (var i = 0; i < x; i++)
                    await OstyCmd.Summon(choiceContext, card.Owner, summonAmount, card);
                return;
            }
            case "NCR:OstyDamage":
            {
                if (card.Owner.Osty is not { } targetedOsty || state.Target is null) return;
                var (value, hits) = DamageAndHits(card, amount, state,
                    damageOperationIndex: operationIndex);
                var results = await ExecuteOstyAttackHits(choiceContext, targetedOsty, card, cardPlay,
                    value, hits, state.Target);
                state.LastAttackKilled |= results.Any(result => result.WasTargetKilled);
                state.LastDamageDealt = decimal.ToInt32(results.Sum(result => result.TotalDamage));
                return;
            }
            case "NCR:OstyAllDamage":
                if (card.Owner.Osty is { } areaOsty)
                {
                    // Osty's area attack is still this card's damage. Route it through the same calculation as
                    // targeted Osty attacks so permanent ExtraDamage and compatible damage/repeat modifiers apply.
                    var (value, hits) = DamageAndHits(card, amount, state,
                        damageOperationIndex: operationIndex);
                    var results = await ExecuteOstyAttackHits(choiceContext, areaOsty, card, cardPlay,
                        value, hits, target: null, combatState);
                    state.LastAttackKilled |= results.Any(result => result.WasTargetKilled);
                    state.LastDamageDealt = decimal.ToInt32(results.Sum(result => result.TotalDamage));
                }
                return;
            case "NCR:ApplyDoomEqualDamage":
                if (state.Target is not null && state.LastDamageDealt > 0)
                    await PowerCmd.Apply<DoomPower>(choiceContext, state.Target, state.LastDamageDealt, card.Owner.Creature, card);
                return;
            case "NCR:NextTurnEnergy":
                await PowerCmd.Apply<EnergyNextTurnPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "NCR:IncreaseAllCardCostsThisTurn":
                foreach (var handCard in PileType.Hand.GetPile(card.Owner).Cards)
                    handCard.EnergyCost.AddThisTurn(amount);
                return;
            case "NCR:TargetHpLoss":
                if (state.Target is not null)
                    await CreatureCmd.Damage(choiceContext, state.Target, amount,
                        ValueProp.Unblockable | ValueProp.Unpowered, card.Owner.Creature, card, cardPlay);
                return;
            case "NCR:UnpoweredDamage":
                if (state.Target is not null)
                {
                    var (damage, hits) = DamageAndHits(card, amount, state,
                        damageOperationIndex: operationIndex);
                    for (var hit = 0; hit < hits; hit++)
                        await CreatureCmd.Damage(choiceContext, state.Target, damage,
                            ValueProp.Unpowered, card.Owner.Creature, card, cardPlay);
                }
                return;
            case "NCR:AddRandomEtherealCardToHand":
            {
                var count = ExecutableOperationCount(operation, amount);
                if (count == 0) return;
                var pool = CurrentCharacterCards(card);
                var generated = CardFactory.GetDistinctForCombat(card.Owner, pool, count,
                    card.Owner.RunState.Rng.CombatCardGeneration).ToArray();
                UpgradeGeneratedCards(card, operationIndex, generated);
                foreach (var candidate in generated) CardCmd.ApplyKeyword(candidate, CardKeyword.Ethereal);
                await CardPileCmd.AddGeneratedCardsToCombat(generated, PileType.Hand, card.Owner);
                return;
            }
            case "NCR:AddSweepingGazeToHand":
                await CreateDerivatives(card, operationIndex, operation, PileType.Hand,
                    ExecutableOperationCount(operation, amount));
                return;
            case "NCR:CreateSoulInDraw":
                await CreateDerivatives(card, operationIndex, operation, PileType.Draw, amount, CardPilePosition.Random);
                return;
            case "NCR:CreateSoulInHand":
                await CreateDerivatives(card, operationIndex, operation, PileType.Hand, amount);
                return;
            case "NCR:CreateSoulInDiscard":
                await CreateDerivatives(card, operationIndex, operation, PileType.Discard, amount);
                return;
            case "NCR:CreateSoulInDrawX":
                await CreateDerivatives(card, operationIndex, operation, PileType.Draw,
                    RuntimeSpecValue(card, operationIndex, "amount", card.ResolveEffectEnergyXValue()),
                    CardPilePosition.Random);
                return;
            case "NCR:ExhaustSelectedDrawCard":
            {
                await ExhaustSelectedCombatPileCards(choiceContext, card.Owner, PileType.Draw, 1);
                return;
            }
            case "NCR:ApplyDoomAll":
                await PowerCmd.Apply<DoomPower>(choiceContext, combatState.HittableEnemies, amount, card.Owner.Creature, card);
                return;
            case "NCR:ApplySelfDoom":
                await PowerCmd.Apply<DoomPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "NCR:ApplyWeakAll":
                await PowerCmd.Apply<WeakPower>(choiceContext, combatState.HittableEnemies, amount, card.Owner.Creature, card);
                return;
            case "NCR:ApplyVulnerableAll":
                await PowerCmd.Apply<VulnerablePower>(choiceContext, combatState.HittableEnemies, amount, card.Owner.Creature, card);
                return;
            case "NCR:DoubleVulnerableWeak":
                if (state.Target is not null)
                {
                    var power = (PowerModel)ModelDb.Power<DebilitatePower>().ToMutable();
                    var powerAmount = ExecutableOperationCount(operation, amount);
                    if (powerAmount > 0)
                        await PowerCmd.Apply(choiceContext, power, state.Target, powerAmount,
                            card.Owner.Creature, card);
                }
                return;
            case "NCR:UpgradeRandomDiscardCards":
            {
                // Mirror Drain Power: take an exact random subset from the live discard pile, then preview every
                // upgraded card. The previous OrderBy(random) path mutated the cards without refreshing their
                // discard-pile presentation, which made the component appear to do nothing.
                var candidates = PileType.Discard.GetPile(card.Owner).Cards.Where(candidate => candidate.IsUpgradable)
                    .TakeRandom(Math.Max(0, amount), card.Owner.RunState.Rng.CombatCardSelection).ToList();
                foreach (var candidate in candidates)
                {
                    UpgradeExistingCombatCard(candidate, operation.Template);
                    CardCmd.Preview(candidate);
                }
                return;
            }
            case "NCR:KillEnemiesAtDoomThreshold":
                foreach (var enemy in combatState.HittableEnemies.ToList())
                    if ((enemy.GetPower<DoomPower>()?.Amount ?? 0) >= enemy.CurrentHp)
                        await CreatureCmd.Kill(enemy, card);
                return;
            // This is a live card rule, not an OnPlay effect. ChaosCardModel mirrors Flatten's
            // AfterCardEnteredCombat/AfterAttack hooks and applies SetThisTurn(0) as soon as it becomes true.
            case "NCR:SetCostZeroIfOstyAttacked": return;
            case "NCR:LoseStrength":
                await PowerCmd.Apply<StrengthPower>(choiceContext, card.Owner.Creature, -amount, card.Owner.Creature, card);
                return;
            case "NCR:MoveDiscardCardToHand":
            {
                await MoveSelectedDiscardCardsToHand(choiceContext, card.Owner, 1);
                return;
            }
            case "NCR:CopyTargetDebuffsToOthers":
                if (state.Target is not null)
                    await CopyTargetDebuffsToOtherEnemies(card, choiceContext, combatState, state.Target,
                        state.TargetDebuffSnapshot ?? CaptureTargetDebuffs(state.Target));
                return;
            case "NCR:ApplyDoom":
                if (state.Target is not null)
                {
                    var doom = amount;
                    var modifier = card.Generated.Operations.FirstOrDefault(op => op.Template == "NCR:DoomPerDoomThreshold");
                    if (modifier is not null)
                    {
                        var modifierIndex = card.Generated.Operations.ToList().IndexOf(modifier);
                        var prefix = modifierIndex > 0 && card.Generated.Operations[modifierIndex - 1].Template == "NCR:ForEachDoomThreshold"
                            ? card.Generated.Operations[modifierIndex - 1]
                            : null;
                        var threshold = prefix is null
                            ? RuntimeSpecValue(card, modifierIndex, "threshold", 0)
                            : RuntimeSpecValue(card, modifierIndex - 1, "threshold", 0);
                        var bonus = prefix is null
                            ? RuntimeSpecValue(card, modifierIndex, "bonus", 0)
                            : RuntimeSpecValue(card, modifierIndex, "bonus", 0);
                        if (threshold > 0 && bonus > 0)
                            doom += ((int)(state.Target.GetPower<DoomPower>()?.Amount ?? 0) / threshold) * bonus;
                    }
                    await PowerCmd.Apply<DoomPower>(choiceContext, state.Target, doom, card.Owner.Creature, card);
                }
                return;
            case "NCR:ApplyEventDamageAsDoom":
                if (state.Target is not null && state.EventAmount > 0)
                    await PowerCmd.Apply<DoomPower>(choiceContext, state.Target, state.EventAmount,
                        card.Owner.Creature, card);
                return;
            case "NCR:AllEnemiesLoseEventHp":
                if (state.EventAmount > 0)
                    foreach (var enemy in combatState.HittableEnemies.ToList())
                        await CreatureCmd.Damage(choiceContext, enemy, state.EventAmount,
                            ValueProp.Unblockable | ValueProp.Unpowered, card.Owner.Creature, card, cardPlay);
                return;
            case "NCR:KillOsty": if (card.Owner.Osty is { } killedOsty) await CreatureCmd.Kill(killedOsty, card); return;
            case "NCR:BlockTripleOstyMaxHp":
                if (card.Owner.Osty is { } blockingOsty)
                {
                    var blockProps = BlockPropsForCardEffect(card.Type, state.IsTriggered);
                    var multiplier = ExecutableOperationCount(operation, amount);
                    if (multiplier > 0)
                        await CreatureCmd.GainBlock(card.Owner.Creature, blockingOsty.MaxHp * multiplier,
                            blockProps, state.IsTriggered ? null : cardPlay);
                }
                return;
            case "NCR:AddVoidToSelectedHandCard":
                ApplyKeywordToSelected(operation, state, CardKeyword.Ethereal);
                return;
            case "NCR:AddRetainToSelectedHandCard":
                ApplyKeywordToSelected(operation, state, CardKeyword.Retain);
                return;
            case "NCR:TargetLoseStrength":
                if (state.Target is not null)
                    await PowerCmd.Apply<StrengthPower>(choiceContext, state.Target, -amount, card.Owner.Creature, card);
                return;
            case "NCR:TargetLoseStrengthThisTurn":
                if (state.Target is not null)
                    await PowerCmd.Apply<PiercingWailPower>(choiceContext, state.Target, amount, card.Owner.Creature, card);
                return;
            case "NCR:HealOsty": if (card.Owner.Osty is { } healedOsty) await CreatureCmd.Heal(healedOsty, amount); return;
            case "NCR:IncreaseThisCardDamageRun": IncreaseCardDamageForRun(card, amount); return;
            case "NCR:DoomScaledDamage":
                if (state.Target is not null)
                {
                    var doom = state.Target.GetPower<DoomPower>()?.Amount ?? 0;
                    var (damage, hits) = DamageAndHits(card, doom, state,
                        damageOperationIndex: operationIndex);
                    if (card.Type == CardType.Power)
                    {
                        var results = new List<DamageResult>();
                        for (var hit = 0; hit < hits; hit++)
                            results.AddRange(await CreatureCmd.Damage(choiceContext, state.Target, damage,
                                ValueProp.Unpowered, card.Owner.Creature, card, cardPlay));
                        CaptureDamageResults(state, results);
                    }
                    else
                    {
                        var command = await DamageCmd.Attack(damage).WithHitCount(hits).FromCard(card, cardPlay)
                            .Targeting(state.Target).WithHitFx(card.Definition.HitFx).Execute(choiceContext);
                        CaptureDamageResults(state, command.Results.SelectMany(result => result));
                    }
                }
                return;
            case "NCR:CreateCopyInDiscard":
                await AddGeneratedCardsToCombat(card, [card.CreateClone()], PileType.Discard, operation);
                return;
            case "NCR:NextVoidCostsZero":
                await PowerCmd.Apply<VeilpiercerPower>(choiceContext, card.Owner.Creature,
                    DependencyMultiplier(card, operationIndex, state.Target, state.PriorAttackHitsOnTargetAtPlayStart),
                    card.Owner.Creature, card);
                return;
            // Evaluated as modifiers, triggers, or card hooks.
            case "NCR:CostDownPerVoidPlayed": case "NCR:DamagePerCardDrawnThisTurn":
            case "NCR:IfOstyAlive": case "NCR:IfDoomAppliedThisTurn": case "NCR:IfFirstPlayThisTurn":
            case "NCR:DoubleHangDamage":
                if (state.Target is not null)
                {
                    var currentMultiplier = state.Target.GetPowerAmount<HangPower>();
                    var increase = Math.Max(2, currentMultiplier);
                    if (currentMultiplier + increase > 999_999_999)
                        increase = Math.Max(0, 999_999_999 - currentMultiplier);
                    if (increase > 0)
                        await PowerCmd.Apply<HangPower>(choiceContext, state.Target, increase,
                            card.Owner.Creature, card);
                }
                return;
            case "NCR:NextTurn": case "NCR:CostDownWhenCreatureDies":
            case "NCR:DoomPerDoomThreshold": case "NCR:OstyMaxHpBonusDamage":
            case "NCR:RepeatPerVoidPlayedCombat": case "NCR:RepeatPerOstyAttackThisTurn":
            case "NCR:ReturnFromDiscardOnHighCostPlay": case "NCR:DamagePerExhaustedSoul":
            case "NCR:DamagePerOstyAttackCard": case "NCR:OstyCurrentHpBonusDamage":
                return;
            default: throw new InvalidOperationException($"Unimplemented Necrobinder operation: {template}");
        }
    }

    private static void ApplyKeywordToSelected(GeneratorOperation operation, ChaosExecutionState state, CardKeyword keyword)
    {
        if (operation.CardTargetSlot is not { } slot) return;
        if (state.CardSelections.TryGetValue(slot, out var selection))
        {
            foreach (var selected in selection)
                ApplyLocalKeyword(selected, keyword);
        }
        else if (state.CardSlots.TryGetValue(slot, out var eventCard))
            ApplyLocalKeyword(eventCard, keyword);
    }

    private static void ApplyLocalKeyword(CardModel card, CardKeyword keyword)
    {
        if (!card.GetKeywordsWithSources(KeywordSources.Local).Contains(keyword))
            CardCmd.ApplyKeyword(card, keyword);
    }

    private static Dictionary<PowerModel, int> CaptureTargetDebuffs(Creature target)
    {
        var debuffs = target.Powers
            .Where(power => power.TypeForCurrentAmount == PowerType.Debuff)
            .Select(power => ((PowerModel)power.ClonePreservingMutability(), power.Amount))
            .ToDictionary(pair => pair.Item1, pair => pair.Amount);

        // Match Misery: temporary wrappers also expose an internally applied Power. Fold their current amount
        // into that persistent Power before copying, while retaining the wrapper entry itself exactly as vanilla.
        foreach (var pair in debuffs.ToArray())
        {
            if (pair.Key is not ITemporaryPower temporaryPower) continue;
            var internalPower = debuffs.FirstOrDefault(candidate =>
                candidate.Key.Id == temporaryPower.InternallyAppliedPower.Id);
            if (internalPower.Key is not null)
                debuffs[internalPower.Key] += pair.Value;
        }
        return debuffs;
    }

    private static async Task CopyTargetDebuffsToOtherEnemies(ChaosCardModel card,
        PlayerChoiceContext choiceContext, ICombatState combatState, Creature target,
        IReadOnlyDictionary<PowerModel, int> debuffs)
    {
        foreach (var enemy in combatState.HittableEnemies.ToList())
        {
            if (enemy == target) continue;
            foreach (var pair in debuffs)
            {
                if (pair.Value == 0) continue;
                var existing = PowerCmd.FindExistingInstanceForStacking(pair.Key, enemy, pair.Key.Applier);
                if (existing is not null)
                {
                    await PowerCmd.ModifyAmount(choiceContext, existing, pair.Value, pair.Key.Applier, card);
                    continue;
                }
                var clone = (PowerModel)pair.Key.ClonePreservingMutability();
                await PowerCmd.Apply(choiceContext, clone, enemy, pair.Value, pair.Key.Applier, card);
            }
        }
    }

    private static async Task CreateCard<T>(ChaosCardModel card, PileType pile, int count) where T : CardModel
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return;
        for (var i = 0; i < count; i++)
            await CardPileCmd.AddGeneratedCardToCombat(combatState.CreateCard<T>(card.Owner), pile, card.Owner);
    }

    private static bool DerivativeIsUpgraded(ChaosCardModel card, int operationIndex)
    {
        if (!card.IsUpgraded || card.Generated.Upgrade is not { } upgrade) return false;
        var operation = card.Generated.Operations[operationIndex];
        return upgrade.Effects.Any(effect => effect.OperationIndex == operationIndex
            && (effect.Kind == CardUpgradeKind.UpgradeReferencedCards
                || effect.Kind == CardUpgradeKind.UpgradeDerivative
                && DerivativeSlotCatalog.SupportsUpgrade(operation.Template, operation.DerivativeId)));
    }

    private static bool GeneratedCardsAreUpgraded(ChaosCardModel card, int operationIndex) =>
        card.IsUpgraded && card.Generated.Upgrade?.Effects.Any(effect =>
            effect.Kind == CardUpgradeKind.UpgradeGeneratedCards && effect.OperationIndex == operationIndex) == true;

    private static void UpgradeGeneratedCards(ChaosCardModel card, int operationIndex,
        IEnumerable<CardModel> generated)
    {
        if (!GeneratedCardsAreUpgraded(card, operationIndex)) return;
        foreach (var generatedCard in generated)
            if (generatedCard.IsUpgradable)
                CardCmd.Upgrade(generatedCard);
    }

    private static async Task CreateDerivatives(ChaosCardModel card, int operationIndex,
        GeneratorOperation operation, PileType pile, int count, CardPilePosition? position = null)
    {
        var owner = card.Owner;
        var combat = CaptureCombatSelection(owner);
        if (combat.State is not { } state || count <= 0 || !CanContinueCombatSelection(owner, combat)) return;
        var upgraded = DerivativeIsUpgraded(card, operationIndex);
        var recipients = MultiplayerCardOperations.Has(operation, MultiplayerCardOperations.AllPlayers)
            ? LivingPlayersIncludingOwner(card, state) : [owner];
        foreach (var recipient in recipients)
        {
            if (!CanContinueCombatSelection(owner, combat)) return;
            var cards = PrepareCombatCards(state, recipient, count,
                () => ChaosDerivativeResolver.Create(state, recipient, operation, upgraded));
            if (!CanContinueCombatSelection(owner, combat))
            {
                foreach (var prepared in cards) ChaosCardMaterializer.ReleaseUnplacedCombatCard(state, recipient, prepared);
                return;
            }
            await AddGeneratedCardsToCombat(card, cards, pile, operation, position ?? CardPilePosition.Bottom);
        }
    }

    internal static Player[] OtherLivingPlayers(Player owner, ICombatState? combat) => combat is null
        ? [] : combat.GetTeammatesOf(owner.Creature)
            .Where(creature => creature.IsAlive && creature.Player is not null && creature.Player != owner)
            .Select(creature => creature.Player!).OrderBy(player => player.NetId).ToArray();

    private static Player[] LivingPlayersIncludingOwner(ChaosCardModel card, ICombatState combat) =>
        [card.Owner, .. OtherLivingPlayers(card.Owner, combat)];

    private static CardModel[] PrepareCombatCards(ICombatState combat, Player owner, int count, Func<CardModel> create)
    {
        var cards = new CardModel[count];
        var prepared = 0;
        try
        {
            for (; prepared < count; prepared++) cards[prepared] = create();
            return cards;
        }
        catch
        {
            for (var i = 0; i < prepared; i++)
                ChaosCardMaterializer.ReleaseUnplacedCombatCard(combat, owner, cards[i]);
            throw;
        }
    }

    /// <summary>
    /// Generated-card insertion is one gameplay transaction regardless of whether the payload is a Status,
    /// derivative, Curse, Soul, or a copy of the source card. Native discard producers always preview the returned
    /// CardPileAddResult; omitting that step leaves no fly animation and can defer the discard counter refresh,
    /// which is indistinguishable from a failed effect to the player. Keep presentation and the postcondition in
    /// the same boundary so every discard producer follows the native contract and a genuine shortfall is logged
    /// with the exact route/card identity.
    /// </summary>
    private static async Task AddGeneratedCardsToCombat(
        ChaosCardModel source, CardModel[] cards, PileType destination, GeneratorOperation operation,
        CardPilePosition position = CardPilePosition.Bottom)
    {
        if (cards.Length == 0) return;

        var results = await CardPileCmd.AddGeneratedCardsToCombat(cards, destination, source.Owner, position);
        if (destination != PileType.Hand)
        {
            var successfulCount = results.Count(result => result.success);
            if (successfulCount > 0)
                CardCmd.PreviewCardPileAdd(successfulCount == results.Count
                    ? results : results.Where(result => result.success).ToArray());
        }

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        if (!CombatManager.Instance.IsOverOrEnding
            && (results.Count != cards.Length || results.Any(result => !result.success
                || destination != PileType.Hand && result.cardAdded.Pile?.Type != destination)))
        {
            Log.Error($"[AutoAnthony] Generated-card route {operation.Template}/{operation.DerivativeId ?? "default"} "
                      + $"expected {cards.Length} add(s) to "
                      + $"{destination}, received {results.Count}: "
                      + string.Join(", ", results.Select(result =>
                          $"{result.cardAdded.Id}@{result.cardAdded.Pile?.Type.ToString() ?? "no pile"}"
                          + $"/success={result.success}")));
        }
        else if (ChaosDiagnostics.VerboseRuntime)
        {
            Log.Info($"[AutoAnthony] Generated-card route {operation.Template}/{operation.DerivativeId ?? "default"} "
                     + $"created {results.Count} card(s): "
                     + string.Join(", ", results.Select(result =>
                         $"{result.cardAdded.Id}@{result.cardAdded.Pile?.Type.ToString() ?? "no pile"}")));
        }
#endif
    }

    /// <summary>
    /// Prepare all replacements before moving a source and submit them together so native hand selection can
    /// reconcile all the holders in a single transformation.
    /// </summary>
    private static Task TransformToDerivatives(ChaosCardModel card, int operationIndex,
        GeneratorOperation operation, IEnumerable<CardModel> sources, CardPreviewStyle style)
    {
        var upgraded = DerivativeIsUpgraded(card, operationIndex);
        var owner = card.Owner;
        return TransformCombatCards(owner, sources,
            combat => ChaosDerivativeResolver.Create(combat, owner, operation, upgraded), style);
    }

    private static async Task TransformCombatCards(Player owner, IEnumerable<CardModel> sources,
        Func<ICombatState, CardModel> createReplacement, CardPreviewStyle style)
    {
        var combat = CaptureCombatSelection(owner);
        if (combat.State is not { } state || !CanContinueCombatSelection(owner, combat)) return;
        bool CanTransform(CardModel source) => ReferenceEquals(source.Owner, owner)
            && source.Pile is { IsCombatPile: true } && source.IsTransformable;
        var selected = sources.Where(CanTransform).Distinct().ToArray();
        if (selected.Length == 0) return;

        var replacements = PrepareCombatCards(state, owner, selected.Length, () => createReplacement(state));
        var submitted = false;
        try
        {
            if (!CanContinueCombatSelection(owner, combat)) return;
            var transformations = new CardTransformation[selected.Length];
            for (var i = 0; i < transformations.Length; i++)
            {
                if (!CanTransform(selected[i])) return;
                transformations[i] = new CardTransformation(selected[i], replacements[i]);
            }

            // Once native hooks see a replacement, its lifetime can also be owned by the combat history.
            submitted = true;
            var results = await CardCmd.Transform(transformations, null, style);
            submitted = results.Any();
        }
        finally
        {
            if (!submitted)
                foreach (var replacement in replacements)
                    ChaosCardMaterializer.ReleaseUnplacedCombatCard(state, owner, replacement);
        }
    }

    private static async Task ExecuteDefectOperation(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state,
        GeneratorOperation operation, int amount)
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return;
        var playerCombatState = card.Owner.PlayerCombatState;
        var template = operation.Template;

        if (template.StartsWith("D:ApplyPower_", StringComparison.Ordinal))
        {
            var typeName = template["D:ApplyPower_".Length..];
            var type = typeof(FocusPower).Assembly.GetType($"MegaCrit.Sts2.Core.Models.Powers.{typeName}");
            if (type is null || !typeof(PowerModel).IsAssignableFrom(type))
                throw new InvalidOperationException($"Unknown Defect power operation: {typeName}");
            var power = ModelDb.DebugPower(type).ToMutable();
            ChaosPowerVisuals.Bind(power, card.Definition);
            var powerAmount = ExecutableOperationCount(operation, amount);
            if (powerAmount > 0)
                await PowerCmd.Apply(choiceContext, power, card.Owner.Creature, powerAmount,
                    card.Owner.Creature, card);
            return;
        }

        switch (template)
        {
            case "D:CreateZeroCostCopyInDiscard":
            {
                var copy = card.CreateClone();
                copy.EnergyCost.SetThisCombat(0);
                await AddGeneratedCardsToCombat(card, [copy], PileType.Discard, operation);
                return;
            }
            case "D:ReturnZeroCostDiscardToHand":
            {
                var candidates = PileType.Discard.GetPile(card.Owner).Cards
                    .Where(candidate => !candidate.EnergyCost.CostsX
                        && candidate.EnergyCost.GetWithModifiers(CostModifiers.All) == 0
                        && candidate.Type is CardType.Attack or CardType.Skill or CardType.Power)
                    .Take(AvailableHandSlots(card.Owner)).ToArray();
                if (candidates.Length > 0) await CardPileCmd.Add(candidates, PileType.Hand);
                return;
            }
            case "D:ChannelLightning": case "D:ChannelFrost": case "D:ChannelDark":
            case "D:ChannelPlasma": case "D:ChannelGlass": case "D:ChannelRandom":
                if (ExecutableOrbRepeatCount(amount) == 0) return;
                await ChaosOrbResolver.Channel(choiceContext, card.Owner, operation, amount); return;
            case "D:AddRandomPowerToHand":
            {
                var count = ExecutableOperationCount(operation, amount);
                if (count == 0) return;
                var powers = CurrentCharacterCards(card)
                    .Where(candidate => candidate.Type == CardType.Power);
                var generated = CardFactory.GetDistinctForCombat(card.Owner, powers, count,
                    card.Owner.RunState.Rng.CombatCardGeneration).ToArray();
                UpgradeGeneratedCards(card, operationIndex, generated);
                await CardPileCmd.AddGeneratedCardsToCombat(generated, PileType.Hand, card.Owner);
                return;
            }
            case "D:TriggerRightmostOrbPassive":
                if (playerCombatState?.OrbQueue.Orbs.FirstOrDefault() is { } rightmost)
                    for (var i = 0; i < ExecutableOrbRepeatCount(amount); i++)
                        await OrbCmd.Passive(choiceContext, rightmost, null);
                return;
            case "D:GainFocus":
                await PowerCmd.Apply<FocusPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "D:LoseFocus":
                await PowerCmd.Apply<FocusPower>(choiceContext, card.Owner.Creature, -amount, card.Owner.Creature, card);
                return;
            case "D:LoseOrbSlots": OrbCmd.RemoveSlots(card.Owner, amount); return;
            case "D:GainOrbSlots": await OrbCmd.AddSlots(card.Owner, amount); return;
            case "D:GainStrength":
                await PowerCmd.Apply<StrengthPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "D:GainDexterity":
                await PowerCmd.Apply<DexterityPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "D:NextTurnEnergy":
                await PowerCmd.Apply<EnergyNextTurnPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                return;
            case "D:IncreaseAllClaws":
                foreach (var chaos in playerCombatState?.AllCards.OfType<ChaosCardModel>()
                             .Where(candidate => candidate.Generated.Operations.Any(op => op.Template == template))
                         ?? Enumerable.Empty<ChaosCardModel>())
                    chaos.ExtraDamage += amount;
                return;
            case "D:CreateDazedInDiscard":
                await CreateDerivatives(card, operationIndex, operation, PileType.Discard,
                    ExecutableDerivativeDiscardCount(operation, amount)); return;
            case "D:CreateTwoWoundsInDiscard":
                await CreateDerivatives(card, operationIndex, operation, PileType.Discard,
                    ExecutableDerivativeDiscardCount(operation, amount)); return;
            case "D:CreateSlimeInDiscard":
                await CreateDerivatives(card, operationIndex, operation, PileType.Discard,
                    ExecutableDerivativeDiscardCount(operation, amount)); return;
            case "D:CreateBurnInDiscard":
                await CreateDerivatives(card, operationIndex, operation, PileType.Discard,
                    ExecutableDerivativeDiscardCount(operation, amount)); return;
            case "D:CreateVoidInDiscard":
                await CreateDerivatives(card, operationIndex, operation, PileType.Discard,
                    ExecutableDerivativeDiscardCount(operation, amount)); return;
            case "D:TransformStatusesToFuel":
                await TransformToDerivatives(card, operationIndex, operation,
                    PileType.Hand.GetPile(card.Owner).Cards.Where(candidate => candidate.Type == CardType.Status),
                    CardPreviewStyle.HorizontalLayout);
                return;
            case "D:DrawPerUniqueOrb":
                await CardPileCmd.Draw(choiceContext,
                    playerCombatState?.OrbQueue.Orbs.Select(orb => orb.Id).Distinct().Count() ?? 0, card.Owner);
                return;
            case "D:TriggerDarkPassives":
                for (var repeat = 0; repeat < UpgradedOperationRepeatCount(card, operationIndex); repeat++)
                    foreach (var orb in playerCombatState?.OrbQueue.Orbs
                                 .Where(candidate => ChaosOrbResolver.MatchesSource(candidate, operation)).ToList() ?? [])
                        await OrbCmd.Passive(choiceContext, orb, null);
                return;
            case "D:ExhaustAllStatuses":
                foreach (var status in playerCombatState?.AllCards
                             .Where(candidate => candidate.Type == CardType.Status).ToList() ?? [])
                {
                    if (status.Pile?.Type == PileType.Exhaust) continue;
                    await CardCmd.Exhaust(choiceContext, status);
                    state.ExhaustedByCard.Add(status);
                }
                return;
            case "D:GainTemporaryFocus":
                await ApplyBoundPower<ChaosTemporaryFocusPower>(card, choiceContext, amount);
                return;
            case "D:IncreaseThisCardBlockRun": IncreaseCardBlockForRun(card, amount); return;
            case "D:MoveDiscardCardToHand":
            {
                await MoveSelectedDiscardCardsToHand(choiceContext, card.Owner, 1);
                return;
            }
            case "D:LoseTemporaryFocus":
                await ApplyBoundPower<ChaosTemporaryFocusDownPower>(card, choiceContext, amount);
                return;
            case "D:IncreaseThisCardCost": LiveCombatSourceCard(card)?.EnergyCost.AddThisCombat(Math.Max(1, amount)); return;
            case "D:SetThisCardCostZero": LiveCombatSourceCard(card)?.EnergyCost.SetThisCombat(0); return;
            case "D:ShuffleAllUnexhaustedIntoDraw":
                foreach (var handCard in PileType.Hand.GetPile(card.Owner).Cards.ToList())
                    await CardPileCmd.Add(handCard, PileType.Draw);
                await CardPileCmd.Shuffle(choiceContext, card.Owner);
                return;
            case "D:DrawAndDiscardNonZero":
            {
                var drawn = await CardPileCmd.Draw(choiceContext, amount, card.Owner);
                var discard = drawn.Where(candidate => candidate.EnergyCost.CostsX
                    || candidate.EnergyCost.GetWithModifiers(CostModifiers.All) != 0).ToList();
                if (discard.Count > 0) await CardCmd.Discard(choiceContext, discard);
                return;
            }
            case "D:EvokeAllTwice":
            {
                var count = playerCombatState?.OrbQueue.Orbs.Count ?? 0;
                var repeats = ExecutableOrbRepeatCount(amount);
                if (repeats == 0) return;
                for (var i = 0; i < count; i++)
                {
                    for (var repeat = 0; repeat < repeats; repeat++)
                    {
                        await OrbCmd.EvokeNext(choiceContext, card.Owner,
                            dequeue: repeat == repeats - 1);
                        if (repeat != repeats - 1)
                            await Cmd.CustomScaledWait(0.15f, 0.25f);
                    }
                }
                return;
            }
            case "D:EvokeRightmostOrb":
                var evokeCount = OrbEvokeRepeatCount(operation, amount);
                if (evokeCount == 0 || playerCombatState?.OrbQueue.Orbs.Count is null or 0) return;
                for (var i = 0; i < evokeCount; i++)
                {
                    await OrbCmd.EvokeNext(choiceContext, card.Owner, dequeue: i == evokeCount - 1);
                    // Dualcast, Quadcast and Multi-Cast deliberately leave a short command gap between repeated
                    // Evokes. Without it the Orb tween and hook queue still own the first activation when the next
                    // one starts, which can collapse the remaining activations and strand the source card in Play.
                    if (i != evokeCount - 1)
                        await Cmd.CustomScaledWait(0.15f, 0.25f);
                }
                return;
            case "D:EvokeLeftmostOrb":
                evokeCount = OrbEvokeRepeatCount(operation, amount);
                if (evokeCount == 0 || playerCombatState?.OrbQueue.Orbs.Count is null or 0) return;
                // Consuming Shadow has no numeric slot: its printed action means one activation. The game's Orb
                // queue stores the visually leftmost Orb at the back, while EvokeNext addresses the rightmost one.
                for (var i = 0; i < evokeCount; i++)
                {
                    await OrbCmd.EvokeLast(choiceContext, card.Owner, dequeue: i == evokeCount - 1);
                    if (i != evokeCount - 1)
                        await Cmd.CustomScaledWait(0.15f, 0.25f);
                }
                return;
            case "D:GainTemporaryFocusPerUniqueOrb":
            {
                var unique = playerCombatState?.OrbQueue.Orbs.Select(orb => orb.Id).Distinct().Count() ?? 0;
                await ApplyBoundPower<ChaosTemporaryFocusPower>(card, choiceContext, amount * unique);
                return;
            }
            case "D:NextPowerCostsZero":
                await PowerCmd.Apply<FreePowerPower>(choiceContext, card.Owner.Creature,
                    DependencyMultiplier(card, operationIndex, state.Target, state.PriorAttackHitsOnTargetAtPlayStart),
                    card.Owner.Creature, card);
                return;
            case "D:TriggerLightningPassivesAtTarget":
                if (state.Target is not null)
                    for (var repeat = 0; repeat < UpgradedOperationRepeatCount(card, operationIndex); repeat++)
                        foreach (var orb in playerCombatState?.OrbQueue.Orbs.OfType<LightningOrb>().ToList() ?? [])
                            await OrbCmd.Passive(choiceContext, orb, state.Target);
                return;
            case "D:AutoPlayRandomAttackFromDraw":
            {
                var played = new HashSet<CardModel>();
                for (var playIndex = 0; playIndex < RandomDrawAutoplayLimit(amount); playIndex++)
                {
                    // Re-read the pile after every resolved play: autoplay can move, exhaust or shuffle cards,
                    // and the next random choice must use the resulting live draw pile.
                    var attacks = PileType.Draw.GetPile(card.Owner).Cards
                        .Where(candidate => candidate.Type == CardType.Attack
                            && !candidate.Keywords.Contains(CardKeyword.Unplayable)
                            && !played.Contains(candidate))
                        .ToList();
                    var selected = card.Owner.RunState.Rng.CombatCardSelection.NextItem(attacks);
                    if (selected is null) break;
                    played.Add(selected);
                    await CardCmd.AutoPlay(choiceContext, selected, null);
                }
                return;
            }
            case "D:ReturnEventCardToHand":
                if (ReferencedCard(operation, state) is { } cardToReturn
                    && cardToReturn.Pile?.Type != PileType.Hand)
                    await TryAddToHand(cardToReturn);
                return;
            case "D:ExhaustSelectedHandCard":
                if (operation.CardTargetSlot is { } slot && state.CardSlots.TryGetValue(slot, out var selectedCard))
                {
                    await CardCmd.Exhaust(choiceContext, selectedCard);
                    state.ExhaustedByCard.Add(selectedCard);
                }
                return;
            // Modifiers, conditions, and card hooks are evaluated elsewhere.
            case "D:RepeatPerOrb":
            case "D:ForEachOrb":
            case "D:ForEachEnemy":
            case "D:ForEachUniqueOrb":
            case "D:IfHasFrost":
            case "D:RepeatDamage":
            case "D:RepeatPerEnergySpentThisTurn":
            case "D:ForEachExhaustedStatus":
            case "D:IfCardsPlayedBelow":
            case "D:IfEnemyIntendsAttack":
            case "D:IfFatal":
            case "D:ReplayEventCard":
            case "D:CostDownWhenStatusGenerated":
                return;
            default:
                throw new InvalidOperationException($"Unimplemented Defect operation: {template}");
        }
    }

    private static async Task CreateStatus<T>(ChaosCardModel card, PileType pile, int count)
        where T : CardModel
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return;
        for (var i = 0; i < count; i++)
            await CardPileCmd.AddGeneratedCardToCombat(combatState.CreateCard<T>(card.Owner), pile, card.Owner);
    }

    private static async Task ExecuteOriginalOperation(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state, GeneratorOperation operation)
    {
        if (operation.Template == "A:ProxyAtomic_Buffer")
        {
            await ApplyGeneratedProxyPower<BufferPower>(card, operationIndex, choiceContext);
            return;
        }
        if (operation.Template == "A:ProxyAtomic_Calcify")
        {
            // The generator is allowed to vary Calcify's printed amount. Invoking the detached original card would
            // always apply its hard-coded 4 (or native upgraded 6), so apply the generated slot directly.
            var amount = Math.Max(1, card.OperationAmount(operationIndex));
            await CreatureCmd.TriggerAnim(card.Owner.Creature, "PowerUp", card.Owner.Character.PowerUpAnimDelay);
            await PowerCmd.Apply<CalcifyPower>(choiceContext, card.Owner.Creature, amount,
                card.Owner.Creature, card);
            return;
        }
        if (operation.Template == "A:ProxyAtomic_Lethality")
        {
            await ApplyGeneratedProxyPower<LethalityPower>(card, operationIndex, choiceContext);
            return;
        }
        if (operation.Template == "A:ProxyAtomic_Parry")
        {
            await ApplyGeneratedProxyPower<ParryPower>(card, operationIndex, choiceContext);
            return;
        }
        if (operation.Template == "A:ProxyAtomic_Royalties")
        {
            await ApplyGeneratedProxyPower<RoyaltiesPower>(card, operationIndex, choiceContext);
            return;
        }
        if (operation.Template == "A:ProxyAtomic_SwordSage")
        {
            await ApplyGeneratedProxyPower<SwordSagePower>(card, operationIndex, choiceContext);
            return;
        }
        if (operation.Template == "A:ProxyAtomic_VoidForm")
        {
            await ApplyGeneratedProxyPower<VoidFormPower>(card, operationIndex, choiceContext);
            PlayerCmd.EndTurn(card.Owner, canBackOut: false);
            return;
        }
        if (operation.Template == "A:VoidFormFirstCardsFree")
        {
            await ApplyGeneratedProxyPower<VoidFormPower>(card, operationIndex, choiceContext);
            return;
        }
        if (operation.Template == "CL:ProxyAtomic_Alchemize")
        {
            // This is a stateless action, not a run-scoped reward flag. Execute it directly for every actual
            // resolution instead of delegating through a detached native card, so Replay/triggered uses cannot
            // inherit proxy lifecycle state and appear to work only once in the run.
            await CreatureCmd.TriggerAnim(card.Owner.Creature, "Cast", card.Owner.Character.CastAnimDelay);
            var potion = PotionFactory.CreateRandomPotionInCombat(card.Owner,
                card.Owner.RunState.Rng.CombatPotionGeneration).ToMutable();
            await PotionCmd.TryToProcure(potion, card.Owner);
            return;
        }
        if (operation.Template == "I:ProxyAtomic_WhiteNoise")
        {
            var powers = CurrentCharacterCards(card)
                .Where(candidate => candidate.Type == CardType.Power);
            var generated = CardFactory.GetDistinctForCombat(card.Owner, powers, 1,
                card.Owner.RunState.Rng.CombatCardGeneration).ToArray();
            UpgradeGeneratedCards(card, operationIndex, generated);
            if (generated.FirstOrDefault() is { } selected)
            {
                selected.SetToFreeThisTurn();
                await CardPileCmd.AddGeneratedCardToCombat(selected, PileType.Hand, card.Owner);
            }
            return;
        }
        if (operation.Template is "CL:ProxyAtomic_Discovery" or "I:ProxyAtomic_Quasar"
            or "CL:ProxyAtomic_Splash")
        {
            var selectionCombat = CaptureCombatSelection(card.Owner);
            if (!CanContinueCombatSelection(card.Owner, selectionCombat)) return;
            IEnumerable<CardModel> pool;
            if (operation.Template == "I:ProxyAtomic_Quasar")
                pool = ModelDb.CardPool<ColorlessCardPool>().GetUnlockedCards(
                    card.Owner.UnlockState, card.Owner.RunState.CardMultiplayerConstraint);
            else if (operation.Template == "CL:ProxyAtomic_Splash")
            {
                var pools = card.Owner.UnlockState.CharacterCardPools.ToList();
                if (pools.Count > 1) pools.Remove(card.Owner.Character.CardPool);
                pool = pools.SelectMany(candidate => candidate.GetUnlockedCards(
                        card.Owner.UnlockState, card.Owner.RunState.CardMultiplayerConstraint))
                    .Where(candidate => candidate.Type == CardType.Attack);
            }
            else
                pool = CurrentCharacterCards(card);

            var candidateCount = GeneratedCardChoiceCandidateCount(card.OperationAmount(operationIndex));
            if (candidateCount == 0) return;
            var generated = CardFactory.GetDistinctForCombat(card.Owner, pool, candidateCount,
                card.Owner.RunState.Rng.CombatCardGeneration).ToList();
            if (generated.Count == 0) return;
            UpgradeGeneratedCards(card, operationIndex, generated);
            CardModel? selected;
            if (choiceContext is ThrowingPlayerChoiceContext)
            {
                // There is no suspended interactive action at some native timing points (e.g. resource spending).
                // Follow the same deterministic policy as the hand/pile selectors without reserving a network choice.
                selected = RunManager.Instance.CardSelectorStack.GetSelector(card.Owner) is { } selector
                    ? (await AwaitCombatSelection(selector.GetSelectedCards(generated, 0, 1),
                        card.Owner, selectionCombat))?.FirstOrDefault()
                    : SelectAutomatically(card.Owner, generated, new CardSelectorPrefs(
                        SelectionPrompt("SELECT_HAND_CARD"), 1)).FirstOrDefault();
            }
            // The compact picker accepts at most three cards. The native grid can show the full larger list.
            else if (generated.Count <= 3)
                selected = await AwaitCombatSelection(CardSelectCmd.FromChooseACardScreen(choiceContext,
                    generated, card.Owner, canSkip: true), card.Owner, selectionCombat);
            else
                selected = (await AwaitCombatSelection(CardSelectCmd.FromSimpleGrid(choiceContext, generated, card.Owner,
                    new CardSelectorPrefs(SelectionPrompt("DISCARD_TO_HAND"), 0, 1)
                    {
                        Cancelable = true
                    }), card.Owner, selectionCombat))?.FirstOrDefault();
            if (selected is not null && CanContinueCombatSelection(card.Owner, selectionCombat))
            {
                if (operation.Template is "CL:ProxyAtomic_Discovery" or "CL:ProxyAtomic_Splash")
                    selected.SetToFreeThisTurn();
                await CardPileCmd.AddGeneratedCardToCombat(selected, PileType.Hand, card.Owner);
            }
            return;
        }
        if (operation.Template == "CL:ProxyAtomic_Catastrophe")
        {
            var activeCombat = card.CombatState ?? card.Owner.Creature.CombatState;
            if (activeCombat is null) return;
            var count = Math.Max(1, card.OperationAmount(operationIndex));
            for (var playIndex = 0; playIndex < count; playIndex++)
            {
                var drawPile = PileType.Draw.GetPile(card.Owner).Cards.ToList();
                if (drawPile.Count == 0) break;
                var playable = drawPile.Where(candidate => !candidate.Keywords.Contains(CardKeyword.Unplayable))
                    .ToList();
                var selected = (playable.Count > 0 ? playable : drawPile)
                    .StableShuffle(card.Owner.RunState.Rng.CombatCardSelection).FirstOrDefault();
                if (selected is null) break;
                Creature? target = null;
                if (selected.TargetType == TargetType.AnyEnemy)
                    target = card.Owner.RunState.Rng.CombatTargets.NextItem(activeCombat.HittableEnemies);
                if (selected.TargetType == TargetType.AnyEnemy && target is null) break;
                await CardCmd.AutoPlay(choiceContext, selected, target);
            }
            return;
        }
        if (operation.Template == "CL:ProxyAtomic_HiddenGem")
        {
            var drawPile = PileType.Draw.GetPile(card.Owner).Cards.ToList();
            var candidates = drawPile.Where(candidate =>
                    !candidate.Keywords.Contains(CardKeyword.Unplayable)
                    && candidate.Type is not (CardType.Status or CardType.Curse)
                    && candidate.GetEnchantedReplayCount() < 1)
                .ToList();
            var ordinaryCards = candidates.Where(candidate => candidate.Type is
                CardType.Attack or CardType.Skill or CardType.Power).ToList();
            var selected = card.Owner.RunState.Rng.CombatCardSelection.NextItem(
                ordinaryCards.Count > 0 ? ordinaryCards : candidates);
            if (selected is not null)
            {
                selected.BaseReplayCount += Math.Max(1, card.OperationAmount(operationIndex));
                CardCmd.Preview(selected);
            }
            return;
        }
        // These original cards read combat-only state from `this`. A proxy created only to invoke OnPlay is
        // detached from every combat pile, so its CombatState is null. Execute the reusable effects against the
        // generated card itself instead; this also preserves its generated damage value and X-star payment.
        if (IsDirectDiscardAttackAutoplay(operation))
        {
            var activeCombat = card.CombatState ?? card.Owner.Creature.CombatState;
            if (activeCombat is null) return;
            var count = Math.Max(1, card.OperationAmount(operationIndex));
            var attacks = PileType.Discard.GetPile(card.Owner).Cards
                .Where(candidate => candidate.Type == CardType.Attack
                    && !candidate.Keywords.Contains(CardKeyword.Unplayable))
                .ToList()
                .StableShuffle(card.Owner.RunState.Rng.CombatCardSelection)
                .Take(count)
                .ToList();
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            var played = 0;
#endif
            foreach (var attack in attacks)
            {
                if (CombatManager.Instance.IsOverOrEnding) break;
                Creature? target = null;
                if (attack.TargetType == TargetType.AnyEnemy)
                    target = card.Owner.RunState.Rng.CombatTargets.NextItem(activeCombat.HittableEnemies);
                if (attack.TargetType == TargetType.AnyEnemy && target is null) break;
                await CardCmd.AutoPlay(choiceContext, attack, target);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                played++;
#endif
            }
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            ChaosDiagnostics.Trace($"[AutoAnthony] Resolved Beat Down component on slot {card.Definition.Slot}: auto-played {played}/{count} discard-pile Attack(s).");
#endif
            return;
        }
        if (operation.Template == "N:ProxyDamage_Atomic_StarX_Stardust")
        {
            var activeCombat = card.CombatState ?? card.Owner.Creature.CombatState;
            if (activeCombat is null) return;
            var baseDamage = RuntimeSpecValue(card, operationIndex, "damage",
                card.OperationAmount(operationIndex));
            var (damage, hits) = DamageAndHits(card, baseDamage, state,
                RuntimeSpecValue(card, operationIndex, "hits",
                    Math.Max(0, card.ResolveEffectStarXValue())), operationIndex);
            if (hits <= 0) return;
            if (card.Type == CardType.Power)
            {
                for (var hit = 0; hit < hits; hit++)
                {
                    var target = card.Owner.RunState.Rng.CombatTargets.NextItem(activeCombat.HittableEnemies);
                    if (target is not null)
                        await CreatureCmd.Damage(choiceContext, target, damage, ValueProp.Unpowered,
                            card.Owner.Creature, card, cardPlay);
                }
            }
            else
                await DamageCmd.Attack(damage).WithHitCount(hits).FromCard(card, cardPlay)
                    .TargetingRandomOpponents(activeCombat)
                    .WithHitFx(card.Definition.HitFx)
                    .Execute(choiceContext);
            ChaosDiagnostics.Trace($"[AutoAnthony] Resolved Stardust component on slot {card.Definition.Slot}: {damage} damage x {hits} Stars.");
            return;
        }
        if (operation.Template == "T:ProxyDamage_Atomic_EnergyX_Eradicate")
        {
            if (state.Target is null) return;
            var baseDamage = RuntimeSpecValue(card, operationIndex, "damage",
                card.OperationAmount(operationIndex));
            var (damage, hits) = DamageAndHits(card, baseDamage, state,
                RuntimeSpecValue(card, operationIndex, "hits",
                    Math.Max(0, card.ResolveEffectEnergyXValue())), operationIndex);
            if (hits <= 0) return;
            if (card.Type == CardType.Power)
            {
                for (var hit = 0; hit < hits; hit++)
                    await CreatureCmd.Damage(choiceContext, state.Target, damage, ValueProp.Unpowered,
                        card.Owner.Creature, card, cardPlay);
            }
            else
                await DamageCmd.Attack(damage).WithHitCount(hits).FromCard(card, cardPlay)
                    .Targeting(state.Target).WithHitFx(card.Definition.HitFx).Execute(choiceContext);
            return;
        }
        if (operation.Template == "T:ProxyDamage_Atomic_Poke")
        {
            if (card.Owner.Osty is not { } osty || state.Target is null) return;
            var baseDamage = card.OperationAmount(operationIndex);
            var (damage, hits) = DamageAndHits(card, baseDamage, state,
                damageOperationIndex: operationIndex);
            if (hits <= 0) return;
            await ExecuteOstyAttackHits(choiceContext, osty, card, cardPlay, damage, hits, state.Target);
            return;
        }
        if (operation.Template == "I:ProxyAtomic_Tempest")
        {
            var channels = RuntimeSpecValue(card, operationIndex, "amount",
                Math.Max(0, card.ResolveEffectEnergyXValue()));
            await ChaosOrbResolver.Channel(choiceContext, card.Owner, operation, channels);
            return;
        }
        // MultiCast's original OnPlay calls ResolveEnergyXValue() on the card instance. A generated operation is
        // invoked through a detached proxy, whose CombatState is null; the vanilla X-value hook walker then throws
        // before the proxy can evoke anything, leaving the source card's PlayCardAction incomplete. Reproduce the
        // small original loop using the X payment already captured by ChaosCardModel.OnPlay instead.
        if (operation.Template == "I:ProxyAtomic_MultiCast")
        {
            await CreatureCmd.TriggerAnim(card.Owner.Creature, "Cast", card.Owner.Character.CastAnimDelay);
            var evokeCount = RuntimeSpecValue(card, operationIndex, "amount",
                Math.Max(0, card.ResolveEffectEnergyXValue()));
            for (var i = 0; i < evokeCount; i++)
            {
                if (card.Owner.PlayerCombatState?.OrbQueue.Orbs.Count is null or 0)
                    break;
                await OrbCmd.EvokeNext(choiceContext, card.Owner, dequeue: i == evokeCount - 1);
                await Cmd.Wait(0.25f);
            }
            return;
        }
        if (operation.Template == "I:ProxyAtomic_Voltaic")
        {
            var sourceCount = CombatManager.Instance.History.Entries.OfType<OrbChanneledEntry>()
                .Count(entry => entry.Actor == card.Owner.Creature
                    && ChaosOrbResolver.MatchesSource(entry.Orb, operation));
            await ChaosOrbResolver.Channel(choiceContext, card.Owner, operation, sourceCount);
            ChaosDiagnostics.Trace($"[AutoAnthony] Resolved Voltaic component on slot {card.Definition.Slot}: channeled {sourceCount} selected Orb(s).");
            return;
        }
        // Orbit is an atomic original card, but its payment threshold is a generated numeric slot and can be
        // reduced by an upgrade. The original OrbitPower hard-codes 4, so use the composite interpreter here.
        if (operation.Template == "A:ProxyAtomic_Orbit")
        {
            var power = (ChaosCompositePower)ModelDb.Power<ChaosCompositePower>().ToMutable();
            power.ConfigureTinkered(card.Generated.Character, card.Definition.Slot, card.IsUpgraded, permanent: true,
                card.ResolvedSpecialXValue, card.ResolvedEnergyXValue, card.ResolvedStarXValue,
                card.CaptureOperationValuesForPower(), sourceTargetCombatId: null, profileId: card.RuntimeProfileId,
                sourceTinkeredDefinitionPayload: card.EffectiveDefinitionPayload,
                sourceDeckIndex: card.DeckVersion is { } deckVersion
                    ? card.Owner.Deck.Cards.ToList().FindIndex(candidate => ReferenceEquals(candidate, deckVersion))
                    : -1);
            await PowerCmd.Apply(choiceContext, power, card.Owner.Creature, 1m, card.Owner.Creature, card);
            return;
        }
        // Dredge and Transfigure normally delegate to an original card instance. Both original OnPlay methods
        // open a player-choice transaction before discovering that their source pile has no legal card. In a
        // generated multi-effect play that needless transaction can cancel the active card-play action and leave
        // the card node in Play. Interpret them directly so absence of an object is a true no-op, not a UI choice.
        if (operation.Template == "I:ProxyAtomic_Dredge")
        {
            await MoveSelectedDiscardCardsToHand(choiceContext, card.Owner,
                Math.Max(1, card.OperationAmount(operationIndex)));
            return;
        }
        if (operation.Template == "I:ProxyAtomic_Transfigure")
        {
            var selected = (await SelectFromHandIfAny(choiceContext, card.Owner,
                new CardSelectorPrefs(SelectionPrompt("SELECT_HAND_CARD"), 1), null, card)).FirstOrDefault();
            if (selected is null) return;
            if (!selected.EnergyCost.CostsX && selected.EnergyCost.GetWithModifiers(CostModifiers.None) >= 0)
                selected.EnergyCost.AddThisCombat(Math.Max(1, card.OperationAmount(operationIndex)));
            selected.BaseReplayCount++;
            return;
        }
        if (operation.Template == "I:ProxyAtomic_ForegoneConclusion")
        {
            await ApplyGeneratedProxyPower<ForegoneConclusionPower>(card, operationIndex, choiceContext,
                animation: "Cast");
            return;
        }
        var typeName = operation.Template[(operation.Template.LastIndexOf('_') + 1)..];
        // Combat transformations cannot safely run through a detached proxy card. CardModel.CombatState is derived
        // from the card's current pile, so even combatState.CreateCard(...) leaves a proxy without CombatState until
        // it is added to a pile. Execute the four atomic in-combat transform cards directly, preserving the original
        // selection source and CardCmd.Transform semantics (these replacements remain combat-only).
        if (await TryExecuteCombatTransformProxy(card, operationIndex, choiceContext, operation, typeName, state))
            return;
        var canonical = OriginalComponentCardCatalog.For(card.Generated.Character)
            .FirstOrDefault(candidate => candidate.GetType().Name == typeName)
            ?? Enum.GetValues<GeneratedCharacter>()
                .SelectMany(OriginalComponentCardCatalog.For)
                .FirstOrDefault(candidate => candidate.GetType().Name == typeName);
        if (canonical is null)
        {
            Log.Error($"[AutoAnthony] Missing original operation source {card.Generated.Character}/{typeName}.");
            return;
        }
        var owner = card.Owner;
        var origin = CaptureCombatSelection(owner);
        var runState = origin.State is null ? owner.RunState : null;
        var proxy = ChaosCardMaterializer.Create(canonical, owner, runState, origin.State);
        try
        {
            if (!IsSameProxyScope(owner, origin, runState)) return;
            if (card.IsUpgraded && card.Generated.Upgrade?.Effects.Any(effect => effect.OperationIndex == operationIndex) == true
                && proxy.IsUpgradable)
            {
                CardCmd.Upgrade(proxy);
                if (!IsSameProxyScope(owner, origin, runState)) return;
            }
            var proxyPlay = new CardPlay
            {
                Card = proxy,
                Player = cardPlay.Player,
                Target = cardPlay.Target,
                ResultPile = cardPlay.ResultPile,
                Resources = cardPlay.Resources,
                IsAutoPlay = cardPlay.IsAutoPlay,
                PlayIndex = cardPlay.PlayIndex,
                PlayCount = cardPlay.PlayCount
            };
            await NativeProxyPlay.Invoke(proxy, choiceContext, proxyPlay);
        }
        finally { FinishTemporaryCard(proxy, owner, origin.State, runState); }
    }

    private static class NativeProxyPlay
    {
        internal static readonly Func<CardModel, PlayerChoiceContext, CardPlay, Task> Invoke = HarmonyLib.AccessTools
            .DeclaredMethod(typeof(CardModel), "OnPlay", [typeof(PlayerChoiceContext), typeof(CardPlay)])
            .CreateDelegate<Func<CardModel, PlayerChoiceContext, CardPlay, Task>>();
    }

    private static bool IsSameProxyScope(Player owner, (ICombatState? State, CombatId? Id) origin, IRunState? run) =>
        origin.State is not null ? IsSameCombat(owner, origin)
            : owner.Creature.CombatState is null && ReferenceEquals(owner.RunState, run);

    private static async Task ApplyGeneratedProxyPower<T>(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, string animation = "PowerUp") where T : PowerModel
    {
        await CreatureCmd.TriggerAnim(card.Owner.Creature, animation,
            animation == "Cast" ? card.Owner.Character.CastAnimDelay : card.Owner.Character.PowerUpAnimDelay);
        await PowerCmd.Apply<T>(choiceContext, card.Owner.Creature,
            Math.Max(1, card.OperationAmount(operationIndex)), card.Owner.Creature, card);
    }

    private static async Task<bool> TryExecuteCombatTransformProxy(ChaosCardModel card, int operationIndex,
        PlayerChoiceContext choiceContext, GeneratorOperation operation, string typeName, ChaosExecutionState state)
    {
        if (typeName is not ("Begone" or "Charge" or "Guards" or "Seance")) return false;
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null) return true;

        switch (typeName)
        {
            case "Begone":
            {
                // Replacing Minion Strike with a cheaper derivative can raise Begone's structured amount above
                // its native implicit one-card count. The description, upgrade and budget all use that amount;
                // executing only FirstOrDefault made every such variant transform exactly one card.
                var count = TransformProxySelectionCount(card.OperationAmount(operationIndex));
                var selected = ResolvedCardSelection(operation, state)?.ToList() ?? (await SelectFromHandIfAny(choiceContext, card.Owner,
                    new CardSelectorPrefs(CardSelectorPrefs.TransformSelectionPrompt, count),
                    candidate => candidate.IsTransformable, card)).ToList();
                await TransformToDerivatives(card, operationIndex, operation, selected,
                    TransformPreviewStyle(choiceContext));
                return true;
            }
            case "Charge":
            {
                var count = Math.Max(1, card.OperationAmount(operationIndex));
                var selected = (await SelectFromCombatPileIfAny(choiceContext, PileType.Draw.GetPile(card.Owner),
                    card.Owner, new CardSelectorPrefs(CardSelectorPrefs.TransformSelectionPrompt, count),
                    candidate => candidate.IsTransformable)).ToList();
                await TransformToDerivatives(card, operationIndex, operation, selected,
                    TransformPreviewStyle(choiceContext));
                return true;
            }
            case "Guards":
            {
                var selected = ResolvedCardSelection(operation, state)?.ToList() ?? (await SelectFromHandIfAny(choiceContext, card.Owner,
                    new CardSelectorPrefs(CardSelectorPrefs.TransformSelectionPrompt, 0, int.MaxValue),
                    candidate => candidate.IsTransformable, card)).ToList();
                await TransformToDerivatives(card, operationIndex, operation, selected,
                    TransformPreviewStyle(choiceContext));
                return true;
            }
            case "Seance":
            {
                var count = Math.Max(1, card.OperationAmount(operationIndex));
                var selected = (await SelectFromCombatPileIfAny(choiceContext, PileType.Draw.GetPile(card.Owner),
                    card.Owner, new CardSelectorPrefs(CardSelectorPrefs.TransformSelectionPrompt, count),
                    candidate => candidate.IsTransformable)).ToList();
                await TransformToDerivatives(card, operationIndex, operation, selected,
                    TransformPreviewStyle(choiceContext));
                return true;
            }
        }
        return false;
    }

    private static CardModel? SelectedCard(GeneratorOperation operation, ChaosExecutionState state) =>
        operation.CardTargetSlot is { } slot && state.CardSlots.TryGetValue(slot, out var selected) ? selected : null;

    /// <summary>
    /// Resolves one card supplied either by an explicit selector or by the event/iteration that owns a linked
    /// payoff. The ordering is intentional: an explicit named slot is the most precise source, a for-each item is
    /// more specific than the outer event, and the outer event is the general fallback.
    /// </summary>
    private static CardModel? ReferencedCard(GeneratorOperation operation, ChaosExecutionState state) =>
        SelectedCard(operation, state) ?? state.LastMovedCard ?? state.IterationCard ?? state.EventCard;

    private static IReadOnlyList<CardModel> SelectedCards(GeneratorOperation operation, ChaosExecutionState state)
    {
        if (operation.CardTargetSlot is not { } slot) return [];
        if (state.CardSelections.TryGetValue(slot, out var selected)) return selected;
        return state.CardSlots.TryGetValue(slot, out var card) ? [card] : [];
    }

    internal static IReadOnlyList<CardModel>? ResolvedCardSelection(
        GeneratorOperation operation, ChaosExecutionState state) =>
        operation.CardTargetSlot is { } slot
        && state.CardSelections.TryGetValue(slot, out var selected)
            ? selected
            : null;

    internal static int HandExhaustSelectionCount(int printedAmount, int availableCards) =>
        Math.Min(Math.Max(1, printedAmount), Math.Max(0, availableCards));

    internal static bool RequiresOriginalOperationRoute(string template) =>
        template.Contains(":Proxy", StringComparison.Ordinal)
        || GeneratedValueProxyTemplates.Contains(template);

    private static async Task Exhaust(ChaosCardModel card, GeneratorOperation operation,
        OperationRuntimeSpec spec, int amount,
        PlayerChoiceContext choiceContext, ChaosExecutionState state)
    {
        var hand = PileType.Hand.GetPile(card.Owner).Cards.ToList();
        IEnumerable<CardModel> targets;
        if (spec.Variant == "all")
            targets = spec.CardFilter == "non_attack"
                ? hand.Where(candidate => candidate.Type != CardType.Attack)
                : hand;
        else if (spec.Variant == "referenced" && ReferencedCard(operation, state) is { } referencedCard)
            targets = [referencedCard];
        else if (spec.Variant == "random")
        {
            var pool = spec.CardFilter == "attack"
                ? hand.Where(candidate => candidate.Type == CardType.Attack).ToList()
                : hand;
            var count = HandExhaustSelectionCount(amount, pool.Count);
            var selected = new List<CardModel>(count);
            while (selected.Count < count)
            {
                var randomCard = card.Owner.RunState.Rng.CombatCardSelection.NextItem(pool);
                if (randomCard is null) break;
                selected.Add(randomCard);
                pool.Remove(randomCard);
            }
            targets = selected;
        }
        else if (spec.Variant == "selected"
                 && ResolvedCardSelection(operation, state) is { } resolvedSelection)
        {
            // ResolveCardSelectionForOperation already presented this named-slot choice. Reuse those exact card
            // models; prompting again made the first choice visual-only and Exhausted only the second choice.
            var count = HandExhaustSelectionCount(amount, resolvedSelection.Count);
            targets = resolvedSelection.Take(count);
        }
        else
        {
            var count = HandExhaustSelectionCount(amount, hand.Count);
            targets = count == 0
                ? []
                : await SelectFromHandIfAny(choiceContext, card.Owner,
                    new CardSelectorPrefs(CardSelectorPrefs.ExhaustSelectionPrompt, count), null, card);
        }
        foreach (var target in targets.ToList())
        {
            await CardCmd.Exhaust(choiceContext, target);
            state.ExhaustedByCard.Add(target);
        }
    }

    private static async Task Discard(ChaosCardModel card, int count, PlayerChoiceContext choiceContext, ChaosExecutionState state)
    {
        var hand = PileType.Hand.GetPile(card.Owner).Cards.ToList();
        var targets = count >= hand.Count
            ? hand
            : (await SelectFromHandForDiscardIfAny(choiceContext, card.Owner,
                new CardSelectorPrefs(CardSelectorPrefs.DiscardSelectionPrompt, count), null, card)).ToList();
        if (targets.Count == 0) return;
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        if (ChaosDiagnostics.VerboseRuntime)
            await ChaosRuntimeDiagnostics.ObserveNestedCommand(
                CardCmd.Discard(choiceContext, targets),
                $"discard source={card.Id}, cards=[{string.Join(",", targets.Select(target => target.Id))}]");
        else
#endif
        await CardCmd.Discard(choiceContext, targets);
        state.DiscardedByCard.AddRange(targets);
    }

    private static async Task CreateCard(ChaosCardModel card, int operationIndex, GeneratorOperation operation,
        OperationRuntimeSpec spec, int amount, ChaosExecutionState state)
    {
        var count = ExecutableOperationCount(operation, amount);
        if (count == 0) return;
        IEnumerable<CardModel> created = [];
        if (spec.Opcode == "create_copy" && spec.Variant == "this_card")
            created = Enumerable.Range(0, count).Select(_ => card.CreateClone());
        else if (spec.Opcode == "create_copy" && spec.Variant is ("referenced_card" or "referenced_attack")
                 && ReferencedCard(operation, state) is { } referencedCard)
            created = Enumerable.Range(0, count).Select(_ => referencedCard.CreateClone());
        else if (spec.Opcode == "create_card" && spec.Variant == "current_character_random")
            created = CardFactory.GetDistinctForCombat(card.Owner,
                CurrentCharacterCards(card), count,
                card.Owner.RunState.Rng.CombatCardGeneration);
        var materialized = created.ToArray();
        UpgradeGeneratedCards(card, operationIndex, materialized);
        await AddGeneratedCardsToCombat(card, materialized,
            spec.DestinationZone == "discard" ? PileType.Discard : PileType.Hand, operation);
    }

    internal static bool IsCurrentCharacterRandomCardGeneration(GeneratorOperation operation) =>
        CardEffectRules.IsRandomCurrentCharacterCardToHand(operation);

    private static async Task MoveCard(ChaosCardModel card, GeneratorOperation operation,
        OperationRuntimeSpec spec, PlayerChoiceContext choiceContext, ChaosExecutionState state)
    {
        var discard = PileType.Discard.GetPile(card.Owner);
        if (spec.Variant == "random" && spec.CardFilter == "attack")
        {
            if (AvailableHandSlots(card.Owner) == 0) return;
            var attacks = discard.Cards.Where(candidate => candidate.Type == CardType.Attack).ToList();
            if (attacks.Count > 0)
            {
                var moved = card.Owner.RunState.Rng.CombatCardSelection.NextItem(attacks);
                if (moved is not null)
                {
                    if (!await TryAddToHand(moved)) return;
                    state.CardSlots[operation.CardTargetSlot ?? "movedCard"] = moved;
                    state.LastMovedCard = moved;
                }
            }
            return;
        }
        var selected = (await SelectFromCombatPileIfAny(choiceContext, discard, card.Owner,
            new CardSelectorPrefs(SelectionPrompt("DISCARD_TO_DRAW_PILE"), 1))).FirstOrDefault();
        if (selected is not null) await CardPileCmd.Add(selected, PileType.Draw, CardPilePosition.Top);
    }

    internal static int AvailableHandSlots(Player player) =>
        Math.Max(0, CardPile.MaxCardsInHand - PileType.Hand.GetPile(player).Cards.Count);

    internal static async Task<bool> TryAddToHand(CardModel card)
    {
        // Return effects can have both a current structured trigger and an old-save lifecycle fallback. Treat an
        // already completed move as success instead of adding the same model to Hand twice.
        if (card.Pile?.Type == PileType.Hand) return true;
        if (AvailableHandSlots(card.Owner) == 0) return false;
        await CardPileCmd.Add(card, PileType.Hand);
        return card.Pile?.Type == PileType.Hand;
    }

    /// <summary>
    /// Composite Powers reconstruct their source from saved values after the original play has completed. That
    /// detached model is valid for calculations, but moving or auto-playing it creates an extra combat card. Resolve
    /// the exact live clone through the applying instance or a recorded DeckVersion. Full definition equality
    /// alone is not an identity: another copy must never inherit a removed/unknown source's mutations.
    /// </summary>
    private static ChaosCardModel? LiveCombatSourceCard(ChaosCardModel source)
    {
        if (TriggerPowers.TryGetValue(source, out var power) && power.SourceCombatCard is { } exactSource)
            // A known original that has left the combat must not fall back to a different same-name copy.
            return ReferenceEquals(exactSource.Owner, source.Owner) && !exactSource.HasBeenRemovedFromState
                ? exactSource : null;
        if (source.Pile?.IsCombatPile == true) return source;
        if (source.DeckVersion is not { } deckVersion || source.Owner.PlayerCombatState is not { } combat)
            return null;
        ChaosCardModel? exact = null;
        foreach (var candidate in combat.AllCards)
        {
            if (candidate is not ChaosCardModel generated || !ReferenceEquals(generated.DeckVersion, deckVersion)
                || generated.Pile?.IsCombatPile != true) continue;
            if (exact is not null) return null;
            exact = generated;
        }
        return exact;
    }

    private static async Task<IReadOnlyList<CardModel>> MoveSelectedDiscardCardsToHand(
        PlayerChoiceContext choiceContext, Player player, int requestedCount)
    {
        var discard = PileType.Discard.GetPile(player);
        var count = Math.Min(Math.Max(0, requestedCount),
            Math.Min(discard.Cards.Count, AvailableHandSlots(player)));
        if (count == 0) return Array.Empty<CardModel>();

        var selected = (await SelectFromCombatPileIfAny(choiceContext, discard, player,
            new CardSelectorPrefs(SelectionPrompt("DISCARD_TO_HAND"), count))).ToArray();
        // A multiplayer choice may resolve after another effect has changed the hand. Recheck the live capacity so
        // CardPileCmd never redirects a selected discard card back into its source pile.
        var movable = selected.Take(AvailableHandSlots(player)).ToArray();
        if (movable.Length > 0) await CardPileCmd.Add(movable, PileType.Hand);
        return movable;
    }

    private static async Task ExecuteIndependent(ChaosCardModel card, int operationIndex,
        GeneratorOperation operation, int amount,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state)
    {
        if (operation.Template == "A:rulePoisonExtraTriggers")
            await ApplyBoundPower<AccelerantPower>(card, choiceContext, amount);
        else if (operation.Template == "A:ruleShivBonusDamage")
            await ApplyBoundPower<AccuracyPower>(card, choiceContext, amount);
        else if (operation.Template == "A:ruleUnblockedAttackPoison")
            await ApplyBoundPower<EnvenomPower>(card, choiceContext, amount);
        else if (operation.Template == "A:ruleShivsHitAll")
            await ApplyBoundPower<FanOfKnivesPower>(card, choiceContext, 1m);
        else if (operation.Template == "A:rulePlayedSkillsGainSly")
            await ApplyBoundPower<MasterPlannerPower>(card, choiceContext, 1m);
        else if (operation.Template == "A:ruleShivsRetainAndFirstBonus")
            await ApplyBoundPower<PhantomBladesPower>(card, choiceContext, amount);
        // Tracking-style percentage rules live in ChaosCompositePower. Applying the native TrackingPower here
        // exposes its raw percentage as a Counter amount (visually resembling "50x") and separates it from the
        // generated card's own Power description.
        else if (operation.Template == "A:ruleWeakEnemiesTakeMoreAttackDamage") { }
        // The composite Power owns the complete-hand retention rule so its behavior cannot drift with
        // WellLaidPlansPower across game versions.
        else if (operation.Template == "A:ruleRetainHand") { }
        else if (operation.Template == "I:FreeHandThisTurn")
        {
            foreach (var handCard in PileType.Hand.GetPile(card.Owner).Cards)
                if (!handCard.EnergyCost.CostsX) handCard.SetToFreeThisTurn();
        }
        else if (operation.Template == "I:ReplayNextSkills")
            await PowerCmd.Apply<BurstPower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
        else if (operation.Template == "I:DiscardHandDrawSame")
        {
            var discarded = PileType.Hand.GetPile(card.Owner).Cards.ToList();
            await CardCmd.Discard(choiceContext, discarded);
            state.DiscardedByCard.AddRange(discarded);
            await CardPileCmd.Draw(choiceContext, discarded.Count, card.Owner);
        }
        else if (operation.Template == "I:DrawAndBlockIfSkill")
        {
            var drawCount = RuntimeSpecValue(card, operationIndex, "draw", 0);
            var drawn = await CardPileCmd.Draw(choiceContext, drawCount, card.Owner);
            if (DrewAnySkill(drawn))
            {
                var blockProps = BlockPropsForCardEffect(card.Type, state.IsTriggered);
                await CreatureCmd.GainBlock(card.Owner.Creature, amount,
                    blockProps, state.IsTriggered ? null : cardPlay);
            }
        }
        else if (operation.Template == "I:DrawWithRetain")
        {
            foreach (var drawn in await CardPileCmd.Draw(choiceContext, amount, card.Owner))
                CardCmd.ApplySingleTurnRetain(drawn);
        }
        else if (operation.Template == "I:GrantSlyToHandSkillThisTurn")
        {
            var selected = (await SelectFromHandIfAny(choiceContext, card.Owner,
                new CardSelectorPrefs(SelectionPrompt("SELECT_HAND_SKILL"), 1),
                candidate => candidate.Type == CardType.Skill && !candidate.IsSlyThisTurn, card,
                restoreAfterSelection: true)).FirstOrDefault();
            if (selected is not null) CardCmd.ApplySingleTurnSly(selected);
        }
        else if (operation.Template == "I:PlayExhaustedShivsAtTarget")
        {
            if (state.Target is null) return;
            var first = true;
            foreach (var shiv in PileType.Exhaust.GetPile(card.Owner).Cards
                         .Where(candidate => ChaosDerivativeResolver.Matches(candidate, operation)).ToList())
            {
                if (DerivativeIsUpgraded(card, operationIndex) && shiv.IsUpgradable) CardCmd.Upgrade(shiv);
                await CardCmd.AutoPlay(choiceContext, shiv, state.Target, AutoPlayType.Default, false, !first);
                first = false;
            }
        }
        else if (operation.Template == "I:CopySelectedCardNextTurn")
        {
            var selected = (await SelectFromHandIfAny(choiceContext, card.Owner,
                new CardSelectorPrefs(SelectionPrompt("SELECT_HAND_CARD"), 1), null, card)).FirstOrDefault();
            if (selected is not null)
            {
                var nightmare = await PowerCmd.Apply<NightmarePower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
                nightmare?.SetSelectedCard(selected);
            }
        }
        else if (operation.Template == "I:TriggerPoisonNow")
        {
            foreach (var enemy in (card.CombatState ?? card.Owner.Creature.CombatState)!.HittableEnemies)
                if (enemy.GetPower<PoisonPower>() is { } poison) await poison.Trigger();
        }
        else if (operation.Template == "I:NextSkillCostsZero")
            await PowerCmd.Apply<FreeSkillPower>(choiceContext, card.Owner.Creature,
                DependencyMultiplier(card, operationIndex, state.Target, state.PriorAttackHitsOnTargetAtPlayStart),
                card.Owner.Creature, card);
        else if (operation.Template == "I:DoubleAttackDamageNextTurn")
            await PowerCmd.Apply<ShadowStepPower>(choiceContext, card.Owner.Creature, 1m, card.Owner.Creature, card);
        else if (operation.Template == "I:DoubleBlockThisTurn")
            await PowerCmd.Apply<ShadowmeldPower>(choiceContext, card.Owner.Creature, 1m, card.Owner.Creature, card);
        else if (operation.Template == "I:AddCardReward")
        {
            if ((card.CombatState ?? card.Owner.Creature.CombatState)?.RunState.CurrentRoom is CombatRoom room)
            {
                room.AddExtraReward(card.Owner, new CardReward(CardCreationOptions.ForRoom(card.Owner, room.RoomType), 3, card.Owner));
                // Match The Hunt's native success indicator. The Power is visual only; the reward itself remains in
                // CombatRoom.ExtraRewards and is serialized/offered through the base-game reward flow.
                await PowerCmd.Apply<TheHuntPower>(choiceContext, card.Owner.Creature, 1m,
                    card.Owner.Creature, card);
                ChaosDiagnostics.Trace($"[AutoAnthony] Registered a Fatal card reward for player {card.Owner.NetId}.");
            }
        }
        else if (operation.Template == "I:ReduceThisCardCostCombat")
            // Delayed triggers run through a detached calculation proxy. Mutate the actual combat card,
            // just like return-to-hand / auto-play effects, without changing its permanent deck version.
            LiveCombatSourceCard(card)?.EnergyCost.AddThisCombat(-amount);
        else if (operation.Template == "I:PlayThisCard")
        {
            if (LiveCombatSourceCard(card) is { } replay) await CardCmd.AutoPlay(choiceContext, replay, null);
        }
        else if (operation.Template == "I:Upgrade")
        {
            var upgradesAll = card.IsUpgraded && card.Generated.Upgrade?.Effects.Any(effect =>
                effect.Kind == CardUpgradeKind.SelectAllCards
                && effect.OperationIndex == operationIndex) == true;
            if (upgradesAll)
            {
                foreach (var selected in PileType.Hand.GetPile(card.Owner).Cards
                             .Where(candidate => candidate.IsUpgradable).ToArray())
                    UpgradeExistingCombatCard(selected, operation.Template);
            }
            else
            {
                var selected = await SelectFromHandForUpgradeIfAny(choiceContext, card.Owner, card);
                if (selected is not null) UpgradeExistingCombatCard(selected, operation.Template);
            }
        }
        else if (operation.Template == "I:UpgradeThatCard"
                 && ReferencedCard(operation, state) is { IsUpgradable: true } referenced)
            UpgradeExistingCombatCard(referenced, operation.Template);
        else if (operation.Template == "I:PlayTopCardAndExhaust")
            await AutoPlayFromDrawPileSequentially(choiceContext, card.Owner, 1, CardPilePosition.Top, forceExhaust: true);
        else if (operation.Template == "I:PlayTopXCards")
            await AutoPlayFromDrawPileSequentially(choiceContext, card.Owner,
                RuntimeSpecValue(card, operationIndex, "amount", card.ResolveEffectEnergyXValue()),
                CardPilePosition.Top, forceExhaust: false);
        else if (operation.Template == "I:Create")
        {
            var count = ExecutableOperationCount(operation, amount);
            if (count == 0) return;
            var attackPool = CurrentCharacterCards(card)
                .Where(candidate => candidate.Type == CardType.Attack).ToArray();
            ChaosDiagnostics.Trace($"[AutoAnthony] Random Attack pool contains {attackPool.Length} card(s) before combat-generation filtering.");
            var created = CardFactory.GetDistinctForCombat(card.Owner, attackPool, count,
                card.Owner.RunState.Rng.CombatCardGeneration).ToArray();
            if (created.Length > 0)
            {
                UpgradeGeneratedCards(card, operationIndex, created);
                foreach (var generated in created) generated.SetToFreeThisTurn();
                await CardPileCmd.AddGeneratedCardsToCombat(created, PileType.Hand, card.Owner);
                ChaosDiagnostics.Trace("[AutoAnthony] Generated free Attack(s) in hand: "
                             + string.Join(", ", created.Select(generated => generated.Id)));
            }
            else Log.Warn("[AutoAnthony] Could not find a combat-generatable Attack for the random Attack trigger.");
        }
        else if (operation.Template == "I:AutoPlayRandomAttackFromHand")
        {
            var played = new HashSet<CardModel>();
            for (var playIndex = 0; playIndex < RandomHandAutoplayLimit(amount); playIndex++)
            {
                if (CombatManager.Instance.IsOverOrEnding) break;
                // Re-read the live hand after each autoplay. The played Attack can move cards between piles,
                // transform cards or end combat, so a single precomputed selection is not valid for later plays.
                var attacks = PileType.Hand.GetPile(card.Owner).Cards
                    .Where(candidate => candidate.Type == CardType.Attack
                        && !candidate.Keywords.Contains(CardKeyword.Unplayable)
                        && !played.Contains(candidate))
                    .ToList();
                var selectedAttack = card.Owner.RunState.Rng.Shuffle.NextItem(attacks);
                if (selectedAttack is null) break;
                played.Add(selectedAttack);
                await CardCmd.AutoPlay(choiceContext, selectedAttack, null);
            }
        }
        else if (operation.Template == "I:PlayAtRandomEnemy")
        {
            var selectedCard = state.EventCard ?? state.IterationCard ?? state.CardSlots.Values.FirstOrDefault();
            if (selectedCard is not null) await CardCmd.AutoPlay(choiceContext, selectedCard, null);
        }
        else if (operation.Template == "I:ExhaustRandomAttack")
        {
            var attacks = PileType.Hand.GetPile(card.Owner).Cards
                .Where(candidate => candidate.Type == CardType.Attack).ToList();
            var exhaustedAttack = EffectiveRuntimeSpec(card, operationIndex).Variant == "i_exhaustselectedattack"
                ? (await SelectFromHandIfAny(choiceContext, card.Owner,
                    new CardSelectorPrefs(CardSelectorPrefs.ExhaustSelectionPrompt, 1),
                    candidate => candidate.Type == CardType.Attack, card)).FirstOrDefault()
                : card.Owner.RunState.Rng.CombatCardSelection.NextItem(attacks);
            if (exhaustedAttack is not null)
            {
                state.LastExhaustedAttackDamage = decimal.ToInt32(CurrentDamage(exhaustedAttack));
                await CardCmd.Exhaust(choiceContext, exhaustedAttack);
                state.ExhaustedByCard.Add(exhaustedAttack);
            }
        }
        else if (operation.Template == "I:AddExhaustedAttackDamage")
        {
            if (LiveCombatSourceCard(card) is { } live) live.ExtraDamage += state.LastExhaustedAttackDamage;
        }
        else if (operation.Template == "I:IncreaseDamageThisCombat")
        {
            if (LiveCombatSourceCard(card) is { } live) live.ExtraDamage += amount;
        }
        else if (operation.Template == "I:Transform")
        {
            var attacks = PileType.Hand.GetPile(card.Owner).Cards
                .Where(candidate => candidate.Type == CardType.Attack && candidate.IsTransformable).ToList();
            await TransformToDerivatives(card, operationIndex, operation, attacks, CardPreviewStyle.HorizontalLayout);
        }
        else if (operation.Template == "I:PreventDrawThisTurn") await PowerCmd.Apply<NoDrawPower>(choiceContext, card.Owner.Creature, 1, card.Owner.Creature, card);
        else if (operation.Template == "I:GainTemporaryStrength") await PowerCmd.Apply<SetupStrikePower>(choiceContext, card.Owner.Creature, amount, card.Owner.Creature, card);
        else if (operation.Template == "I:GainMaxHp") await CreatureCmd.GainMaxHp(card.Owner.Creature, amount);
        else if (operation.Template == "I:DrawUntilNonAttack")
        {
            CardModel? drawn;
            do { drawn = await CardPileCmd.Draw(choiceContext, card.Owner); } while (drawn is not null && drawn.Type == CardType.Attack);
        }
        else if (operation.Template == "I:ApplyToAllEnemies") await PowerCmd.Apply<VulnerablePower>(choiceContext, card.Owner.Creature.CombatState!.HittableEnemies, amount, card.Owner.Creature, card);
    }

    private static async Task ApplyBoundPower<T>(ChaosCardModel card, PlayerChoiceContext choiceContext, decimal amount)
        where T : PowerModel
    {
        var power = (T)ModelDb.Power<T>().ToMutable();
        ChaosPowerVisuals.Bind(power, card.Definition);
        await PowerCmd.Apply(choiceContext, power, card.Owner.Creature, amount, card.Owner.Creature, card);
    }

    private static async Task<IReadOnlyList<DamageResult>> ExecuteOstyAttackHits(
        PlayerChoiceContext choiceContext, Creature osty, ChaosCardModel card, CardPlay cardPlay,
        decimal damage, int hits, Creature? target, ICombatState? combatState = null)
    {
        var results = new List<DamageResult>();
        for (var hit = 0; hit < Math.Max(0, hits); hit++)
        {
            if (card.Type == CardType.Power)
            {
                // A Power instructing Osty to deal damage follows the same unpowered contract as Inferno. Keep
                // Osty as the dealer for ownership/history while avoiding Attack hooks and Vigor consumption.
                if (target is not null)
                    results.AddRange(await CreatureCmd.Damage(choiceContext, target, damage,
                        ValueProp.Unpowered, osty, card, cardPlay));
                else
                    results.AddRange(await CreatureCmd.Damage(choiceContext,
                        (combatState ?? card.CombatState ?? card.Owner.Creature.CombatState
                         ?? throw new InvalidOperationException("Osty area Power damage has no combat state."))
                        .HittableEnemies, damage, ValueProp.Unpowered, osty, card, cardPlay));
                continue;
            }
            // Osty attacks are discrete attacks in the native character kit. Executing one command with an
            // aggregate HitCount makes several generated repeat/dependency paths resolve only the first Osty
            // attack (and prevents per-attack hooks such as Reaper Form from seeing the rest). Keep the printed
            // per-hit value while issuing the actual number of Osty attacks.
            var command = target is not null
                ? await DamageCmd.Attack(damage).FromOsty(osty, card, cardPlay)
                    .Targeting(target).WithHitFx(card.Definition.HitFx).Execute(choiceContext)
                : await DamageCmd.Attack(damage).FromOsty(osty, card, cardPlay)
                    .TargetingAllOpponents(combatState
                        ?? card.CombatState
                        ?? card.Owner.Creature.CombatState
                        ?? throw new InvalidOperationException("Osty area attack has no combat state."))
                    .WithHitFx(card.Definition.HitFx).Execute(choiceContext);
            results.AddRange(command.Results.SelectMany(result => result));
        }
        return results;
    }

    internal static (decimal Damage, int Hits) DamageAndHits(ChaosCardModel card, decimal baseDamage,
        ChaosExecutionState state, int baseHits = 1, int damageOperationIndex = -1)
    {
        decimal damage = baseDamage + card.ExtraDamage + card.OperationDamageBonus(damageOperationIndex);
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        var playerCombatState = card.Owner.PlayerCombatState;
        var hasDynamicHitTotal = false;
        var dynamicHitTotal = 0;
        var additionalHits = 0;
        if (damageOperationIndex >= 0 && IsRepeatedDependencyDamagePayoff(card, damageOperationIndex))
            baseHits *= DependencyMultiplier(card, damageOperationIndex, state.Target,
                state.PriorAttackHitsOnTargetAtPlayStart);
        for (var index = 0; index < card.Generated.Operations.Count; index++)
        {
            var modifier = card.Generated.Operations[index];
            if (modifier.Scope != OperationScope.Modifier) continue;
            if (!DamageModifierSharesResolution(card.Generated.Operations, index, damageOperationIndex)) continue;
            if (!ModifierConditionMatches(card, modifier, state)) continue;
            var modifierAmount = card.OperationAmount(index);
            var dependencyRepeats = ModifierDependencyMultiplier(card, index, state);
            // All generated modifiers carry a structured contract. Resolve extra hits by semantic opcode/flag
            // rather than by the character-specific template name so conditional D:/R:/M: variants all produce
            // independent attack hits through the same execution path.
            var modifierSpec = EffectiveRuntimeSpec(card, index);
            if (modifier.Template == "F:ExtraHitsPerMelody")
                additionalHits += modifierAmount * MelodyCmd.MelodyCount(card.Owner) * dependencyRepeats;
            else if (modifier.Template == "F:DoubleAgainstImpaled")
            {
                if (state.Target is not null && ArrowCmd.CreatureIsImpaledByArrow(state.Target)) damage *= 2;
            }
            else if (modifier.Template is "F:DamagePerMelodyCard" or "F:DamagePerChoKiCard")
            {
                var mask = FoolMelodySubset.Mask(modifier);
                damage += modifierAmount * (playerCombatState?.AllCards.Count(candidate =>
                    ChaosFoolMelodies.Matches(candidate, mask)) ?? 0) * dependencyRepeats;
            }
            else if (modifier.Template == "F:DamagePerSadnessCreated")
                damage += modifierAmount * CombatManager.Instance.History.Entries.OfType<CardGeneratedEntry>()
                    .Count(entry => entry.Actor == card.Owner.Creature && entry.Card is Sadness) * dependencyRepeats;
            else if (CardEffectRules.IsCurrentBlockDamageModifier(modifier))
            {
                // M:value replaces only its own hidden T:D anchor. Older builds applied it to every damage line,
                // making unrelated printed damage disappear whenever the same card also dealt current-Block damage.
                if (damageOperationIndex >= 0
                    && CardEffectRules.CurrentBlockDamageAnchorIndex(card.Generated.Operations, index)
                        == damageOperationIndex)
                    damage = card.Owner.Creature.Block;
            }
            else if (modifier.Template == "M:DamagePerExhaustCard"
                     || modifierSpec?.Variant == "exhaust_pile_scaled")
                damage += modifierAmount * PileType.Exhaust.GetPile(card.Owner).Cards.Count * dependencyRepeats;
            else if (modifierSpec?.Variant == "vulnerable_scaled")
                damage += modifierAmount * (state.Target?.GetPower<VulnerablePower>()?.Amount ?? 0)
                    * dependencyRepeats;
            else if (modifierSpec?.Variant == "strike_count_scaled")
                damage += modifierAmount * (card.Owner.PlayerCombatState?.AllCards.Count(candidate =>
                    candidate.Tags.Contains(MegaCrit.Sts2.Core.Entities.Cards.CardTag.Strike)) ?? 0)
                    * dependencyRepeats;
            else if (modifier.Template == "M:RepeatPerAttackThisTurn")
            {
                hasDynamicHitTotal = true;
                dynamicHitTotal += (combatState is null ? 0 : CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                    entry.CardPlay.Player == card.Owner && entry.CardPlay.Card.Type == CardType.Attack
                    && entry.HappenedThisTurn(combatState))) * dependencyRepeats;
            }
            else if (modifier.Template == "M:RepeatPerSkillInHand")
            {
                hasDynamicHitTotal = true;
                dynamicHitTotal += PileType.Hand.GetPile(card.Owner).Cards.Count(candidate => candidate.Type == CardType.Skill)
                    * dependencyRepeats;
            }
            else if (modifier.Template == "M:DamagePerDiscardThisTurn")
                damage += modifierAmount * (combatState is null ? 0 : CombatManager.Instance.History.Entries
                    .OfType<CardDiscardedEntry>().Count(entry => entry.Actor == card.Owner.Creature
                        && entry.HappenedThisTurn(combatState))) * dependencyRepeats;
            else if (modifier.Template == "M:DamagePerCardDrawnCombat")
                damage += modifierAmount * CombatManager.Instance.History.Entries.OfType<CardDrawnEntry>()
                    .Count(entry => entry.Actor == card.Owner.Creature) * dependencyRepeats;
            else if (modifier.Template == "M:DamageMinusPerCardInHand")
            {
                var handCount = PileType.Hand.GetPile(card.Owner).Cards.Count;
                if (card.Pile?.Type == PileType.Hand) handCount--;
                damage = Math.Max(0, damage - modifierAmount * handCount);
            }
            else if (modifier.Template == "D:RepeatPerOrb")
            {
                hasDynamicHitTotal = true;
                dynamicHitTotal += DynamicRepeatCount(card, index,
                    playerCombatState?.OrbQueue.Orbs.Count ?? 0, dependencyRepeats);
            }
            else if (modifierSpec?.Variant == "hp_loss_scaled")
            {
                // Tear Asunder-style scaling is dynamic: the printed value is the number of extra hits per
                // HP-loss event, not a flat number of extra hits. Keep this branch ahead of the generic flat-hit
                // route so migrated/native-reference specs carrying an obsolete static-hit flag remain correct.
                additionalHits += HpLossScaledAdditionalHits(
                    modifierAmount, HpLossCount(card), dependencyRepeats);
            }
            else if (IsFlatExtraHitModifier(modifierSpec))
                additionalHits += Math.Max(1, modifierAmount) * dependencyRepeats;
            else if (modifier.Template == "D:RepeatPerEnergySpentThisTurn"
                     && modifier.Scope == OperationScope.Modifier)
            {
                hasDynamicHitTotal = true;
                var spent = CombatManager.Instance.History.Entries.OfType<EnergySpentEntry>()
                    .Where(entry => combatState is not null && entry.Actor == card.Owner.Creature
                        && entry.HappenedThisTurn(combatState))
                    .Sum(entry => entry.Amount) - state.CurrentCardEnergySpent;
                var threshold = index > 0
                    && card.Generated.Operations[index - 1].Template == "D:ForEachEnergySpentThisTurn"
                        ? RuntimeSpecValue(card, index - 1, "threshold", 1)
                        : 1;
                dynamicHitTotal += Math.Max(0, spent) / Math.Max(1, threshold) * dependencyRepeats;
            }
            else if (modifier.Template == "NCR:DamagePerCardDrawnThisTurn")
                // The linked count prefix already counted the draws. Do not count them a second time here.
                // Keep the standalone legacy form working without a prefix as well.
                damage += modifierAmount * DynamicRepeatCount(card, index,
                    CountExtraDrawsThisTurn(card), dependencyRepeats);
            else if (modifier.Template == "NCR:OstyMaxHpBonusDamage")
                damage += card.Owner.Osty?.MaxHp ?? 0;
            else if (modifier.Template == "NCR:OstyCurrentHpBonusDamage")
                damage += card.Owner.Osty?.CurrentHp ?? 0;
            else if (modifier.Template == "NCR:RepeatPerVoidPlayedCombat")
            {
                hasDynamicHitTotal = true;
                dynamicHitTotal += DynamicRepeatCount(card, index,
                    CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                        entry.CardPlay.Player == card.Owner
                        && entry.CardPlay.Card.Keywords.Contains(CardKeyword.Ethereal)), dependencyRepeats);
            }
            else if (modifier.Template == "NCR:RepeatPerOstyAttackThisTurn")
                additionalHits += DynamicRepeatCount(card, index,
                    CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                        entry.CardPlay.Player == card.Owner
                        && entry.CardPlay.Card.Tags.Contains(MegaCrit.Sts2.Core.Entities.Cards.CardTag.OstyAttack)
                        && combatState is not null && entry.HappenedThisTurn(combatState)), dependencyRepeats);
            else if (modifier.Template == "NCR:DamagePerExhaustedSoul")
            {
                // ForEachExhaustedSoul already supplies the live derivative count through dependencyRepeats.
                // Counting the pile again squares that count (10 Souls => 100 applications), which looks like
                // the previous bonus was written back into the card every time it is played. Keep the calculation
                // purely local to this damage resolution and apply the linked modifier exactly once per match.
                damage += DependencyScaledDamageBonus(modifierAmount, dependencyRepeats);
            }
            else if (modifier.Template == "NCR:DamagePerOstyAttackCard")
            {
                // ForEachOstyAttackCard already resolves the native Squeeze count (excluding this card) into the
                // dependency multiplier. Counting AllCards again squares the bonus and makes the displayed total
                // jump unpredictably once generated Osty cards start carrying their correct semantic tag.
                damage += DependencyScaledDamageBonus(modifierAmount, dependencyRepeats);
            }
            else if (modifier.Template == "R:BonusPerStarCostCardInHand")
                damage += modifierAmount * dependencyRepeats;
            else if (modifier.Template == "R:RepeatPerSkillPlayedThisTurn")
            {
                hasDynamicHitTotal = true;
                dynamicHitTotal += DynamicRepeatCount(card, index,
                    CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                        entry.CardPlay.Player == card.Owner && entry.CardPlay.Card.Type == CardType.Skill
                        && combatState is not null && entry.HappenedThisTurn(combatState)), dependencyRepeats);
            }
            else if (modifier.Template == "R:RepeatPerStarGainedThisTurn")
            {
                hasDynamicHitTotal = true;
                dynamicHitTotal += DynamicRepeatCount(card, index,
                    CombatManager.Instance.History.Entries.OfType<StarsModifiedEntry>()
                    .Where(entry => entry.Actor == card.Owner.Creature && entry.Amount > 0
                        && combatState is not null && entry.HappenedThisTurn(combatState)).Sum(entry => entry.Amount),
                    dependencyRepeats);
            }
            else if (modifier.Template == "R:BonusPerGeneratedCardThisCombat")
                damage += modifierAmount * DynamicRepeatCount(card, index,
                    CombatManager.Instance.History.Entries.OfType<CardGeneratedEntry>()
                        .Count(entry => entry.Creator == card.Owner), dependencyRepeats);
            else if (modifier.Template == "CL:BonusPerUniqueDebuff")
                damage += modifierAmount * (state.Target?.Powers.Count(power =>
                    power.Type == PowerType.Debuff && power is not ITemporaryPower) ?? 0) * dependencyRepeats;
            else if (IsExternallyScaledDamageDependency(modifier))
            {
                // The multiplier is already applied to the following damage operation before this method is
                // called. Reading a numeric value from the prefix itself yields 0 because the printed amount
                // belongs to the payoff.
            }
        }
        var hits = (hasDynamicHitTotal ? dynamicHitTotal : Math.Max(0, baseHits)) + additionalHits;
        return (damage, Math.Max(0, hits));
    }

    internal static bool IsFlatExtraHitModifier(OperationRuntimeSpec? spec) =>
        spec is { Opcode: "modify_hits", Variant: "flat_extra" };

    internal static int HpLossScaledAdditionalHits(int hitsPerEvent, int hpLossEvents, int dependencyRepeats) =>
        Math.Max(0, hitsPerEvent) * Math.Max(0, hpLossEvents) * Math.Max(0, dependencyRepeats);

    internal static bool DamageModifierSharesResolution(IReadOnlyList<GeneratorOperation> operations,
        int modifierIndex, int damageIndex)
    {
        var owner = operations[modifierIndex].Parameters.GetValueOrDefault("triggerIndex", -1);
        if (owner < 0 || owner >= operations.Count) return true;
        var trigger = operations[owner];
        // A modifier under a persistent event must not zero/replace the hit count of another damage clause.
        // Ordinary on-play conditions remain applicable to the card's base damage (e.g. Vulnerable -> extra hits).
        if (trigger.Scope != OperationScope.AbilityTrigger && !IsLingeringTrigger(trigger)) return true;
        return (uint)damageIndex < (uint)operations.Count
            && operations[damageIndex].Parameters.GetValueOrDefault("triggerIndex", -1) == owner;
    }

    /// <summary>
    /// A growth modifier changes only its immediately preceding area-Damage component. Trigger ownership alone
    /// is insufficient: one trigger can legitimately own several separate Damage fields.
    /// </summary>
    internal static int RollingGrowthDamageIndex(IReadOnlyList<GeneratorOperation> operations, int index) =>
        index > 0 && index < operations.Count && operations[index].Template == "CL:IncreaseRollingDamage"
        && operations[index - 1].Template is "N:AllD" or "CL:RollingAllDamage" ? index - 1 : -1;

    internal static int RollingGrowthOwner(IReadOnlyList<GeneratorOperation> operations, int index)
    {
        var damageIndex = RollingGrowthDamageIndex(operations, index);
        if (damageIndex < 0) return -1;
        var damageOwner = operations[damageIndex].Parameters.GetValueOrDefault("triggerIndex", -1);
        if (operations[index].Parameters.TryGetValue("triggerIndex", out var owner) && owner >= 0)
            return owner == damageOwner ? owner : -1;
        // Older generated cards could detach the growth rider during the random second-payoff decision.
        // It still refers to the immediately preceding rolling damage, never to an unrelated trigger.
        return damageOwner;
    }

    private static bool IsRepeatedDependencyDamagePayoff(ChaosCardModel card, int operationIndex)
    {
        var prefix = DependencyPrefix(card, operationIndex);
        return prefix is not null && CardEffectRules.IsMultiplicativeDependencyPrefix(prefix)
            && CardEffectRules.IsEnemyDamage(card.Generated.Operations[operationIndex]);
    }

    private static int ModifierDependencyMultiplier(ChaosCardModel card, int modifierIndex,
        ChaosExecutionState state)
    {
        var modifier = card.Generated.Operations[modifierIndex];
        if (modifier.Parameters.TryGetValue("triggerIndex", out var foolOwner)
            && foolOwner >= 0 && foolOwner < modifierIndex && IsFoolImmediateRepeat(card.Generated.Operations[foolOwner]))
            return FoolImmediateRepeatCount(card, foolOwner, state);
        var prefix = DependencyPrefix(card, modifierIndex);
        if (prefix is null || !CardEffectRules.IsMultiplicativeDependencyPrefix(prefix)
            || !(CardEffectRules.IsRepeatableDependencyModifier(modifier)
                || CardEffectRules.IsDependencyCountRepeatModifier(modifier))) return 1;
        return Math.Max(0, DependencyMultiplier(card, modifierIndex, state.Target,
            state.PriorAttackHitsOnTargetAtPlayStart));
    }

    private static int CountExtraDrawsThisTurn(ChaosCardModel card)
    {
        var combat = card.CombatState ?? card.Owner.Creature.CombatState;
        return combat is null ? 0 : CombatManager.Instance.History.Entries.OfType<CardDrawnEntry>()
            .Count(entry => entry.Actor == card.Owner.Creature && entry.HappenedThisTurn(combat)
                && !entry.FromHandDraw);
    }

    private static int DynamicRepeatCount(ChaosCardModel card, int modifierIndex, int liveCount,
        int dependencyRepeats)
    {
        // A count prefix and its dependency-only modifier describe the same live count. Consume it once for
        // both extra hits and additive damage; multiplying both counts produces unintended quadratic scaling.
        // Standalone modifiers retain their live count multiplied by any independent dependency context.
        var prefix = DependencyPrefix(card, modifierIndex);
        return CardEffectRules.ResolveDependencyRepeatCount(
            prefix is not null && CardEffectRules.IsMultiplicativeDependencyPrefix(prefix), liveCount, dependencyRepeats);
    }

    internal static void IncreaseCardDamageForRun(ChaosCardModel card, int amount)
    {
        card.ExtraDamage += amount;
        // Combat uses a clone of the card in the run deck. The Scythe's original implementation updates both
        // copies; changing only the combat copy is lost when combat ends (and is especially easy to notice on a
        // Power, because the played combat copy leaves the piles immediately).
        if (card.DeckVersion is ChaosCardModel deckVersion && !ReferenceEquals(deckVersion, card))
            deckVersion.ExtraDamage += amount;
    }

    internal static void IncreaseCardBlockForRun(ChaosCardModel card, int amount)
    {
        card.ExtraBlock += amount;
        // Powers leave combat piles as soon as they are played. Persist growth on the run-deck copy as well as the
        // combat copy, matching Scythe/Rampage-style damage growth and preserving it across later combats and saves.
        if (card.DeckVersion is ChaosCardModel deckVersion && !ReferenceEquals(deckVersion, card))
            deckVersion.ExtraBlock += amount;
        ChaosDiagnostics.Trace($"[AutoAnthony] Slot {card.Definition.Slot} permanently gained {amount} base Block "
                + $"(combat={card.ExtraBlock}, deck={((card.DeckVersion as ChaosCardModel)?.ExtraBlock ?? card.ExtraBlock)})."
            );
    }

    internal static bool IsTargetVulnerableStrength(GeneratorOperation operation) =>
        operation.Template is "N:Self" or "N:StrengthPerTargetVulnerable"
        && OperationRuntimeSpecCompiler.RequireStructured(operation).Variant == "strength_per_target_vulnerable";

    internal static bool IsExhaustPileDamageModifier(GeneratorOperation operation) =>
        operation.Template == "M:DamagePerExhaustCard"
        || operation.Template == "M:base"
        && OperationRuntimeSpecCompiler.RequireStructured(operation).Variant == "exhaust_pile_scaled";

    internal static bool IsExternallyScaledDamageDependency(GeneratorOperation operation) =>
        operation.Template is "CL:ForEachCardPlayedCombat" or "CL:ForEachDrawPileCard";

    internal static bool IsDirectDiscardAttackAutoplay(GeneratorOperation operation) =>
        operation.Template == "CL:ProxyAtomic_BeatDown";

    private static decimal CurrentDamage(CardModel card)
    {
        decimal damage = 0;
        if (card is ChaosCardModel chaos)
        {
            var damageIndex = chaos.Generated.Operations.ToList().FindIndex(CardEffectRules.IsEnemyDamage);
            if (damageIndex >= 0)
                damage = DamageAndHits(chaos,
                    chaos.OperationAmount(damageIndex),
                    new ChaosExecutionState(), damageOperationIndex: damageIndex).Damage;
        }
        else if (card.DynamicVars.ContainsKey("CalculatedDamage")) damage = card.DynamicVars.CalculatedDamage.Calculate(null);
        else if (card.DynamicVars.ContainsKey("Damage")) damage = card.DynamicVars.Damage.BaseValue;
        else if (card.DynamicVars.ContainsKey("OstyDamage")) damage = card.DynamicVars.OstyDamage.BaseValue;
        var props = DamagePropsForCardEffect(card.Type);
        return Hook.ModifyDamage(card.Owner.RunState, card.Owner.Creature.CombatState, null, card.Owner.Creature,
            damage, props, card, null, ModifyDamageHookType.All, CardPreviewMode.None, out _);
    }

    internal static decimal ApplyBlockModifiers(ChaosCardModel card, int baseBlock, int blockOperationIndex = -1,
        Creature? target = null)
    {
        decimal block = baseBlock + card.ExtraBlock;
        for (var index = 0; index < card.Generated.Operations.Count; index++)
        {
            var modifier = card.Generated.Operations[index];
            if (modifier.Scope != OperationScope.Modifier || modifier.Template != "M:base") continue;
            var spec = EffectiveRuntimeSpec(card, index);
            if (spec.Variant == "strength_scaled")
            {
                var strength = Math.Max(0, card.Owner.Creature.GetPower<StrengthPower>()?.Amount ?? 0);
                var interval = RuntimeSpecValue(card, index, "strength_interval", 1);
                var bonus = RuntimeSpecValue(card, index, "block_per_interval", 0);
                var dependencyRepeats = ModifierDependencyMultiplier(card, index,
                    new ChaosExecutionState { Target = target });
                block += strength / Math.Max(1, interval) * bonus * dependencyRepeats;
            }
        }
        return block;
    }

    private static bool DrewAnySkill(IEnumerable<CardModel> cards) => cards.Any(card => card.Type == CardType.Skill);

    private static bool ConditionMatches(ChaosCardModel card, GeneratorOperation trigger, ChaosExecutionState state)
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        var spec = OperationRuntimeSpecCompiler.RequireStructured(trigger);
        var kind = spec.Condition?.Kind;
        if (kind is null) return true;
        var threshold = spec.Values.FirstOrDefault(value => value.Id == "threshold")?.BaseValue ?? 1;
        return kind switch
        {
            "arrow_available" => ArrowCmd.PlayerHasAnyArrows(card.Owner),
            "target_impaled" => state.TargetWasImpaled || state.Target is not null && ArrowCmd.CreatureIsImpaledByArrow(state.Target),
            "target_own_arrow" => state.Target is not null && ArrowCmd.CreatureIsImpaledByPlayersArrow(state.Target, card.Owner),
            "this_card_shot_arrow" => state.ShotArrow,
            "melody_subset" or "melody_wah_or_ki" or "melody_wah_or_cho" or "melody_cho_or_ki" or "melody_ki"
                => ChaosFoolMelodies.HasMelody(card.Owner, FoolMelodySubset.Mask(trigger)),
            "fatal" => state.LastAttackKilled,
            "exhaust_pile_minimum" => PileType.Exhaust.GetPile(card.Owner).Cards.Count >= threshold,
            "card_exhausted_this_turn" => combatState is not null
                && CombatManager.Instance.History.Entries.OfType<CardExhaustedEntry>().Any(entry =>
                    entry.Actor == card.Owner.Creature && entry.HappenedThisTurn(combatState)),
            "owner_lost_hp_this_turn" => combatState is not null
                && CombatManager.Instance.History.Entries.OfType<DamageReceivedEntry>().Any(entry =>
                    entry.Receiver == card.Owner.Creature && entry.Result.UnblockedDamage > 0
                    && entry.HappenedThisTurn(combatState)),
            "target_has_vulnerable" => (state.Target?.GetPower<VulnerablePower>()?.Amount ?? 0) > 0,
            "target_has_poison" => (state.Target?.GetPower<PoisonPower>()?.Amount ?? 0) > 0,
            "draw_pile_empty" => PileType.Draw.GetPile(card.Owner).Cards.Count == 0,
            "last_drawn_card_is_skill" => DrewAnySkill(state.LastDrawnCards),
            "cards_played_this_turn_below" => combatState is not null
                && CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                    entry.CardPlay.Player == card.Owner && entry.HappenedThisTurn(combatState)) < threshold,
            "enemy_intends_attack" => state.Target?.Monster?.IntendsToAttack == true,
            "osty_alive" => card.Owner.IsOstyAlive,
            "doom_applied_this_turn" => combatState is not null
                && CombatManager.Instance.History.Entries.OfType<PowerReceivedEntry>().Any(entry =>
                    entry.HappenedThisTurn(combatState) && entry.Power is DoomPower
                    && entry.Applier == card.Owner.Creature),
            "first_play_of_this_card_this_turn" => combatState is not null
                && !CombatManager.Instance.History.CardPlaysFinished.Any(entry =>
                    entry.CardPlay.Card == card && entry.HappenedThisTurn(combatState)),
            "osty_attacked_this_turn" => combatState is not null
                && CombatManager.Instance.History.Entries.OfType<CreatureAttackedEntry>().Any(entry =>
                    entry.Actor == card.Owner.Osty && entry.HappenedThisTurn(combatState)),
            "no_attacks_in_hand" => PileType.Hand.GetPile(card.Owner).Cards
                .All(candidate => candidate.Type != CardType.Attack),
            "hand_empty" => PileType.Hand.GetPile(card.Owner).Cards.Count == 0,
            _ => true
        };
    }

    /// <summary>
    /// A condition describes one resolution boundary. Every linked payoff observes the result captured when the
    /// condition is reached, even if an earlier payoff mutates the hand, piles, Powers or other queried state.
    /// </summary>
    internal static bool EvaluateConditionOnce(IDictionary<int, bool> results, int triggerIndex,
        Func<bool> evaluate)
    {
        if (results.TryGetValue(triggerIndex, out var cached)) return cached;
        return results[triggerIndex] = evaluate();
    }

    private static bool ModifierConditionMatches(ChaosCardModel card, GeneratorOperation modifier, ChaosExecutionState state)
    {
        if (!modifier.Parameters.TryGetValue("triggerIndex", out var triggerIndex)) return true;
        return ConditionMatches(card, card.Generated.Operations[triggerIndex], state);
    }

    internal static GeneratorOperation? DependencyPrefix(ChaosCardModel card, int effectIndex)
    {
        if (effectIndex <= 0) return null;
        var prefix = card.Generated.Operations[effectIndex - 1];
        var effect = card.Generated.Operations[effectIndex];
        if (!CardEffectRules.IsDependencyPrefix(prefix)
            || !CardEffectRules.IsLegalDependencyPayoff(prefix, effect)) return null;
        return prefix.Parameters.GetValueOrDefault("triggerIndex", -1)
            == effect.Parameters.GetValueOrDefault("triggerIndex", -1) ? prefix : null;
    }

    private static bool DependencyConditionMatches(ChaosCardModel card, int effectIndex)
    {
        var prefix = DependencyPrefix(card, effectIndex);
        if (prefix is null) return true;
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        return prefix.Template switch
        {
            "D:IfHasFrost" => card.Owner.PlayerCombatState?.OrbQueue.Orbs.Any(orb =>
                ChaosOrbResolver.MatchesSource(orb, prefix)) ?? false,
            "R:IfEnergyXAtLeast" => card.ResolvedEnergyXValue >= Math.Max(1,
                card.OperationAmount(effectIndex - 1)),
            "R:IfCardsPlayedAtLeastThisTurn" => combatState is not null
                && CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                    entry.CardPlay.Player == card.Owner && entry.HappenedThisTurn(combatState))
                    >= card.OperationAmount(effectIndex - 1),
            _ => true
        };
    }

    internal static int DependencyMultiplier(ChaosCardModel card, int effectIndex, Creature? target = null,
        int? priorAttackHitsOverride = null)
    {
        var prefix = DependencyPrefix(card, effectIndex);
        if (prefix is null) return 1;
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        var playerCombatState = card.Owner.PlayerCombatState;
        var prefixIndex = effectIndex - 1;
        return prefix.Template switch
        {
            "CL:ForEachGoldThreshold" => Math.Max(0, card.Owner.Gold)
                / Math.Max(1, RuntimeSpecValue(card, prefixIndex, "threshold", 20)),
            "D:ForEachOrb" => playerCombatState?.OrbQueue.Orbs.Count ?? 0,
            "D:ForEachEnemy" => combatState?.HittableEnemies.Count ?? 0,
            "D:ForEachUniqueOrb" => playerCombatState?.OrbQueue.Orbs
                .Select(orb => orb.Id).Distinct().Count() ?? 0,
            "NCR:ForEachEtherealPlayedCombat" => CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                entry.CardPlay.Player == card.Owner && entry.CardPlay.Card.Keywords.Contains(CardKeyword.Ethereal)),
            "NCR:ForEachCardDrawnThisTurn" => CountExtraDrawsThisTurn(card),
            "NCR:ForEachDoomThreshold" => DoomThresholdMultiplier(
                (int)(target?.GetPower<DoomPower>()?.Amount ?? 0),
                prefixIndex < 0 ? 10 : RuntimeSpecValue(card, prefixIndex, "threshold", 10)),
            "NCR:ForEachOstyAttackThisTurn" => CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                entry.CardPlay.Player == card.Owner
                && entry.CardPlay.Card.Tags.Contains(MegaCrit.Sts2.Core.Entities.Cards.CardTag.OstyAttack)
                && combatState is not null && entry.HappenedThisTurn(combatState)),
            "NCR:ForEachExhaustedSoul" => PileType.Exhaust.GetPile(card.Owner).Cards.Count(candidate =>
                ChaosDerivativeResolver.Matches(candidate, prefix)),
            "NCR:ForEachOstyAttackCard" => playerCombatState?.AllCards.Count(candidate =>
                candidate != card
                && candidate.Tags.Contains(MegaCrit.Sts2.Core.Entities.Cards.CardTag.OstyAttack)) ?? 0,
            "R:ForEachPriorAttackHitOnTarget" => priorAttackHitsOverride
                ?? CountPriorAttackHits(card, target),
            "R:ForEachStarCostCard" => playerCombatState?.AllCards.Count(candidate =>
                candidate.CanonicalStarCost >= 0 || candidate.HasStarCostX) ?? 0,
            "R:ForEachSkillPlayedThisTurn" => CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                entry.CardPlay.Player == card.Owner && entry.CardPlay.Card.Type == CardType.Skill
                && combatState is not null && entry.HappenedThisTurn(combatState)),
            "R:ForEachStarGainedThisTurn" => CombatManager.Instance.History.Entries.OfType<StarsModifiedEntry>()
                .Where(entry => entry.Actor == card.Owner.Creature && entry.Amount > 0
                    && combatState is not null && entry.HappenedThisTurn(combatState)).Sum(entry => entry.Amount),
            "R:ForEachGeneratedCardCombat" => CombatManager.Instance.History.Entries.OfType<CardGeneratedEntry>()
                .Count(entry => entry.Creator == card.Owner),
            // Gold Axe counts every completed card play in the combat, matching the original implementation.
            "CL:ForEachCardPlayedCombat" => CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                entry.CardPlay.Player == card.Owner),
            "CL:ForEachDrawPileCard" => PileType.Draw.GetPile(card.Owner).Cards.Count,
            _ => 1
        };
    }

    /// <summary>
    /// Converts Doom stacks into complete threshold groups. The threshold slot is deliberately not upgradable, so
    /// callers must read it from the structured runtime spec rather than OperationAmount, which represents only the
    /// operation's upgradeable value and returns zero for a trigger with no upgradeable slot.
    /// </summary>
    internal static int DoomThresholdMultiplier(int doom, int threshold) =>
        Math.Max(0, doom) / Math.Max(1, threshold);

    internal static decimal DependencyScaledDamageBonus(decimal amountPerMatch, int matchCount) =>
        amountPerMatch * Math.Max(0, matchCount);

    private static bool NeedsPriorAttackHits(IReadOnlyList<GeneratorOperation> operations)
    {
        for (var index = 0; index < operations.Count; index++)
            if (operations[index].Template == "R:ForEachPriorAttackHitOnTarget") return true;
        return false;
    }

    private static int CountPriorAttackHits(ChaosCardModel card, Creature? target)
    {
        var combatState = card.CombatState ?? card.Owner.Creature.CombatState;
        if (combatState is null || target is null) return 0;
        return CombatManager.Instance.History.Entries.OfType<DamageReceivedEntry>().Count(entry =>
            entry.Receiver == target && entry.Dealer == card.Owner.Creature
            && entry.Result.Props.IsPoweredAttack() && entry.HappenedThisTurn(combatState));
    }

    private static int HpLossCount(ChaosCardModel card) => CombatManager.Instance.History.Entries.OfType<DamageReceivedEntry>()
        .Count(entry => entry.Receiver == card.Owner.Creature && entry.Result.UnblockedDamage > 0);

    private static IEnumerable<CardModel> CurrentCharacterCards(ChaosCardModel card)
    {
        // A card obtained from Splash or another cross-character effect keeps the class/pool it came from, while
        // "current character" means the character who is actually playing it. Using Generated.Character here made
        // such cards generate from their source character instead of their owner's current chaos pool.
        var pool = card.Owner.Character.CardPool;
        return pool.GetUnlockedCards(card.Owner.UnlockState, card.Owner.RunState.CardMultiplayerConstraint);
    }

    private static CardModel[] GetCombatCardsWithReplacement(Player owner, IEnumerable<CardModel> candidates, int count)
    {
        // The native repeatable factory assumes it has a candidate for every draw.
        var eligible = CardFactory.FilterForCombat(candidates).Where(card => card.IsAllowedInRun(owner.RunState)).ToArray();
        return eligible.Length == 0
            ? []
            : CardFactory.GetForCombat(owner, eligible, count, owner.RunState.Rng.CombatCardGeneration).ToArray();
    }

    /// <summary>
    /// CardSelectCmd reserves and begins a multiplayer choice before it checks whether a hand/pile has any legal
    /// candidates. Generated cards can combine a selector with effects that empty or transform that source first,
    /// so every interpreter-owned selection must preflight the live source and avoid creating an empty choice.
    /// </summary>
    private static async Task<IEnumerable<CardModel>> SelectFromHandIfAny(PlayerChoiceContext context, Player player,
        CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source,
        bool restoreAfterSelection = false)
    {
        var combat = CaptureCombatSelection(player);
        if (!CanContinueCombatSelection(player, combat)) return [];
        var candidates = PileType.Hand.GetPile(player).Cards.Where(filter ?? (_ => true)).ToList();
        if (candidates.Count == 0)
            return Enumerable.Empty<CardModel>();
        prefs = ClampSelectionPrefs(prefs, candidates.Count);
        if (NeedsAutomaticHandSelection(context, player))
            return SelectAutomatically(player, candidates, prefs);
        // Follow the native hand-selection ownership contract. NPlayerHand keeps the selected holders in its centre
        // container until this exact source emits ExecutionFinished; direct card plays are completed by CardModel,
        // while reconstructed trigger sources are completed in ExecuteTriggered's finally block. Bypassing that
        // contract for a moving effect lets selection visuals finish before the subsequent Exhaust/Discard/Transform
        // command owns the selected holder. In-place edits such as granting Sly must instead restore immediately:
        // the same composite card may open a second selector, and the first source-owned callback would then also
        // act on that selector's shared container during nested discard/autoplay hooks.
        var selected = await AwaitCombatSelection(CardSelectCmd.FromHand(context, player, prefs, filter,
            restoreAfterSelection ? null! : source), player, combat, source);
        // Hook choices can pause until the play phase, while turn-start draws change the hand. The native
        // selector reads candidates AFTER that pause. Validate against the same live pile, not our preflight
        // snapshot, or newly drawn player selections are discarded and replaced by the leftmost old cards.
        if (selected is null || !CanContinueCombatSelection(player, combat)) return [];
        candidates = PileType.Hand.GetPile(player).Cards.Where(filter ?? (_ => true)).ToList();
        return CompleteMandatorySelection(candidates, selected, prefs.MinSelect, prefs.MaxSelect);
    }

    private static async Task<IEnumerable<CardModel>> SelectFromHandForDiscardIfAny(PlayerChoiceContext context,
        Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source)
    {
        var combat = CaptureCombatSelection(player);
        if (!CanContinueCombatSelection(player, combat)) return [];
        var candidates = PileType.Hand.GetPile(player).Cards.Where(filter ?? (_ => true)).ToList();
        if (candidates.Count == 0)
            return Enumerable.Empty<CardModel>();
        prefs = ClampSelectionPrefs(prefs, candidates.Count);
        if (NeedsAutomaticHandSelection(context, player))
            return SelectAutomatically(player, candidates, prefs);
        // See SelectFromHandIfAny: the source owns selected holders until the complete discard effect finishes.
        var selected = await AwaitCombatSelection(CardSelectCmd.FromHandForDiscard(context, player, prefs, filter, source),
            player, combat, source);
        if (selected is null || !CanContinueCombatSelection(player, combat)) return [];
        candidates = PileType.Hand.GetPile(player).Cards.Where(filter ?? (_ => true)).ToList();
        return CompleteMandatorySelection(candidates, selected, prefs.MinSelect, prefs.MaxSelect);
    }

    private static async Task<T?> AwaitCombatSelection<T>(Task<T> selection, Player player,
        (ICombatState? State, CombatId? Id) combat, AbstractModel? handSource = null) where T : class?
    {
        try
        {
            return await selection;
        }
        catch (OperationCanceledException) when (!CanContinueCombatSelection(player, combat))
        {
            // Native selectors can cancel when their screen is removed. Only consume cancellation for a choice
            // that can no longer apply. An unexpected failure in a live combat must still reach its action owner.
            return null;
        }
        catch
        {
            // A late failure from a previous encounter must not close the new encounter's hand selector.
            if (handSource is not null && CanContinueCombatSelection(player, combat))
                CloseFailedHandSelection(player, handSource);
            throw;
        }
    }

    private static void CloseFailedHandSelection(Player player, AbstractModel source)
    {
        if (!LocalContext.IsMe(player) || NPlayerHand.Instance is not { IsInCardSelection: true } hand) return;
        try
        {
            if (CancelHandSelectionVisuals is null)
                throw new MissingMethodException(typeof(NPlayerHand).FullName, "CancelHandSelectionIfNecessary");
            CancelHandSelectionVisuals.Invoke(hand, null);
            Log.Warn($"[AutoAnthony] Closed a Hand selection UI after its operation failed for {source.Id}.");
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Could not close failed Hand selection UI for {source.Id}: {exception}");
        }
    }

    private static async Task<IEnumerable<CardModel>> SelectFromCombatPileIfAny(PlayerChoiceContext context,
        CardPile pile, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter = null)
    {
        var combat = CaptureCombatSelection(player);
        if (!CanContinueCombatSelection(player, combat)) return [];
        var candidates = pile.Cards.Where(filter ?? (_ => true)).ToList();
        if (candidates.Count == 0)
            return Enumerable.Empty<CardModel>();
        prefs = ClampSelectionPrefs(prefs, candidates.Count);
        // Vakuu and other engine-driven auto-play flows install a player-specific selector. Bypass FromCombatPile
        // in that case: opening/reserving a networked selection transaction from inside the auto-play loop can
        // leave the takeover waiting on a UI which the selector was meant to replace.
        IEnumerable<CardModel>? selected;
        if (RunManager.Instance.CardSelectorStack.GetSelector(player) is { } automatedSelector)
        {
            IEnumerable<CardModel> options = candidates;
            if (pile.Type == PileType.Draw)
                options = options.OrderBy(candidate => candidate.Rarity).ThenBy(candidate => candidate);
            selected = await AwaitCombatSelection(automatedSelector.GetSelectedCards(
                options, prefs.MinSelect, prefs.MaxSelect), player, combat);
        }
        else if (context is ThrowingPlayerChoiceContext)
            return SelectAutomatically(player, candidates, prefs);
        else
            selected = await AwaitCombatSelection(CardSelectCmd.FromCombatPile(context, pile, player, prefs, filter),
                player, combat);
        if (selected is null || !CanContinueCombatSelection(player, combat)) return [];
        candidates = pile.Cards.Where(filter ?? (_ => true)).ToList();
        return CompleteMandatorySelection(candidates, selected, prefs.MinSelect, prefs.MaxSelect);
    }

    // v113 cancels native combat choices when the owner dies or combat ends. An empty cancelled choice must
    // never be treated as a partial mandatory answer and filled with cards from a stale hand/pile.
    private static (ICombatState? State, CombatId? Id) CaptureCombatSelection(Player player) =>
        (player.Creature.CombatState, CombatManager.Instance.CurrentCombatId);

    private static bool IsSameCombat(Player player, (ICombatState? State, CombatId? Id) combat) =>
        combat.State is not null && ReferenceEquals(player.Creature.CombatState, combat.State)
        && CombatManager.Instance.CurrentCombatId == combat.Id;

    internal static bool CanContinueCombatSelection(Player player, (ICombatState? State, CombatId? Id) combat) =>
        IsSameCombat(player, combat) && player.Creature.IsAlive && !CombatManager.Instance.IsOverOrEnding;

    private static async Task<IReadOnlyList<CardModel>> ExhaustSelectedCombatPileCards(
        PlayerChoiceContext context, Player player, PileType sourcePileType, int requestedCount)
    {
        var sourcePile = sourcePileType.GetPile(player);
        var count = Math.Min(Math.Max(1, requestedCount), sourcePile.Cards.Count);
        if (count == 0) return Array.Empty<CardModel>();

        var selected = (await SelectFromCombatPileIfAny(context, sourcePile, player,
            new CardSelectorPrefs(CardSelectorPrefs.ExhaustSelectionPrompt, count))).ToArray();
        var exhausted = new List<CardModel>(selected.Length);
        foreach (var candidate in selected)
        {
            // Multiplayer choices may arrive after another action moved the card. Never exhaust a stale object
            // from an unrelated zone, and suppress the cross-pile tween that can strand the selector holder.
            if (!ReferenceEquals(candidate.Pile, sourcePile)) continue;
            await CardCmd.Exhaust(context, candidate, skipVisuals: true);
            if (candidate.Pile?.Type == PileType.Exhaust)
                exhausted.Add(candidate);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            else
                Log.Error($"[AutoAnthony] Selected {sourcePileType} card {candidate.Id} did not enter Exhaust.");
#endif
        }
        return exhausted;
    }

    /// <summary>
    /// Exact-count selectors are an execution contract, not merely a UI hint. A stale multiplayer response or a
    /// selector implementation returning a partial result must not silently turn "2 cards" into one. Preserve all
    /// valid player choices, remove duplicates/out-of-pool entries, then fill only the mandatory shortfall in stable
    /// source order. Optional selections (minimum zero) remain optional.
    /// </summary>
    internal static IReadOnlyList<T> CompleteMandatorySelection<T>(IReadOnlyList<T> candidates,
        IEnumerable<T> selected, int minSelect, int maxSelect) where T : notnull
    {
        var (required, maximum) = ClampedSelectionBounds(minSelect, maxSelect, candidates.Count);
        if (maximum == 0) return [];
        var remaining = candidates.ToHashSet();
        var result = new List<T>(maximum);
        foreach (var candidate in selected)
        {
            if (!remaining.Remove(candidate)) continue;
            result.Add(candidate);
            if (result.Count == maximum) return result;
        }
        if (result.Count >= required) return result;
        foreach (var candidate in candidates)
        {
            if (!remaining.Remove(candidate)) continue;
            result.Add(candidate);
            if (result.Count >= required) break;
        }
        return result;
    }

    internal static bool RecoveryRequiresCreation(int matchingCount, int recoverableCount) =>
        matchingCount == 0 && recoverableCount == 0;

    internal static (int Min, int Max) ClampedSelectionBounds(int minSelect, int maxSelect, int availableCards)
    {
        var available = Math.Max(0, availableCards);
        var max = Math.Min(Math.Max(0, maxSelect), available);
        var min = Math.Min(Math.Max(0, minSelect), max);
        return (min, max);
    }

    private static CardSelectorPrefs ClampSelectionPrefs(CardSelectorPrefs prefs, int availableCards)
    {
        var (min, max) = ClampedSelectionBounds(prefs.MinSelect, prefs.MaxSelect, availableCards);
        if (min == prefs.MinSelect && max == prefs.MaxSelect) return prefs;
        return new CardSelectorPrefs(prefs.Prompt, min, max)
        {
            RequireManualConfirmation = prefs.RequireManualConfirmation && min != max,
            Cancelable = prefs.Cancelable,
            Comparison = prefs.Comparison,
            UnpoweredPreviews = prefs.UnpoweredPreviews,
            PretendCardsCanBePlayed = prefs.PretendCardsCanBePlayed,
            ShouldGlowGold = prefs.ShouldGlowGold
        };
    }

    private static bool NeedsAutomaticHandSelection(PlayerChoiceContext context, Player player) =>
        context is ThrowingPlayerChoiceContext && RunManager.Instance.CardSelectorStack.GetSelector(player) is null;

    private static IEnumerable<CardModel> SelectAutomatically(Player player, IReadOnlyList<CardModel> candidates,
        CardSelectorPrefs prefs)
    {
        // A ThrowingPlayerChoiceContext is an explicit engine promise that this hook cannot open UI. Old snapshots
        // may still contain combinations generated before that invariant was validated. Resolve their mandatory
        // choice deterministically from combat RNG, while optional “any number” selections choose zero cards.
        var count = Math.Min(candidates.Count, Math.Max(0, prefs.MinSelect));
        if (count == 0) return Enumerable.Empty<CardModel>();
        return candidates.ToList().StableShuffle(player.RunState.Rng.CombatCardSelection).Take(count).ToArray();
    }

    private static CardPreviewStyle TransformPreviewStyle(PlayerChoiceContext context) =>
        context is ThrowingPlayerChoiceContext ? CardPreviewStyle.None : CardPreviewStyle.HorizontalLayout;

    private static async Task<CardModel?> SelectFromHandForUpgradeIfAny(PlayerChoiceContext context, Player player,
        AbstractModel source)
    {
        var combat = CaptureCombatSelection(player);
        if (!CanContinueCombatSelection(player, combat)) return null;
        var candidates = PileType.Hand.GetPile(player).Cards.Where(candidate => candidate.IsUpgradable).ToList();
        if (candidates.Count == 0)
            return null;
        // Some engine hooks explicitly prohibit opening a UI choice. Current generation does not attach Armaments-
        // style selection to those hooks, but an older saved snapshot can. Resolve it deterministically instead of
        // passing ThrowingPlayerChoiceContext into the vanilla selector and aborting the trigger/card-play task.
        if (NeedsAutomaticHandSelection(context, player))
        {
            var selected = candidates.Count == 1
                ? candidates[0]
                : candidates.StableShuffle(player.RunState.Rng.CombatCardSelection).First();
            ChaosDiagnostics.Trace($"[AutoAnthony] Auto-selected {selected.Id} for an upgrade effect running without a choice context.");
            return selected;
        }
        // Upgrade selection follows the same source-owned holder lifecycle as Exhaust/Discard. The direct card or
        // reconstructed trigger source emits ExecutionFinished after the in-place upgrade has completed.
        var result = await AwaitCombatSelection(CardSelectCmd.FromHandForUpgrade(context, player, source),
            player, combat, source);
        return result is { IsUpgradable: true } && CanContinueCombatSelection(player, combat)
            && PileType.Hand.GetPile(player).Cards.Contains(result) ? result : null;
    }

    private static void UpgradeExistingCombatCard(CardModel card, string operationTemplate)
    {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var originalPile = card.Pile;
#endif
        CardCmd.Upgrade(card);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        // Vanilla CardCmd.Upgrade mutates the model in place and never changes its pile. If another patch violates
        // that contract, identify the responsible timing in the log instead of leaving a misleading “upgrade made
        // my card disappear” report with no operation/card identity.
        if (originalPile is not null && !ReferenceEquals(originalPile, card.Pile))
            Log.Error($"[AutoAnthony] Combat upgrade {operationTemplate} moved {card.Id} from "
                      + $"{originalPile.Type} to {card.Pile?.Type.ToString() ?? "no pile"}; CardCmd.Upgrade must be in-place.");
#endif
    }

    internal static async Task AutoPlayFromDrawPileSequentially(PlayerChoiceContext context, Player player,
        int count, CardPilePosition position, bool forceExhaust)
    {
        var combat = CaptureCombatSelection(player);
        var drawPile = PileType.Draw.GetPile(player);
        for (var index = 0; index < Math.Max(0, count); index++)
        {
            if (!CanContinueCombatSelection(player, combat)) break;
            await CardPileCmd.ShuffleIfNecessary(context, player);
            if (!CanContinueCombatSelection(player, combat)) break;
            var next = position switch
            {
                CardPilePosition.Top => drawPile.Cards.FirstOrDefault(),
                CardPilePosition.Bottom => drawPile.Cards.LastOrDefault(),
                CardPilePosition.Random => player.RunState.Rng.CombatCardSelection.NextItem(drawPile.Cards),
                _ => null
            };
            if (next is null) break;
            if (forceExhaust)
                next.ExhaustOnNextPlay = true;
            // Do not stage later cards in Play. OnPlayWrapper moves this one card into Play and then to its final
            // pile before we inspect the live draw pile for the next iteration.
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            if (ChaosDiagnostics.VerboseRuntime)
                await ChaosRuntimeDiagnostics.ObserveNestedCommand(
                    CardCmd.AutoPlay(context, next, null),
                    $"autoplay-draw source={context.LastInvolvedModel?.Id}, card={next.Id}, exhaust={forceExhaust}");
            else
#endif
            await CardCmd.AutoPlay(context, next, null);
        }
    }

    private static LocString SelectionPrompt(string key) => new("cards", $"AUTO_ANTHONY.{key}");

    private static bool IsLingeringTrigger(GeneratorOperation operation) => operation.Scope == OperationScope.ConditionalTrigger
        && (operation.Template is "F:UntilNonMinionDies" or "F:NextShotKills" or "F:WhenThisDislodgesArrow" or "F:WhileDiscardArrowShot"
            or "C:untilTurnEnd" or "C:untilTurnEndCardDrawn" or "C:after" or "C:for"
            or "C:grantNextAttacksThisTurn" or "C:grantNextAttack" or "C:untilTurnEndCardPlayed"
            or "C:untilTurnEndAttackPlayed" or "C:untilTurnEndAttackReceived"
            or "C:VulnerableEnemyDamageReductionThisTurn"
            or "C:whenThisCardExhausted" or "C:AtTurnEndIfInExhaust"
            or "C:NextTurnStart" or "C:NextTurnsStart"
            or "NCR:NextTurn" or "R:NextTurn" or "R:AtTurnStartIfInExhaust" or "D:NextTurnsStart"
            or "CL:AtNextTurnStart");

    private static bool IsCompositePowerTrigger(GeneratorOperation operation) => operation.Scope == OperationScope.ConditionalTrigger
        && (operation.Template is "F:UntilNonMinionDies" or "F:NextShotKills" or "C:untilTurnEnd" or "C:untilTurnEndCardDrawn" or "C:for"
            or "C:grantNextAttacksThisTurn" or "C:grantNextAttack" or "C:untilTurnEndCardPlayed"
            or "C:untilTurnEndAttackPlayed" or "C:untilTurnEndAttackReceived"
            or "C:VulnerableEnemyDamageReductionThisTurn"
            or "C:NextTurnStart" or "C:NextTurnsStart"
            or "NCR:NextTurn" or "R:NextTurn" or "D:NextTurnsStart"
            or "CL:AtNextTurnStart");

    internal static bool RequiresCompositePower(GeneratorOperation operation) =>
        operation.Scope == OperationScope.AbilityTrigger
        || operation.Scope == OperationScope.AbilityRule && operation.Template is
            "A:rule" or "A:ruleShivsRetain" or "A:ruleFirstShivBonusDamage"
                or "A:ruleWeakEnemiesTakeMoreAttackDamage" or "A:ruleRetainHand"
                or "CL:DieOnUnblockedAttack"
        || IsCompositePowerTrigger(operation);

    internal static OperationRuntimeSpec EffectiveRuntimeSpec(ChaosCardModel card, int operationIndex)
    {
        var operations = card.IsUpgraded
            ? CardUpgradeGenerator.GetUpgradedOperations(card.Generated)
            : card.Generated.Operations;
        return OperationRuntimeSpecCompiler.RequireStructured(operations[operationIndex]);
    }

    internal static int FillHandTargetCount(bool returnsThisToHand) =>
        Math.Max(0, CardPile.MaxCardsInHand - (returnsThisToHand ? 1 : 0));
    internal static int ExecutableOrbRepeatCount(int amount) => Math.Max(0, amount);

    internal static int OrbEvokeRepeatCount(GeneratorOperation operation, int amount)
    {
        var spec = OperationRuntimeSpecCompiler.RequireStructured(operation);
        // The native Consuming Shadow action has no amount variable at all. OperationAmount therefore correctly
        // returns zero for storage purposes, but execution must distinguish that fixed one-shot action from an
        // X-scaled activation whose resolved payment is genuinely zero.
        return operation.Template == "D:EvokeLeftmostOrb" && spec.Values.Count == 0
            ? 1
            : ExecutableOrbRepeatCount(amount);
    }
    internal static int ExecutableGeneratedCardCount(int amount) => Math.Max(0, amount);
    internal static int ExecutableOperationCount(GeneratorOperation operation, int amount)
    {
        if (amount > 0) return amount;
        var spec = OperationRuntimeSpecCompiler.RequireStructured(operation);
        // Native singular clauses such as Manifest Authority, Collision Course and several derivative producers
        // intentionally have no numeric slot. Their count is one, not zero. X-backed zero remains a real no-op.
        if (spec.Values.Any(value => value.Source is "energy_x" or "star_x" or "special_x")) return 0;
        return spec.Flags.Contains("add_one_card_to_hand_reference") ? 1 : 0;
    }

    internal static int SelectionCountForEffect(GeneratorOperation operation, int amount)
    {
        // Most card-reference operations select one card and use their number for a different purpose (notably
        // "play the selected Skill N times"). Only batch operations interpret their amount as selection count.
        if (operation.Template is "R:PutSelectedHandCardsOnDraw" or "NCR:AddVoidToSelectedHandCard")
            // Glimmer's native PutBack=1 is implicit in this component. Missing numeric slots are not X=0.
            return SkipsCardSelectionAtZero(operation, amount) ? 0 : Math.Max(1, amount);
        if (operation.Template == "CL:TransformSelectedHandCards")
            return Math.Max(1, amount);
        if (operation.Template == "I:ProxyAtomic_Begone") return TransformProxySelectionCount(amount);
        if (operation.Template == "I:ProxyAtomic_Guards") return int.MaxValue;
        return 1;
    }

    internal static bool SkipsCardSelectionAtZero(GeneratorOperation operation, int amount)
    {
        if (amount > 0
            || operation.Template is not ("R:PlaySelectedSkillMultipleTimes"
                or "R:PutSelectedHandCardsOnDraw"
                or "NCR:AddVoidToSelectedHandCard"
                or "CL:TransformSelectedHandCards"))
            return false;
        return OperationRuntimeSpecCompiler.RequireStructured(operation).Values.Any(value =>
            value.Source is "energy_x" or "star_x" or "special_x");
    }

    /// <summary>
    /// Native Begone has an implicit one-card payload, while derivative substitution and upgrades can materialize
    /// an explicit larger amount. Both shapes share the same executor and must never collapse a printed count to 1.
    /// </summary>
    internal static int TransformProxySelectionCount(int amount) => Math.Max(1, amount);
    /// <summary>
    /// Fixed-count status-to-discard clauses can reach this boundary without a materialized DynamicVar (notably
    /// detached previews and migrated snapshots). Recover their structured fixed base value in that case. X-backed
    /// slots deliberately keep zero as a no-op, while pre-structured legacy templates retain their native fallback.
    /// </summary>
    internal static int ExecutableDerivativeDiscardCount(GeneratorOperation operation, int amount)
    {
        var values = OperationRuntimeSpecCompiler.RequireStructured(operation).Values;
        var fixedValue = values.FirstOrDefault(value => value.Source == "fixed");
        if (fixedValue is not null)
            return ExecutableGeneratedCardCount(amount > 0 ? amount : fixedValue.BaseValue + fixedValue.Offset);
        if (values.Any(value => value.Source is "energy_x" or "star_x" or "special_x"))
            return ExecutableGeneratedCardCount(amount);
        return operation.Template == "D:CreateTwoWoundsInDiscard" ? 2 : 1;
    }
    internal static int GeneratedCardChoiceCandidateCount(int amount) =>
        Math.Clamp(amount, 0, NumericGenerationTuning.MaximumCardActionCount);
    internal static int RandomDrawAutoplayLimit(int amount) => Math.Max(0, amount);
    internal static int RandomHandAutoplayLimit(int amount) => Math.Max(0, amount);
    /// <summary>
    /// Structured-value reader addressed by a stable ASCII slot ID. The fallback is an explicit gameplay default
    /// for operations whose contract omits the requested optional slot; it is never parsed from localized text.
    /// </summary>
    private static int RuntimeSpecValue(ChaosCardModel card, int operationIndex, string slotId, int fallback) =>
        TryGetRuntimeSpecValue(card, operationIndex, EffectiveRuntimeSpec(card, operationIndex), slotId, out var value)
            ? value : fallback;

    internal static bool TryGetRuntimeSpecValue(ChaosCardModel card, int operationIndex,
        OperationRuntimeSpec spec, string slotId, out int value)
    {
        var slot = spec.Values.FirstOrDefault(candidate => candidate.Id == slotId);
        if (slot is null)
        {
            value = 0;
            return false;
        }
        var operation = card.Generated.Operations[operationIndex];
        // One operation owns one live DynamicVar.  When the requested stable slot is that live slot, retain its
        // upgraded/per-card value instead of falling back to the immutable generation-time RuntimeSpec value.
        // Multi-value X damage still reads its fixed damage slot structurally, while ordinary upgraded damage and
        // fixed hit-count upgrades keep the exact value stored on the card instance.
        if (ChaosOperationVariables.TryGetInitialSlot(operation, out var liveSlotId)
            && liveSlotId == slotId
            && card.DynamicVars.TryGetValue(ChaosOperationVariables.Name(operation, operationIndex),
                out var liveVariable))
        {
            value = liveVariable.IntValue;
            return true;
        }
        // Resolve only the resource source owned by this slot. Passing all three values as eager method arguments
        // calls CardModel.ResolveEnergyXValue/ResolveStarXValue even for an ordinary fixed-cost damage operation;
        // the base game correctly throws in that situation and leaves the played card in the centre Play pile.
        value = slot.Source switch
        {
            "special_x" => Math.Max(0, card.ResolveEffectSpecialXValue() + slot.Offset),
            "energy_x" => Math.Max(0, card.ResolveEffectEnergyXValue() + slot.Offset),
            "star_x" => Math.Max(0, card.ResolveEffectStarXValue() + slot.Offset),
            _ => slot.BaseValue + slot.Offset
        };
        return true;
    }

    internal static int ResolvedRuntimeSpecValue(OperationRuntimeSpec spec, string slotId, int fallback,
        int specialX, int energyX, int starX)
    {
        var slot = spec.Values.FirstOrDefault(candidate => candidate.Id == slotId);
        if (slot is null) return fallback;
        return slot.Source switch
        {
            "special_x" => Math.Max(0, specialX + slot.Offset),
            "energy_x" => Math.Max(0, energyX + slot.Offset),
            "star_x" => Math.Max(0, starX + slot.Offset),
            _ => slot.BaseValue + slot.Offset
        };
    }

    private static int UpgradedOperationRepeatCount(ChaosCardModel card, int operationIndex)
    {
        if (!card.IsUpgraded || card.Generated.Upgrade is not { } upgrade) return 1;
        return Math.Max(1, 1 + upgrade.Effects.Where(effect =>
                effect.Kind == CardUpgradeKind.RepeatOperation && effect.OperationIndex == operationIndex)
            .Sum(effect => effect.Delta ?? 0));
    }

}
