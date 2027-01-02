using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace AutoAnthony;

internal static class ChaosModSettings
{
    private sealed class SettingsData
    {
        public int Schema { get; set; } = 18;
        public Dictionary<string, bool>? PresetOverrides { get; set; }
        public bool Enabled { get; set; } = true;
        public bool AddGeneratedCards { get; set; } = true;
        public bool ReplaceStartingCards { get; set; } = true;
        public bool UltimateChaos { get; set; }
        public bool NumericBalanceOptimization { get; set; }
        public bool NumericRandomMode { get; set; }
        public bool BiweeklyBalanceAdjustments { get; set; }
        public bool PreserveOriginalCards { get; set; }
        public bool DecomposeOriginalCards { get; set; }
        public bool RandomCardArt { get; set; }
        public bool AnytimeCardEditing { get; set; }
        public bool ShowGenerationModeHoverTips { get; set; } = true;
        public bool ShowCardInternalIds { get; set; }
        public bool SurpriseMode { get; set; }
        public bool SurpriseModeLite { get; set; }
        public bool SurpriseModePro { get; set; }
        public Dictionary<int, string> HistoryOptimizationSignatures { get; set; } = [];
    }

    private const string ModId = "AutoAnthony";
    private const string SettingsFile = "settings.json";
    private static readonly object LoadGate = new();
    private static volatile bool _loaded;
    private static bool _enabled = true;
    private static bool _addGeneratedCards = true;
    private static bool _replaceStartingCards = true;
    private static bool _ultimateChaos;
    private static bool _numericBalanceOptimization;
    private static bool _numericRandomMode;
    private static bool _biweeklyBalanceAdjustments;
    private static bool _preserveOriginalCards;
    private static bool _decomposeOriginalCards;
    private static bool _randomCardArt;
    private static bool _anytimeCardEditing;
    private static bool _showGenerationModeHoverTips = true;
    private static bool _showCardInternalIds;
    private static bool _surpriseMode;
    private static bool _surpriseModeLite;
    private static bool _surpriseModePro;
    private static Dictionary<int, string> _historyOptimizationSignatures = [];
    [ThreadStatic] private static bool? _generationOverride;
    [ThreadStatic] private static bool? _numericBalanceOverride;
    [ThreadStatic] private static bool? _numericRandomOverride;

    /// <summary>The persisted preference, unless an internal audit/save migration explicitly pins a mode.</summary>
    private static volatile Dictionary<PlayOption, bool> _shortcuts = [];
    private sealed record OptionsCache(GenerationRuleSettings Settings,
        IReadOnlyDictionary<PlayOption, bool> Shortcuts, GameplayOptions Options);
    private static volatile OptionsCache? _cached;

    internal static IReadOnlyDictionary<PlayOption, bool> Shortcuts
    {
        get { EnsureLoaded(); return _shortcuts; }
    }

    internal static GameplayOptions EffectiveOptions
    {
        get
        {
            var shortcuts = Shortcuts;
            var settings = GenerationRuleSettings.Live;
            var cache = _cached;
            if (cache is null || !ReferenceEquals(cache.Settings, settings) || !ReferenceEquals(cache.Shortcuts, shortcuts))
                _cached = cache = new(settings, shortcuts, settings.Current("Run").Resolve(shortcuts).Gameplay!);
            return cache.Options;
        }
    }

    internal static bool SetShortcut(PlayOption key, bool? value)
    {
        EnsureLoaded();
        var previous = _shortcuts;
        var next = new Dictionary<PlayOption, bool>(previous);
        if (value is { } on) next[key] = on;
        else next.Remove(key);
        _shortcuts = next;
        if (Save()) return true;
        _shortcuts = previous;
        return false;
    }

    internal static bool EffectiveUltimateChaos => _generationOverride ?? UltimateChaos;
    internal static bool EffectiveNumericBalanceOptimization =>
        _numericBalanceOverride ?? NumericBalanceOptimization;
    internal static bool EffectiveNumericRandomMode => _numericRandomOverride ?? NumericRandomMode;
    internal static bool EffectiveGeneratedCardsEnabled => Enabled && AddGeneratedCards;

