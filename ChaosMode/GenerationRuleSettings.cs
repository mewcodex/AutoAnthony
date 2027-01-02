using System.Text.Json;
using System.Text.Json.Serialization;
using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace AutoAnthony;

internal sealed partial record GenerationPreset(string Name, EffectExclusion[] Rules,
    GenerationPolicy[]? Policies = null, ComponentOverride[]? Components = null,
    PoolSource[]? Pools = null, GameplayOptions? Gameplay = null, GenerationStyle? Style = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NumericDistribution? Numeric = null, int Revision = 0)
{
    internal const int CurrentRevision = 5;

    // v1 stored exclusions only. v2 had no pool quotas or numeric rule.
    private GenerationPolicy[] LegacyPolicies()
    {
        if (Policies is null) return GenerationRuleSet.Original.Policies!;
        if (Numeric is { } old && !Policies.Any(p => p.Kind == PolicyKind.NumericRoll))
            return [.. Policies, new(PolicyKind.NumericRoll,
                [old.LowChance, old.MidChance, old.LowEnd, old.MidEnd, old.HighEnd], OriginalId: "NumericRoll")];
        if (Gameplay is not null || Style is not null || Pools is not null) return Policies;
        return [.. Policies, .. GenerationRuleSet.Original.Policies!.Where(p =>
            p.Kind is PolicyKind.StartingCoverage or PolicyKind.XQuota or PolicyKind.NumericRoll
            && !Policies.Any(p.SameScope))];
    }

    private GenerationPolicy[] CompletePolicies()
    {
        var policies = LegacyPolicies();
        if (Revision >= CurrentRevision || Policies is null) return policies;
        return [.. policies, .. GenerationRuleSet.Original.Policies!.Where(p =>
            (p.Kind == PolicyKind.Parameter || Revision < 4 && p.Kind is >= PolicyKind.FeedbackV1 and <= PolicyKind.EffectPrice)
            && !policies.Any(p.SameScope))];
    }

    internal GenerationPreset Complete() => this with
    {
        Revision = CurrentRevision,
        Policies = CompletePolicies(),
        Components = Components ?? [],
        Pools = Revision < 4 && Pools is not null
            ? Pools.Select(p => p.RandomCount > 0 ? p with { SampleOnly = true } : p).ToArray()
            : Pools ?? DefaultPools(Gameplay?.UltimateChaos == true),
        Gameplay = Gameplay ?? new(),
        Style = Style ?? GenerationStyle.For(Gameplay?.UltimateChaos == true),
        Numeric = null
    };
}

// The author preset lives only in the assembly. User slots and exchange files contain complete
// definitions, never differences against whatever version happens to be installed next.
internal sealed record GenerationRuleSettings(GenerationPreset[] Presets, [property: JsonRequired] int Active)
{
    private const string FileName = "generation-rules.json";
    private const int Version = GenerationPreset.CurrentRevision;
    private sealed record Archive(int Version, GenerationPreset[] Presets);
    private sealed record Legacy(EffectExclusion[] Changes, bool UseOriginal);
    private static readonly JsonSerializerOptions Json = new(GenerationRuleSet.Json)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static readonly GenerationRuleSettings Original = new([], -1);
    internal static readonly GenerationRuleSettings Ultimate = new([], -2);
    internal bool IsOriginal => Active < 0;
    internal bool IsUltimate => Active == -2;
    internal int SelectedIndex => IsUltimate ? 1 : Active == -1 ? 0 : Active + 2;
    internal IReadOnlyList<EffectExclusion> Rules => IsOriginal
        ? GenerationRuleSet.Original.Exclusions : Presets[Active].Rules;

    internal GenerationPreset Current(string name) => IsOriginal
        ? GenerationPreset.BuiltIn(name, IsUltimate)
        : Presets[Active].Complete() with { Name = name };

