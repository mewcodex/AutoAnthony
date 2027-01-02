using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using System.Buffers.Binary;
using ChaosCardGenerator;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Cards;

using static ChaosCardGenerator.GenerationParameters;

namespace AutoAnthony;

public sealed record ChaosCardDefinition(
    int Slot,
    GeneratedCard Card,
    string PortraitPath,
    string HitFx,
    string AttackAnimation,
    string PowerIconPath,
    string PowerBigIconPath,
    IReadOnlyList<OperationRuntimeSpec>? RuntimeSpecs = null,
    IReadOnlyList<string?>? UpgradeValueSlots = null,
    string? PortraitSourceId = null,
    string? PortraitVariantId = null,
    string? PortraitVariantPath = null);

public static class ChaosRunDefinitions
{
    private sealed record ArtSource(
        GeneratedCharacter Owner,
        CardModel Card,
        IReadOnlySet<string> DescriptionSchemas,
        IReadOnlySet<string> Templates,
        ComponentAtom? PrimaryEffect);

    private sealed record ArtCandidate(
        ArtSource Source,
        string PortraitPath,
        string? VariantId,
        string? VariantPath);

    private sealed record ArtQuery(
        IReadOnlySet<string> DescriptionSchemas,
        IReadOnlySet<string> Templates,
        GeneratorOperation? PrimaryEffect);

