using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChaosCardGenerator;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace AutoAnthony;

/// <summary>
/// Optional run rule which applies a small, persistent rebalance pass after every second combat. The modifier is
/// stored in the run rather than consulting live settings, so saves and multiplayer peers keep the host's new-run
/// choice. All plans are derived from the run seed, combat ordinal and the ordered multiplayer deck multiset before
/// the local confirmation UI, so every peer applies the same run-wide pool mutation.
/// </summary>
public sealed class BalanceAdjustmentModifier : ModifierModel
{
    private const int GoldPerAdjustment = 8;
    private static readonly JsonSerializerOptions PoolStateJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly ConditionalWeakTable<RewardsSet, GoldQueued> RewardSets = new();
    private sealed class GoldQueued;
    private TaskCompletionSource? _rewardPreparation;
    private (string Payload, AddedPoolCard[] Entries)? _addedPoolCache;
    private (string Payload, HashSet<string> Entries)? _removedPoolCache;

    [SavedProperty] public int CompletedCombats { get; set; }
    [SavedProperty] public bool AdjustmentPending { get; set; }
    [SavedProperty] public string PendingCombatKey { get; set; } = string.Empty;
    // Read the old per-player acknowledgement so a partly applied legacy batch will not be planned again.
    [SavedProperty] public string ProcessedPlayerIds { get; set; } = string.Empty;
    [SavedProperty] public string ConfirmedRewardCombatKey { get; set; } = string.Empty;
    [SavedProperty] public int ConfirmedGoldRewards { get; set; }
    [SavedProperty] public string AddedPoolCardsPayload { get; set; } = string.Empty;
    [SavedProperty] public string RemovedPoolCardIds { get; set; } = string.Empty;

    public override LocString Title => new("main_menu_ui", "AUTO_ANTHONY_BIWEEKLY_BALANCE_ADJUSTMENTS");
    public override LocString Description => new("main_menu_ui",
        "AUTO_ANTHONY_BALANCE_ADJUSTMENT_MODIFIER_DESCRIPTION");

    public override Task AfterCombatEnd(CombatRoom room)
    {
        AssertMutable();
        CompletedCombats++;
        ClearPending();
        ConfirmedRewardCombatKey = string.Empty;
        ConfirmedGoldRewards = 0;
        if (CompletedCombats % 2 == 0 && room.Encounter.ShouldGiveRewards)
        {
            AdjustmentPending = true;
            PendingCombatKey = CombatKey(room, CompletedCombats);
        }
        return Task.CompletedTask;
    }

    internal bool HasPendingRewardBatch(CombatRoom room) =>
        AdjustmentPending && PendingCombatKey == CombatKey(room, CompletedCombats);

    internal async Task PrepareRewardBatch(CombatRoom room)
    {
        if (!HasPendingRewardBatch(room)) return;
        if (_rewardPreparation is { } pending)
        {
            await pending.Task;
            return;
        }

        var completion = new TaskCompletionSource();
        _rewardPreparation = completion;
        try
        {
            await ConfirmAndCommitBatch(room);
            completion.SetResult();
        }
        catch (OperationCanceledException exception)
        {
            completion.SetCanceled(exception.CancellationToken);
        }
        catch (Exception exception)
        {
            completion.SetException(exception);
        }
        finally
        {
            _rewardPreparation = null;
        }
        await completion.Task;
    }