    internal GenerationExclusions ForPool(GeneratedCharacter pool) => Current("Run").RulesFor(pool);

    // A legacy snapshot stores mode flags on its envelope, without a per-preset style.
    internal static GenerationPreset ForRun(ChaosPoolSnapshot.LiveRunOptions options)
    {
        if (options.GenerationRules is null) return GenerationPreset.BuiltIn("Run", options.UltimateChaos);
        return Parse(options.GenerationRules).Current("Run").WithMode(options.UltimateChaos);
    }

    internal string? Snapshot => Active == -1 ? null : JsonSerializer.Serialize(Current("Run"), Json);

    private static volatile GenerationRuleSettings? _live;
    internal static GenerationRuleSettings Live => _live ?? Load(out _);
    internal GenerationPreset Effective(string name) => Current(name).Resolve(ChaosModSettings.Shortcuts);

    internal static ChaosPoolSnapshot.LiveRunOptions Capture(string seed, ChaosPoolSnapshot.LiveRunOptions options)
    {
        if (options.GenerationRules is not null) return options;
        var settings = Live;
        var run = settings.Effective("Run").Freeze(seed, options);
        if (settings.Active == -1 && run.Gameplay == new GameplayOptions()) return options;
        var global = new GenerationPolicies(run.Policies!, run.Components!, null);
        return options with
        {
            AncientFuel = ChaosRunDefinitions.RollAncientFuel(seed, global),
            GenerationRules = JsonSerializer.Serialize(run, Json)
        };
    }

