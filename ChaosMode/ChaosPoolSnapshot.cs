using System.IO.Compression;
using System.Globalization;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChaosCardGenerator;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace AutoAnthony;

public sealed class ChaosPoolSnapshotModifier : ModifierModel
{
    // Registering this property with ModelIdSerializationCache makes the manually attached snapshot marker
    // legal in both JSON saves and multiplayer packets.
    [SavedProperty]
    public string PoolSnapshot { get; set; } = string.Empty;

    [SavedProperty]
    public string SurpriseKnowledge { get; set; } = string.Empty;

    // A transient copy of this modifier is also used as a versioned lobby configuration carrier. The host
    // appends it to the vanilla begin-run message and every peer removes it before RunState is constructed.
    // This keeps local settings from silently producing different generated pools in the same lobby.
    [SavedProperty]
    public bool MultiplayerGenerationModeSpecified { get; set; }

    [SavedProperty]
    public bool MultiplayerModEnabled { get; set; }

    [SavedProperty]
    public bool MultiplayerAddGeneratedCardsSpecified { get; set; }

    [SavedProperty]
    public bool MultiplayerAddGeneratedCards { get; set; }

    [SavedProperty]
    public bool MultiplayerUltimateChaos { get; set; }

    [SavedProperty]
    public bool MultiplayerReplaceStartingCardsSpecified { get; set; }

    [SavedProperty]
    public bool MultiplayerReplaceStartingCards { get; set; }

    [SavedProperty]
    public bool MultiplayerNumericBalanceOptimizationSpecified { get; set; }

    [SavedProperty]
    public bool MultiplayerNumericBalanceOptimization { get; set; }

    [SavedProperty]
    public bool MultiplayerNumericRandomMode { get; set; }

    [SavedProperty]
    public bool MultiplayerPreserveOriginalCards { get; set; }

    [SavedProperty]
    public bool MultiplayerRandomCardArtSpecified { get; set; }

    [SavedProperty]
    public bool MultiplayerRandomCardArt { get; set; }

    [SavedProperty]
    public bool MultiplayerBiweeklyBalanceAdjustmentsSpecified { get; set; }

    [SavedProperty]
    public bool MultiplayerBiweeklyBalanceAdjustments { get; set; }

    // Vanilla's begin-run message carries the gameplay checksum. Current peers transfer and validate the
    // host's complete snapshot before that message. Older peers can regenerate and compare the checksum.
    [SavedProperty]
    public string MultiplayerGenerationFingerprint { get; set; } = string.Empty;

    // The property-name registry used by multiplayer SavedProperties is populated from [SavedProperty] members.
    // Ghost Seed writes this marker onto selected SerializableCards (rather than this modifier) so an otherwise
    // non-serializable local keyword survives autosaves, reloads, and peer card transfer.
    [SavedProperty]
    public bool GhostSeedEthereal { get; set; }

    public override bool ShouldReceiveCombatHooks => false;
}

public sealed record ChaosPoolRestoreReport(string SavedVersion, bool VersionChanged,
    int RestoredCards, int RegeneratedCards, string? Failure = null);

internal sealed record ChaosHistorySnapshotRestore(
    string SavedVersion,
    bool AncientFuel,
    bool UltimateChaos,
    bool ReplaceStartingCards,
    bool NumericBalanceOptimization,
    bool NumericRandomMode,
    bool PreserveOriginalCards,
    IReadOnlyDictionary<GeneratedCharacter, IReadOnlyDictionary<int, ChaosCardDefinition>> Cards,
    int RejectedCards);

public static class ChaosPoolSnapshot
{
    public const string ModVersion = "0.3.195";
    private const int SchemaVersion = 10;
    // Schema 1-4 predate the stable all-pool/run-mode layout. They remain readable for historical card display,
    // but resuming one as a live run now regenerates the pool instead of retaining increasingly fragile gameplay
    // migration branches. Schema 5 is the oldest live-save contract maintained by current releases.
    private const int MinimumLiveSchemaVersion = 5;
    internal const string PayloadProperty = "PoolSnapshot";
    private const string SurpriseKnowledgeProperty = "SurpriseKnowledge";
    internal const string Prefix = "AA1:";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record PoolEnvelope(GeneratedCharacter Character, IReadOnlyList<ChaosCardDefinition> Cards);
    private sealed record Envelope(int Schema, string ModVersion, IReadOnlyList<GeneratedCharacter> ActiveCharacters,
        string Seed, bool AncientFuel, bool UltimateChaos, bool ReplaceStartingCards,
        bool NumericBalanceOptimization,
        bool NumericRandomMode,
        bool PreserveOriginalCards,
        IReadOnlyList<PoolEnvelope> Pools, bool? RandomCardArt = null, string? GenerationRules = null);
    internal sealed record CachedRunPayload(IReadOnlyList<GeneratedCharacter> ActiveCharacters, string Seed,
        LiveRunOptions Options,
        IReadOnlyList<IReadOnlyList<ChaosCardDefinition>> PoolReferences, string Payload,
        string? RestoredPayload = null);

    private static readonly object PayloadCacheGate = new();
    private static readonly Lazy<IReadOnlySet<string>> SupportedTemplates = new(BuildSupportedTemplates,
        LazyThreadSafetyMode.ExecutionAndPublication);
    private static CachedRunPayload? _cachedRunPayload;

    public static SerializableModifier ToSerializableModifier(GeneratedCharacter activeCharacter, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools) =>
        ToSerializableModifier([activeCharacter], seed, pools);

    public static SerializableModifier ToSerializableModifier(IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools)
    {
        return CreateSerializableModifier(EncodeRunPools(NormalizeCharacters(activeCharacters), seed,
            pools, ChaosRunDefinitions.CurrentOptions));
    }

    /// <summary>
    /// New multiplayer runs use the host's immutable all-pool payload as their authoritative card database.
    /// The lobby player list can still contain RandomCharacter at this point, so recipients rebind only the
    /// active-character metadata after vanilla resolves those choices; card definitions and run-mode flags stay
    /// byte-for-byte host-authored.
    /// </summary>
    internal static string GetAuthoritativeMultiplayerPayload(
        IReadOnlyCollection<GeneratedCharacter> provisionalActiveCharacters,
        string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools,
        LiveRunOptions? preparedOptions = null) =>
        EncodeRunPools(NormalizeCharacters(provisionalActiveCharacters), seed, pools,
            preparedOptions ?? ChaosRunDefinitions.CurrentOptions);

    private static string EncodeRunPools(IReadOnlyList<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools, LiveRunOptions options)
    {
        var ordered = ChaosRunDefinitions.SupportedPools
            .Select(character => CreatePoolEnvelope(character, pools[character])).ToArray();
        return Encode(new Envelope(SchemaVersion, ModVersion, activeCharacters, seed, options.AncientFuel,
            options.UltimateChaos, options.ReplaceStartingCards, options.NumericBalanceOptimization,
            options.NumericRandomMode, options.PreserveOriginalCards, ordered, options.RandomCardArt, options.GenerationRules));
    }

