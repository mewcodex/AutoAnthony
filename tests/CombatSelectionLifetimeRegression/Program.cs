using System.Reflection;
using System.Runtime.CompilerServices;
using AutoAnthony;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Runs;

static void Field(object value, Type owner, string name, object? contents) =>
    AccessTools.Field(owner, name).SetValue(value, contents);
static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}
var h = new Harmony("autoanthony.test-combat-selection-lifetime");
h.Patch(AccessTools.PropertyGetter(typeof(CombatManager), nameof(CombatManager.IsOverOrEnding)),
    prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.CombatEnded)));
h.Patch(AccessTools.PropertyGetter(typeof(CombatManager), nameof(CombatManager.CurrentCombatId)),
    prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.CurrentCombat)));
foreach (var name in new[] { "FromHand", "FromHandForDiscard" })
    h.Patch(AccessTools.Method(typeof(CardSelectCmd), name),
        prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.Select)));
h.Patch(AccessTools.Method(typeof(CardSelectCmd), "FromHandForUpgrade"),
    prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.SelectUpgrade)));
h.Patch(AccessTools.Method(typeof(CardPileCmd), nameof(CardPileCmd.ShuffleIfNecessary)),
    prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.Shuffle)));
h.Patch(AccessTools.Method(typeof(CardCmd), nameof(CardCmd.AutoPlay)),
    prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.AutoPlay)));
var executor = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.ChaosOperationExecutor", true)!;
var run = DispatchProxy.Create<IRunState, RunProxy>();
var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
Field(player, typeof(Player), "_runState", run);
var combat = new CombatState(runState: run);
var creature = new Creature(player, 70, 70) { CombatState = combat };
Field(player, typeof(Player), "<Creature>k__BackingField", creature);
var state = (PlayerCombatState)RuntimeHelpers.GetUninitializedObject(typeof(PlayerCombatState));
var hand = new CardPile(PileType.Hand);
var draw = new CardPile(PileType.Draw);
Field(state, typeof(PlayerCombatState), "<Hand>k__BackingField", hand);
Field(state, typeof(PlayerCombatState), "<DrawPile>k__BackingField", draw);
Field(state, typeof(PlayerCombatState), "_player", player);
Field(player, typeof(Player), "<PlayerCombatState>k__BackingField", state);
List<CardModel> Cards(CardPile pile) =>
    (List<CardModel>)AccessTools.Field(typeof(CardPile), "_cards").GetValue(pile)!;
CardModel Card(CardPile? pile = null)
{
    var card = (CardModel)RuntimeHelpers.GetUninitializedObject(typeof(DefendDefect));
    Field(card, typeof(AbstractModel), "<IsMutable>k__BackingField", true);
    card.Owner = player;
    Cards(pile ?? hand).Add(card);
    return card;
}
var original = Card();
var prefs = new CardSelectorPrefs(CardSelectorPrefs.ExhaustSelectionPrompt, 1);
foreach (var name in new[] { "SelectFromHandIfAny", "SelectFromHandForDiscardIfAny" })
{
    Task<IEnumerable<CardModel>> Select()
    {
        var args = new List<object?> { new BlockingPlayerChoiceContext(), player, prefs, null, original };
        if (name == "SelectFromHandIfAny") args.Add(false);
        return (Task<IEnumerable<CardModel>>)AccessTools.Method(executor, name).Invoke(null, args.ToArray())!;
    }
    foreach (var reason in new[] { "death", "ending", "new owner combat", "new manager combat" })
    {
        Hooks.Ended = false;
        Hooks.Id = new(1);
        creature.CombatState = combat;
        Field(creature, typeof(Creature), "_currentHp", 70);
        Hooks.Answer = new();
        var pending = Select();
        Check(!pending.IsCompleted, name + " suspends on a real asynchronous choice");
        switch (reason)
        {
            case "death": Field(creature, typeof(Creature), "_currentHp", 0); break;
            case "ending": Hooks.Ended = true; break;
            case "new owner combat": creature.CombatState = new CombatState(runState: run); break;
            case "new manager combat": Hooks.Id = new(2); break;
        }
        Hooks.Answer.SetResult([]);
        Check(!(await pending).Any(), name + " does not force a card after " + reason);
    }
    Hooks.Ended = false;
    Hooks.Id = new(1);
    creature.CombatState = combat;
    Field(creature, typeof(Creature), "_currentHp", 70);
    Hooks.Answer = new();
    var valid = Select();
    var drawnWhilePaused = Card();
    Hooks.Answer.SetResult([drawnWhilePaused]);
    Check((await valid).Single() == drawnWhilePaused, name + " preserves live choices drawn while paused");
    Hooks.Answer = new();
    var count = Hooks.Choices;
    Hooks.Ended = true;
    Check(!(await Select()).Any() && Hooks.Choices == count,
        name + " does not start a new choice after combat has ended");

    Hooks.Ended = false;
    Hooks.Answer = new();
    var cancelled = Select();
    Hooks.Id = new(2);
    Hooks.Answer.SetCanceled();
    Check(!(await cancelled).Any(), name + " consumes cancellation only after its original combat is gone");

    Hooks.Answer = new();
    var cancelledInCombat = Select();
    Hooks.Answer.SetCanceled();
    try
    {
        await cancelledInCombat;
        throw new InvalidOperationException("Live selector cancellation was swallowed.");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("PASS " + name + " still propagates unexpected cancellation in a live combat");
    }
}
Hooks.Ended = false;
var selectHand = AccessTools.Method(executor, "SelectFromHandIfAny");
foreach (var restoreAfterSelection in new[] { false, true })
{
    Hooks.Answer = new();
    var pending = (Task<IEnumerable<CardModel>>)selectHand.Invoke(null,
        [new BlockingPlayerChoiceContext(), player, prefs, null, original, restoreAfterSelection])!;
    Check(ReferenceEquals(Hooks.SelectionSource, restoreAfterSelection ? null : original),
        restoreAfterSelection ? "in-place edits release holder ownership immediately"
            : "moving effects keep native source-owned hand holders");
    Hooks.Answer.SetResult([original]);
    Check((await pending).Single() == original, "hand holder ownership does not change the selected card");
}