    internal static bool Enabled
    {
        get
        {
            EnsureLoaded();
            return _enabled;
        }
        set
        {
            EnsureLoaded();
            if (_enabled == value) return;
            _enabled = value;
            Save();
            ChaosDiagnostics.Trace($"[AutoAnthony] Mod effects {(value ? "enabled" : "disabled")}; the change applies to new runs. Saved generated runs and run history remain readable.");
        }
    }

    internal static bool UltimateChaos
    {
        get => EffectiveOptions.UltimateChaos;
        set => SetShortcut(PlayOption.UltimateChaos, value);
    }

    internal static bool NumericBalanceOptimization
    {
        get => EffectiveOptions.NumericBalanceOptimization;
        set => SetShortcut(PlayOption.NumericBalanceOptimization, value);
    }

    internal static bool NumericRandomMode
    {
        get => EffectiveOptions.NumericRandomMode;
        set => SetShortcut(PlayOption.NumericRandomMode, value);
    }

    internal static bool BiweeklyBalanceAdjustments
    {
        get => EffectiveOptions.BiweeklyBalanceAdjustments;
        set => SetShortcut(PlayOption.BiweeklyBalanceAdjustments, value);
    }

    internal static bool PreserveOriginalCards
    {
        get => EffectiveOptions.PreserveOriginalCards;
        set => SetShortcut(PlayOption.PreserveOriginalCards, value);
    }

    internal static bool DecomposeOriginalCards
    {
        get { EnsureLoaded(); return _decomposeOriginalCards; }
        set
        {
            EnsureLoaded();
            if (_decomposeOriginalCards == value) return;
            _decomposeOriginalCards = value;
            Save();
            ChaosDiagnostics.Trace($"[AutoAnthony] Original-card component descriptions {(value ? "enabled" : "disabled")}.");
        }
    }

    internal static bool AddGeneratedCards
    {
        get => EffectiveOptions.AddGeneratedCards;
        set => SetShortcut(PlayOption.AddGeneratedCards, value);
    }

    internal static bool RandomCardArt
    {
        get { EnsureLoaded(); return _randomCardArt; }
        set
        {
            EnsureLoaded();
            if (_randomCardArt == value) return;
            _randomCardArt = value;
            Save();
            ChaosDiagnostics.Trace($"[AutoAnthony] Random Card Art {(value ? "enabled" : "disabled")}; "
                     + "the change applies to newly generated runs.");
        }
    }

    internal static bool AnytimeCardEditing
    {
        get => EffectiveOptions.AnytimeCardEditing;
        set => SetShortcut(PlayOption.AnytimeCardEditing, value);
    }

    internal static bool ReplaceStartingCards
    {
        get => EffectiveOptions.ReplaceStartingCards;
        set => SetShortcut(PlayOption.ReplaceStartingCards, value);
    }

    internal static bool ShowCardInternalIds
    {
        get
        {
            EnsureLoaded();
            return _showCardInternalIds;
        }
        set
        {
            EnsureLoaded();
            if (_showCardInternalIds == value) return;
            _showCardInternalIds = value;
            Save();
            ChaosDiagnostics.Trace($"[AutoAnthony] Card internal-ID hover tips {(value ? "enabled" : "disabled")}.");
        }
    }

    internal static bool ShowGenerationModeHoverTips
    {
        get
        {
            EnsureLoaded();
            return _showGenerationModeHoverTips;
        }
        set
        {
            EnsureLoaded();
            if (_showGenerationModeHoverTips == value) return;
            _showGenerationModeHoverTips = value;
            Save();
            ChaosDiagnostics.Trace($"[AutoAnthony] Generated-card mode hover tips {(value ? "enabled" : "disabled")}.");
        }
    }

    internal static bool SurpriseMode
    {
        get
        {
            EnsureLoaded();
            return _surpriseMode;
        }
        set
        {
            EnsureLoaded();
            if (_surpriseMode == value && (!value || !_surpriseModeLite && !_surpriseModePro)) return;
            _surpriseMode = value;
            if (value)
            {
                _surpriseModeLite = false;
                _surpriseModePro = false;
            }
            Save();
            ChaosDiagnostics.Trace($"[AutoAnthony] Surprise Mode {(value ? "enabled" : "disabled")}; the change applies immediately.");
        }
    }