    public const int BasicCount = BuiltInPoolLayout.BasicCount;
    public const int SilentBasicCount = BuiltInPoolLayout.SilentBasicCount;
    public const int CommonCount = BuiltInPoolLayout.CommonCount;
    public const int UncommonCount = BuiltInPoolLayout.UncommonCount;
    public const int RareCount = BuiltInPoolLayout.RareCount;
    public const int AncientCount = BuiltInPoolLayout.AncientCount;
    public const int ColorlessUncommonCount = BuiltInPoolLayout.ColorlessUncommonCount;
    public const int ColorlessRareCount = BuiltInPoolLayout.ColorlessRareCount;
    public const int ColorlessCount = ColorlessUncommonCount + ColorlessRareCount;
    public const int TotalCount = BasicCount + CommonCount + UncommonCount + RareCount + AncientCount;
    public const int SilentTotalCount = SilentBasicCount + CommonCount + UncommonCount + RareCount + AncientCount;
    public const int FoolRareCount = BuiltInPoolLayout.FoolRareCount;
    public const int FoolTotalCount = BasicCount + CommonCount + UncommonCount + FoolRareCount + AncientCount;

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim AsyncGenerationGate = new(1, 1);
    private static readonly Dictionary<GeneratedCharacter, InstalledPool> InstalledPools = new();
    private static readonly HashSet<GeneratedCharacter> ActiveCharacterSet = [];
    private static volatile IReadOnlyList<GeneratedCharacter> _activeCharactersSnapshot = Array.Empty<GeneratedCharacter>();
    private static volatile bool _ancientFuelActive;
    private static volatile bool _activeUltimateChaos;
    private static volatile bool _activeNumericBalanceOptimization = true;
    private static volatile bool _activeReplaceStartingCards = true;
    private static volatile bool _activeNumericRandomMode;
    private static volatile bool _activePreserveOriginalCards;
    private static volatile bool _activeRandomCardArt;
    private static volatile bool _runActive;
    private static CardModel[]? _originalColorlessCards;
    private static ArtSource[]? _originalArtSources;
    private static readonly object ArtSourceGate = new();
    private static readonly Lazy<IReadOnlyDictionary<string, Type>> NativeCardTypesByName = new(() =>
        typeof(CardModel).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(CardModel).IsAssignableFrom(type))
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal));

    internal sealed record InstalledPool(string Seed, ChaosPoolSnapshot.LiveRunOptions Options,
        IReadOnlyList<ChaosCardDefinition> Cards);

    internal sealed record RuntimePoolState(
        IReadOnlyDictionary<GeneratedCharacter, InstalledPool> Pools,
        IReadOnlyList<GeneratedCharacter> ActiveCharacters,
        ChaosPoolSnapshot.LiveRunOptions Options,
        ChaosPoolSnapshot.CachedRunPayload? PayloadCache);
    internal static readonly GeneratedCharacter[] SupportedPools =
    [
        GeneratedCharacter.Ironclad, GeneratedCharacter.Silent, GeneratedCharacter.Defect,
        GeneratedCharacter.Necrobinder, GeneratedCharacter.Regent, GeneratedCharacter.Colorless, GeneratedCharacter.Fool
    ];

    public static string ActiveSeed
    {
        get
        {
            lock (Gate) return InstalledPools.GetValueOrDefault(GeneratedCharacter.Ironclad)?.Seed ?? string.Empty;
        }
    }
    public static bool AncientFuelActive => _ancientFuelActive;
    public static bool ActiveUltimateChaos => _activeUltimateChaos;
    public static bool ActiveNumericBalanceOptimization => _activeNumericBalanceOptimization;
    public static bool ActiveReplaceStartingCards => _activeReplaceStartingCards;
    public static bool ActiveNumericRandomMode => _activeNumericRandomMode;
    public static bool ActivePreserveOriginalCards => _activePreserveOriginalCards;
    public static bool ActiveRandomCardArt => _activeRandomCardArt;
    public static IReadOnlyList<GeneratedCharacter> ActiveCharacters => _activeCharactersSnapshot;
    // Kept for older call sites that genuinely require a single-player run. Multiplayer callers must use
    // ActiveCharacters or IsCharacterRunActive instead of silently choosing one player.
    public static GeneratedCharacter? ActiveCharacter
    {
        get
        {
            var active = _activeCharactersSnapshot;
            return active.Count == 1 ? active[0] : null;
        }
    }
    public static bool IsRunActive => _runActive;
    public static bool IsCharacterRunActive(GeneratedCharacter character)
    {
        lock (Gate) return ActiveCharacterSet.Contains(character);
    }
    public static IReadOnlyList<ChaosCardDefinition> Cards => GetCards(GeneratedCharacter.Ironclad);

    internal static RuntimePoolState CaptureRuntimeState()
    {
        lock (Gate)
            return new RuntimePoolState(new Dictionary<GeneratedCharacter, InstalledPool>(InstalledPools),
                ActiveCharacters, CurrentOptions, ChaosPoolSnapshot.CaptureRunPayloadCache());
    }

    internal static void RestoreRuntimeState(RuntimePoolState state)
    {
        lock (Gate)
        {
            SetActiveCharacters(state.ActiveCharacters);
            ApplyRunOptions(state.Options);
            foreach (var character in SupportedPools)
            {
                if (state.Pools.TryGetValue(character, out var previous))
                {
                    if (!ReferenceEquals(InstalledPools.GetValueOrDefault(character), previous))
                        SetDefinitions(character, previous);
                }
                else if (InstalledPools.Remove(character)) ResetCanonicalCardCaches(character);
            }
            ChaosPoolSnapshot.RestoreRunPayloadCache(state.PayloadCache);
        }
    }

    public static void ActivateLibraryPreview()
    {
        // Library placeholders are not a run and must stay cheap/stable regardless of the persisted option.
        // The selected mode is applied by Activate when an actual run is created.
        const bool ultimateChaos = false;
        lock (Gate)
        {
            CaptureOriginalColorlessCards();
            foreach (var character in SupportedPools)
                BuildPreview(character, $"{character.ToString().ToUpperInvariant()}_CHAOS_LIBRARY_PREVIEW", ultimateChaos,
                    balancedValues: true);
        }
    }

    public static void Activate(string seed) => Activate(GeneratedCharacter.Ironclad, seed);

    public static void Activate(GeneratedCharacter character, string seed)
        => Activate([character], seed);

    public static void Activate(IEnumerable<GeneratedCharacter> characters, string seed)
        => ActivateWithMode(characters, seed, ChaosModSettings.EffectiveUltimateChaos,
            ChaosModSettings.ReplaceStartingCards, ChaosModSettings.EffectiveNumericBalanceOptimization,
            ChaosModSettings.EffectiveNumericRandomMode, ChaosModSettings.PreserveOriginalCards,
            ChaosModSettings.RandomCardArt, showProgress: true);

    internal static Task<ChaosGenerationProgressOverlay?> ActivateAsync(GeneratedCharacter character, string seed)
        => ActivateAsync([character], seed);

    internal sealed record PreparedPools(string Seed, ChaosPoolSnapshot.LiveRunOptions Options,
        IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> Definitions,
        ChaosGenerationProgressOverlay? Progress);

    internal static async Task<ChaosGenerationProgressOverlay?> ActivateAsync(
        IEnumerable<GeneratedCharacter> characters, string seed, bool? forcedUltimateChaos = null,
        bool? forcedReplaceStartingCards = null, bool? forcedNumericBalanceOptimization = null,
        bool? forcedNumericRandomMode = null, bool? forcedPreserveOriginalCards = null,
        bool? forcedRandomCardArt = null)
    {
        var activeCharacters = NormalizeCharacters(characters);
        if (activeCharacters.Length == 0)
        {
            DeactivateRun();
            return null;
        }

        seed = NormalizeSeed(activeCharacters, seed);
        var options = new ChaosPoolSnapshot.LiveRunOptions(ShouldUseAncientFuel(seed),
            forcedUltimateChaos ?? ChaosModSettings.EffectiveUltimateChaos,
            forcedReplaceStartingCards ?? ChaosModSettings.ReplaceStartingCards,
            forcedNumericBalanceOptimization ?? ChaosModSettings.EffectiveNumericBalanceOptimization,
            forcedNumericRandomMode ?? ChaosModSettings.EffectiveNumericRandomMode,
            forcedPreserveOriginalCards ?? ChaosModSettings.PreserveOriginalCards,
            forcedRandomCardArt ?? ChaosModSettings.RandomCardArt);
        var prepared = await PreparePoolsAsync(seed, options);
        try
        {
            InstallPreparedPools(activeCharacters, prepared);
            return prepared.Progress;
        }
        catch
        {
            prepared.Progress?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Generates a complete candidate on worker threads and assembles Godot-backed presentation data on the
    /// main thread. The candidate can be cancelled or discarded without changing the active run.
    /// </summary>
    internal static async Task<PreparedPools> PreparePoolsAsync(string seed, ChaosPoolSnapshot.LiveRunOptions options,
        CancellationToken cancellationToken = default)
    {
        options = GenerationRuleSettings.Capture(seed, options);
        await AsyncGenerationGate.WaitAsync(cancellationToken);
        ChaosGenerationProgressOverlay? progress = null;
        try
        {
            Dictionary<GeneratedCharacter, InstalledPool> previous;
            var prepared = new Dictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>>();
            lock (Gate)
            {
                CaptureOriginalColorlessCards();
                previous = new(InstalledPools);
                foreach (var pool in SupportedPools)
                    if (!NeedsBuild(pool, seed, options))
                        prepared.Add(pool, InstalledPools[pool].Cards);
            }
            var pendingPools = SupportedPools.Where(pool => !prepared.ContainsKey(pool)).ToArray();
            if (pendingPools.Length == 0) return new PreparedPools(seed, options, prepared, null);

            progress = ChaosGenerationProgressOverlay.Create(
                pendingPools.Sum(pool => GenerationCountFor(pool, options.PreserveOriginalCards)));
            var completed = 0;
            foreach (var pool in pendingPools)
            {
                cancellationToken.ThrowIfCancellationRequested();
                previous.TryGetValue(pool, out var previousPool);
                prepared[pool] = await GenerateDefinitionsWithRecoveryAsync(pool, seed, options,
                    completed, progress, previousPool?.Cards, cancellationToken);
                completed += GenerationCountFor(pool, options.PreserveOriginalCards);
                progress.Report(completed);
            }
            // Leave the completed counter visible for one process frame before the lobby or run transition.
            await NextProcessFrame();
            cancellationToken.ThrowIfCancellationRequested();
            progress.ShowEnteringRun();
            await NextProcessFrame();
            cancellationToken.ThrowIfCancellationRequested();
            return new PreparedPools(seed, options, prepared, progress);
        }
        catch
        {
            progress?.Dispose();
            throw;
        }
        finally
        {
            AsyncGenerationGate.Release();
        }
    }

    internal static void InstallPreparedPools(IEnumerable<GeneratedCharacter> characters, PreparedPools prepared)
    {
        lock (Gate)
        {
            var previous = CaptureRuntimeState();
            try
            {
                SetActiveCharacters(NormalizeCharacters(characters));
                ApplyRunOptions(prepared.Options);
                foreach (var pool in SupportedPools)
                    if (NeedsBuild(pool, prepared.Seed, prepared.Options)
                        || !ReferenceEquals(InstalledPools[pool].Cards, prepared.Definitions[pool]))
                        SetDefinitions(pool, new InstalledPool(prepared.Seed, prepared.Options, prepared.Definitions[pool]));
            }
            catch
            {
                RestoreRuntimeState(previous);
                throw;
            }
        }
    }

    private static string? _activeGenerationRules;
    internal static bool ActiveInitialArrow { get; private set; }
    internal static bool ActiveStarterRelics { get; private set; }

    private static void ApplyRunOptions(ChaosPoolSnapshot.LiveRunOptions options)
    {
        _ancientFuelActive = options.AncientFuel;
        _activeUltimateChaos = options.UltimateChaos;
        _activeReplaceStartingCards = options.ReplaceStartingCards;
        _activeNumericBalanceOptimization = options.NumericBalanceOptimization;
        _activeNumericRandomMode = options.NumericRandomMode;
        _activePreserveOriginalCards = options.PreserveOriginalCards;
        _activeRandomCardArt = options.RandomCardArt;
        _activeGenerationRules = options.GenerationRules;
        var gameplay = GenerationRuleSettings.ForRun(options).Gameplay!;
        ActiveInitialArrow = gameplay.InitialArrow;
        ActiveStarterRelics = options.ReplaceStartingCards && gameplay.StarterRelics;
    }

    internal static ChaosPoolSnapshot.LiveRunOptions CurrentOptions =>
        new(AncientFuelActive, ActiveUltimateChaos, ActiveReplaceStartingCards, ActiveNumericBalanceOptimization,
            ActiveNumericRandomMode, ActivePreserveOriginalCards, ActiveRandomCardArt)
        { GenerationRules = _activeGenerationRules };

    private static ChaosPoolSnapshot.LiveRunOptions ActiveOptions(bool ultimateChaos, bool balancedValues,
        bool randomizeNumericValues) => CurrentOptions with
        {
            UltimateChaos = ultimateChaos,
            NumericBalanceOptimization = balancedValues,
            NumericRandomMode = randomizeNumericValues
        };

    /// <summary>
    /// A single pool must never silently turn an otherwise generated run into a vanilla run. First retry the
    /// constrained assembly with an independent deterministic stream, then use a reference-free relaxed pool.
    /// The immutable preview/previous pool is the last-resort playable database if the generator itself throws.
    /// Multiplayer remains deterministic because the host serializes the recovered definitions authoritatively.
    /// </summary>
    private static async Task<IReadOnlyList<ChaosCardDefinition>> GenerateDefinitionsWithRecoveryAsync(
        GeneratedCharacter character, string seed, ChaosPoolSnapshot.LiveRunOptions options,
        int completed, ChaosGenerationProgressOverlay progress, IReadOnlyList<ChaosCardDefinition>? previous,
        CancellationToken cancellationToken)
    {
        var recovery = GenerationRuleSettings.ForRun(options).RulesFor(character).Policies.ValuesFor("Recovery");
        var stages = new[]
        {
            (Seed: seed, EnforceConstraints: true, SuppressDerivativeReferences: false, Name: "primary"),
            (Seed: seed + "/POOL_RECOVERY", EnforceConstraints: true,
                SuppressDerivativeReferences: true, Name: "constrained recovery"),
            (Seed: seed + "/POOL_RELAXED_RECOVERY", EnforceConstraints: false,
                SuppressDerivativeReferences: true, Name: "relaxed recovery")
        };
        Exception? lastFailure = null;
        foreach (var stage in stages)
        {
            if (stage.Name == "constrained recovery" && recovery[0] == 0
                || stage.Name == "relaxed recovery" && recovery[1] == 0) continue;
            cancellationToken.ThrowIfCancellationRequested();
            var latestInPool = 1;
            progress.Report(completed + latestInPool);
            await NextProcessFrame();
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var placeholders = CaptureAncientPlaceholders(character, options.PreserveOriginalCards,
                    stage.EnforceConstraints);
                var generationTask = Task.Run(() => GenerateCardCandidates(character, stage.Seed, options,
                    stage.EnforceConstraints, current => Interlocked.Exchange(ref latestInPool, current),
                    stage.SuppressDerivativeReferences, placeholders, cancellationToken), cancellationToken);
                while (!generationTask.IsCompleted)
                {
                    if (cancellationToken.IsCancellationRequested)
                        progress.Dispose();
                    else
                        progress.Report(completed + Math.Clamp(Volatile.Read(ref latestInPool), 1,
                            GenerationCountFor(character, options.PreserveOriginalCards)));
                    await NextProcessFrame();
                }

                var candidate = await generationTask;
                cancellationToken.ThrowIfCancellationRequested();
                var definitions = BuildDefinitions(character, options, stage.EnforceConstraints, candidate);
                if (stage.Name != "primary")
                    Log.Warn($"[AutoAnthony] Recovered {character} run-pool generation through {stage.Name}.");
                return definitions;
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastFailure = exception;
                Log.Error($"[AutoAnthony] {character} {stage.Name} pool generation failed: {exception}");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (recovery[2] != 0 && previous?.Count == FullCountFor(character))
        {
            Log.Error($"[AutoAnthony] Reused the complete previous {character} pool after all deterministic "
                      + $"recovery stages failed. Last failure: {lastFailure}");
            return previous;
        }

        throw new InvalidOperationException(
            $"Could not generate or recover a complete {character} card pool.", lastFailure);
    }

    private static async Task NextProcessFrame()
    {
        if (Engine.GetMainLoop() is SceneTree tree)
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        else
            await Task.Delay(16);
    }

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static void ActivateForStartupAudit(IEnumerable<GeneratedCharacter> characters, string seed,
        bool randomizeNumericValues = false)
        => ActivateWithMode(characters, seed, ultimateChaos: false, replaceStartingCards: true,
            balancedValues: true, randomizeNumericValues, preserveOriginalCards: false,
            randomCardArt: false, showProgress: false);

    internal static void SelectActiveCharactersForStartupAudit(IEnumerable<GeneratedCharacter> characters,
        bool replaceStartingCards = true, bool preserveOriginalCards = false)
    {
        // ModelDb startup already built and audited the immutable library-preview definitions for all six pools.
        // Replacement audits only need to vary which characters are active; regenerating all pools for every
        // single-player case used to dominate startup time without testing any additional generation behavior.
        lock (Gate)
        {
            SetActiveCharacters(NormalizeCharacters(characters));
            ApplyRunOptions(new ChaosPoolSnapshot.LiveRunOptions(false, false, replaceStartingCards, true, false,
                preserveOriginalCards, false));
        }
    }
#endif

    private static void ActivateWithMode(IEnumerable<GeneratedCharacter> characters, string seed, bool ultimateChaos,
        bool replaceStartingCards, bool balancedValues, bool randomizeNumericValues, bool preserveOriginalCards,
        bool randomCardArt, bool showProgress)
    {
        var activeCharacters = NormalizeCharacters(characters);
        if (activeCharacters.Length == 0)
        {
            DeactivateRun();
            return;
        }
        seed = NormalizeSeed(activeCharacters, seed);
        lock (Gate)
        {
            SetActiveCharacters(activeCharacters);
            var options = GenerationRuleSettings.Capture(seed, new ChaosPoolSnapshot.LiveRunOptions(
                ShouldUseAncientFuel(seed), ultimateChaos, replaceStartingCards, balancedValues,
                randomizeNumericValues, preserveOriginalCards, randomCardArt));
            ApplyRunOptions(options);
            CaptureOriginalColorlessCards();
            var pendingPools = SupportedPools.Where(pool => NeedsBuild(pool, seed, options)).ToArray();
            using var progress = showProgress && pendingPools.Length > 0
                ? ChaosGenerationProgressOverlay.Create(pendingPools.Sum(GenerationCountFor))
                : null;
            var completed = 0;
            foreach (var pool in pendingPools)
            {
                var completedBeforePool = completed;
                Build(pool, seed, ultimateChaos, balancedValues, randomizeNumericValues,
                    current => progress?.Report(completedBeforePool + current));
                completed += GenerationCountFor(pool);
            }
        }
    }

    public static ChaosPoolRestoreReport ActivateFromSave(GeneratedCharacter character, string seed, string? snapshot)
        => ActivateFromSave([character], seed, snapshot);

    public static ChaosPoolRestoreReport ActivateFromSave(IEnumerable<GeneratedCharacter> characters, string seed, string? snapshot) =>
        ActivateFromSave(characters, seed, snapshot, preferSavedSeed: false);

    internal static ChaosPoolRestoreReport ActivateFromRunSave(IEnumerable<GeneratedCharacter> characters,
        string runtimeSeed, string? snapshot) => ActivateFromSave(characters, runtimeSeed, snapshot, preferSavedSeed: true);

    private static ChaosPoolRestoreReport ActivateFromSave(IEnumerable<GeneratedCharacter> characters, string seed,
        string? snapshot, bool preferSavedSeed)
    {
        var activeCharacters = NormalizeCharacters(characters);
        if (activeCharacters.Length == 0)
            throw new InvalidOperationException("A generated-card save must contain at least one supported player character.");
        seed = NormalizeSeed(activeCharacters, seed);
        lock (Gate)
        {
            CaptureOriginalColorlessCards();
            var scan = ChaosPoolSnapshot.ScanForLiveRestore(snapshot, activeCharacters, seed, preferSavedSeed);
            var restored = new Dictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>>(SupportedPools.Length);
            foreach (var pair in scan.Pools)
                if (!pair.Value.NeedsFallback)
                    restored.Add(pair.Key, pair.Value.Merge(null));

            if (restored.Count != SupportedPools.Length)
                RecoverMissingPools(scan, restored);

            InstallPreparedPools(activeCharacters, new PreparedPools(scan.Seed, scan.Options, restored, Progress: null));
            return scan.Report;
        }
    }

    private static void RecoverMissingPools(ChaosPoolSnapshot.LiveSnapshotRecovery scan,
        Dictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> restored)
    {
        var options = scan.Options;
        var affected = SupportedPools.Where(character => scan.Pools[character].NeedsFallback).ToArray();
        using var generationMode = ChaosModSettings.OverrideGenerationMode(options.UltimateChaos,
            options.NumericBalanceOptimization, options.NumericRandomMode);
        using var progress = ChaosGenerationProgressOverlay.Create(
            affected.Sum(pool => GenerationCountFor(pool, options.PreserveOriginalCards)));
        var completed = 0;
        foreach (var pool in affected)
        {
            var completedBeforePool = completed;
            // Keep the existing seed and pool-level generation constraints for replacement candidates.
            // Only missing slots are filled, including when an intact saved card depends on a retired component.
            var fallback = GenerateDefinitionsResponsive(pool, scan.Seed, options,
                current => progress.Report(completedBeforePool + current));
            restored.Add(pool, scan.Pools[pool].Merge(fallback));
            completed += GenerationCountFor(pool, options.PreserveOriginalCards);
        }
    }

    private static bool NeedsBuild(GeneratedCharacter character, string seed, ChaosPoolSnapshot.LiveRunOptions options) =>
        !InstalledPools.TryGetValue(character, out var cached) || cached.Seed != seed
        || cached.Options != options || cached.Cards.Count != FullCountFor(character);

    private static void Build(GeneratedCharacter character, string seed, bool ultimateChaos, bool balancedValues,
        bool randomizeNumericValues, Action<int>? progress = null)
    {
        var options = ActiveOptions(ultimateChaos, balancedValues, randomizeNumericValues);
        if (!NeedsBuild(character, seed, options)) return;

        SetDefinitions(character, new InstalledPool(seed, options,
            GenerateDefinitions(character, seed, ultimateChaos, balancedValues, randomizeNumericValues,
                progress: progress)));
    }

    private static void BuildPreview(GeneratedCharacter character, string seed, bool ultimateChaos,
        bool balancedValues)
    {
        var options = new ChaosPoolSnapshot.LiveRunOptions(false, ultimateChaos, true, balancedValues, false,
            false, false);
        if (!NeedsBuild(character, seed, options)) return;
        var candidate = GenerateCardCandidates(character, seed, options, enforcePoolConstraints: false, progress: null);
        SetDefinitions(character, new InstalledPool(seed, options,
            BuildDefinitions(character, options, enforcePoolConstraints: false, candidate)));
    }

    private static IReadOnlyList<ChaosCardDefinition> GenerateDefinitions(GeneratedCharacter character, string seed,
        bool ultimateChaos, bool balancedValues, bool randomizeNumericValues,
        bool enforcePoolConstraints = true, Action<int>? progress = null)
    {
        var options = ActiveOptions(ultimateChaos, balancedValues, randomizeNumericValues);
        var candidate = GenerateCardCandidates(character, seed, options, enforcePoolConstraints, progress);
        return BuildDefinitions(character, options, enforcePoolConstraints, candidate);
    }

    /// <summary>
    /// RunState.FromSerializable is synchronous in v111. Generate its rare incompatible-save fallbacks on a worker
    /// and service native window events while waiting, so Windows does not mark the game as hung and the overlay
    /// can still redraw even though this boundary cannot await Godot process frames.
    /// </summary>
    private static IReadOnlyList<ChaosCardDefinition> GenerateDefinitionsResponsive(
        GeneratedCharacter character,
        string seed,
        ChaosPoolSnapshot.LiveRunOptions options,
        Action<int> progress)
    {
        var latest = 1;
        progress(latest);
        // ActivateFromSave holds Gate on this thread. Capture shared placeholders before starting the
        // worker: acquiring Gate from that worker while this thread waits for it is a real deadlock.
        // Quick reload mods can enter this compatibility-recovery path without returning to the menu.
        var ancientPlaceholders = CaptureAncientPlaceholders(character, options.PreserveOriginalCards,
            enforcePoolConstraints: true);
        var task = Task.Run(() => GenerateCardCandidates(character, seed, options, enforcePoolConstraints: true,
            current => Interlocked.Exchange(ref latest, current), ancientPlaceholders: ancientPlaceholders));
        while (!task.Wait(8))
        {
            progress(Math.Clamp(Volatile.Read(ref latest), 1, GenerationCountFor(character, options.PreserveOriginalCards)));
            try
            {
                DisplayServer.ProcessEvents();
            }
            catch
            {
                // Headless audits have no active display server.
            }
        }
        var candidate = task.GetAwaiter().GetResult();
        progress(GenerationCountFor(character, options.PreserveOriginalCards));
        return BuildDefinitions(character, options, enforcePoolConstraints: true, candidate);
    }

    private sealed record GeneratedPoolCandidate(
        GeneratedCard[] Cards,
        Random Random,
        GeneratedRarity[] Rarities
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        , int AttemptsUsed,
        long GenerationMilliseconds,
        long CardAssemblyMilliseconds,
        long PoolRepairMilliseconds
#endif
        );

    private static GeneratedPoolCandidate GenerateCardCandidates(GeneratedCharacter character, string seed,
        ChaosPoolSnapshot.LiveRunOptions options, bool enforcePoolConstraints,
        Action<int>? progress, bool suppressDerivativeReferences = false,
        GeneratedCard[]? ancientPlaceholders = null, CancellationToken cancellationToken = default)
    {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var stopwatch = Stopwatch.StartNew();
#endif
        var random = new Random(StableSeed(character, seed));
        var preset = GenerationRuleSettings.ForRun(options);
        var exclusions = preset.RulesFor(character);
        var request = new ComponentProfileRequest(character, options.UltimateChaos);
        var profile = preset.Profile(character);
        var poolPolicy = PoolGenerationPolicy.For(character, exclusions.Policies);
        using var policyScope = new GenerationPolicies.Scope(exclusions.Policies);
        var poolAttempts = exclusions.Policies.Get(PolicyKind.PoolAttempts)?[0] ?? 1;
        var rarities = BuiltInPoolLayout.Rarities(character);
        var omitGeneratedAncients = enforcePoolConstraints && options.PreserveOriginalCards
            && character != GeneratedCharacter.Colorless;
        var generatedRarities = omitGeneratedAncients
            ? rarities.Take(rarities.Length - AncientCount).ToArray()
            : rarities;
        GeneratedCard[]? generatedCards;
        var poolConstraintFailure = string.Empty;
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var attemptsUsed = 0;
        long cardAssemblyMilliseconds = 0;
        long poolRepairMilliseconds = 0;
#endif
        GeneratedCard[] GenerateCandidate(RandomCardGenerator generator)
        {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            var candidateStopwatch = Stopwatch.StartNew();
            long localRepairMilliseconds = 0;
#endif
            var cards = new GeneratedCard[generatedRarities.Length];
            for (var index = 0; index < generatedRarities.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cards[index] = generator.Generate(generatedRarities[index]);
                progress?.Invoke(index + 1);
                // Repair the complete starting subset before the generator has reserved names and pool-unique
                // components for the other ~80 cards. Late repair could exhaust the uniqueness space and fail even
                // though plenty of legal Basic replacements existed when this subset was first assembled.
                if (index + 1 == poolPolicy.StartingDeckSize && enforcePoolConstraints
                    && poolPolicy.EnforceStartingCoverage && options.ReplaceStartingCards)
                {
                    var startingCards = cards.Take(poolPolicy.StartingDeckSize).ToArray();
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                    var repairStopwatch = Stopwatch.StartNew();
#endif
                    EnsureStartingDeckCoverage(startingCards, generator, poolPolicy);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                    repairStopwatch.Stop();
                    localRepairMilliseconds += repairStopwatch.ElapsedMilliseconds;
#endif
                    Array.Copy(startingCards, cards, startingCards.Length);
                }
            }
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            candidateStopwatch.Stop();
            cardAssemblyMilliseconds += Math.Max(0,
                candidateStopwatch.ElapsedMilliseconds - localRepairMilliseconds);
            poolRepairMilliseconds += localRepairMilliseconds;
#endif
            return cards;
        }
        // Relaxed recovery skips pool quotas but must retain the run's card-level exclusions.
        // Library previews supply default options.
        if (!enforcePoolConstraints)
        {
            var previewGenerator = new RandomCardGenerator(request, exclusions, random.Next(),
                options.AncientFuel, balancedValues: options.NumericBalanceOptimization,
                randomizeNumericValues: options.NumericRandomMode,
                suppressDerivativeReferences: suppressDerivativeReferences, resolvedProfile: profile);
            generatedCards = GenerateCandidate(previewGenerator);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            attemptsUsed = 1;
#endif
        }
        else
        {
            generatedCards = null;
            for (var attempt = 0; attempt < poolAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                attemptsUsed = attempt + 1;
#endif
                var generator = new RandomCardGenerator(request, exclusions, random.Next(), options.AncientFuel,
                    suppressDerivativeReferences: suppressDerivativeReferences && On("Recovery", 3)
                        || attempt == poolAttempts - 1
                        && exclusions.Policies.Get(PolicyKind.FinalReferenceFree) is not null,
                    balancedValues: options.NumericBalanceOptimization, randomizeNumericValues: options.NumericRandomMode,
                    resolvedProfile: profile, canRetryPool: attempt + 1 < poolAttempts);
                GeneratedCard[] candidateCards;
                try
                {
                    candidateCards = GenerateCandidate(generator);
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                    var repairStopwatch = Stopwatch.StartNew();
#endif
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureXCostDistribution(candidateCards, generatedRarities, generator, random, poolPolicy);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!TryResolvePoolSupportConstraints(candidateCards, generatedRarities, generator, random,
                            poolPolicy,
                            checkStartingDeck: options.ReplaceStartingCards
                                               && character != GeneratedCharacter.Colorless,
                            out poolConstraintFailure))
                    {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                        repairStopwatch.Stop();
                        poolRepairMilliseconds += repairStopwatch.ElapsedMilliseconds;
#endif
                        continue;
                    }
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
                    repairStopwatch.Stop();
                    poolRepairMilliseconds += repairStopwatch.ElapsedMilliseconds;
#endif
                }
                catch (Exception exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Coverage/X-quota repair is part of speculative whole-pool assembly. A failed candidate must
                    // consume one bounded attempt, not escape after every card slot was already reported complete.
                    poolConstraintFailure = exception.Message;
                    continue;
                }
                generatedCards = candidateCards;
                break;
            }
        }
        if (generatedCards is null)
            throw new InvalidOperationException($"Could not assemble a constraint-consistent {character} pool after "
                + $"{poolAttempts} bounded attempts: {poolConstraintFailure}");

        if (!ComponentPolicy.TryAuditGeneratedPool(generatedCards, exclusions.Policies, out var multiplicityFailure))
            throw new InvalidOperationException($"Generated {character} pool violates component multiplicity: "
                                                + multiplicityFailure);

        if (omitGeneratedAncients)
        {
            var placeholders = ancientPlaceholders ?? CaptureAncientPlaceholders(character, options.PreserveOriginalCards, enforcePoolConstraints);
            generatedCards = generatedCards.Concat(placeholders).ToArray();
        }

        var multiplayer = MultiplayerCardGenerator.Generate(character,
            StableSeed(character, seed + "/multiplayer-v1"), options.UltimateChaos,
            options.NumericBalanceOptimization, options.NumericRandomMode, options.AncientFuel, generatedCards,
            exclusions, profile);
        if (!ComponentPolicy.TryAuditGeneratedPool(multiplayer, exclusions.Policies, out multiplicityFailure))
            throw new InvalidOperationException($"Generated {character} multiplayer pool violates component multiplicity: "
                + multiplicityFailure);
        for (var index = 0; index < multiplayer.Length; index++)
            progress?.Invoke(generatedRarities.Length + index + 1);
        generatedCards = generatedCards.Concat(multiplayer).ToArray();
        rarities = rarities.Concat(multiplayer.Select(card => card.Rarity)).ToArray();

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        stopwatch.Stop();
        return new GeneratedPoolCandidate(generatedCards, random, rarities, attemptsUsed,
            stopwatch.ElapsedMilliseconds, cardAssemblyMilliseconds, poolRepairMilliseconds);
#else
        return new GeneratedPoolCandidate(generatedCards, random, rarities);
#endif
    }

    private static GeneratedCard[] CaptureAncientPlaceholders(GeneratedCharacter character, bool preserveOriginalCards,
        bool enforcePoolConstraints)
    {
        if (!enforcePoolConstraints || !preserveOriginalCards || character == GeneratedCharacter.Colorless)
            return [];
        lock (Gate)
        {
            if (!InstalledPools.TryGetValue(character, out var existing) || existing.Cards.Count < CountFor(character))
                throw new InvalidOperationException(
                    $"The {character} library preview did not provide fixed Ancient slot placeholders.");
            return existing.Cards.Skip(CountFor(character) - AncientCount).Take(AncientCount)
                .Select(definition => definition.Card).ToArray();
        }
    }

    // Only edit positions that can improve a violated count. Leave X allocation and all
    // already satisfied quotas intact. The normal support passes get the final say.
    private static int Contribution(GenerationPolicy rule, GeneratedCard card)
    {
        bool Has(GenerationEffect effect) => card.Operations.Any(op => EffectExclusion.Matches(effect, op));
        var demand = Has(rule.Effect!.Value) ? 1 : 0;
        if (rule.Kind != PolicyKind.SupplyRatio) return demand;
        return (Has(rule.Partner!.Value) ? rule.Values[0] : 0) - demand * rule.Values[1];
    }

    private static int Gap(GenerationPolicy rule, int count) => rule.Kind == PolicyKind.SupplyRatio
        ? Math.Max(0, -count) : Math.Abs(count - Math.Clamp(count, rule.Values[0], rule.Values[1]));

    private static bool CheckQuotas(GeneratedCard[] cards, int starters, bool checkStartingDeck, out string failure)
    {
        foreach (var rule in GenerationPolicies.Current.Quotas)
        {
            if (!checkStartingDeck && rule.Kind == PolicyKind.StarterQuota) continue;
            var count = cards.Take(rule.Kind == PolicyKind.StarterQuota ? starters : cards.Length)
                .Sum(card => Contribution(rule, card));
            if (Gap(rule, count) == 0) continue;
            failure = rule.Kind == PolicyKind.SupplyRatio
                ? $"Insufficient {rule.Partner} support for {rule.Effect}."
                : $"{rule.Kind} {rule.Effect}: {count} outside {rule.Values[0]}–{rule.Values[1]}";
            return false;
        }
        failure = string.Empty;
        return true;
    }

    private static bool RepairQuotas(GeneratedCard[] cards, PoolGenerationPolicy policy, bool checkStartingDeck,
        RandomCardGenerator generator, Random random, out string failure)
    {
        var rules = GenerationPolicies.Current.Quotas
            .Where(q => checkStartingDeck || q.Kind != PolicyKind.StarterQuota).ToArray();
        failure = string.Empty;
        if (rules.Length == 0) return true;
        int Length(GenerationPolicy rule) => rule.Kind == PolicyKind.StarterQuota
            ? Math.Min(policy.StartingDeckSize, cards.Length) : cards.Length;
        var counts = rules.Select(q => cards.Take(Length(q)).Sum(card => Contribution(q, card))).ToArray();
        var limit = Math.Min(policy.ReplacementAttemptLimit, cards.Length * 2);
        for (var attempt = 0; attempt < limit; attempt++)
        {
            var target = 0;
            while (target < rules.Length && Gap(rules[target], counts[target]) == 0) target++;
            if (target == rules.Length) return true;
            var rule = rules[target];
            var needMore = rule.Kind == PolicyKind.SupplyRatio || counts[target] < rule.Values[0];
            var slots = Enumerable.Range(0, Length(rule))
                .Where(i => needMore ? Contribution(rule, cards[i]) <= 0 : Contribution(rule, cards[i]) > 0).ToArray();
            if (slots.Length == 0) break;
            var index = slots[random.Next(slots.Length)];
            var old = cards[index];
            int Delta(GenerationPolicy q, GeneratedCard next) => index >= Length(q) ? 0 :
                Contribution(q, next) - Contribution(q, old);
            bool Accept(GeneratedCard next)
            {
                if (Gap(rule, counts[target] + Delta(rule, next)) >= Gap(rule, counts[target])
                    || SpecialXCardConverter.IsOrdinaryX(old) != SpecialXCardConverter.IsOrdinaryX(next)) return false;
                for (var i = 0; i < rules.Length; i++)
                    if (Gap(rules[i], counts[i] + Delta(rules[i], next)) > Gap(rules[i], counts[i])) return false;
                return true;
            }
            try
            {
                var next = SpecialXCardConverter.IsSpecial(old)
                    ? generator.GenerateReferenceFreeSpecialXMatching(old.Rarity, Accept)
                    : generator.GenerateReferenceFreeWithoutSpecialXMatching(old.Rarity, Accept);
                for (var i = 0; i < rules.Length; i++) counts[i] += Delta(rules[i], next);
                cards[index] = next;
            }
            catch (InvalidOperationException) { /* Bounded retry at another eligible slot. */ }
        }
        return CheckQuotas(cards, policy.StartingDeckSize, checkStartingDeck, out failure);
    }

    private static bool TryResolvePoolSupportConstraints(GeneratedCard[] cards,
        IReadOnlyList<GeneratedRarity> rarities, RandomCardGenerator generator, Random random,
        PoolGenerationPolicy policy, bool checkStartingDeck, out string failure)
    {
        // Resolve the complete character pool first. Sly repair is reference-free and preserves the Osty ratio;
        // derivative repair then preserves both ratios while binding or replacing any remaining consumers.
        if (!RepairQuotas(cards, policy, checkStartingDeck, generator, random, out failure)) return false;
        if (!OstyPoolConstraintResolver.TryResolve(cards, rarities, generator, random,
                policy.ReplacementAttemptLimit, out failure)
            || !SlyPoolConstraintResolver.TryResolve(cards, rarities, generator, random,
                policy.ReplacementAttemptLimit, out failure)
            || !DerivativePoolConstraintResolver.TryRepairAndResolve(cards, rarities, generator, random,
                policy.ReplacementAttemptLimit, out failure))
            return false;

        try
        {
            OstyPoolConstraintResolver.Audit(cards);
            SlyPoolConstraintResolver.Audit(cards);
            DerivativePoolConstraintResolver.Audit(cards);
        }
        catch (Exception exception)
        {
            failure = exception.Message;
            return false;
        }

        if (!checkStartingDeck)
        {
            return CheckQuotas(cards, policy.StartingDeckSize, checkStartingDeck, out failure) && GeneratedCardEffectIdentity.TryAudit(cards, out failure);
        }

        // The starting deck is the complete Basic subset (twelve for Silent, ten for the other characters).
        // Re-run every support relationship over that same subset only after the whole pool passes.
        // Basic producers are counted inside this local graph; the whole-pool graph retains its Common/Uncommon
        // producer rule. Failure rerolls the bounded outer candidate rather than disturbing 4/4 combat coverage.
        if (cards.Length < policy.StartingDeckSize)
        {
            failure = "The generated pool does not contain the complete starting-deck subset.";
            return false;
        }
        var startingCards = cards.Take(policy.StartingDeckSize).ToArray();
        if (!StartingPoolConstraintResolver.TryRepair(startingCards, generator, random,
                policy.MinimumStartingDamage, policy.MinimumStartingDefense,
                policy.ReplacementAttemptLimit, out failure))
            return false;
        Array.Copy(startingCards, cards, startingCards.Length);
        try
        {
            OstyPoolConstraintResolver.Audit(cards);
            SlyPoolConstraintResolver.Audit(cards);
            DerivativePoolConstraintResolver.Audit(cards);
        }
        catch (Exception exception)
        {
            failure = "Starting-deck repair invalidated the complete pool: " + exception.Message;
            return false;
        }
        return CheckQuotas(cards, policy.StartingDeckSize, checkStartingDeck, out failure) && GeneratedCardEffectIdentity.TryAudit(cards, out failure);
    }

    private static IReadOnlyList<ChaosCardDefinition> BuildDefinitions(GeneratedCharacter character,
        ChaosPoolSnapshot.LiveRunOptions options, bool enforcePoolConstraints, GeneratedPoolCandidate candidate)
    {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        var assemblyStopwatch = Stopwatch.StartNew();
#endif
        var expected = FullCountFor(character);
        var random = candidate.Random;
        var rarities = candidate.Rarities;
        var generatedCards = candidate.Cards;
        // Portraits deliberately use a run-independent all-color source catalog. The generated card pool still
        // owns its own used-path set, so another character may reuse a portrait while this one never does.
        var artSources = OriginalArtSources();
        var ancientArt = artSources.Where(source => source.Owner == character
                && source.Card.Rarity == CardRarity.Ancient)
            .ToArray();
        var normalArt = artSources.Where(source => source.Card.Rarity != CardRarity.Ancient).ToArray();
        if (normalArt.Length == 0 || character != GeneratedCharacter.Colorless && ancientArt.Length != AncientCount)
            throw new InvalidOperationException($"The portrait pools could not be resolved for {character}: "
                + $"normal={normalArt.Length}, ownAncient={ancientArt.Length}, total={artSources.Length}.");

        var hitFx = character == GeneratedCharacter.Silent
            ? new[] { "vfx/vfx_attack_slash", "vfx/vfx_dagger_spray", "vfx/vfx_flying_slash", "vfx/vfx_dramatic_stab", "vfx/vfx_dagger_throw" }
            : new[] { "vfx/vfx_attack_blunt", "vfx/vfx_heavy_blunt", "vfx/vfx_attack_slash", "vfx/vfx_bloody_impact", "vfx/vfx_rock_shatter" };
        var powerIcons = character == GeneratedCharacter.Silent
            ? new[] { "accelerant", "accuracy", "afterimage", "burst", "corrosive_wave", "envenom", "infinite_blades", "noxious_fumes", "phantom_blades", "serpent_form", "speedster", "tools_of_the_trade", "well_laid_plans", "wraith_form" }
            : new[] { "aggression", "barricade", "corruption", "crimson_mantle", "dark_embrace", "demon_form", "feel_no_pain", "inferno", "strength", "juggernaut", "rupture", "plating", "unmovable", "vicious" };
        var built = new List<ChaosCardDefinition>(expected);
        var usedPortraits = new HashSet<string>(StringComparer.Ordinal);
        var ancientAssignments = SelectAncientArt(character, generatedCards, rarities, ancientArt, random);
        for (var slot = 0; slot < rarities.Length; slot++)
        {
            var rarity = rarities[slot];
            var card = generatedCards[slot];
            var art = rarity == GeneratedRarity.Ancient
                ? SelectArtVariant(ancientAssignments[slot], options.RandomCardArt, random)
                : SelectRelatedArt(character, card, normalArt, usedPortraits, options.RandomCardArt, random);
            usedPortraits.Add(ArtCandidateKey(art));
            var powerIcon = powerIcons[random.Next(powerIcons.Length)] + "_power";
            built.Add(new ChaosCardDefinition(
                slot,
                card,
                art.PortraitPath,
                hitFx[random.Next(hitFx.Length)],
                card.Type == GeneratedCardType.Attack && random.Next(4) == 0 ? "heavyAttack" : card.Type == GeneratedCardType.Attack ? "Attack" : "Cast",
                $"res://images/atlases/power_atlas.sprites/{powerIcon}.tres",
                $"res://images/powers/{powerIcon}.png",
                card.Operations.Select(OperationRuntimeSpecCompiler.RequireStructured).ToArray(),
                card.Upgrade?.Effects.Select(effect => effect.ValueSlotId).ToArray() ?? [],
                art.Source.Card.Id.ToString(),
                art.VariantId,
                art.VariantPath));
        }
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        assemblyStopwatch.Stop();
        Log.Info($"[AutoAnthony.Perf] Generated {character} {(enforcePoolConstraints ? "run" : "preview")} pool "
            + $"({built.Count} cards, attempts={candidate.AttemptsUsed}, ultimate={options.UltimateChaos}) in "
            + $"{candidate.GenerationMilliseconds} ms (card assembly={candidate.CardAssemblyMilliseconds} ms, "
            + $"pool repair={candidate.PoolRepairMilliseconds} ms); "
            + $"art/definition assembly={assemblyStopwatch.ElapsedMilliseconds} ms.");
#endif
        return built;
    }

    internal static AutoAnthonyEditorIdentity RerollEditorIdentity(GeneratedCard current, int seed,
        bool includePortraitVariants = true)
    {
        if (!SupportedPools.Contains(current.Character))
            throw new ArgumentOutOfRangeException(nameof(current),
                $"No native name and portrait catalog is registered for {current.Character}.");

        var signature = GeneratedCardEffectIdentity.Signature(current);
        var nameRandom = EditorIdentityRandom(current.Character, seed, signature, "name");
        var artRandom = EditorIdentityRandom(current.Character, seed, signature, "portrait");
        var usedChinese = current.Name is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>([current.Name.Chinese], StringComparer.Ordinal);
        var usedEnglish = current.Name is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>([current.Name.English], StringComparer.Ordinal);
        var nameCatalog = (_runActive ? GenerationRuleSettings.ForRun(CurrentOptions)
            : GenerationRuleSettings.Live.Effective("Editor")).Profile(current.Character).NameCatalog;
        GeneratedCardName name;
        try
        {
            name = CardNameGenerator.Generate(nameCatalog, current,
                nameRandom, usedChinese, usedEnglish);
        }
        catch (InvalidOperationException)
        {
            // A very small externally supplied name catalog may have no second legal combination. Identity reroll
            // must remain usable there, so fall back to the best legal name even when it equals the current one.
            name = CardNameGenerator.Generate(nameCatalog, current,
                EditorIdentityRandom(current.Character, seed, signature, "name-fallback"));
        }

        var sources = OriginalArtSources();
        var randomPortraits = includePortraitVariants && (_runActive ? _activeRandomCardArt : ChaosModSettings.RandomCardArt);
        ArtCandidate art;
        if (current.Rarity == GeneratedRarity.Ancient)
        {
            var ancient = sources.Where(source => source.Owner == current.Character
                    && source.Card.Rarity == CardRarity.Ancient)
                .ToArray();
            if (ancient.Length == 0)
                throw new InvalidOperationException(
                    $"No native Ancient portrait fallback is available for {current.Character}.");
            var query = CreateArtQuery(current);
            var best = ancient.GroupBy(source => ArtRank(current.Character, current, query, source))
                .OrderByDescending(group => group.Key).First().ToArray();
            art = SelectArtVariant(best[artRandom.Next(best.Length)], randomPortraits, artRandom);
        }
        else
        {
            // Ancient and ordinary card frames use different portrait dimensions. This filter is deliberately
            // applied before relevance ranking and before external variants are expanded.
            var ordinary = sources.Where(source => source.Card.Rarity != CardRarity.Ancient).ToArray();
            if (ordinary.Length == 0)
                throw new InvalidOperationException("No ordinary native portrait fallback is available.");
            art = SelectRelatedArt(current.Character, current, ordinary,
                new HashSet<string>(StringComparer.Ordinal), randomPortraits, artRandom);
        }

        return new AutoAnthonyEditorIdentity(name, art.PortraitPath, art.Source.Card.Id.ToString(),
            art.VariantId, art.VariantPath);
    }

    internal static void ValidateEditorIdentity(GeneratedCard card, AutoAnthonyEditorIdentity identity)
    {
        if (string.IsNullOrWhiteSpace(identity.Name.Chinese)
            || string.IsNullOrWhiteSpace(identity.Name.English))
            throw new ArgumentException("An editor identity must contain both localized card names.",
                nameof(identity));
        if (!SupportedPools.Contains(card.Character))
            throw new ArgumentOutOfRangeException(nameof(card), "Unsupported generated-card character.");

        var sources = OriginalArtSources();
        var source = sources.FirstOrDefault(candidate =>
            string.Equals(PortraitPath(candidate), identity.PortraitPath, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(identity.PortraitSourceId)
                || string.Equals(candidate.Card.Id.ToString(), identity.PortraitSourceId,
                    StringComparison.OrdinalIgnoreCase)))
            ?? throw new ArgumentException("The editor portrait does not identify a native portrait source.",
                nameof(identity));
        if (card.Rarity == GeneratedRarity.Ancient)
        {
            if (source.Owner != card.Character || source.Card.Rarity != CardRarity.Ancient)
                throw new ArgumentException(
                    "An Ancient generated card must use an Ancient portrait from its own character.",
                    nameof(identity));
        }
        else if (source.Card.Rarity == CardRarity.Ancient)
        {
            throw new ArgumentException("An ordinary generated card cannot use an Ancient-sized portrait.",
                nameof(identity));
        }

        // Do not require the optional variant provider to exist on the applying machine. Save reloads and
        // multiplayer peers may legitimately lack the host's cosmetic pack; ResolvePath/TryResolveDirectTexture
        // retain the stable native source and fall back to its original portrait in that case.
    }

    private static Random EditorIdentityRandom(GeneratedCharacter character, int seed, string signature,
        string stream)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"AutoAnthony/EditorIdentity/v1|{character}|{seed}|{stream}|{signature}"));
        return new Random(BinaryPrimitives.ReadInt32LittleEndian(hash) & int.MaxValue);
    }

    internal static GeneratedRarity[] ExpectedRarities(GeneratedCharacter character) =>
        BuiltInPoolLayout.Rarities(character).Concat(MultiplayerCardOperations.Rarities(character)).ToArray();

    private static int FullCountFor(GeneratedCharacter character) =>
        CountFor(character) + MultiplayerCardOperations.Rarities(character).Length;

    private static ArtSource[] OriginalArtSources()
    {
        lock (ArtSourceGate)
        {
            if (_originalArtSources is not null) return _originalArtSources;
            _originalArtSources = ResolveOriginalArtSources(owner => OriginalPool(owner));
            ChaosDiagnostics.Trace($"[AutoAnthony] Resolved immutable native portrait catalog with {_originalArtSources.Length} entries.");
            return _originalArtSources;
        }
    }

    private static ArtSource[] ResolveOriginalArtSources(
        Func<GeneratedCharacter, IEnumerable<CardModel>> visiblePool)
    {
        var sources = new List<ArtSource>();
        foreach (var owner in SupportedPools)
        {
            var recipes = CharacterComponentCatalogs.Get(owner).Recipes;
            // Prefer the currently visible vanilla pool so normal model overrides remain observable. Card pools
            // are mutable extension points, however: another mod may replace/filter one before our ModelDbReady
            // postfix, and InitIds can be invoked more than once. Recover every missing source directly from
            // the registered v111 card type named by the offline component catalog.
            var visibleByType = visiblePool(owner)
                .Where(card => card is not ChaosCardModel
                    && card.GetType().Assembly == typeof(CardModel).Assembly)
                .GroupBy(card => card.GetType().Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (var recipe in recipes)
            {
                if (!visibleByType.TryGetValue(recipe.Id, out var card))
                    card = ResolveNativeArtCard(recipe.Id);
                if (card is null)
                {
                    Log.Warn($"[AutoAnthony] Could not resolve native portrait source {owner}/{recipe.Id}.");
                    continue;
                }
                if (card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly) continue;
                sources.Add(CreateArtSource(owner, card, recipe));
            }
        }
        return sources.ToArray();
    }

    private static CardModel? ResolveNativeArtCard(string recipeId)
    {
        if (!NativeCardTypesByName.Value.TryGetValue(recipeId, out var cardType)) return null;
        try
        {
            return ModelDb.GetById<CardModel>(ModelDb.GetId(cardType));
        }
        catch (Exception exception)
        {
            Log.Warn($"[AutoAnthony] Failed to recover native portrait model {recipeId}: {exception.Message}");
            return null;
        }
    }

    private static ArtSource CreateArtSource(GeneratedCharacter owner, CardModel card, IroncladCardRecipe? recipe)
    {
        var atoms = recipe?.Atoms ?? [];
        ChaosPortraitCompatibility.RegisterStableSource(
            $"res://images/atlases/card_atlas.sprites/{owner.ToString().ToLowerInvariant()}/{card.Id.Entry.ToLowerInvariant()}.tres",
            card);
        return new ArtSource(owner, card,
            atoms.Select(CardNameGenerator.RelationSchema).ToHashSet(StringComparer.Ordinal),
            atoms.Select(atom => atom.Template).ToHashSet(StringComparer.Ordinal),
            PrimaryEffect(atoms));
    }

    private static IReadOnlyDictionary<int, ArtSource> SelectAncientArt(GeneratedCharacter character,
        IReadOnlyList<GeneratedCard> cards, IReadOnlyList<GeneratedRarity> rarities,
        IReadOnlyList<ArtSource> ancientArt, Random random)
    {
        var slots = Enumerable.Range(0, rarities.Count)
            .Where(index => rarities[index] == GeneratedRarity.Ancient).ToArray();
        if (slots.Length == 0) return new Dictionary<int, ArtSource>();
        if (slots.Length != AncientCount || ancientArt.Count != AncientCount)
            throw new InvalidOperationException(
                $"{character} must match exactly two generated Ancient cards to its two original Ancient portraits.");

        var firstCard = cards[slots[0]];
        var secondCard = cards[slots[1]];
        var firstQuery = CreateArtQuery(firstCard);
        var secondQuery = CreateArtQuery(secondCard);
        var direct = AggregateArtRank(
            ArtRank(character, firstCard, firstQuery, ancientArt[0]),
            ArtRank(character, secondCard, secondQuery, ancientArt[1]));
        var crossed = AggregateArtRank(
            ArtRank(character, firstCard, firstQuery, ancientArt[1]),
            ArtRank(character, secondCard, secondQuery, ancientArt[0]));
        var useCrossed = crossed.CompareTo(direct) > 0
            || crossed == direct && random.Next(2) == 1;
        return new Dictionary<int, ArtSource>
        {
            [slots[0]] = ancientArt[useCrossed ? 1 : 0],
            [slots[1]] = ancientArt[useCrossed ? 0 : 1]
        };
    }

    private static ArtCandidate SelectRelatedArt(GeneratedCharacter character, GeneratedCard card,
        IReadOnlyList<ArtSource> eligible, IReadOnlySet<string> usedPortraits, bool randomPortraits, Random random)
    {
        var query = CreateArtQuery(card);
        foreach (var rankGroup in eligible
                     .GroupBy(source => ArtRank(character, card, query, source))
                     .OrderByDescending(group => group.Key))
        {
            // Variants do not alter semantic relevance. Expand only the highest-ranked group that still has an
            // unused visual; this preserves the exact priority model while avoiding a full 481-card texture scan.
            var available = ExpandArtCandidates(rankGroup, randomPortraits)
                .Where(candidate => !usedPortraits.Contains(ArtCandidateKey(candidate))).ToArray();
            if (available.Length > 0) return available[random.Next(available.Length)];
        }
        throw new InvalidOperationException(
            $"No unused portrait satisfies the Ancient-card boundary for {character}/{card.Rarity}.");
    }

    private static IEnumerable<ArtCandidate> ExpandArtCandidates(IEnumerable<ArtSource> sources, bool randomPortraits)
    {
        foreach (var source in sources)
        {
            var stablePath = PortraitPath(source);
            if (!randomPortraits)
            {
                yield return new ArtCandidate(source, stablePath, null, null);
                continue;
            }
            foreach (var variant in ChaosPortraitCompatibility.GetAvailableVariants(source.Card, stablePath))
                yield return new ArtCandidate(source, stablePath, variant.Id, variant.Path);
        }
    }

    private static ArtCandidate SelectArtVariant(ArtSource source, bool randomPortraits, Random random)
    {
        var variants = ExpandArtCandidates([source], randomPortraits).ToArray();
        return variants[random.Next(variants.Length)];
    }

    private static string ArtCandidateKey(ArtCandidate candidate) => candidate.PortraitPath
        + "|" + (candidate.VariantId ?? "$winning")
        + "|" + (candidate.VariantPath ?? string.Empty);

    private static ArtQuery CreateArtQuery(GeneratedCard card) => new(
        card.Operations.Select(CardNameGenerator.RelationSchema).ToHashSet(StringComparer.Ordinal),
        card.Operations.Select(operation => operation.Template).ToHashSet(StringComparer.Ordinal),
        PrimaryEffect(card.Operations));

    private static (int Description, int PrimaryEffect, int SameColorTypeCost, int SameColorType,
        int SameTypeCost, int SameType) ArtRank(GeneratedCharacter character, GeneratedCard card,
        ArtQuery query, ArtSource source)
    {
        var sameType = SourceType(source.Card) == card.Type;
        var sameCost = SamePrintedCost(card, source.Card);
        var sameColor = source.Owner == character;
        return (
            DescriptionSimilarity(query, source),
            PrimaryEffectSimilarity(query.PrimaryEffect, source.PrimaryEffect),
            sameColor && sameType && sameCost ? 1 : 0,
            sameColor && sameType ? 1 : 0,
            sameType && sameCost ? 1 : 0,
            sameType ? 1 : 0);
    }

    private static (int Description, int PrimaryEffect, int SameColorTypeCost, int SameColorType,
        int SameTypeCost, int SameType) AggregateArtRank(
        (int Description, int PrimaryEffect, int SameColorTypeCost, int SameColorType,
            int SameTypeCost, int SameType) first,
        (int Description, int PrimaryEffect, int SameColorTypeCost, int SameColorType,
            int SameTypeCost, int SameType) second) =>
        (first.Description + second.Description,
            first.PrimaryEffect + second.PrimaryEffect,
            first.SameColorTypeCost + second.SameColorTypeCost,
            first.SameColorType + second.SameColorType,
            first.SameTypeCost + second.SameTypeCost,
            first.SameType + second.SameType);

    private static int DescriptionSimilarity(ArtQuery query, ArtSource source)
    {
        // Exact normalized clauses dominate, while shared operation templates give a weaker whole-description
        // relationship when the wording or target shape differs. Dice similarity rewards matching the whole card
        // rather than a single incidental line on a much larger source card.
        return DiceSimilarity(query.DescriptionSchemas, source.DescriptionSchemas) * 1_000
            + DiceSimilarity(query.Templates, source.Templates);
    }

    private static int DiceSimilarity(IReadOnlySet<string> left, IReadOnlySet<string> right)
    {
        if (left.Count == 0 || right.Count == 0) return 0;
        var intersection = left.Count <= right.Count
            ? left.Count(right.Contains)
            : right.Count(left.Contains);
        return 200 * intersection / (left.Count + right.Count);
    }

    private static int PrimaryEffectSimilarity(GeneratorOperation? generated, ComponentAtom? source)
    {
        if (generated is null || source is null) return 0;
        if (CardNameGenerator.RelationSchema(generated) == CardNameGenerator.RelationSchema(source)) return 3;
        if (generated.Template == source.Template) return 2;
        var generatedFamily = CardEffectRules.EffectFamily(generated);
        var sourceFamily = CardEffectRules.EffectFamily(source);
        return generatedFamily.Length > 0 && generatedFamily == sourceFamily ? 1 : 0;
    }

    private static GeneratorOperation? PrimaryEffect(IEnumerable<GeneratorOperation> operations) => operations
        .Where(operation => CardEffectRules.IsBeneficialEffect(operation)
            && operation.Scope is not (OperationScope.AbilityTrigger or OperationScope.ConditionalTrigger)
            && !CardEffectRules.IsDependencyPrefix(operation))
        .MaxBy(EffectBalanceModel.EstimatedEffectValue);

    private static ComponentAtom? PrimaryEffect(IEnumerable<ComponentAtom> atoms) => atoms
        .Where(atom => CardEffectRules.IsBeneficialEffect(atom)
            && atom.Scope is not (OperationScope.AbilityTrigger or OperationScope.ConditionalTrigger)
            && !CardEffectRules.IsDependencyPrefix(atom))
        .MaxBy(EffectBalanceModel.EstimatedEffectValue);

    private static GeneratedCardType SourceType(CardModel card) => card.Type switch
    {
        CardType.Attack => GeneratedCardType.Attack,
        CardType.Power => GeneratedCardType.Power,
        _ => GeneratedCardType.Skill
    };

    private static bool SamePrintedCost(GeneratedCard generated, CardModel source)
    {
        if ((generated.Cost < 0) != source.EnergyCost.CostsX) return false;
        if (generated.Cost >= 0 && generated.Cost != source.EnergyCost.Canonical) return false;
        if (generated.HasStarCostX != source.HasStarCostX) return false;
        if (!generated.HasStarCostX && generated.StarCost != source.CanonicalStarCost) return false;
        return true;
    }

    private static string PortraitPath(ArtSource source) =>
        $"res://images/atlases/card_atlas.sprites/{source.Owner.ToString().ToLowerInvariant()}/{source.Card.Id.Entry.ToLowerInvariant()}.tres";

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static void AuditPortraitSelections(GeneratedCharacter character,
        IReadOnlyList<ChaosCardDefinition> definitions)
    {
        var sources = OriginalArtSources();
        var randomPortraits = definitions.Any(definition => definition.PortraitVariantId is not null);
        var normal = sources.Where(source => source.Card.Rarity != CardRarity.Ancient).ToArray();
        var ownAncient = sources.Where(source => source.Owner == character
                && source.Card.Rarity == CardRarity.Ancient)
            .ToArray();
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var definition in definitions.Where(definition =>
                     definition.Card.Rarity != GeneratedRarity.Ancient).OrderBy(definition => definition.Slot))
        {
            // Multiplayer peers and reloaded saves need not have the host's optional portrait pack. Audit the
            // stable semantic source and saved variant identity; rendering falls back to the original when the
            // provider itself is absent.
            var source = normal.FirstOrDefault(source => PortraitPath(source) == definition.PortraitPath)
                ?? throw new InvalidOperationException(
                    $"{character} slot {definition.Slot} uses an unknown or Ancient-sized portrait source.");
            var selected = new ArtCandidate(source, definition.PortraitPath,
                definition.PortraitVariantId, definition.PortraitVariantPath);
            if (used.Contains(ArtCandidateKey(selected)))
                throw new InvalidOperationException($"{character} repeats an exact portrait variant.");
            var query = CreateArtQuery(definition.Card);
            var bestRank = normal.GroupBy(candidate => ArtRank(character, definition.Card, query, candidate))
                .OrderByDescending(group => group.Key)
                .First(group => ExpandArtCandidates(group, randomPortraits)
                    .Any(candidate => !used.Contains(ArtCandidateKey(candidate)))).Key;
            if (ArtRank(character, definition.Card, query, selected.Source) != bestRank)
                throw new InvalidOperationException(
                    $"{character} slot {definition.Slot} did not use its highest-priority available portrait.");
            AuditPortraitSource(character, definition, selected.Source);
            used.Add(ArtCandidateKey(selected));
        }

        var ancientDefinitions = definitions.Where(definition =>
                definition.Card.Rarity == GeneratedRarity.Ancient)
            .OrderBy(definition => definition.Slot).ToArray();
        if (ancientDefinitions.Length == 0) return;
        if (ancientDefinitions.Length != AncientCount || ownAncient.Length != AncientCount)
            throw new InvalidOperationException($"{character} Ancient portrait pair is incomplete.");
        var selectedAncient = ancientDefinitions.Select(definition => ownAncient.FirstOrDefault(source =>
                PortraitPath(source) == definition.PortraitPath)
            ?? throw new InvalidOperationException(
                $"{character} Ancient slot {definition.Slot} uses another color or a non-Ancient portrait."))
            .ToArray();
        if (selectedAncient[0] == selectedAncient[1]
            || !used.Add(DefinitionPortraitKey(ancientDefinitions[0]))
            || !used.Add(DefinitionPortraitKey(ancientDefinitions[1])))
            throw new InvalidOperationException($"{character} repeats an Ancient portrait.");
        AuditPortraitSource(character, ancientDefinitions[0], selectedAncient[0]);
        AuditPortraitSource(character, ancientDefinitions[1], selectedAncient[1]);

        var first = ancientDefinitions[0].Card;
        var second = ancientDefinitions[1].Card;
        var firstQuery = CreateArtQuery(first);
        var secondQuery = CreateArtQuery(second);
        var actual = AggregateArtRank(
            ArtRank(character, first, firstQuery, selectedAncient[0]),
            ArtRank(character, second, secondQuery, selectedAncient[1]));
        var swapped = AggregateArtRank(
            ArtRank(character, first, firstQuery, selectedAncient[1]),
            ArtRank(character, second, secondQuery, selectedAncient[0]));
        if (actual.CompareTo(swapped) < 0)
            throw new InvalidOperationException($"{character} Ancient portrait pair used the less similar mapping.");
    }