Task<CardModel?> SelectUpgrade() => (Task<CardModel?>)AccessTools
    .Method(executor, "SelectFromHandForUpgradeIfAny")
    .Invoke(null, [new BlockingPlayerChoiceContext(), player, original])!;
var upgradeTarget = Card();
Hooks.Upgrade = new();
var movedUpgrade = SelectUpgrade();
Cards(hand).Remove(upgradeTarget);
Cards(draw).Add(upgradeTarget);
Hooks.Upgrade.SetResult(upgradeTarget);
Check(await movedUpgrade is null, "upgrade ignores a selected card that left the hand during the choice");
Hooks.Upgrade = new();
var cancelledUpgrade = SelectUpgrade();
Hooks.Ended = true;
Hooks.Upgrade.SetCanceled();
Check(await cancelledUpgrade is null, "an upgrade selector can cancel as combat ends");

Hooks.Ended = false;
Hooks.ShuffleAnswer = new();
var playFromDraw = (Task)AccessTools.Method(executor, "AutoPlayFromDrawPileSequentially").Invoke(null,
    [new BlockingPlayerChoiceContext(), player, 1, CardPilePosition.Top, true])!;
Check(!playFromDraw.IsCompleted, "draw-pile autoplay suspends for shuffle");
Hooks.Id = new(3);
Hooks.ShuffleAnswer.SetResult();
await playFromDraw;
Check(Hooks.Autoplays == 0 && !upgradeTarget.ExhaustOnNextPlay,
    "a stale shuffle does not autoplay or mark the old pile's card in the new combat");

var completeSelection = AccessTools.Method(executor, "CompleteMandatorySelection").MakeGenericMethod(typeof(int));
IReadOnlyList<int> Complete(int min, int max) => (IReadOnlyList<int>)completeSelection.Invoke(null,
    [new[] { 3, 1, 7, 2 }, new[] { 7, 7, 4, 2 }, min, max])!;
Check(Complete(3, 4).SequenceEqual([7, 2, 3]), "mandatory completion preserves choices and fills in pile order");
Check(Complete(0, 4).SequenceEqual([7, 2]) && Complete(0, 1).SequenceEqual([7]) && Complete(0, 0).Count == 0,
    "optional completion removes duplicate and invalid choices without adding cards");

var assembly = typeof(ChaosCardModel).Assembly;
var scopePatch = assembly.GetType("AutoAnthony.Patches.ChaosCardPlayChoiceContextScopePatch", true)!;
h.CreateClassProcessor(scopePatch).Patch();
var onPlayWrapper = AccessTools.Method(typeof(CardModel), nameof(CardModel.OnPlayWrapper));
new Harmony("autoanthony.test-other-card-play-mod").Patch(onPlayWrapper,
    prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.ReplaceCardPlay))
    { priority = Priority.First });
var choiceScope = assembly.GetType("AutoAnthony.ChaosChoiceContext", true)!;
var parentContext = new BlockingPlayerChoiceContext();
using ((IDisposable)AccessTools.Method(choiceScope, "Enter").Invoke(null, [parentContext])!)
{
    var missingContext = new ThrowingPlayerChoiceContext();
    var result = (Task)onPlayWrapper.Invoke(Card(), [missingContext, null, false, default(ResourceInfo), false])!;
    Check(ReferenceEquals(result, Hooks.ReplacementPlay.Task), "a skipped prefix preserves the other mod's play task");
    Check(ReferenceEquals(AccessTools.Method(choiceScope, "Resolve").Invoke(null, [missingContext, player.NetId]), parentContext),
        "a skipped prefix leaves the parent choice context intact");
    Hooks.ReplacementPlay.SetResult();
    await result;
}
Console.WriteLine("Combat selection lifetime regression passed. No game or user saves were accessed.");

public class RunProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method!.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null;
}
static class Hooks
{
    public static bool Ended;
    public static CombatId? Id = new(1);
    public static int Choices;
    public static AbstractModel? SelectionSource;
    public static TaskCompletionSource<IEnumerable<CardModel>> Answer = new();
    public static TaskCompletionSource<CardModel?> Upgrade = new();
    public static TaskCompletionSource ShuffleAnswer = new();
    public static int Autoplays;
    public static TaskCompletionSource ReplacementPlay = new();
    public static bool ReplaceCardPlay(ref Task __result)
    {
        __result = ReplacementPlay.Task;
        return false;
    }
    public static bool CombatEnded(ref bool __result) { __result = Ended; return false; }
    public static bool CurrentCombat(ref CombatId? __result) { __result = Id; return false; }
    public static bool Select(AbstractModel? source, ref Task<IEnumerable<CardModel>> __result)
    {
        Choices++;
        SelectionSource = source;
        __result = Answer.Task;
        return false;
    }
    public static bool SelectUpgrade(ref Task<CardModel?> __result)
    {
        __result = Upgrade.Task;
        return false;
    }
    public static bool Shuffle(ref Task __result)
    {
        __result = ShuffleAnswer.Task;
        return false;
    }
    public static bool AutoPlay(ref Task __result)
    {
        Autoplays++;
        __result = Task.CompletedTask;
        return false;
    }
}