    internal static bool SurpriseModeLite
    {
        get
        {
            EnsureLoaded();
            return _surpriseModeLite;
        }
        set
        {
            EnsureLoaded();
            if (_surpriseModeLite == value && (!value || !_surpriseMode && !_surpriseModePro)) return;
            _surpriseModeLite = value;
            if (value)
            {
                _surpriseMode = false;
                _surpriseModePro = false;
            }
            Save();
            ChaosDiagnostics.Trace($"[AutoAnthony] Surprise Mode Lite {(value ? "enabled" : "disabled")}; the change applies immediately.");
        }
    }

    internal static bool SurpriseModePro
    {
        get
        {
            EnsureLoaded();
            return _surpriseModePro;
        }
        set
        {
            EnsureLoaded();
            if (_surpriseModePro == value && (!value || !_surpriseMode && !_surpriseModeLite)) return;
            _surpriseModePro = value;
            if (value)
            {
                _surpriseMode = false;
                _surpriseModeLite = false;
            }
            Save();
            ChaosDiagnostics.Trace($"[AutoAnthony] Surprise Mode Pro {(value ? "enabled" : "disabled")}; the change applies immediately.");
        }
    }

    internal static bool AnySurpriseMode
    {
        get
        {
            EnsureLoaded();
            return _surpriseMode || _surpriseModeLite || _surpriseModePro;
        }
    }