    internal static string RebindMultiplayerActiveCharacters(string payload,
        IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed)
    {
        using var document = Decode(payload);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetInt32() != SchemaVersion)
            throw new InvalidDataException("The host sent an unsupported multiplayer pool snapshot schema.");
        if (!string.Equals(root.GetProperty("seed").GetString(), seed, StringComparison.Ordinal))
            throw new InvalidDataException("The host multiplayer pool snapshot uses a different run seed.");
        var envelope = root.Deserialize<Envelope>(JsonOptions)
            ?? throw new JsonException("The host multiplayer pool snapshot was empty.");
        return Encode(envelope with { ActiveCharacters = NormalizeCharacters(activeCharacters) });
    }

    internal static string MultiplayerFingerprint(string payload)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..16];
    }

    /// <summary>
    /// Stable gameplay-only identity used by the lightweight multiplayer start protocol. Presentation fields
    /// (localized text, names, portraits and VFX) are intentionally excluded so cosmetic card-art differences
    /// cannot prevent otherwise compatible peers from starting a run.
    /// </summary>
    internal static string MultiplayerGameplayFingerprint(
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools)
    {
        var builder = new StringBuilder(256 * 1024);
        foreach (var character in ChaosRunDefinitions.SupportedPools)
        {
            AppendFingerprintInt(builder, (int)character).Append(':');
            foreach (var definition in pools[character].OrderBy(definition => definition.Slot))
            {
                var card = definition.Card;
                AppendFingerprintInt(builder, definition.Slot).Append('|');
                AppendFingerprintInt(builder, card.Cost).Append('|');
                AppendFingerprintInt(builder, card.StarCost).Append('|')
                    .Append(card.HasStarCostX ? '1' : '0').Append('|')
                    ;
                AppendFingerprintInt(builder, (int)card.Type).Append('|');
                AppendFingerprintInt(builder, (int)card.Target).Append('|');
                AppendFingerprintInt(builder, (int)card.Rarity).Append('|')
                    .Append(card.UnifiedChaos ? '1' : '0').Append('|');
                foreach (var tag in card.Tags.OrderBy(tag => tag))
                    AppendFingerprintInt(builder, (int)tag).Append(',');
                builder.Append('|');
                foreach (var keyword in (card.CustomKeywords ?? []).OrderBy(id => id, StringComparer.Ordinal))
                    AppendFingerprintToken(builder, keyword);
                builder.Append('|');
                for (var operationIndex = 0; operationIndex < card.Operations.Count; operationIndex++)
                {
                    var operation = card.Operations[operationIndex];
                    AppendFingerprintToken(builder, operation.Template);
                    AppendFingerprintInt(builder, (int)operation.Scope).Append('|')
                        .Append(operation.RequiresSingleTarget ? '1' : '0').Append('|');
                    AppendFingerprintToken(builder, operation.CardTargetSlot);
                    AppendFingerprintToken(builder, operation.DerivativeId);
                    AppendFingerprintToken(builder, operation.DerivativeEnchantmentId);
                    AppendFingerprintToken(builder, operation.OrbSourceId);
                    AppendFingerprintToken(builder, operation.OrbOutputId);
                    builder.Append(operation.DerivativeEnchantmentAmount?.ToString(CultureInfo.InvariantCulture)
                                   ?? "-").Append('|');
                    foreach (var parameter in operation.Parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        AppendFingerprintToken(builder, parameter.Key);
                        AppendFingerprintInt(builder, parameter.Value).Append(',');
                    }
                    builder.Append('|');
                    var spec = definition.RuntimeSpecs is { Count: > 0 }
                               && operationIndex < definition.RuntimeSpecs.Count
                        ? definition.RuntimeSpecs[operationIndex]
                        : OperationRuntimeSpecCompiler.RequireStructured(operation);
                    AppendFingerprintToken(builder, spec.StableSignature());
                    builder.Append(';');
                }
                builder.Append('|');
                if (card.Upgrade is { } upgrade)
                {
                    AppendFingerprintInt(builder, upgrade.UpgradedCost).Append('|')
                        .Append(upgrade.UpgradedStarCost?.ToString(CultureInfo.InvariantCulture) ?? "-")
                        .Append('|');
                    foreach (var tag in upgrade.AddedKeywords.OrderBy(tag => tag))
                        AppendFingerprintInt(builder.Append('+'), (int)tag).Append(',');
                    foreach (var tag in (upgrade.RemovedKeywords ?? []).OrderBy(tag => tag))
                        AppendFingerprintInt(builder.Append('-'), (int)tag).Append(',');
                    foreach (var keyword in (upgrade.AddedCustomKeywords ?? []).OrderBy(id => id, StringComparer.Ordinal))
                    {
                        builder.Append('+');
                        AppendFingerprintToken(builder, keyword);
                    }
                    foreach (var keyword in (upgrade.RemovedCustomKeywords ?? []).OrderBy(id => id, StringComparer.Ordinal))
                    {
                        builder.Append('-');
                        AppendFingerprintToken(builder, keyword);
                    }
                    builder.Append('|');
                    for (var effectIndex = 0; effectIndex < upgrade.Effects.Count; effectIndex++)
                    {
                        var effect = upgrade.Effects[effectIndex];
                        AppendFingerprintInt(builder, (int)effect.Kind).Append(',')
                            .Append(effect.OperationIndex?.ToString(CultureInfo.InvariantCulture) ?? "-")
                            .Append(',')
                            .Append(effect.Delta?.ToString(CultureInfo.InvariantCulture) ?? "-").Append(',');
                        AppendFingerprintToken(builder,
                            definition.UpgradeValueSlots is { Count: > 0 }
                            && effectIndex < definition.UpgradeValueSlots.Count
                                ? definition.UpgradeValueSlots[effectIndex]
                                : effect.ValueSlotId);
                        AppendFingerprintToken(builder, effect.KeywordId);
                        builder.Append(';');
                    }
                }
                // Fingerprints are compared across Windows/Linux peers. StringBuilder.AppendLine uses the host
                // platform newline (CRLF vs LF), so identical generated pools previously hashed differently.
                builder.Append('\n');
            }
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash)[..16];
    }

    private static void AppendFingerprintToken(StringBuilder builder, string? value)
    {
        value ??= string.Empty;
        builder.Append(value.Length).Append('#').Append(value).Append('|');
    }

    private static StringBuilder AppendFingerprintInt(StringBuilder builder, int value) =>
        builder.Append(value.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Completed-run history only needs definitions for generated cards that remain in a player's final deck.
    /// Live saves deliberately continue to use <see cref="ToCachedSerializableModifier"/> and retain all six
    /// pools, because events, rewards, other-character generation and multiplayer reconnects can still reference
    /// any slot while the run is in progress.
    /// </summary>
    public static SerializableModifier? ToHistorySerializableModifier(
        IReadOnlyCollection<GeneratedCharacter> activeCharacters,
        string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools,
        IEnumerable<ModelId> finalDeckCardIds,
        out int savedCardCount)
    {
        var slotsByCharacter = new Dictionary<GeneratedCharacter, HashSet<int>>();
        foreach (var id in finalDeckCardIds)
        {
            if (!ChaosCardRegistry.TryGetGeneratedCardSlot(id, out var character, out var slot)) continue;
            if (!slotsByCharacter.TryGetValue(character, out var slots))
                slotsByCharacter[character] = slots = [];
            slots.Add(slot);
        }

        var ordered = ChaosRunDefinitions.SupportedPools
            .Where(slotsByCharacter.ContainsKey)
            .Select(character => CreatePoolEnvelope(character, pools[character]
                .Where(definition => slotsByCharacter[character].Contains(definition.Slot))
                .OrderBy(definition => definition.Slot)
                .ToArray()))
            .Where(pool => pool.Cards.Count > 0)
            .ToArray();
        savedCardCount = ordered.Sum(pool => pool.Cards.Count);
        if (savedCardCount == 0) return null;

        var payload = Encode(new Envelope(SchemaVersion, ModVersion, NormalizeCharacters(activeCharacters), seed,
            ChaosRunDefinitions.AncientFuelActive, ChaosRunDefinitions.ActiveUltimateChaos,
            ChaosRunDefinitions.ActiveReplaceStartingCards,
            ChaosRunDefinitions.ActiveNumericBalanceOptimization, ChaosRunDefinitions.ActiveNumericRandomMode,
            ChaosRunDefinitions.ActivePreserveOriginalCards, ordered));
        return CreateSerializableModifier(payload);
    }

    /// <summary>
    /// Rewrites an existing historical payload without generating or validating gameplay content. Definitions not
    /// referenced by the recorded final decks are discarded; accepted legacy definitions retain their exact card
    /// data and original producer version. A null compact modifier means no generated definition needs saving
    /// for the final deck. If a rejected definition could belong to that deck, preserve the original snapshot.
    /// </summary>
    internal static bool TryCompactHistorySnapshot(
        string? payload,
        IReadOnlyCollection<GeneratedCharacter> activeCharacters,
        string seed,
        IEnumerable<ModelId> finalDeckCardIds,
        out SerializableModifier? compactModifier,
        out int sourceCardCount,
        out int keptCardCount,
        out string? failure)
    {
        compactModifier = null;
        sourceCardCount = 0;
        keptCardCount = 0;
        if (!TryRestoreForHistory(payload, activeCharacters, seed, out var historical, out failure))
        {
            failure ??= "The history snapshot contains no readable generated-card definitions.";
            return false;
        }

        var requested = new Dictionary<GeneratedCharacter, HashSet<int>>();
        foreach (var id in finalDeckCardIds.Distinct())
        {
            if (!ChaosCardRegistry.TryGetGeneratedCardSlot(id, out var character, out var slot)) continue;
            if (!requested.TryGetValue(character, out var slots)) requested[character] = slots = [];
            slots.Add(slot);
        }

        sourceCardCount = historical.Cards.Values.Sum(cards => cards.Count);
        var compactPools = historical.Cards
            .OrderBy(pair => pair.Key)
            .Select(pair => CreatePoolEnvelope(pair.Key, pair.Value
                .Where(card => requested.TryGetValue(pair.Key, out var slots) && slots.Contains(card.Key))
                .OrderBy(card => card.Key)
                .Select(card => card.Value)
                .ToArray()))
            .Where(pool => pool.Cards.Count > 0)
            .ToArray();
        keptCardCount = compactPools.Sum(pool => pool.Cards.Count);
        if (historical.RejectedCards != 0 && keptCardCount < requested.Values.Sum(slots => slots.Count))
        {
            failure = "A rejected definition may belong to the final deck; the original snapshot is needed for recovery.";
            return false;
        }
        if (sourceCardCount == keptCardCount && historical.RejectedCards == 0)
        {
            failure = null;
            return false;
        }

        if (keptCardCount > 0)
        {
            var compactPayload = Encode(new Envelope(SchemaVersion, historical.SavedVersion,
                NormalizeCharacters(activeCharacters), seed, historical.AncientFuel, historical.UltimateChaos,
                historical.ReplaceStartingCards, historical.NumericBalanceOptimization,
                historical.NumericRandomMode, historical.PreserveOriginalCards, compactPools));
            compactModifier = CreateSerializableModifier(compactPayload);
        }
        failure = null;
        return true;
    }

    public static void PrimeRunPayload(IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools,
        string? restoredPayload = null)
    {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var stopwatch = Stopwatch.StartNew();
        bool rebuilt;
#endif
        lock (PayloadCacheGate)
        {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            _ = GetOrCreateRunPayload(activeCharacters, seed, pools, out rebuilt);
#else
            _ = GetOrCreateRunPayload(activeCharacters, seed, pools, out _);
#endif
            // Recognize a successfully restored older encoding only while its exact pool references stay active.
            // Saves continue to use the current encoding; pool replacement invalidates both identities together.
            if (!string.IsNullOrEmpty(restoredPayload) && _cachedRunPayload is { } cached)
                _cachedRunPayload = cached with { RestoredPayload = restoredPayload };
        }
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        stopwatch.Stop();
        if (rebuilt)
            Log.Info($"[AutoAnthony] Prepared immutable run-pool snapshot cache in {stopwatch.ElapsedMilliseconds} ms.");
#endif
    }

    public static SerializableModifier ToCachedSerializableModifier(
        IReadOnlyCollection<GeneratedCharacter> activeCharacters,
        string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools,
        string? surpriseKnowledge = null)
    {
        var payload = GetOrCreateRunPayload(activeCharacters, seed, pools, out var rebuilt);
        if (rebuilt)
            Log.Warn("[AutoAnthony] The run-pool snapshot cache was unavailable or stale during save; rebuilt it once.");
        return CreateSerializableModifier(payload, surpriseKnowledge);
    }

    internal static CachedRunPayload? CaptureRunPayloadCache()
    {
        lock (PayloadCacheGate) return _cachedRunPayload;
    }

    internal static void RestoreRunPayloadCache(CachedRunPayload? snapshot)
    {
        lock (PayloadCacheGate) _cachedRunPayload = snapshot;
    }

    public static void ClearRunPayloadCache() => RestoreRunPayloadCache(null);

    internal static bool IsCachedRunPayload(IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools, string? payload)
    {
        if (string.IsNullOrEmpty(payload)) return false;
        var normalizedCharacters = NormalizeCharacters(activeCharacters);
        var poolReferences = ChaosRunDefinitions.SupportedPools.Select(character => pools[character]).ToArray();
        lock (PayloadCacheGate)
        {
            return _cachedRunPayload is { } cached
                && cached.Seed == seed
                && cached.Options == ChaosRunDefinitions.CurrentOptions
                && cached.ActiveCharacters.SequenceEqual(normalizedCharacters)
                && cached.PoolReferences.Count == poolReferences.Length
                && cached.PoolReferences.Zip(poolReferences).All(pair => ReferenceEquals(pair.First, pair.Second))
                && (string.Equals(cached.Payload, payload, StringComparison.Ordinal)
                    || string.Equals(cached.RestoredPayload, payload, StringComparison.Ordinal));
        }
    }

    private static string GetOrCreateRunPayload(
        IReadOnlyCollection<GeneratedCharacter> activeCharacters,
        string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools,
        out bool rebuilt)
    {
        var normalizedCharacters = NormalizeCharacters(activeCharacters);
        var poolReferences = ChaosRunDefinitions.SupportedPools.Select(character => pools[character]).ToArray();
        var options = ChaosRunDefinitions.CurrentOptions;
        lock (PayloadCacheGate)
        {
            if (_cachedRunPayload is { } cached
                && cached.Seed == seed
                && cached.Options == options
                && cached.ActiveCharacters.SequenceEqual(normalizedCharacters)
                && cached.PoolReferences.Count == poolReferences.Length
                && cached.PoolReferences.Zip(poolReferences).All(pair => ReferenceEquals(pair.First, pair.Second)))
            {
                rebuilt = false;
                return cached.Payload;
            }

            var payload = EncodeRunPools(normalizedCharacters, seed, pools, options);
            _cachedRunPayload = new CachedRunPayload(normalizedCharacters, seed, options, poolReferences, payload);
            rebuilt = true;
            return payload;
        }
    }

    internal static SerializableModifier CreateSerializableModifier(string payload, string? surpriseKnowledge = null)
    {
        var strings = new List<SavedProperties.SavedProperty<string>>
        {
            new(PayloadProperty, payload)
        };
        if (!string.IsNullOrEmpty(surpriseKnowledge))
            strings.Add(new SavedProperties.SavedProperty<string>(SurpriseKnowledgeProperty, surpriseKnowledge));
        return new SerializableModifier
        {
            Id = ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id,
            Props = new SavedProperties
            {
                strings = strings
            }
        };
    }

    private static PoolEnvelope CreatePoolEnvelope(GeneratedCharacter character,
        IEnumerable<ChaosCardDefinition> definitions) =>
        new(character, definitions.Select(definition =>
            HydrateRuntimeSpecs(definition, requirePersisted: false)).ToArray());

    public static string? ReadFrom(SerializableRun save) => FindStringProperty(save, PayloadProperty, remove: false);

    public static string? ReadFrom(RunHistory history)
    {
        var id = ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id;
        for (var index = history.Modifiers.Count - 1; index >= 0; index--)
        {
            var modifier = history.Modifiers[index];
            if (modifier.Id != id) continue;
            return modifier.Props?.strings?
                .FirstOrDefault(property => property.name == PayloadProperty).value;
        }
        return null;
    }

    public static string? ReadSurpriseKnowledge(SerializableRun save) =>
        FindStringProperty(save, SurpriseKnowledgeProperty, remove: false);

    internal static void WriteRecoveredPayload(SerializableRun save,
        IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools)
    {
        var payload = GetOrCreateRunPayload(activeCharacters, seed, pools, out _);
        var id = ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id;
        var marker = save.Modifiers.LastOrDefault(modifier => modifier.Id == id);
        if (marker is null)
        {
            save.Modifiers.Add(CreateSerializableModifier(payload));
            return;
        }

        marker.Props ??= new SavedProperties();
        var strings = marker.Props.strings ??= [];
        var index = strings.FindIndex(property => property.name == PayloadProperty);
        var recovered = new SavedProperties.SavedProperty<string>(PayloadProperty, payload);
        if (index >= 0) strings[index] = recovered;
        else strings.Add(recovered);
    }

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    /// <summary>
    /// The generated pool has its own immutable seed identity. Some run-continuation mods deliberately replace
    /// RunState.Rng between acts/loops while keeping the same deck and save; that mutable gameplay seed must not be
    /// used to reinterpret or regenerate an already persisted card pool.
    /// </summary>
    internal static string? ReadPoolSeed(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var document = Decode(payload);
            var root = document.RootElement;
            if (!root.TryGetProperty("seed", out var seedElement)
                || seedElement.ValueKind != JsonValueKind.String)
                return null;
            var seed = seedElement.GetString();
            return string.IsNullOrWhiteSpace(seed) ? null : seed;
        }
        catch
        {
            return null;
        }
    }

    internal static string ResolveGeneratedPoolSeed(string? payload, string runtimeSeed) =>
        ReadPoolSeed(payload) ?? runtimeSeed;