#endif

    private static string DefinitionPortraitKey(ChaosCardDefinition definition) => definition.PortraitPath
        + "|" + (definition.PortraitVariantId ?? "$winning")
        + "|" + (definition.PortraitVariantPath ?? string.Empty);

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static void AuditPortraitSourceCompatibility()
    {
        // Exercise the exact recovery route used when another mod has emptied/replaced every visible character
        // pool. This is intentionally independent of the cached normal catalog, so startup proves that all five
        // Ancient pairs and enough normal portraits can be rebuilt from native type IDs alone.
        var recovered = ResolveOriginalArtSources(_ => Array.Empty<CardModel>());
        var recoveredNormal = recovered.Count(source => source.Card.Rarity != CardRarity.Ancient);
        var incompleteAncients = SupportedPools.Where(owner => owner != GeneratedCharacter.Colorless)
            .Where(owner => recovered.Count(source => source.Owner == owner
                && source.Card.Rarity == CardRarity.Ancient) != AncientCount)
            .ToArray();
        if (recoveredNormal == 0 || incompleteAncients.Length > 0)
            throw new InvalidOperationException("Native portrait fallback audit failed: "
                + $"normal={recoveredNormal}, incompleteAncients={string.Join(',', incompleteAncients)}.");

        var definitions = SupportedPools.SelectMany(GetCards).ToArray();
        var redirectedPaths = 0;
        var directTextureProbe = false;
        foreach (var definition in definitions)
        {
            if (!ChaosPortraitCompatibility.TryResolveSource(definition, out var source)
                || !string.IsNullOrWhiteSpace(definition.PortraitSourceId)
                && !string.Equals(source.Id.ToString(), definition.PortraitSourceId,
                    StringComparison.OrdinalIgnoreCase)
                || source.GetType().Assembly != typeof(CardModel).Assembly)
                throw new InvalidOperationException(
                    $"{definition.Card.Character} slot {definition.Slot} has an unresolved portrait source.");
            if (!string.Equals(ChaosPortraitCompatibility.ResolvePath(definition), definition.PortraitPath,
                    StringComparison.Ordinal))
                redirectedPaths++;
            if (!directTextureProbe
                && ChaosPortraitCompatibility.TryResolveDirectTexture(definition, out _))
                directTextureProbe = true;

            var legacy = definition with { PortraitSourceId = null };
            if (!ChaosPortraitCompatibility.TryResolveSource(legacy, out var legacySource)
                || legacySource.Id != source.Id)
                throw new InvalidOperationException(
                    $"{definition.Card.Character} slot {definition.Slot} cannot recover its legacy portrait source.");
        }
        var unsafeLegacy = definitions[0] with
        {
            PortraitSourceId = null,
            PortraitPath = "res://InactivePortraitMod/unused_variant.png"
        };
        if (ChaosPortraitCompatibility.TryResolveSource(unsafeLegacy, out _))
            throw new InvalidOperationException("A non-vanilla legacy portrait path resolved to a card source.");
        Log.Info($"[AutoAnthony] Portrait-source compatibility and empty-pool recovery audit passed for "
            + $"{definitions.Length} cards; recoveredNative={recovered.Length}; "
            + $"{redirectedPaths} paths are currently redirected by loaded card-art mods; "
            + $"directTextureProbe={directTextureProbe}.");
    }

    private static void AuditPortraitSource(GeneratedCharacter character, ChaosCardDefinition definition,
        ArtSource selected)
    {
        if (!string.Equals(definition.PortraitSourceId, selected.Card.Id.ToString(),
                StringComparison.OrdinalIgnoreCase)
            || !ChaosPortraitCompatibility.TryResolveSource(definition, out var resolved)
            || resolved.Id != selected.Card.Id)
            throw new InvalidOperationException(
                $"{character} slot {definition.Slot} lost its original-card portrait source identity.");

        // Older snapshots have only PortraitPath. Their deterministic atlas filename must still recover the same
        // source card so existing runs also inherit installed portrait mods.
        var legacy = definition with { PortraitSourceId = null };
        if (!ChaosPortraitCompatibility.TryResolveSource(legacy, out var legacyResolved)
            || legacyResolved.Id != selected.Card.Id)
            throw new InvalidOperationException(
                $"{character} slot {definition.Slot} could not recover its portrait source from a legacy path.");
    }