    internal static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (LoadGate)
        {
            if (_loaded) return;
            try
            {
                var migrate = false;
                try
                {
                    var storage = ModStorage.For(ModId);
                    if (storage.ReadText(SettingsFile) is { } json)
                    {
                        Apply(ParseSettings(json));
                        return;
                    }
                    migrate = !storage.Exists(SettingsFile);
                }
                catch (Exception exception)
                {
                    Log.Warn($"[AutoAnthony] Could not load ModStorage settings; checking the legacy file: {exception.Message}");
                }

                var legacyPath = Path.Combine(OS.GetUserDataDir(), ModId, SettingsFile);
                if (!File.Exists(legacyPath)) return;
                Apply(ParseSettings(File.ReadAllText(legacyPath)));
                if (migrate) Save();
            }
            catch (Exception exception)
            {
                Apply(new SettingsData());
                Log.Error($"[AutoAnthony] Failed to load settings; using defaults: {exception}");
            }
            finally { _loaded = true; }
        }
    }

    private static void Apply(SettingsData settings)
    {
        _enabled = settings.Enabled;
        _addGeneratedCards = settings.AddGeneratedCards;
        _replaceStartingCards = settings.ReplaceStartingCards;
        _ultimateChaos = settings.UltimateChaos;
        _numericBalanceOptimization = settings.NumericBalanceOptimization;
        _numericRandomMode = settings.NumericRandomMode;
        _biweeklyBalanceAdjustments = settings.BiweeklyBalanceAdjustments;
        _preserveOriginalCards = settings.PreserveOriginalCards;
        _decomposeOriginalCards = settings.DecomposeOriginalCards;
        _randomCardArt = settings.RandomCardArt;
        _anytimeCardEditing = settings.AnytimeCardEditing;
        _showGenerationModeHoverTips = settings.ShowGenerationModeHoverTips;
        _showCardInternalIds = settings.ShowCardInternalIds;
        _surpriseMode = settings.SurpriseMode;
        _surpriseModeLite = settings.SurpriseModeLite;
        _surpriseModePro = settings.SurpriseModePro;
        _historyOptimizationSignatures = settings.HistoryOptimizationSignatures;
        NormalizeSurpriseModes(ref _surpriseMode, ref _surpriseModeLite, ref _surpriseModePro);
        NormalizePoolSettings(ref _addGeneratedCards, ref _preserveOriginalCards, ref _replaceStartingCards);
        var overrides = new Dictionary<PlayOption, bool>();
        if (settings.PresetOverrides is { } saved)
        {
            foreach (var (name, value) in saved)
                if (Enum.TryParse<PlayOption>(name, out var key) && Enum.IsDefined(key)) overrides[key] = value;
        }
        else
        {
            // Old settings always serialized every flag. Only deviations from defaults express preferences.
            var legacy = new GameplayOptions(_ultimateChaos, _numericBalanceOptimization, _numericRandomMode,
                _biweeklyBalanceAdjustments, _addGeneratedCards, _preserveOriginalCards, _replaceStartingCards,
                AnytimeCardEditing: _anytimeCardEditing);
            var defaults = new GameplayOptions();
            foreach (var key in Enum.GetValues<PlayOption>())
                if (legacy.Get(key) != defaults.Get(key)) overrides[key] = legacy.Get(key);
        }
        _shortcuts = overrides;
    }

    private static bool Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(
                new SettingsData
                {
                    PresetOverrides = _shortcuts.ToDictionary(p => p.Key.ToString(), p => p.Value),
                    Enabled = _enabled,
                    AddGeneratedCards = _addGeneratedCards,
                    ReplaceStartingCards = _replaceStartingCards,
                    UltimateChaos = _ultimateChaos,
                    NumericBalanceOptimization = _numericBalanceOptimization,
                    NumericRandomMode = _numericRandomMode,
                    BiweeklyBalanceAdjustments = _biweeklyBalanceAdjustments,
                    PreserveOriginalCards = _preserveOriginalCards,
                    DecomposeOriginalCards = _decomposeOriginalCards,
                    RandomCardArt = _randomCardArt,
                    AnytimeCardEditing = _anytimeCardEditing,
                    ShowGenerationModeHoverTips = _showGenerationModeHoverTips,
                    ShowCardInternalIds = _showCardInternalIds,
                    SurpriseMode = _surpriseMode,
                    SurpriseModeLite = _surpriseModeLite,
                    SurpriseModePro = _surpriseModePro,
                    HistoryOptimizationSignatures = new Dictionary<int, string>(_historyOptimizationSignatures)
                },
                new JsonSerializerOptions { WriteIndented = true });
            ModStorage.For(ModId).WriteText(SettingsFile, json);
            return true;
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Failed to save settings: {exception}");
            return false;
        }
    }

    internal static IDisposable OverrideGenerationMode(bool ultimateChaos,
        bool? numericBalanceOptimization = null, bool? numericRandomMode = null)
    {
        var previous = _generationOverride;
        var previousNumeric = _numericBalanceOverride;
        var previousRandom = _numericRandomOverride;
        _generationOverride = ultimateChaos;
        if (numericBalanceOptimization.HasValue)
            _numericBalanceOverride = numericBalanceOptimization.Value;
        if (numericRandomMode.HasValue)
            _numericRandomOverride = numericRandomMode.Value;
        return new GenerationOverrideScope(previous, previousNumeric, previousRandom);
    }

    private static SettingsData ParseSettings(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var defaults = new SettingsData();

        // Keep first-in-file precedence when multiple aliases appear in an older settings file.
        bool Read(bool defaultValue, params string[] names)
        {
            if (root.ValueKind != JsonValueKind.Object) return defaultValue;
            foreach (var property in root.EnumerateObject())
                if (names.Any(name => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    return TryReadBoolean(property.Value, out var value) ? value : defaultValue;
            return defaultValue;
        }

        return new SettingsData
        {
            PresetOverrides = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(nameof(SettingsData.PresetOverrides), out var overrides)
                && overrides.ValueKind == JsonValueKind.Object
                    ? overrides.Deserialize<Dictionary<string, bool>>() : null,
            Enabled = Read(defaults.Enabled, nameof(SettingsData.Enabled), "mod_enabled", "enableModEffects"),
            AddGeneratedCards = Read(defaults.AddGeneratedCards, nameof(SettingsData.AddGeneratedCards),
                "add_generated_cards", "addAutoAnthonyCards"),
            ReplaceStartingCards = Read(defaults.ReplaceStartingCards, nameof(SettingsData.ReplaceStartingCards),
                "replace_starting_cards", "replaceBasicCards"),
            UltimateChaos = TryReadBoolean(root, out var legacyMode) ? legacyMode
                : Read(defaults.UltimateChaos, nameof(SettingsData.UltimateChaos), "ultimate_chaos", "unlockComponentRoles"),
            NumericBalanceOptimization = Read(defaults.NumericBalanceOptimization,
                nameof(SettingsData.NumericBalanceOptimization), "numeric_balance_optimization", "balancedValues"),
            NumericRandomMode = Read(defaults.NumericRandomMode, nameof(SettingsData.NumericRandomMode), "numeric_random_mode"),
            BiweeklyBalanceAdjustments = Read(defaults.BiweeklyBalanceAdjustments,
                nameof(SettingsData.BiweeklyBalanceAdjustments), "biweekly_balance_adjustments"),
            PreserveOriginalCards = Read(defaults.PreserveOriginalCards, nameof(SettingsData.PreserveOriginalCards),
                "preserve_original_cards"),
            DecomposeOriginalCards = Read(defaults.DecomposeOriginalCards, nameof(SettingsData.DecomposeOriginalCards),
                "decompose_original_cards"),
            RandomCardArt = Read(defaults.RandomCardArt, nameof(SettingsData.RandomCardArt), "random_card_art"),
            AnytimeCardEditing = Read(defaults.AnytimeCardEditing, nameof(SettingsData.AnytimeCardEditing), "anytime_card_editing"),
            ShowGenerationModeHoverTips = Read(defaults.ShowGenerationModeHoverTips,
                nameof(SettingsData.ShowGenerationModeHoverTips), "show_generation_mode_hover_tips"),
            ShowCardInternalIds = Read(defaults.ShowCardInternalIds, nameof(SettingsData.ShowCardInternalIds),
                "show_card_internal_ids", "showCardIds"),
            SurpriseMode = Read(defaults.SurpriseMode, nameof(SettingsData.SurpriseMode), "surprise_mode"),
            SurpriseModeLite = Read(defaults.SurpriseModeLite, nameof(SettingsData.SurpriseModeLite), "surprise_mode_lite"),
            SurpriseModePro = Read(defaults.SurpriseModePro, nameof(SettingsData.SurpriseModePro), "surprise_mode_pro"),
            HistoryOptimizationSignatures = ParseHistoryOptimizationSignatures(root)
        };
    }

    private static Dictionary<int, string> ParseHistoryOptimizationSignatures(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return [];
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals("HistoryOptimizationSignatures", StringComparison.OrdinalIgnoreCase)
                || property.Value.ValueKind != JsonValueKind.Object) continue;
            var result = new Dictionary<int, string>();
            foreach (var entry in property.Value.EnumerateObject())
                if (int.TryParse(entry.Name, out var profileId)
                    && entry.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(entry.Value.GetString()))
                    result[profileId] = entry.Value.GetString()!;
            return result;
        }
        return [];
    }

    internal static bool HasHistoryOptimizationRecord(int profileId)
    {
        EnsureLoaded();
        return _historyOptimizationSignatures.ContainsKey(profileId);
    }

    internal static void MarkHistoryOptimizationComplete(int profileId)
    {
        EnsureLoaded();
        // Keep the legacy settings field so existing completion records still hide the migration action.
        if (_historyOptimizationSignatures.TryAdd(profileId, "complete")) Save();
    }

    private static void NormalizeSurpriseModes(ref bool full, ref bool lite, ref bool pro)
    {
        // A manually edited or future/legacy settings file may contain more than one. Preserve the legacy full
        // mode first, then Lite, so upgrading an existing settings file is deterministic.
        if (full)
        {
            lite = false;
            pro = false;
        }
        else if (lite)
            pro = false;
    }

    private static bool TryReadBoolean(JsonElement element, out bool value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True: value = true; return true;
            case JsonValueKind.False: value = false; return true;
            case JsonValueKind.Number when element.TryGetInt32(out var number): value = number != 0; return true;
            case JsonValueKind.String when bool.TryParse(element.GetString(), out value): return true;
            default: value = false; return false;
        }
    }

    private static void NormalizePoolSettings(ref bool addGeneratedCards, ref bool preserveOriginalCards,
        ref bool replaceStartingCards)
    {
        if (addGeneratedCards) return;
        preserveOriginalCards = true;
        replaceStartingCards = false;
    }

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static void AuditCompatibility()
    {
        var defaults = ParseSettings("""{"Schema":1}""");
        if (!defaults.Enabled || !defaults.AddGeneratedCards || !defaults.ReplaceStartingCards
            || !defaults.ShowGenerationModeHoverTips || defaults.UltimateChaos || defaults.NumericBalanceOptimization
            || defaults.NumericRandomMode || defaults.PreserveOriginalCards || defaults.DecomposeOriginalCards
            || defaults.RandomCardArt || defaults.AnytimeCardEditing || defaults.ShowCardInternalIds
            || defaults.SurpriseMode || defaults.SurpriseModeLite || defaults.SurpriseModePro)
            throw new InvalidOperationException("Settings defaults changed for files that predate the current options.");

        var migrated = ParseSettings("""
            {
              "mod_enabled": 0, "add_generated_cards": false, "replace_starting_cards": 0,
              "unlockComponentRoles": "true", "balancedValues": "true", "NumericRandomMode": true,
              "biweekly_balance_adjustments": 1, "preserve_original_cards": 1, "decompose_original_cards": 1,
              "random_card_art": 1, "anytime_card_editing": 1, "show_generation_mode_hover_tips": false,
              "showCardIds": "true", "surprise_mode": true, "surprise_mode_lite": 1, "surprise_mode_pro": 1,
              "HistoryOptimizationSignatures": {"1":"ABC","bad":"ignored"}
            }
            """);
        if (migrated.Enabled || migrated.AddGeneratedCards || migrated.ReplaceStartingCards
            || !migrated.UltimateChaos || !migrated.NumericBalanceOptimization || !migrated.NumericRandomMode
            || !migrated.BiweeklyBalanceAdjustments || !migrated.PreserveOriginalCards || !migrated.DecomposeOriginalCards
            || !migrated.RandomCardArt || !migrated.AnytimeCardEditing || migrated.ShowGenerationModeHoverTips
            || !migrated.ShowCardInternalIds || !migrated.SurpriseMode || !migrated.SurpriseModeLite || !migrated.SurpriseModePro
            || migrated.HistoryOptimizationSignatures.Count != 1
            || migrated.HistoryOptimizationSignatures.GetValueOrDefault(1) != "ABC"
            || !ParseSettings("true").UltimateChaos || ParseSettings("false").UltimateChaos
            || ParseSettings("""{"mod_enabled":0,"Enabled":true}""").Enabled)
            throw new InvalidOperationException("Legacy settings migration audit failed.");
        var addGenerated = false;
        var addOriginal = false;
        var replaceStarting = true;
        NormalizePoolSettings(ref addGenerated, ref addOriginal, ref replaceStarting);
        if (addGenerated || !addOriginal || replaceStarting)
            throw new InvalidOperationException("Card-pool setting dependency normalization failed.");
        var full = true;
        var lite = true;
        var pro = true;
        NormalizeSurpriseModes(ref full, ref lite, ref pro);
        if (!full || lite || pro)
            throw new InvalidOperationException("Mutually exclusive Surprise Mode settings normalization failed.");

        var persisted = UltimateChaos;
        var persistedNumeric = NumericBalanceOptimization;
        var persistedRandom = NumericRandomMode;
        using (OverrideGenerationMode(!persisted, !persistedNumeric, !persistedRandom))
        {
            if (EffectiveUltimateChaos == persisted)
                throw new InvalidOperationException("Ultimate Chaos generation-mode override audit failed.");
            using (OverrideGenerationMode(persisted))
                if (EffectiveUltimateChaos != persisted)
                    throw new InvalidOperationException("Nested generation-mode override audit failed.");
            if (EffectiveUltimateChaos == persisted)
                throw new InvalidOperationException("Nested generation-mode override restoration audit failed.");
            if (EffectiveNumericBalanceOptimization == persistedNumeric)
                throw new InvalidOperationException("Numeric balance generation-mode override audit failed.");
            if (EffectiveNumericRandomMode == persistedRandom)
                throw new InvalidOperationException("Numeric random generation-mode override audit failed.");
        }
        if (EffectiveUltimateChaos != persisted)
            throw new InvalidOperationException("Generation-mode override changed the persisted setting.");
        if (EffectiveNumericBalanceOptimization != persistedNumeric)
            throw new InvalidOperationException("Numeric balance override changed the persisted setting.");
        if (EffectiveNumericRandomMode != persistedRandom)
            throw new InvalidOperationException("Numeric random override changed the persisted setting.");
    }
#endif

    private sealed class GenerationOverrideScope(bool? previous, bool? previousNumeric, bool? previousRandom) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _generationOverride = previous;
            _numericBalanceOverride = previousNumeric;
            _numericRandomOverride = previousRandom;
        }
    }
}