    private async Task ConfirmAndCommitBatch(CombatRoom room)
    {
        AssertMutable();
        IReadOnlyList<BalanceAdjustmentPlan> plans = [];
        if (string.IsNullOrEmpty(ProcessedPlayerIds))
        {
            try
            {
                var seed = StableSeed(RunState.Rng.StringSeed, PendingCombatKey);
                plans = BalanceAdjustmentPlanner.CreatePlans(this, RunState.Players, seed);
            }
            catch (Exception exception)
            {
                Log.Error($"[AutoAnthony] Balance-adjustment planning failed; rewards will continue normally: {exception}");
            }
        }

        try
        {
            for (var index = 0; index < plans.Count; index++)
            {
                var plan = plans[index];
                if (!await BalanceAdjustmentOverlay.ShowAsync(plan.BeforePreview, plan.AfterPreview,
                        plan.LocalizationKey, index + 1, plans.Count))
                    throw new OperationCanceledException("The reward screen closed before balance adjustments were confirmed.");
                EnsureCurrentRoom(room);
            }

            // Keep the deck and pool untouched until the complete batch is confirmed. The native combat-end
            // checkpoint can then replay the same plans after an interruption, even if the player saw some previews.
            var applied = 0;
            foreach (var plan in plans)
            {
                EnsureCurrentRoom(room);
                try
                {
                    if (await plan.Apply()) applied++;
                }
                catch (Exception exception)
                {
                    Log.Error($"[AutoAnthony] Could not apply a confirmed balance adjustment: {exception}");
                }
            }

            EnsureCurrentRoom(room);
            ConfirmedRewardCombatKey = PendingCombatKey;
            ConfirmedGoldRewards = applied;
            ClearPending();
            // Checkpoint the deck, pool and gold entitlement together, before vanilla consumes the reward RNG.
            // SaveManager uses the normal host/singleplayer save policy and leaves clients' files alone.
            await SaveManager.Instance.SaveRun(room, saveProgress: false);
        }
        finally
        {
            foreach (var plan in plans) plan.ReleasePreview();
        }
    }

    public override Task BeforeCombatRewardOffered(RewardsSet rewards, CombatRoom room)
    {
        if (ConfirmedGoldRewards <= 0 || ConfirmedRewardCombatKey != CombatKey(room, CompletedCombats)
            || RewardSets.TryGetValue(rewards, out _))
            return Task.CompletedTask;

        RewardSets.Add(rewards, new GoldQueued());
        // Most options were generated after the pool changed. Existing room extras can have materialized cards
        // from an earlier hook, so refresh only those before the reward synchronizer receives the set.
        if (room.ExtraRewards.TryGetValue(rewards.Player, out var extras))
        {
            try { RefreshPreparedRewardCards(rewards, extras.OfType<CardReward>()); }
            catch (Exception exception)
            {
                Log.Error($"[AutoAnthony] Could not refresh pre-existing card rewards after balance adjustments: {exception}");
            }
        }
        for (var index = 0; index < ConfirmedGoldRewards; index++)
            rewards.Rewards.Add(new GoldReward(GoldPerAdjustment, rewards.Player));
        rewards.Rewards.Sort((left, right) => left.RewardsSetIndex.CompareTo(right.RewardsSetIndex));
        return Task.CompletedTask;
    }