    internal static GenerationRuleSettings Parse(string? json)
    {
        if (json is null) return Original;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
            return new([new("Run", ValidateRules(root.Deserialize<EffectExclusion[]>(Json)))], 0);
        if (root.TryGetProperty("Rules", out _))
        {
            var preset = root.Deserialize<GenerationPreset>(Json);
            ValidatePreset(preset);
            return new([preset!.Complete()], 0);
        }
        if (root.TryGetProperty("Changes", out _))
        {
            // First-stage settings used overrides. Materialize their effective rules once, on migration.
            var legacy = root.Deserialize<Legacy>(Json)!;
            var changes = ValidateRules(legacy.Changes);
            return changes.Length == 0 ? Original : new([new("My changes",
                GenerationRuleSet.WithChanges(changes).Exclusions.ToArray())], legacy.UseOriginal ? -1 : 0);
        }
        var settings = root.Deserialize<GenerationRuleSettings>(Json)!;
        if (settings.Presets is null || settings.Active < -2 || settings.Active >= settings.Presets.Length)
            throw new InvalidDataException("Invalid preset selection.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in settings.Presets)
        {
            ValidatePreset(preset);
            if (!names.Add(preset.Name)) throw new InvalidDataException("Duplicate preset name.");
        }
        return settings with { Presets = settings.Presets.Select(p => p.Complete()).ToArray() };
    }

    private static EffectExclusion[] ValidateRules(EffectExclusion[]? rules)
    {
        var ids = new HashSet<string>();
        if (rules is null || rules.Length > 512 || rules.Any(rule => rule is null
                || rule.Waive && rule.Pool is null
                || !Enum.IsDefined(rule.Left) || !Enum.IsDefined(rule.Right) || !Enum.IsDefined(rule.Relation)
                || rule.Pool is { } pool && !pool.Valid
                || rule.OriginalId is { } id && (id.Length is 0 or > 96 || !ids.Add(id))))
            throw new InvalidDataException("Invalid exclusion rules.");
        return rules;
    }

    private static void ValidatePreset(GenerationPreset? preset)
    {
        if (preset is null || string.IsNullOrWhiteSpace(preset.Name) || preset.Name.Length > 48
            || preset.Name.Any(char.IsControl)) throw new InvalidDataException("Invalid preset name.");
        ValidateRules(preset.Rules);
        var pools = preset.Pools ?? [];
        if (preset.Revision is < 0 or > Version || pools.Any(p => p is not { Valid: true }) || pools.DistinctBy(p => p.Target).Count() != pools.Length
            || preset.Style is { Valid: false } || preset.Numeric is { Valid: false })
            throw new InvalidDataException("Invalid component pools, generation style or numeric distribution.");
        var policies = preset.Policies ?? [];
        var components = preset.Components ?? [];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (policies.Length > 4096 || policies.Any(rule => rule is not { Valid: true }
                || rule.Pool is { } pool && !pool.Valid
                || rule.OriginalId is { } id && (id.Length is 0 or > 96 || !ids.Add(id)))
            || policies.DistinctBy(r => r.Identity).Count() != policies.Length)
            throw new InvalidDataException("Invalid generation policies.");
        if (components.Length > 8192 || components.Any(c => c is not { Valid: true })
            || components.DistinctBy(c => c.Id).Count() != components.Length)
            throw new InvalidDataException("Invalid component settings.");
    }

    internal bool NameAvailable(string name, int except = -1) => !string.IsNullOrWhiteSpace(name)
        && name.Length <= 48 && !name.Any(char.IsControl) && name != "原版"
        && !name.Equals("Original", StringComparison.OrdinalIgnoreCase) && name != "终极混乱"
        && !name.Equals("Ultimate Chaos", StringComparison.OrdinalIgnoreCase)
        && !Presets.Where((_, i) => i != except).Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    internal string NewName(string source)
    {
        source = source.Trim();
        if (NameAvailable(source)) return source;
        for (var n = 2; ; n++)
        {
            var suffix = $" ({n})";
            var name = source[..Math.Min(source.Length, 48 - suffix.Length)] + suffix;
            if (NameAvailable(name)) return name;
        }
    }

    internal GenerationRuleSettings Copy(string name, bool effective = false) =>
        new([.. Presets, effective ? Effective(name) : Current(name)], Presets.Length);

    internal GenerationRuleSettings Replace(GenerationPreset preset)
    {
        var slots = Presets.ToArray();
        slots[Active] = preset;
        return this with { Presets = slots };
    }

    internal static string Export(GenerationPreset[] selection) =>
        JsonSerializer.Serialize(new Archive(Version, selection.Select(p => p.Complete()).ToArray()), Json);

    internal GenerationRuleSettings Import(IEnumerable<string> files)
    {
        var next = this;
        foreach (var file in files)
        {
            using var stream = File.OpenRead(file);
            if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("Preset archive too large.");
            var archive = JsonSerializer.Deserialize<Archive>(stream, Json);
            if (archive?.Version is not (1 or 2 or 3 or 4 or Version) || archive.Presets is not { Length: > 0 })
                throw new InvalidDataException("Unsupported preset archive.");
            foreach (var item in archive.Presets)
            {
                ValidatePreset(item);
                next = next with { Presets = [.. next.Presets, item.Complete() with { Name = next.NewName(item.Name) }] };
            }
        }
        return next;
    }

    internal static GenerationRuleSettings Load(out bool failed)
    {
        try
        {
            failed = false;
            var json = ModStorage.For("AutoAnthony").ReadText(FileName);
            var settings = Parse(json);
            if (json is not null && json.TrimStart().StartsWith("{\"Changes\"", StringComparison.Ordinal))
                failed = !settings.Save();
            _live = settings;
            return settings;
        }
        catch (Exception exception)
        {
            failed = true;
            _live = Original;
            Log.Warn($"[AutoAnthony] Could not load generation rules. Using defaults. {exception.Message}");
            return Original;
        }
    }

    internal bool Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, Json);
            Parse(json);
            ModStorage.For("AutoAnthony").WriteText(FileName, json);
            _live = this;
            return true;
        }
        catch (Exception exception)
        {
            Log.Warn($"[AutoAnthony] Could not save generation rules. {exception.Message}");
            return false;
        }
    }
}