#endif

    private static void SetDefinitions(GeneratedCharacter character, InstalledPool pool)
    {
        InstalledPools[character] = pool;
        ResetCanonicalCardCaches(character);
        InstallLocalizedTitles(character, pool.Cards);
    }

    private static void InstallLocalizedTitles(GeneratedCharacter character,
        IReadOnlyList<ChaosCardDefinition> definitions)
    {
        if (LocManager.Instance is not { } localization) return;
        var chinese = localization.Language is "zhs" or "zht";
        var cardTypes = ChaosCardRegistry.TypesFor(character);
        var titles = definitions.ToDictionary(
            definition => ModelDb.GetId(cardTypes[definition.Slot]).Entry + ".title",
            definition => chinese ? definition.Card.Name!.Chinese : definition.Card.Name!.English,
            StringComparer.Ordinal);
        ChaosRuntimeDescriptionCache.InstallAllIfChanged(localization.GetTable("cards"), titles);
    }

    private static GeneratedCharacter[] NormalizeCharacters(IEnumerable<GeneratedCharacter> characters) =>
        characters.Where(character => character != GeneratedCharacter.Colorless && SupportedPools.Contains(character))
            .Distinct().OrderBy(character => character).ToArray();

    private static string NormalizeSeed(IReadOnlyList<GeneratedCharacter> characters, string seed) =>
        string.IsNullOrWhiteSpace(seed)
            ? $"{string.Join('_', characters.Select(character => character.ToString().ToUpperInvariant()))}_CHAOS_EMPTY_SEED"
            : seed;

    private static void SetActiveCharacters(IEnumerable<GeneratedCharacter> characters)
    {
        ActiveCharacterSet.Clear();
        ActiveCharacterSet.UnionWith(characters);
        _activeCharactersSnapshot = Array.AsReadOnly(
            ActiveCharacterSet.OrderBy(character => character).ToArray());
        _runActive = ActiveCharacterSet.Count > 0;
    }

    private static void EnsureStartingDeckCoverage(GeneratedCard[] cards, RandomCardGenerator generator,
        PoolGenerationPolicy policy)
    {
        if (cards.Length < policy.StartingDeckSize)
            throw new InvalidOperationException("The generated pool does not contain the complete starting deck.");

        void Damage() => RepairCoverage(cards, generator, CountsAsStartingDamage, CountsAsStartingDefense,
            policy.MinimumStartingDamage, policy.MinimumStartingDefense, policy.StartingDeckSize,
            policy.ReplacementAttemptLimit, "damage");
        void Defense() => RepairCoverage(cards, generator, CountsAsStartingDefense, CountsAsStartingDamage,
            policy.MinimumStartingDefense, policy.MinimumStartingDamage, policy.StartingDeckSize,
            policy.ReplacementAttemptLimit, "defense");
        if (On("EarlyCoverage")) { Defense(); Damage(); }
        else { Damage(); Defense(); }

        var damage = cards.Take(policy.StartingDeckSize).Count(CountsAsStartingDamage);
        var defense = cards.Take(policy.StartingDeckSize).Count(CountsAsStartingDefense);
        if (damage < policy.MinimumStartingDamage || defense < policy.MinimumStartingDefense)
            throw new InvalidOperationException($"Starting deck coverage repair failed: damage={damage}, defense={defense}.");
    }

    private static void RepairCoverage(
        GeneratedCard[] cards,
        RandomCardGenerator generator,
        Func<GeneratedCard, bool> required,
        Func<GeneratedCard, bool> protectedCoverage,
        int minimum,
        int protectedMinimum,
        int deckSize,
        int attemptLimit,
        string label)
    {
        while (cards.Take(deckSize).Count(required) < minimum)
        {
            _ = attemptLimit; // Matching generation owns one bounded, non-committing retry loop.
            GeneratedCard replacement;
            try
            {
                replacement = generator.GenerateMatching(GeneratedRarity.Basic, required);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException(
                    $"Could not generate a Basic {label} card for the starting deck.", exception);
            }

            var protectedCount = cards.Take(deckSize).Count(protectedCoverage);
            var slots = Enumerable.Range(0, deckSize);
            var slot = (On("EarlyCoverage", 1) ? slots.Reverse() : slots).FirstOrDefault(index =>
                !required(cards[index])
                && (!protectedCoverage(cards[index]) || protectedCoverage(replacement)
                    || protectedCount > protectedMinimum), -1);
            if (slot < 0)
                throw new InvalidOperationException($"No safe starting-deck slot was available for {label} coverage repair.");
            cards[slot] = replacement;
        }
    }

    private static void EnsureXCostDistribution(GeneratedCard[] cards, IReadOnlyList<GeneratedRarity> rarities,
        RandomCardGenerator generator, Random random, PoolGenerationPolicy policy)
    {
        if (policy.OrdinaryXMaximum == int.MaxValue && !policy.EnforceSpecialXMinimum) return;
        var basicCount = cards.TakeWhile(card => card.Rarity == GeneratedRarity.Basic).Count();

        // Ordinary native X cards keep their original generator path, but no run pool may be flooded by them.
        var ordinary = Enumerable.Range(0, cards.Length)
            .Where(index => SpecialXCardConverter.IsOrdinaryX(cards[index]))
            // Skip retains the first entries. The original ordinary-X order keeps non-starters first.
            .OrderBy(index => (index < basicCount) == On("XPriority") ? 0 : 1)
            .ThenBy(_ => random.Next()).ToList();
        foreach (var index in ordinary.Skip(policy.OrdinaryXMaximum))
            cards[index] = GenerateNonX(rarities[index], generator, policy.ReplacementAttemptLimit);

        if (!policy.EnforceSpecialXMinimum) return;
        var ordinaryCount = cards.Count(SpecialXCardConverter.IsOrdinaryX);
        var targetSpecial = policy.RollSpecialXTarget(random, ordinaryCount);

        var special = Enumerable.Range(0, cards.Length)
            .Where(index => SpecialXCardConverter.IsSpecial(cards[index]))
            .OrderBy(index => (index < basicCount) == On("XPriority", 1) ? 0 : 1)
            .ThenBy(_ => random.Next())
            .ToList();
        foreach (var index in special.Skip(targetSpecial))
            cards[index] = GenerateNonX(rarities[index], generator, policy.ReplacementAttemptLimit);

        var missing = targetSpecial - cards.Count(SpecialXCardConverter.IsSpecial);
        if (missing > 0)
        {
            var replacementSlots = Enumerable.Range(basicCount, cards.Length - basicCount)
                .Where(index => !SpecialXCardConverter.IsSpecial(cards[index])
                    && !SpecialXCardConverter.IsOrdinaryX(cards[index])
                    && (On("SlotProtection") || rarities[index] != GeneratedRarity.Ancient))
                .OrderBy(_ => random.Next())
                .Take(missing)
                .ToArray();
            if (replacementSlots.Length != missing)
                throw new InvalidOperationException("The generated pool has too few non-Basic slots for special X cards.");
            foreach (var index in replacementSlots)
                cards[index] = generator.GenerateSpecialX(rarities[index]);
        }

        ordinaryCount = cards.Count(SpecialXCardConverter.IsOrdinaryX);
        var specialCount = cards.Count(SpecialXCardConverter.IsSpecial);
        if (!policy.IsValidXDistribution(ordinaryCount, specialCount))
            throw new InvalidOperationException(
                $"X-cost pool quota failed: ordinary={ordinaryCount}, special={specialCount}.");
    }

    private static GeneratedCard GenerateNonX(GeneratedRarity rarity, RandomCardGenerator generator,
        int attemptLimit)
    {
        _ = attemptLimit; // Matching generation owns one bounded, non-committing retry loop.
        return generator.GenerateWithoutSpecialXMatching(rarity,
            replacement => !SpecialXCardConverter.IsOrdinaryX(replacement));
    }

    internal static bool CountsAsStartingDamage(GeneratedCard card) =>
        StartingPoolConstraintResolver.CountsAsDamage(card);

    internal static bool CountsAsStartingDefense(GeneratedCard card) =>
        StartingPoolConstraintResolver.CountsAsDefense(card);

    public static void DeactivateRun()
    {
        lock (Gate)
        {
            ActiveCharacterSet.Clear();
            _activeCharactersSnapshot = Array.Empty<GeneratedCharacter>();
            _runActive = false;
            _ancientFuelActive = false;
            _activeUltimateChaos = false;
            ActiveInitialArrow = false;
            ActiveStarterRelics = false;
            _activeGenerationRules = null;
            _activeNumericBalanceOptimization = true;
            _activeReplaceStartingCards = true;
            _activeNumericRandomMode = false;
            _activePreserveOriginalCards = false;
            _activeRandomCardArt = false;
        }
        ChaosPoolSnapshot.ClearRunPayloadCache();
    }
    public static int CountFor(GeneratedCharacter character) => character switch
    {
        GeneratedCharacter.Silent => SilentTotalCount,
        GeneratedCharacter.Fool => FoolTotalCount,
        GeneratedCharacter.Colorless => ColorlessCount,
        _ => TotalCount
    };
    internal static int GenerationCountFor(GeneratedCharacter character) =>
        GenerationCountFor(character, _activePreserveOriginalCards);

    private static int GenerationCountFor(GeneratedCharacter character, bool preserveOriginalCards) =>
        FullCountFor(character) - (preserveOriginalCards && character != GeneratedCharacter.Colorless ? AncientCount : 0);
    public static int BasicCountFor(GeneratedCharacter character) => BuiltInPoolLayout.BasicCountFor(character);

    public static IReadOnlyList<ChaosCardDefinition> GetCards(GeneratedCharacter character)
    {
        lock (Gate)
        {
            var desiredMode = IsRunActive && ActiveUltimateChaos;
            var desiredBalancedValues = !IsRunActive || ActiveNumericBalanceOptimization;
            var desiredNumericRandomMode = IsRunActive && ActiveNumericRandomMode;
            if (InstalledPools.TryGetValue(character, out var pool)
                && pool.Options.UltimateChaos == desiredMode
                && pool.Options.NumericBalanceOptimization == desiredBalancedValues
                && pool.Options.NumericRandomMode == desiredNumericRandomMode)
                return pool.Cards;

            CaptureOriginalColorlessCards();
            var previewSeed = $"{character.ToString().ToUpperInvariant()}_CHAOS_LIBRARY_PREVIEW";
            if (IsRunActive)
                Build(character, ActiveSeed, desiredMode, desiredBalancedValues, desiredNumericRandomMode);
            else
                BuildPreview(character, previewSeed, desiredMode, desiredBalancedValues);
            return InstalledPools[character].Cards;
        }
    }

    public static IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> GetAllCards()
    {
        lock (Gate) return SupportedPools.ToDictionary(character => character, GetCards);
    }

    internal static bool UsesNumericRandomValues(GeneratedCharacter character)
    {
        lock (Gate)
            return InstalledPools.GetValueOrDefault(character)?.Options.NumericRandomMode ?? ActiveNumericRandomMode;
    }

    public static ChaosCardDefinition ForSlot(int slot) => ForSlot(GeneratedCharacter.Ironclad, slot);

    public static ChaosCardDefinition ForSlot(GeneratedCharacter character, int slot)
    {
        var cards = GetCards(character);
        if ((uint)slot >= (uint)cards.Count) throw new ArgumentOutOfRangeException(nameof(slot));
        return cards[slot];
    }

    /// <summary>
    /// Replaces the gameplay definition behind one fixed generated-card slot for the remainder of the current run.
    /// The slot identity and presentation assets stay stable, so existing instances can rebind without changing
    /// their name/art source unexpectedly and future pool draws use the adjusted effects.
    /// </summary>
    internal static void ReplaceRunPoolCard(GeneratedCharacter character, int slot, GeneratedCard card)
    {
        card = OperationRuntimeSpecCompiler.Attach(card);
        lock (Gate)
        {
            if (!InstalledPools.TryGetValue(character, out var pool)
                || (uint)slot >= (uint)pool.Cards.Count)
                throw new ArgumentOutOfRangeException(nameof(slot),
                    $"No active {character} generated-card slot {slot} is available.");
            var updated = pool.Cards.ToArray();
            var current = updated[slot];
            updated[slot] = current with
            {
                Card = card,
                RuntimeSpecs = card.Operations.Select(OperationRuntimeSpecCompiler.RequireStructured).ToArray(),
                UpgradeValueSlots = card.Upgrade?.Effects.Select(effect => effect.ValueSlotId).ToArray() ?? []
            };
            SetDefinitions(character, pool with { Cards = Array.AsReadOnly(updated) });
        }
        // A new list reference invalidates the ordinary snapshot cache check as well, but clear explicitly so a
        // save immediately following an adjustment cannot reuse a payload captured before this mutation.
        ChaosPoolSnapshot.ClearRunPayloadCache();
    }

    public static IReadOnlyList<ChaosCardDefinition> AncientCards => GetCards(GeneratedCharacter.Ironclad)
        .Skip(TotalCount - AncientCount).Take(AncientCount).ToArray();

    internal static bool ShouldUseAncientFuel(string seed) => RollAncientFuel(seed, GenerationPolicies.Default);

    internal static bool RollAncientFuel(string seed, GenerationPolicies policies)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"AutoAnthony/v111/easter/ancient-fuel-v1/{seed}"));
        var roll = policies.ValuesFor("FuelRoll")[0];
        return BitConverter.ToUInt32(hash, 0) % 10u < roll;
    }

    internal static string ReplaceFuelDisplay(string text, bool chinese, bool ancientFuel)
    {
        if (!ancientFuel) return text;
        if (chinese)
            return text.Contains("先古燃料", StringComparison.Ordinal)
                ? text
                : text.Replace("燃料", "先古燃料", StringComparison.Ordinal);
        return text.Contains("Ancient Fuel", StringComparison.OrdinalIgnoreCase)
            ? text
            : text.Replace("Fuel", "Ancient Fuel", StringComparison.OrdinalIgnoreCase);
    }

    private static int StableSeed(GeneratedCharacter character, string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"AutoAnthony/v111/all-pools-v2/{character}/{seed}"));
        return BitConverter.ToInt32(hash, 0) & int.MaxValue;
    }

    private static void ResetCanonicalCardCaches(GeneratedCharacter character) =>
        ResetCanonicalCardCaches(ChaosCardRegistry.TypesFor(character));

    internal static void ResetCanonicalCardCaches(IEnumerable<Type> cardTypes)
    {
        var energy = AccessTools.Field(typeof(CardModel), "_energyCost");
        var dynamicVars = AccessTools.Field(typeof(CardModel), "_dynamicVars");
        var keywords = AccessTools.Field(typeof(CardModel), "_keywords");
        var tags = AccessTools.Field(typeof(CardModel), "_tags");
        foreach (var type in cardTypes)
        {
            var canonical = ModelDb.GetById<CardModel>(ModelDb.GetId(type));
            energy.SetValue(canonical, null);
            dynamicVars.SetValue(canonical, null);
            keywords.SetValue(canonical, null);
            tags.SetValue(canonical, null);
            ChaosCardModel.ResetInitialStarCostCache(canonical);
        }
    }

    private static IEnumerable<CardModel> OriginalPool(GeneratedCharacter character) => character switch
    {
        GeneratedCharacter.Ironclad => ModelDb.CardPool<IroncladCardPool>().AllCards,
        GeneratedCharacter.Silent => ModelDb.CardPool<SilentCardPool>().AllCards,
        GeneratedCharacter.Defect => ModelDb.CardPool<DefectCardPool>().AllCards,
        GeneratedCharacter.Necrobinder => ModelDb.CardPool<NecrobinderCardPool>().AllCards,
        GeneratedCharacter.Regent => ModelDb.CardPool<RegentCardPool>().AllCards,
        GeneratedCharacter.Fool => ModelDb.CardPool<FoolCardPool>().AllCards,
        GeneratedCharacter.Colorless => _originalColorlessCards
            ?? throw new InvalidOperationException("The original v111 Colorless card pool was not captured."),
        _ => throw new ArgumentOutOfRangeException(nameof(character))
    };

    internal static IReadOnlyList<CardModel> OriginalCardsForPool(GeneratedCharacter character)
    {
        CaptureOriginalColorlessCards();
        return OriginalPool(character)
            .Where(card => card.MultiplayerConstraint != CardMultiplayerConstraint.MultiplayerOnly)
            // Fasten is deliberately absent from the random Colorless catalog because its effect is hard-wired to
            // the vanilla Defend family. Keep that generator/decomposition contract separate from the complete
            // original pool used by the opt-in preserve-original setting below.
            .Where(card => character != GeneratedCharacter.Colorless || card is not Fasten)
            .ToArray();
    }

    /// <summary>
    /// Complete vanilla pool used by the additive "preserve original cards" policy. Unlike the component catalog,
    /// this must retain MultiplayerOnly cards (and Fasten): CardPoolModel.GetUnlockedCards applies the actual run's
    /// multiplayer constraint later, while the card library requests None so its multiplayer-card toggle can show
    /// those cards as normally unlocked.
    /// </summary>
    internal static IReadOnlyList<CardModel> OriginalCardsForPreservedPool(GeneratedCharacter character)
    {
        CaptureOriginalColorlessCards();
        return OriginalPool(character).ToArray();
    }

    private static void CaptureOriginalColorlessCards()
    {
        if (_originalColorlessCards is not null) return;
        var pool = ModelDb.CardPool<ColorlessCardPool>();
        var captured = pool.AllCards.ToArray();
        // Check completeness against this game's native catalog, rather than a version-specific card count.
        // Additional registered mod cards are allowed, but an early/partial cache must never become authoritative.
        var nativeCards = (CardModel[])AccessTools.Method(typeof(ColorlessCardPool), "GenerateAllCards")
            .Invoke(pool, null)!;
        var capturedIds = captured.Select(card => card.Id).ToHashSet();
        if (captured.Any(card => card is ChaosCardModel)
            || nativeCards.Any(card => !capturedIds.Contains(card.Id)))
            throw new InvalidOperationException(
                $"The native Colorless pool is incomplete: expected {nativeCards.Length} native cards, found {captured.Length} entries.");
        _originalColorlessCards = captured;
    }
}