    private void EnsureCurrentRoom(CombatRoom room)
    {
        if (!ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), RunState)
            || !ReferenceEquals(RunState.CurrentRoom, room))
            throw new OperationCanceledException("The run left the balance-adjustment reward room.");
    }

    private void ClearPending()
    {
        AdjustmentPending = false;
        PendingCombatKey = string.Empty;
        ProcessedPlayerIds = string.Empty;
    }

    internal static IReadOnlyList<ModifierModel> Configure(IReadOnlyList<ModifierModel> modifiers, bool enabled)
    {
        var result = modifiers.Where(modifier => modifier is not BalanceAdjustmentModifier).ToList();
        if (enabled)
            result.Add(ModelDb.Modifier<BalanceAdjustmentModifier>().ToMutable());
        return result;
    }

    private static string CombatKey(CombatRoom room, int ordinal) =>
        $"{room.CombatState.RunState.CurrentActIndex}:{room.CombatState.RunState.TotalFloor}:"
        + $"{room.CombatState.RunState.CurrentRoomCount}:{room.RoomType}:{ordinal}";

    private static int StableSeed(string runSeed, string combatKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{runSeed}|balance|{combatKey}|shared"));
        return BitConverter.ToInt32(bytes, 0);
    }

    internal Task<bool> ApplyDefinitionChange(ChaosCardModel source, GeneratedCard adjusted, string portraitPath)
    {
        AssertMutable();
        // Capture before changing the shared definition; matching after the mutation compares against a moving target.
        var matchingCards = MatchingDeckCards(source).ToArray();
        if (matchingCards.Length == 0) return Task.FromResult(false);
        var poolEntryId = source.BalancePoolEntryId;
        if (poolEntryId.Length > 0)
        {
            var additions = AddedPoolCards().ToList();
            var index = additions.FindIndex(entry => entry.EntryId == poolEntryId);
            if (index < 0)
                throw new InvalidOperationException($"Balance pool entry '{poolEntryId}' is not registered.");
            additions[index] = additions[index] with
            {
                CardPayload = CardTinkeringApi.SerializeCard(adjusted),
                PortraitPath = portraitPath
            };
            SaveAddedPoolCards(additions);
            foreach (var card in matchingCards)
            {
                card.ApplyFreeformDefinition(adjusted);
                card.FreeformPortraitPath = portraitPath;
                card.BalancePoolEntryId = poolEntryId;
                AutoAnthonyBalanceAdjustmentApi.NotifyDefinitionChanged(card);
            }
            return Task.FromResult(true);
        }

        if (!ChaosCardRegistry.TryGetGeneratedCardSlot(source.Id, out var character, out var slot))
        {
            var replacedExternalPool = ExternalComponentCharacterApi.TryReplaceRunPoolCard(source, adjusted);
            foreach (var card in matchingCards)
            {
                if (replacedExternalPool) card.RebindToSharedPoolDefinition();
                else
                {
                    card.ApplyFreeformDefinition(adjusted);
                    card.FreeformPortraitPath = portraitPath;
                }
                AutoAnthonyBalanceAdjustmentApi.NotifyDefinitionChanged(card);
            }
            return Task.FromResult(true);
        }

        ChaosRunDefinitions.ReplaceRunPoolCard(character, slot, adjusted);
        foreach (var card in matchingCards)
        {
            card.RebindToSharedPoolDefinition();
            AutoAnthonyBalanceAdjustmentApi.NotifyDefinitionChanged(card);
        }
        return Task.FromResult(true);
    }

    internal async Task<bool> ApplyRemoval(ChaosCardModel source)
    {
        AssertMutable();
        var matches = MatchingDeckCards(source).ToArray();
        var removedAny = false;
        try
        {
            foreach (var card in matches)
            {
                if (!card.IsRemovable) continue;
                var owner = card.Owner;
                var placeholder = owner.RunState.CreateCard(ModelDb.Card<DeprecatedCard>(), owner);
                CardModel? inserted = null;
                try
                {
                    var result = await CardPileCmd.Add(placeholder, PileType.Deck);
                    if (!result.success) continue;
                    inserted = result.cardAdded;
                    if (inserted is not DeprecatedCard) continue;
                    await CardPileCmd.RemoveFromDeck(card, showPreview: false);
                }
                catch (Exception exception) when (!ReferenceEquals(card.Pile, owner.Deck))
                {
                    Log.Warn($"[AutoAnthony] A deck observer failed after balance adjustment removed {card.Id}: {exception.Message}");
                    ReleaseDetachedCard(card);
                }
                finally
                {
                    if (ReferenceEquals(card.Pile, owner.Deck))
                    {
                        // A rejected replacement must leave the original intact. An observer can also throw
                        // after the placeholder joined the deck but before the old card was removed.
                        var staged = inserted ?? placeholder;
                        if (ReferenceEquals(staged.Pile, owner.Deck)) owner.Deck.RemoveInternal(staged, silent: true);
                        ReleaseDetachedCard(staged);
                    }
                    else
                    {
                        removedAny = true;
                    }
                    if (!ReferenceEquals(placeholder, inserted)) ReleaseDetachedCard(placeholder);
                }
            }
        }
        finally
        {
            if (removedAny) RetirePoolEntry(source);
        }
        return removedAny;
    }

    private void RetirePoolEntry(ChaosCardModel source)
    {
        if (source.BalancePoolEntryId.Length > 0)
        {
            SaveAddedPoolCards(AddedPoolCards().Where(entry => entry.EntryId != source.BalancePoolEntryId));
            return;
        }
        var removed = new HashSet<string>(RemovedPoolIds(), StringComparer.Ordinal);
        removed.Add(source.Id.ToString());
        RemovedPoolCardIds = JsonSerializer.Serialize(removed.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            PoolStateJsonOptions);
    }

    internal static void ReleaseDetachedCard(CardModel card)
    {
        if (card.Owner is { } owner && card.Pile is null && owner.RunState.ContainsCard(card))
            owner.RunState.RemoveCard(card);
    }

    internal string CreatePoolEntryId(GeneratedCard card, int nonce)
    {
        var ordinal = AddedPoolCards().Count;
        var payload = CardTinkeringApi.SerializeCard(card);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{RunState.Rng.StringSeed}|{PendingCombatKey}|addition|{ordinal}|{nonce}|{payload}"));
        return Convert.ToHexString(hash)[..24];
    }

    internal async Task<bool> ApplyAddition(ChaosCardModel card, string profileId, string poolEntryId)
    {
        AssertMutable();
        var additions = AddedPoolCards().ToList();
        if (additions.Any(entry => entry.EntryId == poolEntryId)) return false;
        var owner = card.Owner;
        var entry = new AddedPoolCard(poolEntryId, profileId, card.Pool.Id.ToString(),
            CardTinkeringApi.SerializeCard(card.Generated), card.EffectivePortraitDefinition.PortraitPath);
        card.BalancePoolEntryId = poolEntryId;
        ChaosCardModel? inserted = null;
        try
        {
            var result = await CardPileCmd.Add(card, PileType.Deck);
            if (result.success) inserted = result.cardAdded as ChaosCardModel;
        }
        catch (Exception exception) when (ReferenceEquals(card.Pile, owner.Deck))
        {
            Log.Warn($"[AutoAnthony] A deck observer failed after balance adjustment added {card.Id}: {exception.Message}");
        }
        finally
        {
            // A late observer can throw after the native add committed. Also respect effects which replace
            // newly acquired cards, so a different result never publishes an unowned generated definition.
            inserted ??= card;
            if (inserted.BalancePoolEntryId == poolEntryId && ReferenceEquals(inserted.Pile, owner.Deck))
            {
                additions.Add(entry);
                SaveAddedPoolCards(additions);
            }
        }
        return inserted.BalancePoolEntryId == poolEntryId && ReferenceEquals(inserted.Pile, owner.Deck);
    }

    // Do not persist a WithFilter delegate in CardReward.Options: native ToSerializable explicitly rejects it.
    // Retired identities are replaced in the late materialized-options hook instead.

    public override IEnumerable<CardModel> ModifyMerchantCardPool(Player player, IEnumerable<CardModel> options)
    {
        var removed = RemovedPoolIds();
        return removed.Count == 0 ? options : options.Where(card => !removed.Contains(card.Id.ToString()));
    }

    public override bool TryModifyCardRewardOptionsLate(Player player,
        List<CardCreationResult> cardRewardOptions, CardCreationOptions creationOptions)
    {
        var additions = AddedPoolCards();
        var changed = ReplaceRetiredRewardCards(player, cardRewardOptions, creationOptions);
        if (additions.Count == 0) return changed;
        var availablePoolIds = creationOptions.CardPools.Select(pool => pool.Id.ToString())
            .ToHashSet(StringComparer.Ordinal);
        var baseCards = creationOptions.GetPossibleCards(player).ToArray();
        var chosenAdditions = new HashSet<string>(StringComparer.Ordinal);
        var rng = creationOptions.RngOverride ?? player.PlayerRng.Rewards;

        foreach (var result in cardRewardOptions)
        {
            var candidates = additions.Where(entry => !chosenAdditions.Contains(entry.EntryId)
                                                       && availablePoolIds.Contains(entry.PoolId))
                .Where(entry => ToGameRarity(entry.Definition.Rarity) == result.Card.Rarity
                                && ToGameType(entry.Definition.Type) == result.Card.Type)
                .ToList();
            if (candidates.Count == 0) continue;
            if (creationOptions.CardPoolFilter is { } filter)
                candidates.RemoveAll(candidate => !AdditionPassesFilter(player, candidate, filter));
            if (candidates.Count == 0) continue;

            var baseCount = baseCards.Count(card => card.Rarity == result.Card.Rarity
                                                    && card.Type == result.Card.Type);
            var roll = rng.NextInt(Math.Max(1, baseCount + candidates.Count));
            if (roll < baseCount) continue;
            var selected = candidates[roll - baseCount];
            if (!TryReplaceRewardCard(result, () => CreateAddedPoolCard(player, selected))) continue;
            chosenAdditions.Add(selected.EntryId);
            changed = true;
        }
        return changed;
    }

    private bool ReplaceRetiredRewardCards(Player player, List<CardCreationResult> results,
        CardCreationOptions options)
    {
        var removed = RemovedPoolIds();
        if (removed.Count == 0) return false;
        var changed = false;
        var used = results.Where(result => !removed.Contains(result.Card.Id.ToString()))
            .Select(result => result.Card.Id).ToHashSet();
        var candidates = options.GetPossibleCards(player)
            .Where(card => !removed.Contains(card.Id.ToString())).ToArray();
        var rng = options.RngOverride ?? player.PlayerRng.Rewards;
        foreach (var result in results.ToArray())
        {
            if (!removed.Contains(result.Card.Id.ToString())) continue;
            var available = candidates.Where(card => !used.Contains(card.Id)).ToArray();
            if (TryReplaceRetiredRewardCard(player, result, available, rng)) used.Add(result.Card.Id);
            else results.Remove(result);
            changed = true;
        }
        return changed;
    }

    private static bool TryReplaceRetiredRewardCard(Player player, CardCreationResult result, CardModel[] available, Rng rng)
    {
        if (available.Length == 0) return false;
        var rarity = result.Card.Rarity;
        var sameRarity = available.Where(card => card.Rarity == rarity).ToArray();
        var preferred = sameRarity.Length > 0 ? sameRarity : available;
        var start = rng.NextInt(preferred.Length);
        // The first choice uses the original RNG roll. Further candidates are tried in pool order, so recovery
        // does not shift the reward RNG for another option or a subsequent room.
        for (var offset = 0; offset < preferred.Length; offset++)
        {
            var candidate = preferred[(start + offset) % preferred.Length];
            if (TryReplaceRewardCard(result, () => ChaosCardMaterializer.Create(candidate, player, run: player.RunState)))
                return true;
        }
        if (sameRarity.Length == 0) return false;
        foreach (var candidate in available)
            if (candidate.Rarity != rarity
                && TryReplaceRewardCard(result, () => ChaosCardMaterializer.Create(candidate, player, run: player.RunState)))
                return true;
        return false;
    }

    private void RefreshPreparedRewardCards(RewardsSet rewards, IEnumerable<CardReward> extras)
    {
        foreach (var reward in extras)
        {
            if (!rewards.Rewards.Contains(reward)) continue;
            var additions = AddedPoolCards().ToDictionary(entry => entry.EntryId, StringComparer.Ordinal);
            var results = (List<CardCreationResult>)AccessTools.Field(typeof(CardReward), "_cards")
                .GetValue(reward)!;
            var options = (CardCreationOptions)AccessTools.PropertyGetter(typeof(CardReward), "Options")
                .Invoke(reward, null)!;
            results.RemoveAll(result => result.Card is ChaosCardModel { BalancePoolEntryId.Length: > 0 } added
                && !additions.ContainsKey(added.BalancePoolEntryId));
            ReplaceRetiredRewardCards(rewards.Player, results, options);
            if (results.Count == 0)
            {
                rewards.Rewards.Remove(reward);
                continue;
            }
            foreach (var card in reward.Cards.OfType<ChaosCardModel>())
            {
                if (card.BalancePoolEntryId.Length > 0)
                {
                    if (!additions.TryGetValue(card.BalancePoolEntryId, out var entry)) continue;
                    card.ApplyFreeformDefinition(entry.Definition);
                    card.FreeformPortraitPath = entry.PortraitPath;
                }
                else if (!card.HasTinkeredDefinition) card.RebindToSharedPoolDefinition();
            }
        }
    }

    private IEnumerable<ChaosCardModel> MatchingDeckCards(ChaosCardModel source)
    {
        // A slot ID is only the shared pool identity. Card Tinkering may give one physical copy a different
        // structured definition while retaining that ID. Match the full effective definition as well so a pool
        // rebalance never erases an independently edited copy.
        var definition = source.Generated;
        var entryId = source.BalancePoolEntryId;
        string? sourcePayload = null;
        return RunState.Players.SelectMany(player => player.Deck.Cards.OfType<ChaosCardModel>())
            .Where(card => card.BalancePoolEntryId == entryId && (entryId.Length > 0 || card.Id == source.Id)
                && (ReferenceEquals(card.Generated, definition) || CardTinkeringApi.SerializeCard(card.Generated)
                    == (sourcePayload ??= CardTinkeringApi.SerializeCard(definition))));
    }

    internal bool IsAdjustablePoolRepresentative(ChaosCardModel card)
    {
        if (card.BalancePoolEntryId.Length == 0)
            return !card.HasTinkeredDefinition;
        var entry = AddedPoolCards().FirstOrDefault(candidate => candidate.EntryId == card.BalancePoolEntryId);
        return entry is not null
               && CardTinkeringApi.SerializeCard(card.Generated) == entry.CardPayload;
    }

    private IReadOnlyList<AddedPoolCard> AddedPoolCards()
    {
        var payload = AddedPoolCardsPayload;
        if (_addedPoolCache is { } cache && cache.Payload == payload) return cache.Entries;
        AddedPoolCard[] decoded;
        try
        {
            decoded = string.IsNullOrWhiteSpace(payload) ? []
                : JsonSerializer.Deserialize<AddedPoolCard[]>(payload, PoolStateJsonOptions) ?? [];
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Ignoring invalid balance-adjustment added-pool state: {exception.Message}");
            decoded = [];
        }

        var valid = new List<AddedPoolCard>(decoded.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in decoded)
        {
            if (entry is null || string.IsNullOrEmpty(entry.EntryId) || string.IsNullOrEmpty(entry.PoolId)
                || seen.Contains(entry.EntryId)) continue;
            try
            {
                var cardPayload = entry.CardPayload;
                var definition = OperationRuntimeSpecCompiler.Attach(CardTinkeringApi.DeserializeCard(cardPayload));
                var profileId = string.IsNullOrWhiteSpace(entry.ProfileId)
                    ? ComponentProfileRequest.BuiltInId(definition.Character) : entry.ProfileId;
                if (profileId == ComponentProfileRequest.BuiltInId(definition.Character))
                    definition = ChaosPoolSnapshot.RestorePoolNameTags(definition, ref cardPayload);
                valid.Add(entry with { ProfileId = profileId, Definition = definition, CardPayload = cardPayload });
                seen.Add(entry.EntryId);
            }
            catch (Exception exception)
            {
                Log.Warn($"[AutoAnthony] Ignoring unreadable balance-adjustment card {entry.EntryId}: {exception.Message}");
            }
        }
        var entries = valid.ToArray();
        _addedPoolCache = (payload, entries);
        return entries;
    }

    private void SaveAddedPoolCards(IEnumerable<AddedPoolCard> additions) =>
        AddedPoolCardsPayload = JsonSerializer.Serialize(additions.ToArray(), PoolStateJsonOptions);

    private IReadOnlySet<string> RemovedPoolIds()
    {
        var payload = RemovedPoolCardIds;
        if (_removedPoolCache is { } cache && cache.Payload == payload) return cache.Entries;
        string[] ids;
        try
        {
            ids = string.IsNullOrWhiteSpace(payload) ? []
                : JsonSerializer.Deserialize<string[]>(payload, PoolStateJsonOptions) ?? [];
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Ignoring invalid balance-adjustment removed-pool state: {exception.Message}");
            ids = [];
        }
        var entries = ids.ToHashSet(StringComparer.Ordinal);
        _removedPoolCache = (payload, entries);
        return entries;
    }

    private static ChaosCardModel CreateAddedPoolCard(Player player, AddedPoolCard entry)
    {
        var created = AutoAnthonyFreeformCardApi.CreateForDeck(player, entry.ProfileId, entry.Definition, entry.PortraitPath);
        created.BalancePoolEntryId = entry.EntryId;
        return created;
    }

    private static bool AdditionPassesFilter(Player player, AddedPoolCard entry, Func<CardModel, bool> filter)
    {
        try
        {
            var preview = AutoAnthonyFreeformCardApi.CreatePreview(player, entry.ProfileId, entry.Definition, entry.PortraitPath);
            preview.BalancePoolEntryId = entry.EntryId;
            return filter(preview);
        }
        catch (Exception exception)
        {
            Log.Warn($"[AutoAnthony] Skipped incompatible reward candidate {entry.EntryId}: {exception.Message}");
            return false;
        }
    }

    private static bool TryReplaceRewardCard(CardCreationResult result, Func<CardModel> create)
    {
        CardModel? replacement = null;
        try
        {
            replacement = create();
            if (!TryCopyRewardCardState(result.Card, replacement)) return false;
            result.ModifyCard(replacement);
            return true;
        }
        catch (Exception exception)
        {
            if (replacement is not null && ReferenceEquals(result.Card, replacement)) return true;
            Log.Warn($"[AutoAnthony] Could not replace one balance-adjustment card reward: {exception.Message}");
            return false;
        }
        finally
        {
            if (replacement is not null && !ReferenceEquals(result.Card, replacement)) ReleaseDetachedCard(replacement);
        }
    }

    private static bool TryCopyRewardCardState(CardModel source, CardModel target)
    {
        var upgradeLevel = source.CurrentUpgradeLevel;
        if (target.CurrentUpgradeLevel > upgradeLevel || upgradeLevel > target.MaxUpgradeLevel
            || upgradeLevel > target.CurrentUpgradeLevel && target is ChaosCardModel { Generated.Upgrade: null })
            return false;
        if (source.Enchantment is { } enchantment)
        {
            if (!enchantment.CanEnchant(target)) return false;
            var copy = EnchantmentModel.FromSerializable(enchantment.ToSerializable());
            target.EnchantInternal(copy, enchantment.Amount);
            target.Enchantment!.ModifyCard();
            target.FinalizeUpgradeInternal();
        }
        for (var level = target.CurrentUpgradeLevel; level < upgradeLevel; level++)
        {
            if (!target.IsUpgradable) return false;
            target.UpgradeInternal();
            target.FinalizeUpgradeInternal();
        }
        return true;
    }

    private static CardRarity ToGameRarity(GeneratedRarity rarity) => rarity switch
    {
        GeneratedRarity.Basic => CardRarity.Basic,
        GeneratedRarity.Common => CardRarity.Common,
        GeneratedRarity.Uncommon => CardRarity.Uncommon,
        GeneratedRarity.Rare => CardRarity.Rare,
        GeneratedRarity.Ancient => CardRarity.Ancient,
        _ => CardRarity.Common
    };

    private static CardType ToGameType(GeneratedCardType type) => type switch
    {
        GeneratedCardType.Attack => CardType.Attack,
        GeneratedCardType.Skill => CardType.Skill,
        GeneratedCardType.Power => CardType.Power,
        _ => CardType.Skill
    };

    private sealed record AddedPoolCard(string EntryId, string ProfileId, string PoolId,
        string CardPayload, string PortraitPath)
    {
        [JsonIgnore] public GeneratedCard Definition { get; init; } = null!;
    }
}

internal sealed record BalanceAdjustmentPlan(
    CardModel? BeforePreview,
    CardModel AfterPreview,
    string LocalizationKey,
    Func<Task<bool>> Apply)
{
    internal void ReleasePreview() => BalanceAdjustmentModifier.ReleaseDetachedCard(AfterPreview);
}
