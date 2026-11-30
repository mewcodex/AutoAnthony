using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace AutoAnthony.Patches;

internal sealed record HistoricalCardBinding(ChaosCardDefinition Definition, bool AncientFuel, bool NumericRandomMode);

internal static class RunHistoryCards
{
    internal sealed record Page(ChaosHistorySnapshotRestore? Snapshot)
    {
        internal bool TryGetGeneratedSlot(ModelId id, out ChaosCardDefinition? definition)
        {
            definition = null;
            if (!ChaosCardRegistry.TryGetGeneratedCardSlot(id, out var character, out var slot)) return false;
            if (Snapshot is { } snapshot && snapshot.Cards.TryGetValue(character, out var pool))
                pool.TryGetValue(slot, out definition);
            return true;
        }
    }

    internal readonly record struct PendingCard(ModelId? Id, HistoricalCardBinding? Binding);

    // History can be hidden while the player inspects a card, then shown again without DisplayRun. Retain
    // the page for that deck node until navigation replaces it or the node is no longer referenced.
    private static readonly ConditionalWeakTable<NDeckHistory, Page> Pages = new();
    [ThreadStatic] internal static Page? CurrentPage;
    [ThreadStatic] internal static PendingCard Pending;

    internal static void SetPage(NDeckHistory deck, RunHistory history) => Pages.AddOrUpdate(deck, ReadPage(history));

    internal static Page? PageFor(NDeckHistory deck) => Pages.TryGetValue(deck, out var page) ? page : null;

    internal static void ClearPage(NDeckHistory deck) => Pages.Remove(deck);

    private static Page ReadPage(RunHistory history)
    {
        var payload = ChaosPoolSnapshot.ReadFrom(history);
        if (string.IsNullOrWhiteSpace(payload)) return new Page(null);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var stopwatch = Stopwatch.StartNew();
#endif
        var characters = ChaosCharacterMapping.From(history);
        if (!ChaosPoolSnapshot.TryRestoreForHistory(payload, characters, history.Seed, out var snapshot, out var failure))
        {
            Log.Warn("[AutoAnthony] Could not read run-history card definitions. Generated cards without saved "
                     + $"definitions use the missing-card placeholder. {failure}");
            return new Page(null);
        }

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var restored = snapshot.Cards.Values.Sum(cards => cards.Count);
        Log.Info($"[AutoAnthony.Perf] Read run-history card snapshot in {stopwatch.ElapsedMilliseconds} ms: "
                 + $"savedVersion={snapshot.SavedVersion}, restored={restored}, rejected={snapshot.RejectedCards}.");
#endif
        return new Page(snapshot);
    }
}

[HarmonyPatch(typeof(NRunHistory), "DisplayRun")]
internal static class GeneratedCardHistorySnapshotPatch
{
    private static void Prefix(NDeckHistory ____deckHistory, RunHistory history) =>
        RunHistoryCards.SetPage(____deckHistory, history);
}

[HarmonyPatch(typeof(NSubmenu), nameof(NSubmenu.OnSubmenuClosed))]
internal static class GeneratedCardHistorySnapshotCleanupPatch
{
    private static readonly AccessTools.FieldRef<NRunHistory, NDeckHistory> DeckHistory =
        AccessTools.FieldRefAccess<NRunHistory, NDeckHistory>("_deckHistory");

    private static void Postfix(NSubmenu __instance)
    {
        if (__instance is NRunHistory history && DeckHistory(history) is { } deck)
            RunHistoryCards.ClearPage(deck);
    }
}

[HarmonyPatch(typeof(NDeckHistory), nameof(NDeckHistory.LoadDeck))]
internal static class GeneratedCardHistoryScopePatch
{
    private static void Prefix(NDeckHistory __instance, out RunHistoryCards.Page? __state)
    {
        __state = RunHistoryCards.CurrentPage;
        RunHistoryCards.CurrentPage = RunHistoryCards.PageFor(__instance);
    }

    private static void Finalizer(RunHistoryCards.Page? __state) => RunHistoryCards.CurrentPage = __state;
}

[HarmonyPatch(typeof(SaveUtil), nameof(SaveUtil.CardOrDeprecated))]
internal static class GeneratedCardHistoryPlaceholderPatch
{
    private static bool Prefix(ModelId id, ref CardModel __result)
    {
        if (RunHistoryCards.CurrentPage?.TryGetGeneratedSlot(id, out var definition) != true
            || definition is not null) return true;
        __result = ModelDb.Card<DeprecatedCard>();
        return false;
    }
}

// Native loading applies saved properties, enchantments and upgrades after ToMutable. Supply the historical
// definition at that clone boundary so all three are interpreted against the same historical card.
[HarmonyPatch(typeof(CardModel), nameof(CardModel.FromSerializable))]
internal static class GeneratedCardHistoryCloneScopePatch
{
    private static void Prefix(SerializableCard save, out RunHistoryCards.PendingCard __state)
    {
        __state = RunHistoryCards.Pending;
        RunHistoryCards.Pending = default;
        var page = RunHistoryCards.CurrentPage;
        if (save.Id is not { } id || page?.Snapshot is not { } snapshot
            || !page.TryGetGeneratedSlot(id, out var definition) || definition is null) return;
        RunHistoryCards.Pending = new RunHistoryCards.PendingCard(id,
            new HistoricalCardBinding(definition, snapshot.AncientFuel, snapshot.NumericRandomMode));
    }

    private static void Finalizer(RunHistoryCards.PendingCard __state) => RunHistoryCards.Pending = __state;
}

internal sealed class HistoricalCardDescription(LocString original, ChaosCardModel card)
    : LocString(original.LocTable, original.LocEntryKey)
{
    internal string GetText()
    {
        var chinese = LocManager.Instance?.Language is "zhs" or "zht";
        return ChaosRuntimeDescriptionCache.GetFormatted(card, chinese);
    }
}

[HarmonyPatch(typeof(CardModel), nameof(CardModel.Description), MethodType.Getter)]
internal static class HistoricalCardDescriptionPatch
{
    private static void Postfix(CardModel __instance, ref LocString __result)
    {
        if (__instance is not ChaosCardModel { IsHistoricalCard: true } card) return;
        var description = new HistoricalCardDescription(__result, card);
        foreach (var (key, value) in __result.Variables) description.AddObj(key, value);
        __result = description;
    }
}

[HarmonyPatch(typeof(LocString), nameof(LocString.GetRawText))]
internal static class HistoricalCardDescriptionTextPatch
{
    private static bool Prefix(LocString __instance, ref string __result)
    {
        if (__instance is not HistoricalCardDescription description) return true;
        __result = description.GetText();
        return false;
    }
}