#endif

    public static string? ExtractFrom(SerializableRun save) => FindStringProperty(save, PayloadProperty, remove: true);

    private static string? FindStringProperty(SerializableRun save, string propertyName, bool remove)
    {
        var id = ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id;
        string? payload = null;
        for (var index = save.Modifiers.Count - 1; index >= 0; index--)
        {
            var modifier = save.Modifiers[index];
            if (modifier.Id != id) continue;
            payload ??= modifier.Props?.strings?
                .FirstOrDefault(property => property.name == propertyName).value;
            if (remove) save.Modifiers.RemoveAt(index);
        }
        return payload;
    }

    public static IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> RestoreAll(
        string? payload, GeneratedCharacter activeCharacter, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> fallbacks,
        out ChaosPoolRestoreReport report, bool logFailures = true) =>
        RestoreAll(payload, [activeCharacter], seed, fallbacks, out report, logFailures);

    public static IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> RestoreAll(
        string? payload, IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> fallbacks,
        out ChaosPoolRestoreReport report, bool logFailures = true)
    {
        var layout = fallbacks.ToDictionary(pair => pair.Key,
            pair => pair.Value.Select(definition => definition.Card.Rarity).ToArray());
        var scan = ReadLiveSnapshot(payload, activeCharacters, seed, layout);
        report = scan.Report;
        if (logFailures && report.Failure is { } failure)
            Log.Warn($"[AutoAnthony] Saved card-pool recovery: {failure}");
        return scan.Pools.ToDictionary(pair => pair.Key,
            pair => pair.Value.Merge(pair.Value.NeedsFallback ? fallbacks[pair.Key] : null));
    }

    internal sealed class RecoveredPool(int size)
    {
        private readonly ChaosCardDefinition?[] _cards = new ChaosCardDefinition?[size];
        private Dictionary<int, ChaosCardDefinition>? _rejectedIdentities;
        internal int Accepted { get; private set; }
        internal bool NeedsFallback => Accepted != _cards.Length;

        internal bool HasCard(int slot) => _cards[slot] is not null;

        internal void Accept(ChaosCardDefinition definition)
        {
            _cards[definition.Slot] = definition;
            Accepted++;
        }

        internal void RememberIdentity(ChaosCardDefinition definition)
        {
            _rejectedIdentities ??= new Dictionary<int, ChaosCardDefinition>();
            _rejectedIdentities.TryAdd(definition.Slot, definition);
        }

        internal IReadOnlyList<ChaosCardDefinition> Merge(IReadOnlyList<ChaosCardDefinition>? fallback)
        {
            var merged = new ChaosCardDefinition[_cards.Length];
            for (var slot = 0; slot < merged.Length; slot++)
            {
                if (_cards[slot] is { } saved)
                    merged[slot] = saved;
                else if (_rejectedIdentities?.TryGetValue(slot, out var rejected) == true)
                    merged[slot] = PreserveSavedIdentity(fallback![slot], rejected);
                else
                    merged[slot] = fallback![slot];
            }
            return merged;
        }
    }

    internal sealed record LiveSnapshotRecovery(string Seed, LiveRunOptions Options,
        IReadOnlyDictionary<GeneratedCharacter, RecoveredPool> Pools, ChaosPoolRestoreReport Report);

    private static readonly Lazy<IReadOnlyDictionary<GeneratedCharacter, GeneratedRarity[]>> LiveSnapshotLayout = new(() =>
        ChaosRunDefinitions.SupportedPools.ToDictionary(character => character, ChaosRunDefinitions.ExpectedRarities));

    internal static LiveSnapshotRecovery ScanForLiveRestore(string? payload,
        IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed, bool preferSavedSeed) =>
        ReadLiveSnapshot(payload, activeCharacters, seed, LiveSnapshotLayout.Value, preferSavedSeed);

    internal static bool TryRestoreComplete(string? payload,
        IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        out IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> restoredPools,
        out ChaosPoolRestoreReport report) =>
        TryReadComplete(payload, activeCharacters, seed, out restoredPools, out _, out report);

    internal static bool TryReadComplete(string? payload,
        IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        out IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> restoredPools,
        out LiveRunOptions options, out ChaosPoolRestoreReport report, bool requireCurrentSchema = false)
    {
        var scan = ReadLiveSnapshot(payload, activeCharacters, seed, LiveSnapshotLayout.Value,
            requireCurrentSchema: requireCurrentSchema);
        options = scan.Options;
        report = scan.Report;
        if (report.Failure is not null)
        {
            restoredPools = new Dictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>>();
            return false;
        }
        restoredPools = scan.Pools.ToDictionary(pair => pair.Key, pair => pair.Value.Merge(null));
        return true;
    }

    private static LiveSnapshotRecovery ReadLiveSnapshot(string? payload,
        IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, GeneratedRarity[]> layout,
        bool preferSavedSeed = false, bool requireCurrentSchema = false)
    {
        var pools = layout.ToDictionary(pair => pair.Key, pair => new RecoveredPool(pair.Value.Length));
        var total = layout.Values.Sum(rarities => rarities.Length);
        var version = string.Empty;
        var options = DefaultLiveRunOptions(seed);
        var rejected = 0;
        string? note = null;
        if (string.IsNullOrWhiteSpace(payload))
            note = "This save predates all-pool snapshots.";
        else
        {
            try
            {
                using var document = Decode(payload);
                var root = document.RootElement;
                var savedSeed = root.GetProperty("seed").GetString();
                if (preferSavedSeed && !string.IsNullOrWhiteSpace(savedSeed))
                    seed = savedSeed;
                if (!string.Equals(savedSeed, seed, StringComparison.Ordinal))
                    throw new InvalidDataException("Snapshot seed does not match the run seed.");

                options = ReadEnvelopeOptions(root, DefaultLiveRunOptions(seed));
                var schema = root.GetProperty("schema").GetInt32();
                if (schema < MinimumLiveSchemaVersion || schema > SchemaVersion
                    || requireCurrentSchema && schema != SchemaVersion)
                    throw new InvalidDataException($"Unsupported pool snapshot schema {schema}.");
                var savedActive = root.GetProperty("activeCharacters")
                    .Deserialize<GeneratedCharacter[]>(JsonOptions) ?? [];
                if (!NormalizeCharacters(savedActive).SequenceEqual(NormalizeCharacters(activeCharacters)))
                    throw new InvalidDataException("Snapshot characters do not match the run's supported players.");

                version = root.GetProperty("modVersion").GetString() ?? string.Empty;
                var seen = new HashSet<GeneratedCharacter>();
                foreach (var pool in root.GetProperty("pools").EnumerateArray())
                {
                    if (pool.ValueKind != JsonValueKind.Object
                        || !pool.TryGetProperty("character", out var id) || id.ValueKind != JsonValueKind.Number
                        || !id.TryGetInt32(out var characterId)
                        || !pools.TryGetValue((GeneratedCharacter)characterId, out var recovery)
                        || !pool.TryGetProperty("cards", out var cards) || cards.ValueKind != JsonValueKind.Array
                        || !seen.Add((GeneratedCharacter)characterId))
                    {
                        rejected++;
                        note ??= "Invalid, unknown, or duplicate saved pool.";
                        continue;
                    }

                    var character = (GeneratedCharacter)characterId;
                    foreach (var card in cards.EnumerateArray())
                    {
                        if (TryAcceptLiveCard(card, character, layout[character], recovery, schema, options,
                                out var cardFailure)) continue;
                        rejected++;
                        note ??= cardFailure;
                    }
                }
            }
            catch (Exception exception)
            {
                note = exception.Message;
            }
        }

        var kept = pools.Values.Sum(pool => pool.Accepted);
        var missing = total - kept;
        var failure = rejected == 0 && missing == 0 && note is null ? null
            : $"Rejected={rejected}, regenerated={missing}." + (note is null ? string.Empty : $" {note}");
        return new LiveSnapshotRecovery(seed, options, pools, new ChaosPoolRestoreReport(version,
            !string.Equals(version, ModVersion, StringComparison.Ordinal), kept, missing, failure));
    }

    private static bool TryAcceptLiveCard(JsonElement card, GeneratedCharacter character,
        GeneratedRarity[] rarities, RecoveredPool recovery, int schema, LiveRunOptions options,
        out string? failure)
    {
        ChaosCardDefinition? saved = null;
        try
        {
            saved = card.Deserialize<ChaosCardDefinition>(JsonOptions)
                ?? throw new JsonException("Card definition was null.");
            if ((uint)saved.Slot >= (uint)rarities.Length)
                throw new InvalidDataException($"Slot {saved.Slot} is outside the current pool.");
            if (recovery.HasCard(saved.Slot))
                throw new InvalidDataException($"Duplicate slot {saved.Slot}.");
            var definition = HydrateRuntimeSpecs(saved, requirePersisted: schema >= 8);
            ValidateDefinitionCore(definition, character, rarities[saved.Slot], options);
            recovery.Accept(definition);
            failure = null;
            return true;
        }
        catch (Exception exception)
        {
            if (saved is not null && (uint)saved.Slot < (uint)rarities.Length && !recovery.HasCard(saved.Slot))
                recovery.RememberIdentity(saved);
            failure = $"{character}: {exception.Message}";
            return false;
        }
    }

    /// <summary>
    /// Run history only needs the immutable identity and card text that were saved with the completed run. It must
    /// never generate a replacement 514-card pool merely because a newer version tightened gameplay validation.
    /// Deserialize each structurally safe historical definition and let unavailable slots use DeprecatedCard.
    /// Unlike the live-run restore path, this deliberately does not execute current balance/assembly validation.
    /// </summary>
    internal static bool TryRestoreForHistory(string? payload,
        IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        out ChaosHistorySnapshotRestore restore, out string? failure)
    {
        restore = new ChaosHistorySnapshotRestore(string.Empty, false, false, true, true, false, false,
            new Dictionary<GeneratedCharacter, IReadOnlyDictionary<int, ChaosCardDefinition>>(), 0);
        failure = null;
        if (string.IsNullOrWhiteSpace(payload))
        {
            failure = "The history entry has no generated-card snapshot.";
            return false;
        }

        try
        {
            using var document = Decode(payload);
            var root = document.RootElement;
            var schema = root.GetProperty("schema").GetInt32();
            var savedSeed = root.GetProperty("seed").GetString() ?? string.Empty;
            if (!string.Equals(savedSeed, seed, StringComparison.Ordinal))
                throw new InvalidDataException("Snapshot seed does not match the run-history seed.");

            var normalizedCharacters = NormalizeCharacters(activeCharacters);
            if (schema == 1)
            {
                var savedCharacter = root.GetProperty("character").Deserialize<GeneratedCharacter>(JsonOptions);
                EnsureLegacyCharacterMatches(savedCharacter, normalizedCharacters);
            }
            else if (schema == 2)
            {
                var savedCharacter = root.GetProperty("activeCharacter").Deserialize<GeneratedCharacter>(JsonOptions);
                EnsureLegacyCharacterMatches(savedCharacter, normalizedCharacters);
            }
            else if (schema is 3 or 4 or 5 or 6 or 7 or 8 or 9 or SchemaVersion)
            {
                var savedActive = root.GetProperty("activeCharacters")
                    .Deserialize<GeneratedCharacter[]>(JsonOptions) ?? [];
                if (!NormalizeCharacters(savedActive).SequenceEqual(normalizedCharacters))
                    throw new InvalidDataException("Snapshot characters do not match the run-history players.");
            }
            else
                throw new InvalidDataException($"Unsupported pool snapshot schema {schema}.");

            var restored = new Dictionary<GeneratedCharacter, IReadOnlyDictionary<int, ChaosCardDefinition>>();
            var rejected = 0;
            if (schema == 1)
            {
                var character = root.GetProperty("character").Deserialize<GeneratedCharacter>(JsonOptions);
                restored[character] = RestoreHistoryPool(root.GetProperty("cards"), character, ref rejected,
                    requirePersistedSpecs: false);
            }
            else
            {
                foreach (var poolElement in root.GetProperty("pools").EnumerateArray())
                {
                    var character = poolElement.GetProperty("character").Deserialize<GeneratedCharacter>(JsonOptions);
                    if (!ChaosRunDefinitions.SupportedPools.Contains(character) || restored.ContainsKey(character))
                    {
                        rejected++;
                        continue;
                    }
                    restored[character] = RestoreHistoryPool(poolElement.GetProperty("cards"), character,
                        ref rejected, requirePersistedSpecs: schema >= 8);
                }
            }

            var ancientFuel = schema >= 4 && root.TryGetProperty("ancientFuel", out var ancientFuelElement)
                ? ancientFuelElement.GetBoolean()
                : ChaosRunDefinitions.ShouldUseAncientFuel(seed);
            var ultimateChaos = root.TryGetProperty("ultimateChaos", out var ultimateElement)
                                && ultimateElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? ultimateElement.GetBoolean()
                : schema == 4 && ContainsUltimateChaosCard(root);
            var replaceStartingCards = root.TryGetProperty("replaceStartingCards", out var replaceElement)
                                       && replaceElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? replaceElement.GetBoolean()
                : true;
            var numericBalanceOptimization = root.TryGetProperty("numericBalanceOptimization", out var balanceElement)
                                             && balanceElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? balanceElement.GetBoolean()
                // All generator versions before this option used what is now the balanced distribution.
                : true;
            var numericRandomMode = root.TryGetProperty("numericRandomMode", out var randomElement)
                                    && randomElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                && randomElement.GetBoolean();
            var preserveOriginalCards = root.TryGetProperty("preserveOriginalCards", out var preserveElement)
                                        && preserveElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                && preserveElement.GetBoolean();
            restore = new ChaosHistorySnapshotRestore(
                root.GetProperty("modVersion").GetString() ?? string.Empty,
                ancientFuel, ultimateChaos, replaceStartingCards, numericBalanceOptimization, numericRandomMode,
                preserveOriginalCards, restored, rejected);
            return restored.Values.Sum(cards => cards.Count) > 0;
        }
        catch (Exception exception)
        {
            failure = exception.Message;
            return false;
        }
    }

    private static IReadOnlyDictionary<int, ChaosCardDefinition> RestoreHistoryPool(JsonElement elements,
        GeneratedCharacter character, ref int rejected, bool requirePersistedSpecs)
    {
        var expectedRarities = ChaosRunDefinitions.ExpectedRarities(character);
        var cards = new Dictionary<int, ChaosCardDefinition>();
        foreach (var element in elements.EnumerateArray())
        {
            try
            {
                var definition = element.Deserialize<ChaosCardDefinition>(JsonOptions)
                    ?? throw new JsonException("Card definition was null.");
                definition = HydrateRuntimeSpecs(definition, requirePersistedSpecs);
                ValidateHistoryDefinition(definition, character, expectedRarities);
                if (!cards.TryAdd(definition.Slot, definition))
                    throw new InvalidDataException($"Duplicate slot {definition.Slot}.");
            }
            catch
            {
                rejected++;
            }
        }
        return cards;
    }

    private static void ValidateHistoryDefinition(ChaosCardDefinition definition, GeneratedCharacter character,
        IReadOnlyList<GeneratedRarity> expectedRarities)
    {
        if ((uint)definition.Slot >= (uint)expectedRarities.Count)
            throw new InvalidDataException($"Slot {definition.Slot} is outside the historical pool.");
        if (definition.Card is null || definition.Card.Character != character
                                    || definition.Card.Rarity != expectedRarities[definition.Slot])
            throw new InvalidDataException($"Slot {definition.Slot} has an invalid historical identity.");
        if (definition.Card.Operations is null || definition.Card.Operations.Any(operation =>
                operation is null || operation.Parameters is null))
            throw new InvalidDataException($"Slot {definition.Slot} has malformed historical operations.");
        if (definition.Card.Upgrade?.Effects.Any(effect => !Enum.IsDefined(effect.Kind)
                || effect.OperationIndex is { } operationIndex
                && (operationIndex < 0 || operationIndex >= definition.Card.Operations.Count)) == true)
            throw new InvalidDataException($"Slot {definition.Slot} has malformed historical upgrades.");
        if (string.IsNullOrWhiteSpace(definition.Card.Name?.Chinese)
            || string.IsNullOrWhiteSpace(definition.Card.Name.English)
            || string.IsNullOrWhiteSpace(definition.PortraitPath))
            throw new InvalidDataException($"Slot {definition.Slot} has no historical name or portrait.");
    }

    internal readonly record struct LiveRunOptions(
        bool AncientFuel,
        bool UltimateChaos,
        bool ReplaceStartingCards,
        bool NumericBalanceOptimization,
        bool NumericRandomMode,
        bool PreserveOriginalCards,
        bool RandomCardArt)
    {
        internal string? GenerationRules { get; init; }
    }

    // Saves predating these settings used balanced values and replaced the starting deck. Menu preferences
    // must never silently change an existing run.
    private static LiveRunOptions DefaultLiveRunOptions(string seed) =>
        new(ChaosRunDefinitions.ShouldUseAncientFuel(seed), UltimateChaos: false, ReplaceStartingCards: true,
            NumericBalanceOptimization: true, NumericRandomMode: false, PreserveOriginalCards: false,
            RandomCardArt: false);

    // External-only games have no native card slots. Keep the same envelope and snapshot
    // transport, with just the frozen settings needed by the character's own generator.
    internal static string EncodeExternalOptions(string seed, LiveRunOptions options) =>
        Encode(new Envelope(SchemaVersion, ModVersion, [], seed, options.AncientFuel, options.UltimateChaos,
            options.ReplaceStartingCards, options.NumericBalanceOptimization, options.NumericRandomMode,
            options.PreserveOriginalCards, [], options.RandomCardArt, options.GenerationRules));

    internal static LiveRunOptions ReadExternalOptions(string payload, string seed)
    {
        using var document = Decode(payload);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetInt32() != SchemaVersion
            || root.GetProperty("seed").GetString() != seed || root.GetProperty("pools").GetArrayLength() != 0)
            throw new InvalidDataException("Unexpected external generation snapshot.");
        return ReadEnvelopeOptions(root, DefaultLiveRunOptions(seed));
    }

    internal static LiveRunOptions ReadLiveRunOptions(string? payload, string seed)
    {
        var defaults = DefaultLiveRunOptions(seed);
        if (string.IsNullOrWhiteSpace(payload)) return defaults;
        try
        {
            using var document = Decode(payload);
            var root = document.RootElement;
            return string.Equals(root.GetProperty("seed").GetString(), seed, StringComparison.Ordinal)
                ? ReadEnvelopeOptions(root, defaults) : defaults;
        }
        catch
        {
            return defaults;
        }
    }

    private static LiveRunOptions ReadEnvelopeOptions(JsonElement root, LiveRunOptions defaults)
    {
        var supportedLiveSchema = root.TryGetProperty("schema", out var schemaElement)
            && schemaElement.ValueKind == JsonValueKind.Number && schemaElement.TryGetInt32(out var schema)
            && schema >= MinimumLiveSchemaVersion && schema <= SchemaVersion;
        return new LiveRunOptions(
            supportedLiveSchema ? ReadSnapshotBoolean(root, "ancientFuel", defaults.AncientFuel) : defaults.AncientFuel,
            supportedLiveSchema && ReadSnapshotBoolean(root, "ultimateChaos"),
            ReadSnapshotBoolean(root, "replaceStartingCards", defaults.ReplaceStartingCards),
            ReadSnapshotBoolean(root, "numericBalanceOptimization", defaults.NumericBalanceOptimization),
            SnapshotUsesNumericRandomValues(root),
            ReadSnapshotBoolean(root, "preserveOriginalCards"),
            root.TryGetProperty("randomCardArt", out var randomArt)
                && randomArt.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? randomArt.GetBoolean() : HasSavedPortraitVariant(root))
        {
            GenerationRules = supportedLiveSchema && root.TryGetProperty("generationRules", out var rules)
                ? GenerationRuleSettings.Parse(rules.GetString()).Snapshot : null
        };
    }

    private static bool ReadSnapshotBoolean(JsonElement root, string propertyName, bool defaultValue = false) =>
        root.TryGetProperty(propertyName, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? flag.GetBoolean() : defaultValue;

    private static bool SnapshotUsesNumericRandomValues(JsonElement root) =>
        ReadSnapshotBoolean(root, "numericRandomMode");

    private static bool HasSavedPortraitVariant(JsonElement root)
    {
        if (!root.TryGetProperty("pools", out var pools) || pools.ValueKind != JsonValueKind.Array) return false;
        foreach (var pool in pools.EnumerateArray())
        {
            if (pool.ValueKind != JsonValueKind.Object
                || !pool.TryGetProperty("cards", out var cards) || cards.ValueKind != JsonValueKind.Array) continue;
            foreach (var card in cards.EnumerateArray())
            {
                if (card.ValueKind == JsonValueKind.Object
                    && card.TryGetProperty("portraitVariantId", out var variant)
                    && variant.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(variant.GetString()))
                    return true;
            }
        }
        return false;
    }

    private static bool ContainsUltimateChaosCard(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("unifiedChaos") && property.Value.ValueKind == JsonValueKind.True)
                    return true;
                if (ContainsUltimateChaosCard(property.Value)) return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
                if (ContainsUltimateChaosCard(child)) return true;
        }
        return false;
    }

    private static GeneratedCharacter[] NormalizeCharacters(IEnumerable<GeneratedCharacter> characters) =>
        characters.Where(character => character != GeneratedCharacter.Colorless)
            .Distinct().OrderBy(character => character).ToArray();

    private static void EnsureLegacyCharacterMatches(GeneratedCharacter savedCharacter,
        IReadOnlyList<GeneratedCharacter> activeCharacters)
    {
        if (activeCharacters.Count != 1 || activeCharacters[0] != savedCharacter)
            throw new InvalidDataException($"Legacy snapshot character {savedCharacter} does not match [{string.Join(", ", activeCharacters)}].");
    }

    private static ChaosCardDefinition PreserveSavedIdentity(ChaosCardDefinition fallback, ChaosCardDefinition saved)
    {
        var savedName = saved.Card?.Name;
        var name = !string.IsNullOrWhiteSpace(savedName?.Chinese) && !string.IsNullOrWhiteSpace(savedName.English)
            ? savedName : fallback.Card.Name;
        var hasSavedPortrait = !string.IsNullOrWhiteSpace(saved.PortraitPath)
            && ChaosPortraitCompatibility.IsStableOriginalPath(saved.PortraitPath);
        return fallback with
        {
            Card = FoolMelodyNames.ApplyPoolNameTags(fallback.Card with { Name = name }),
            PortraitPath = hasSavedPortrait ? saved.PortraitPath : fallback.PortraitPath,
            // Old snapshots predate PortraitSourceId. If they have their own portrait path, leave the source null
            // so the compatibility resolver infers the original card from that saved path instead of incorrectly
            // borrowing the newly generated fallback slot's art identity.
            PortraitSourceId = hasSavedPortrait ? saved.PortraitSourceId : fallback.PortraitSourceId,
            PortraitVariantId = hasSavedPortrait ? saved.PortraitVariantId : fallback.PortraitVariantId,
            PortraitVariantPath = hasSavedPortrait ? saved.PortraitVariantPath : fallback.PortraitVariantPath,
            HitFx = NonEmpty(saved.HitFx, fallback.HitFx),
            AttackAnimation = NonEmpty(saved.AttackAnimation, fallback.AttackAnimation),
            PowerIconPath = NonEmpty(saved.PowerIconPath, fallback.PowerIconPath),
            PowerBigIconPath = NonEmpty(saved.PowerBigIconPath, fallback.PowerBigIconPath)
        };
    }

    private static string NonEmpty(string? saved, string fallback) => string.IsNullOrWhiteSpace(saved) ? fallback : saved;

    // v115 removed the leading damage atom from both recipes. The old index can now name
    // a different effect or no effect at all. Move only the matching text reference and
    // keep the saved execution spec, including rolled amounts, X sources and upgrades.
    private static string? RestoreLocalizationId(GeneratorOperation operation, OperationRuntimeSpec spec) =>
        operation.LocalizationId switch
        {
            "necrobinder/fear/1" when operation.Template == "T:Apply"
                && spec is { Opcode: "apply_power", Variant: "vulnerable", Target: "selected_enemy" }
                => "necrobinder/fear/0",
            "fool/steadycadence/1" when operation.Template == "F:ForEachMelody"
                && spec is { Opcode: "trigger", Trigger.Kind: "melody_types" }
                => "fool/steadycadence/0",
            "fool/steadycadence/2" when operation.Template == "N:Draw"
                && spec is { Opcode: "draw_cards", Variant: "immediate" }
                => "fool/steadycadence/1",
            _ => operation.LocalizationId
        };

    private static OperationLocalizedText? SavedLocalization(GeneratorOperation operation, OperationRuntimeSpec spec)
    {
        if (operation.Template == "NCR:AddVoidToSelectedHandCard" && spec.Values.Count == 0)
            return OperationLocalizedText.LegacyHandEthereal;

        // A reused catalog index can change trigger semantics without changing the generic
        // trigger/event opcode. Prefer the original Fool contract in that case.
        if (ComponentLocalizationApi.TryGet(operation.LocalizationId, out var text)
            && (!CatalogRuntimeSpecRegistry.TryGet(operation.LocalizationId, out var source)
                || source.Opcode == spec.Opcode && source.Variant == spec.Variant
                    && source.Trigger?.Kind == spec.Trigger?.Kind && source.Trigger?.Lifetime == spec.Trigger?.Lifetime))
            return text;
        return FoolComponentDefinitions.Localized(operation.Template);
    }

    internal static GeneratedCard RestorePoolNameTags(GeneratedCard card, ref string payload)
    {
        var restored = FoolMelodyNames.ApplyPoolNameTags(card);
        if (!ReferenceEquals(restored, card)) payload = CardTinkeringApi.SerializeCard(restored);
        return restored;
    }

    private static ChaosCardDefinition HydrateRuntimeSpecs(ChaosCardDefinition definition, bool requirePersisted)
    {
        if (definition.Card?.Operations is null)
            throw new InvalidDataException($"Slot {definition.Slot} has no operations.");
        IReadOnlyList<OperationRuntimeSpec> specs;
        if (definition.RuntimeSpecs is { } persisted)
        {
            if (persisted.Count != definition.Card.Operations.Count)
                throw new InvalidDataException($"Slot {definition.Slot} has a mismatched RuntimeSpec count.");
            foreach (var spec in persisted) spec.Validate();
            specs = persisted;
        }
        else
        {
            if (requirePersisted)
                throw new InvalidDataException($"Slot {definition.Slot} is missing persisted RuntimeSpecs.");
            specs = definition.Card.Operations.Select(OperationRuntimeSpecCompiler.CompileLegacy).ToArray();
        }

        var operations = definition.Card.Operations.Select((operation, index) =>
        {
            var hydrated = operation with
            {
                RuntimeSpec = specs[index],
                LocalizationId = RestoreLocalizationId(operation, specs[index])
            };
            if (hydrated.LocalizedText is not null) return hydrated;
            if (specs[index] is { Opcode: "template_self_action", Variant: "n_select_hand_card" })
                return hydrated with { LocalizedText = OperationLocalizedText.HandCardSelection };
            if (specs[index] is { Opcode: "template_self_action", Variant: "n_select_hand_attack" })
                return hydrated with { LocalizedText = OperationLocalizedText.HandAttackSelection };
            // A native rework can reuse the same card/atom index for a different operation. Matching value-slot
            // names alone is insufficient (old Expertise's Draw+Retain and new Draw both expose "draw").
            // Keep the saved operation and rebuild its old prose instead of silently borrowing the new effect.
            if (SavedLocalization(hydrated, specs[index]) is { } registeredLocalization)
            {
                try
                {
                    // Most schema-10 operations can reuse their immutable catalog localization. A derivative
                    // producer may, however, turn an authored implicit one-card amount into an explicit numeric
                    // slot after derivative-value conversion. That shape is intentionally persisted in the
                    // RuntimeSpec, so fall back to compiling the saved rendered text instead of forcing the
                    // original one-card template onto it.
                    var localized = DerivativeSlotCatalog.RestoreSourceCountLocalization(hydrated,
                        registeredLocalization, specs[index]);
                    if (specs[index].Flags.Contains("melody_subset_slot"))
                        localized = FoolMelodySubset.BindLabels(localized, specs[index]);
                    localized.Validate(specs[index]);
                    var registeredEnglish = localized.RenderEnglish(specs[index])
                        ?? EnglishCardDescriptionRenderer.OperationText(hydrated);
                    if (hydrated.DerivativeId is not null)
                        localized = DerivativeSlotCatalog.BindSourceLocalizedText(hydrated, localized,
                            registeredEnglish, specs[index]);
                    if (hydrated.OrbSourceId is not null || hydrated.OrbOutputId is not null)
                        localized = OrbSlotCatalog.BindResolvedLocalizedText(hydrated, localized,
                            registeredEnglish, specs[index]);
                    return hydrated with { LocalizedText = localized };
                }
                catch (InvalidOperationException)
                {
                    // Continue through the bounded migration compiler below. This is presentation-only and does
                    // not infer or change gameplay semantics, which remain fully defined by the persisted spec.
                }
            }
            // Named localization templates are deliberately not persisted per operation: doing so would duplicate
            // the already stored card text throughout every live/history snapshot. Rebuild this presentation-only
            // cache only for schema 5-9 operations without a stable ID. Schema 10 takes the registry path above and
            // therefore does not recompile hundreds of localized sentences while a run is loading.
            try
            {
                var english = EnglishCardDescriptionRenderer.OperationText(hydrated);
                if (!OperationLocalizedText.TryCompile(hydrated.ChineseText, english, specs[index],
                        out var localized) || localized is null)
                    return hydrated;
                if (hydrated.DerivativeId is not null)
                    localized = DerivativeSlotCatalog.BindLocalizedText(hydrated, localized, english);
                if (hydrated.OrbSourceId is not null || hydrated.OrbOutputId is not null)
                    localized = OrbSlotCatalog.BindResolvedLocalizedText(hydrated, localized, english, specs[index]);
                return hydrated with { LocalizedText = localized };
            }
            catch (InvalidOperationException)
            {
                return hydrated;
            }
        }).ToArray();
        var effects = definition.Card.Upgrade?.Effects ?? [];
        IReadOnlyList<string?> upgradeSlots;
        if (definition.UpgradeValueSlots is { } persistedUpgradeSlots)
        {
            if (persistedUpgradeSlots.Count != effects.Count)
                throw new InvalidDataException($"Slot {definition.Slot} has a mismatched upgrade-slot count.");
            foreach (var slot in persistedUpgradeSlots.Where(slot => slot is not null))
                OperationRuntimeSpec.ValidateId(slot!, "upgrade_value_slot", required: true);
            upgradeSlots = persistedUpgradeSlots;
        }
        else
        {
            if (requirePersisted)
                throw new InvalidDataException($"Slot {definition.Slot} is missing persisted upgrade slots.");
            // Old schemas intentionally retain null here: their execution used the historical first-number
            // projection, including the documented DrawAndBlock anomaly.
            upgradeSlots = Enumerable.Repeat<string?>(null, effects.Count).ToArray();
        }
        var upgradedPlan = definition.Card.Upgrade is null ? null : definition.Card.Upgrade with
        {
            Effects = effects.Select((effect, index) => effect with
            {
                ValueSlotId = upgradeSlots[index]
            }).ToArray()
        };
        return definition with
        {
            Card = FoolMelodyNames.ApplyPoolNameTags(definition.Card with { Operations = operations, Upgrade = upgradedPlan }),
            RuntimeSpecs = specs,
            UpgradeValueSlots = upgradeSlots
        };
    }

    private static void ValidateDefinitionCore(ChaosCardDefinition definition, GeneratedCharacter character,
        GeneratedRarity expectedRarity, LiveRunOptions options)
    {
        if (definition.Card is null || definition.Card.Character != character)
            throw new InvalidDataException($"Slot {definition.Slot} belongs to another pool.");
        if (definition.Card.Rarity != expectedRarity)
            throw new InvalidDataException($"Slot {definition.Slot} has the wrong rarity.");
        if (definition.Card.Operations is null || definition.Card.Operations.Any(operation =>
                operation is null || operation.Parameters is null || !IsSupported(operation.Template)))
            throw new InvalidDataException($"Slot {definition.Slot} contains an unknown operation.");
        if (definition.RuntimeSpecs is null
            || definition.RuntimeSpecs.Count != definition.Card.Operations.Count
            || definition.Card.Operations.Select((operation, index) =>
                    operation.RuntimeSpec is null
                    || operation.RuntimeSpec.StableSignature() != definition.RuntimeSpecs[index].StableSignature())
                .Any(invalid => invalid))
            throw new InvalidDataException($"Slot {definition.Slot} contains invalid RuntimeSpecs.");
        if (definition.UpgradeValueSlots is null
            || definition.UpgradeValueSlots.Count != (definition.Card.Upgrade?.Effects.Count ?? 0)
            || definition.Card.Upgrade?.Effects.Select((effect, index) =>
                    !string.Equals(effect.ValueSlotId, definition.UpgradeValueSlots[index],
                        StringComparison.Ordinal)).Any(mismatch => mismatch) == true)
            throw new InvalidDataException($"Slot {definition.Slot} contains invalid upgrade value slots.");
        if (definition.Card.Operations.Any(operation =>
                operation.DerivativeId is { } derivativeId
                && (!DerivativeSlotCatalog.IsSlotOperation(operation.Template)
                    || !DerivativeSlotCatalog.IsKnownId(derivativeId)
                    || DerivativeSlotCatalog.Resolve(derivativeId, operation.Template) is not { } slottedDerivative
                    || !DerivativeSlotCatalog.CanUseAssigned(operation.Template, slottedDerivative))))
            throw new InvalidDataException($"Slot {definition.Slot} contains an unknown derivative slot.");
        if (definition.Card.Operations.Any(operation => operation.DerivativeEnchantmentId is { } enchantmentId
                && (!DerivativeSlotCatalog.IsProducer(operation.Template)
                    || !DerivativeEnchantmentCatalog.IsKnownId(enchantmentId)
                    || DerivativeSlotCatalog.Resolve(operation.DerivativeId, operation.Template) is not { } derivative
                    || !DerivativeEnchantmentCatalog.CanUse(derivative,
                        DerivativeEnchantmentCatalog.Resolve(enchantmentId)!))))
            throw new InvalidDataException($"Slot {definition.Slot} contains an invalid derivative enchantment.");
        if (definition.Card.Operations.Any(operation => operation.DerivativeEnchantmentAmount is { } amount
                && (operation.DerivativeEnchantmentId is not { } enchantmentId
                    || DerivativeEnchantmentCatalog.Resolve(enchantmentId) is not { } enchantment
                    || !DerivativeEnchantmentCatalog.IsAllowedAmount(enchantment, amount))))
            throw new InvalidDataException($"Slot {definition.Slot} contains an invalid derivative enchantment amount.");
        if (definition.Card.Operations.Any(operation => operation.OrbSourceId is { } sourceId
                && (!OrbSlotCatalog.IsKnownId(sourceId)
                    || !OrbSlotCatalog.UsesSource(operation.Template)
                    || !OrbSlotCatalog.CanUseSource(operation.Template, OrbSlotCatalog.Resolve(sourceId)!)))
            || definition.Card.Operations.Any(operation => operation.OrbOutputId is { } outputId
                && (!OrbSlotCatalog.IsKnownId(outputId)
                    || !OrbSlotCatalog.UsesOutput(operation.Template)
                    || !OrbSlotCatalog.CanUseOutput(operation.Template, OrbSlotCatalog.Resolve(outputId)!))))
            throw new InvalidDataException($"Slot {definition.Slot} contains an invalid Orb slot.");
        if (definition.Card.Tags.Any(tag => !Enum.IsDefined(tag))
            || GeneratedCardTagPolicy.AddedKeywords(definition.Card.Upgrade).Any(tag => !Enum.IsDefined(tag))
            || GeneratedCardTagPolicy.RemovedKeywords(definition.Card.Upgrade).Any(tag => !Enum.IsDefined(tag)))
            throw new InvalidDataException($"Slot {definition.Slot} contains an unknown keyword.");
        if ((definition.Card.CustomKeywords ?? [])
                .Concat(GeneratedCardTagPolicy.AddedCustomKeywords(definition.Card.Upgrade))
                .Concat(GeneratedCardTagPolicy.RemovedCustomKeywords(definition.Card.Upgrade))
                .Any(keywordId => !ComponentKeywordApi.IsRegistered(keywordId)))
            throw new InvalidDataException($"Slot {definition.Slot} contains an unknown custom keyword.");
        if (definition.Card.Upgrade?.Effects.Any(effect => !Enum.IsDefined(effect.Kind)
                || effect.OperationIndex is { } operationIndex
                    && (operationIndex < 0 || operationIndex >= definition.Card.Operations.Count)) == true)
            throw new InvalidDataException($"Slot {definition.Slot} contains an invalid upgrade operation.");
        if (string.IsNullOrWhiteSpace(definition.PortraitPath)
            || !ChaosPortraitCompatibility.IsStableOriginalPath(definition.PortraitPath)
            || string.IsNullOrWhiteSpace(definition.HitFx)
            || string.IsNullOrWhiteSpace(definition.AttackAnimation)
            || string.IsNullOrWhiteSpace(definition.PowerIconPath)
            || string.IsNullOrWhiteSpace(definition.PowerBigIconPath)
            || string.IsNullOrWhiteSpace(definition.Card.Name?.Chinese)
            || string.IsNullOrWhiteSpace(definition.Card.Name?.English))
            throw new InvalidDataException($"Slot {definition.Slot} is missing its name or visual identity.");
        // Keep legacy validation for original pools. Custom rules govern generation, including replacement
        // slots, but do not retroactively reject cards edited after generation or apply local preferences.
        var exclusions = options.GenerationRules is null ? GenerationExclusions.Default : GenerationExclusions.None;
        CardTemplateValidator.ValidateForGeneration(definition.Card, exclusions, options.NumericRandomMode);
        // RuntimeSpecs are the authoritative execution representation and both localized descriptions are already
        // persisted in the snapshot. Re-rendering them here made resume success depend on process-local legacy text
        // mappings that are populated incidentally while generating cards. An older but fully structured card could
        // therefore fail the first validation, force all six fallback pools to generate, then pass the identical
        // validation after that generation happened to register its wording. Besides the long black screen, this
        // violated the snapshot's purpose. Text projection belongs to generation/migration, never ordinary load.
    }

    private static bool IsSupported(string template) => SupportedTemplates.Value.Contains(template);

    private static IReadOnlySet<string> BuildSupportedTemplates()
    {
        var templates = Enum.GetValues<GeneratedCharacter>()
            .SelectMany(character => CharacterComponentCatalogs.Get(character).Atoms)
            .Select(atom => atom.Template)
            .ToHashSet(StringComparer.Ordinal);
        templates.UnionWith([
            "N_SELECT_HAND_CARD", "N_SELECT_HAND_ATTACK", "I:DrawAndBlockIfSkill",
            // v113 reworked their source cards; the old executable components remain valid in saved runs.
            "I:DrawWithRetain", "M:DamagePerDiscardThisTurn",
            "A:ProxyAtomic_Orbit", "A:ProxyAtomic_ChildOfTheStars",
            // v114 removed these source effects, not their persisted generated-card contracts.
            "F:CreateTheShot", "F:DiscardShootToHand", "F:DiscardToDrawTop",
            "F:ExhaustShoot", "F:IfKi", "F:IfWahKi", "F:NextCardFree",
            "F:DamagePerMelodyCard", "F:MelodyReplay", "F:DislodgeAll",
            // The v115 replacements have different lifetimes or triggers.
            "F:ReplayWahCho", "F:ShotVulnerable", "F:UntilNonMinionDies",
            "F:OnFirstArrowDislodged", "F:UpgradeRandomHand"
        ]);
        return templates;
    }

    private static string Encode<T>(T envelope)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true)) gzip.Write(json);
        return Prefix + Convert.ToBase64String(output.ToArray());
    }

    private static JsonDocument Decode(string payload)
    {
        if (!payload.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Unknown pool snapshot encoding.");
        var compressed = Convert.FromBase64String(payload[Prefix.Length..]);
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        return JsonDocument.Parse(gzip);
    }

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static void AuditRoundTrip(IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools)
    {
        var marker = ToSerializableModifier(activeCharacters, seed, pools);
        var payload = marker.Props?.strings?.Single(property => property.name == PayloadProperty).value
            ?? throw new InvalidOperationException("Pool snapshot audit did not produce a payload.");
        if (!string.Equals(ReadPoolSeed(payload), seed, StringComparison.Ordinal)
            || !string.Equals(ResolveGeneratedPoolSeed(payload, seed + "_ENDLESS_LOOP"),
                seed, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "A mutable run RNG seed replaced the immutable generated-pool snapshot identity.");
        ClearRunPayloadCache();
        var firstCachedPayload = GetOrCreateRunPayload(activeCharacters, seed, pools, out var firstCacheBuild);
        var reusedCachedPayload = GetOrCreateRunPayload(activeCharacters, seed, pools, out var repeatedCacheBuild);
        if (!firstCacheBuild || repeatedCacheBuild || !ReferenceEquals(firstCachedPayload, reusedCachedPayload))
            throw new InvalidOperationException("Run-pool snapshot cache did not reuse its immutable payload.");
        if (!IsCachedRunPayload(activeCharacters, seed, pools, firstCachedPayload)
            || IsCachedRunPayload(activeCharacters, seed + "_OTHER", pools, firstCachedPayload))
            throw new InvalidOperationException("Run-pool snapshot cache identity audit failed.");
        var replacedPools = pools.ToDictionary(pair => pair.Key, pair => pair.Value);
        var replacedCharacter = ChaosRunDefinitions.SupportedPools[0];
        replacedPools[replacedCharacter] = pools[replacedCharacter].ToArray();
        _ = GetOrCreateRunPayload(activeCharacters, seed, replacedPools, out var replacementCacheBuild);
        if (!replacementCacheBuild)
            throw new InvalidOperationException("Run-pool snapshot cache did not detect a replaced pool definition list.");
        ClearRunPayloadCache();
        if (payload.Length > 512_000)
            throw new InvalidOperationException($"Compressed all-pool snapshot is unexpectedly large: {payload.Length} characters.");
        var syntheticSave = new SerializableRun
        {
            Modifiers = [marker], SerializableOdds = new SerializableRunOddsSet(), Players = [],
            SerializableRng = new SerializableRunRngSet { Seed = string.Empty },
            SerializableSharedRelicGrabBag = new SerializableRelicGrabBag(), ExtraFields = new SerializableExtraRunFields()
        };
        var writer = new PacketWriter { WarnOnGrow = false };
        writer.Write(syntheticSave);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer[..writer.BytePosition]);
        var packetSave = reader.Read<SerializableRun>();
        var markerCount = packetSave.Modifiers.Count;
        var readPayload = ReadFrom(packetSave);
        if (!string.Equals(readPayload, payload, StringComparison.Ordinal)
            || packetSave.Modifiers.Count != markerCount)
            throw new InvalidOperationException("Pool snapshot non-mutating load audit failed.");
        var packetPayload = ExtractFrom(packetSave);
        if (!string.Equals(packetPayload, payload, StringComparison.Ordinal)
            || packetSave.Modifiers.Any(modifier => modifier.Id == marker.Id))
            throw new InvalidOperationException("Pool snapshot multiplayer packet round-trip failed.");

        var restored = RestoreAll(payload, activeCharacters, seed, pools, out var report, logFailures: true);
        var roundTripMismatch = FirstDefinitionMismatch(pools, restored);
        if (report.RegeneratedCards != 0 || report.RestoredCards != pools.Values.Sum(cards => cards.Count)
            || roundTripMismatch is not null)
            throw new InvalidOperationException("All-pool snapshot round-trip audit failed: "
                                                + $"restored={report.RestoredCards}, regenerated={report.RegeneratedCards}, "
                                                + $"expected={pools.Values.Sum(cards => cards.Count)}"
                                                + (roundTripMismatch is null ? "." : $"; {roundTripMismatch}"));
        if (!TryRestoreComplete(payload, activeCharacters, seed, out var fastRestored, out var fastReport)
            || fastReport.RegeneratedCards != 0
            || fastReport.RestoredCards != pools.Values.Sum(cards => cards.Count)
            || ChaosRunDefinitions.SupportedPools.Any(character =>
                JsonSerializer.Serialize(fastRestored[character], JsonOptions)
                != JsonSerializer.Serialize(pools[character], JsonOptions)))
            throw new InvalidOperationException("Complete snapshot fast-path audit failed.");

        var reboundCharacters = activeCharacters.Count == 1
                                && activeCharacters.Contains(GeneratedCharacter.Regent)
            ? new[] { GeneratedCharacter.Ironclad }
            : new[] { GeneratedCharacter.Regent };
        var reboundPayload = RebindMultiplayerActiveCharacters(payload, reboundCharacters, seed);
        if (!TryRestoreComplete(reboundPayload, reboundCharacters, seed,
                out var reboundRestored, out var reboundReport)
            || reboundReport.RegeneratedCards != 0
            || reboundReport.RestoredCards != pools.Values.Sum(cards => cards.Count)
            || ChaosRunDefinitions.SupportedPools.Any(character =>
                JsonSerializer.Serialize(reboundRestored[character], JsonOptions)
                != JsonSerializer.Serialize(pools[character], JsonOptions))
            || string.IsNullOrWhiteSpace(MultiplayerFingerprint(payload)))
            throw new InvalidOperationException("Authoritative multiplayer snapshot rebinding audit failed.");

        var lobbyCarrier = (ChaosPoolSnapshotModifier)ModelDb.Modifier<ChaosPoolSnapshotModifier>().ToMutable();
        lobbyCarrier.MultiplayerGenerationModeSpecified = true;
        lobbyCarrier.MultiplayerModEnabled = true;
        lobbyCarrier.PoolSnapshot = payload;
        var serializedCarrier = lobbyCarrier.ToSerializable();
        if (serializedCarrier.Props?.strings?
                .SingleOrDefault(property => property.name == PayloadProperty).value != payload)
            throw new InvalidOperationException("Authoritative multiplayer snapshot carrier serialization failed.");
        if (!TryRestoreForHistory(payload, activeCharacters, seed, out var historyRestored,
                out var historyFailure)
            || historyFailure is not null
            || historyRestored.RejectedCards != 0
            || historyRestored.Cards.Values.Sum(cards => cards.Count) != pools.Values.Sum(cards => cards.Count))
            throw new InvalidOperationException("Run-history snapshot fast-path audit failed.");

        var sparseIds = new[]
        {
            ChaosCardRegistry.Canonical(GeneratedCharacter.Ironclad, 0).Id,
            ChaosCardRegistry.Canonical(GeneratedCharacter.Ironclad, 0).Id,
            ChaosCardRegistry.Canonical(GeneratedCharacter.Colorless, 1).Id
        };
        var sparseMarker = ToHistorySerializableModifier(activeCharacters, seed, pools, sparseIds,
            out var sparseSavedCount)
            ?? throw new InvalidOperationException("Sparse run-history snapshot was unexpectedly empty.");
        var sparsePayload = sparseMarker.Props?.strings?
            .Single(property => property.name == PayloadProperty).value;
        if (sparseSavedCount != 2
            || string.IsNullOrEmpty(sparsePayload)
            || !TryRestoreForHistory(sparsePayload, activeCharacters, seed,
                out var sparseHistoryRestored, out var sparseHistoryFailure)
            || sparseHistoryFailure is not null
            || sparseHistoryRestored.RejectedCards != 0
            || sparseHistoryRestored.Cards.Values.Sum(cards => cards.Count) != 2
            || sparseHistoryRestored.Cards[GeneratedCharacter.Ironclad].Keys.Single() != 0
            || sparseHistoryRestored.Cards[GeneratedCharacter.Colorless].Keys.Single() != 1)
            throw new InvalidOperationException("Sparse final-deck run-history snapshot audit failed.");
        if (!TryCompactHistorySnapshot(payload, activeCharacters, seed, sparseIds,
                out var migratedSparseMarker, out var migrationSourceCount, out var migrationKeptCount,
                out var migrationFailure)
            || migrationFailure is not null
            || migratedSparseMarker is null
            || migrationSourceCount != pools.Values.Sum(cards => cards.Count)
            || migrationKeptCount != 2)
            throw new InvalidOperationException("Legacy full run-history snapshot compaction audit failed.");
        var migratedSparsePayload = migratedSparseMarker.Props?.strings?
            .Single(property => property.name == PayloadProperty).value;
        if (!TryRestoreForHistory(migratedSparsePayload, activeCharacters, seed,
                out var migratedSparseRestore, out var migratedSparseFailure)
            || migratedSparseFailure is not null
            || migratedSparseRestore.Cards.Values.Sum(cards => cards.Count) != 2)
            throw new InvalidOperationException("Compacted legacy run-history snapshot round-trip audit failed.");
        var options = ReadLiveRunOptions(payload, seed);
        if (options.AncientFuel != ChaosRunDefinitions.AncientFuelActive
            || options.UltimateChaos != ChaosRunDefinitions.ActiveUltimateChaos
            || options.ReplaceStartingCards != ChaosRunDefinitions.ActiveReplaceStartingCards
            || options.NumericBalanceOptimization != ChaosRunDefinitions.ActiveNumericBalanceOptimization
            || options.NumericRandomMode != ChaosRunDefinitions.ActiveNumericRandomMode
            || options.PreserveOriginalCards != ChaosRunDefinitions.ActivePreserveOriginalCards)
            throw new InvalidOperationException("Live generation options failed the snapshot round-trip audit.");
        var wrongSeedOptions = ReadLiveRunOptions(payload, seed + "_OTHER");
        if (wrongSeedOptions.UltimateChaos || !wrongSeedOptions.ReplaceStartingCards
            || !wrongSeedOptions.NumericBalanceOptimization || wrongSeedOptions.NumericRandomMode
            || wrongSeedOptions.PreserveOriginalCards || wrongSeedOptions.RandomCardArt)
            throw new InvalidOperationException("An unrelated snapshot changed the live generation defaults.");

        var savedActive = NormalizeCharacters(activeCharacters);
        var orderedPools = ChaosRunDefinitions.SupportedPools
            .Select(character => new PoolEnvelope(character, pools[character])).ToArray();
        var forcedAncientPayload = Encode(new Envelope(SchemaVersion, ModVersion, savedActive, seed, true,
            ChaosRunDefinitions.ActiveUltimateChaos, ChaosRunDefinitions.ActiveReplaceStartingCards,
            ChaosRunDefinitions.ActiveNumericBalanceOptimization, ChaosRunDefinitions.ActiveNumericRandomMode,
            ChaosRunDefinitions.ActivePreserveOriginalCards, orderedPools));
        if (!ReadLiveRunOptions(forcedAncientPayload, seed).AncientFuel)
            throw new InvalidOperationException("Ancient Fuel true snapshot flag was not restored.");
        var retiredLivePayload = Encode(new
        {
            Schema = 4,
            ModVersion = "0.1.0",
            ActiveCharacters = savedActive,
            Seed = seed,
            AncientFuel = false,
            Pools = orderedPools
        });
        _ = RestoreAll(retiredLivePayload, activeCharacters, seed, pools,
            out var retiredLiveReport, logFailures: false);
        if (retiredLiveReport.RestoredCards != 0
            || retiredLiveReport.RegeneratedCards != pools.Values.Sum(cards => cards.Count)
            || !TryRestoreForHistory(retiredLivePayload, activeCharacters, seed,
                out var retiredHistory, out var retiredHistoryFailure)
            || retiredHistoryFailure is not null
            || retiredHistory.Cards.Values.Sum(cards => cards.Count) != pools.Values.Sum(cards => cards.Count))
            throw new InvalidOperationException(
                "Retired schema live-regeneration/history-read compatibility audit failed.");
        var legacyV7Pools = orderedPools.Select(pool => new PoolEnvelope(pool.Character,
            pool.Cards.Select(definition => definition with
            {
                RuntimeSpecs = null,
                UpgradeValueSlots = null
            }).ToArray())).ToArray();
        var legacyV7Payload = Encode(new Envelope(7, "0.2.120", savedActive, seed,
            ChaosRunDefinitions.AncientFuelActive, ChaosRunDefinitions.ActiveUltimateChaos,
            ChaosRunDefinitions.ActiveReplaceStartingCards,
            ChaosRunDefinitions.ActiveNumericBalanceOptimization, false, false, legacyV7Pools));
        var legacyV7Restored = RestoreAll(legacyV7Payload, activeCharacters, seed, pools,
            out var legacyV7Report, logFailures: false);
        if (legacyV7Report.RegeneratedCards != 0
            || legacyV7Restored.Values.SelectMany(cards => cards).Any(definition =>
                definition.RuntimeSpecs is null || definition.UpgradeValueSlots is null
                || definition.Card.Operations.Any(operation => operation.RuntimeSpec is null)))
            throw new InvalidOperationException("Version 7 RuntimeSpec migration audit failed.");

        var legacyV9Payload = Encode(new Envelope(9, "0.3.8", savedActive, seed,
            ChaosRunDefinitions.AncientFuelActive, ChaosRunDefinitions.ActiveUltimateChaos,
            ChaosRunDefinitions.ActiveReplaceStartingCards,
            ChaosRunDefinitions.ActiveNumericBalanceOptimization, ChaosRunDefinitions.ActiveNumericRandomMode,
            ChaosRunDefinitions.ActivePreserveOriginalCards, orderedPools));
        var legacyV9Restored = RestoreAll(legacyV9Payload, activeCharacters, seed, pools,
            out var legacyV9Report, logFailures: false);
        if (legacyV9Report.RegeneratedCards != 0
            || legacyV9Restored.Values.SelectMany(cards => cards).Any(definition =>
                definition.RuntimeSpecs is null || definition.UpgradeValueSlots is null
                || definition.Card.Operations.Any(operation => operation.RuntimeSpec is null)))
            throw new InvalidOperationException("Version 9 structured snapshot migration audit failed.");

        var invalidPools = pools.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<ChaosCardDefinition>)pair.Value.ToArray());
        var invalidCharacter = ChaosRunDefinitions.SupportedPools[0];
        var invalidCards = invalidPools[invalidCharacter].ToArray();
        var invalidOperations = invalidCards[0].Card.Operations.ToArray();
        invalidOperations[0] = invalidOperations[0] with { Template = "REMOVED:Operation" };
        invalidCards[0] = invalidCards[0] with { Card = invalidCards[0].Card with { Operations = invalidOperations } };
        invalidPools[invalidCharacter] = invalidCards;
        var incompatiblePayload = Encode(new Envelope(SchemaVersion, "0.0.0", NormalizeCharacters(activeCharacters), seed,
            ChaosRunDefinitions.AncientFuelActive, ChaosRunDefinitions.ActiveUltimateChaos,
            ChaosRunDefinitions.ActiveReplaceStartingCards,
            ChaosRunDefinitions.ActiveNumericBalanceOptimization,
            ChaosRunDefinitions.ActiveNumericRandomMode,
            ChaosRunDefinitions.ActivePreserveOriginalCards,
            ChaosRunDefinitions.SupportedPools.Select(character => new PoolEnvelope(character, invalidPools[character])).ToArray()));
        var selectivelyRestored = RestoreAll(incompatiblePayload, activeCharacters, seed, pools,
            out var incompatibleReport, logFailures: false);
        if (!incompatibleReport.VersionChanged || incompatibleReport.RegeneratedCards != 1
            || JsonSerializer.Serialize(selectivelyRestored[invalidCharacter][0].Card.Operations, JsonOptions)
                != JsonSerializer.Serialize(pools[invalidCharacter][0].Card.Operations, JsonOptions)
            || selectivelyRestored[invalidCharacter][0].Card.Name?.Chinese != invalidCards[0].Card.Name?.Chinese
            || selectivelyRestored[invalidCharacter][0].PortraitPath != invalidCards[0].PortraitPath)
            throw new InvalidOperationException("All-pool snapshot selective-regeneration audit failed.");
        if (!TryRestoreForHistory(incompatiblePayload, activeCharacters, seed,
                out var incompatibleHistory, out var incompatibleHistoryFailure)
            || incompatibleHistoryFailure is not null
            || incompatibleHistory.RejectedCards != 0
            || incompatibleHistory.Cards[invalidCharacter][0].Card.Operations[0].Template != "REMOVED:Operation")
            throw new InvalidOperationException("Run history applied live gameplay validation or regenerated an old card.");
    }

    private static string? FirstDefinitionMismatch(
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> expected,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> actual)
    {
        foreach (var character in ChaosRunDefinitions.SupportedPools)
        {
            var expectedCards = expected[character];
            var actualCards = actual[character];
            if (expectedCards.Count != actualCards.Count)
                return $"{character} count {actualCards.Count}, expected {expectedCards.Count}";
            for (var index = 0; index < expectedCards.Count; index++)
            {
                var expectedJson = JsonSerializer.Serialize(expectedCards[index], JsonOptions);
                var actualJson = JsonSerializer.Serialize(actualCards[index], JsonOptions);
                if (string.Equals(expectedJson, actualJson, StringComparison.Ordinal)) continue;
                var offset = 0;
                var shared = Math.Min(expectedJson.Length, actualJson.Length);
                while (offset < shared && expectedJson[offset] == actualJson[offset]) offset++;
                var expectedTail = expectedJson.Substring(Math.Max(0, offset - 48),
                    Math.Min(160, expectedJson.Length - Math.Max(0, offset - 48)));
                var actualTail = actualJson.Substring(Math.Max(0, offset - 48),
                    Math.Min(160, actualJson.Length - Math.Max(0, offset - 48)));
                return $"{character} slot {index}, offset {offset}; expected `{expectedTail}`; actual `{actualTail}`";
            }
        }
        return null;
    }

    internal static void AuditAuthoritativeMultiplayerRoundTrip(
        IReadOnlyCollection<GeneratedCharacter> activeCharacters, string seed,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools)
    {
        var gameplayFingerprint = MultiplayerGameplayFingerprint(pools);
        if (gameplayFingerprint.Length != 16)
            throw new InvalidOperationException("Deterministic multiplayer gameplay fingerprint is malformed.");
        var presentationOnlyPools = pools.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<ChaosCardDefinition>)pair.Value.Select(definition => definition with
            {
                PortraitPath = definition.PortraitPath + "#cosmetic-audit",
                HitFx = definition.HitFx + "#cosmetic-audit"
            }).ToArray());
        if (MultiplayerGameplayFingerprint(presentationOnlyPools) != gameplayFingerprint)
            throw new InvalidOperationException(
                "Cosmetic card fields unexpectedly affect the deterministic multiplayer fingerprint.");
        var gameplayChangedPools = pools.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<ChaosCardDefinition>)pair.Value.ToArray());
        var changedCharacter = ChaosRunDefinitions.SupportedPools[0];
        var changedCards = gameplayChangedPools[changedCharacter].ToArray();
        changedCards[0] = changedCards[0] with
        {
            Card = changedCards[0].Card with { Cost = changedCards[0].Card.Cost + 1 }
        };
        gameplayChangedPools[changedCharacter] = changedCards;
        if (MultiplayerGameplayFingerprint(gameplayChangedPools) == gameplayFingerprint)
            throw new InvalidOperationException(
                "A gameplay card change did not affect the deterministic multiplayer fingerprint.");

        var carrier = (ChaosPoolSnapshotModifier)ModelDb.Modifier<ChaosPoolSnapshotModifier>().ToMutable();
        carrier.MultiplayerGenerationModeSpecified = true;
        carrier.MultiplayerModEnabled = true;
        carrier.MultiplayerAddGeneratedCardsSpecified = true;
        carrier.MultiplayerAddGeneratedCards = true;
        carrier.MultiplayerUltimateChaos = true;
        carrier.MultiplayerReplaceStartingCardsSpecified = true;
        carrier.MultiplayerReplaceStartingCards = false;
        carrier.MultiplayerNumericBalanceOptimizationSpecified = true;
        carrier.MultiplayerNumericBalanceOptimization = true;
        carrier.MultiplayerNumericRandomMode = true;
        carrier.MultiplayerPreserveOriginalCards = true;
        carrier.MultiplayerRandomCardArtSpecified = true;
        carrier.MultiplayerRandomCardArt = true;
        carrier.MultiplayerBiweeklyBalanceAdjustmentsSpecified = true;
        carrier.MultiplayerBiweeklyBalanceAdjustments = true;
        carrier.MultiplayerGenerationFingerprint = gameplayFingerprint;
        var serializedCarrier = carrier.ToSerializable();
        var packetWriter = new PacketWriter { WarnOnGrow = false };
        packetWriter.Write(serializedCarrier);
        var restoredCarrier = (ChaosPoolSnapshotModifier)ModifierModel.FromSerializable(serializedCarrier);
        if (packetWriter.BytePosition > 2_048
            || restoredCarrier.PoolSnapshot.Length != 0
            || restoredCarrier.MultiplayerGenerationFingerprint != gameplayFingerprint
            || !restoredCarrier.MultiplayerAddGeneratedCardsSpecified
            || !restoredCarrier.MultiplayerAddGeneratedCards
            || !restoredCarrier.MultiplayerRandomCardArtSpecified
            || !restoredCarrier.MultiplayerRandomCardArt
            || !restoredCarrier.MultiplayerBiweeklyBalanceAdjustmentsSpecified
            || !restoredCarrier.MultiplayerBiweeklyBalanceAdjustments)
            throw new InvalidOperationException(
                $"The lightweight multiplayer generation carrier failed round-trip validation ({packetWriter.BytePosition} bytes).");
        Log.Info($"[AutoAnthony] Lightweight multiplayer carrier audit: fingerprint={gameplayFingerprint}, bytes={packetWriter.BytePosition}.");

        var payload = GetAuthoritativeMultiplayerPayload(activeCharacters, seed, pools);
        var reboundCharacters = new[] { GeneratedCharacter.Ironclad, GeneratedCharacter.Regent };
        var reboundPayload = RebindMultiplayerActiveCharacters(payload, reboundCharacters, seed);
        var restoredComplete = TryRestoreComplete(reboundPayload, reboundCharacters, seed,
            out var restored, out var report);
        var mismatch = restoredComplete ? FirstDefinitionMismatch(pools, restored) : null;
        if (!restoredComplete
            || report.RegeneratedCards != 0
            || report.RestoredCards != pools.Values.Sum(cards => cards.Count)
            || mismatch is not null)
            throw new InvalidOperationException(
                "Numeric-random authoritative multiplayer snapshot round-trip failed: "
                + $"complete={restoredComplete}, restored={report.RestoredCards}, "
                + $"regenerated={report.RegeneratedCards}, mismatch={mismatch ?? "none"}, "
                + $"failure={report.Failure ?? "none"}.");
    }
#endif
}
