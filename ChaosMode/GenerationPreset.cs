using System.Security.Cryptography;
using System.Text;
using ChaosCardGenerator;

namespace AutoAnthony;

// Shortcut keys also name the legacy settings fields. Presentation and global mod switches stay outside.
internal enum PlayOption
{
    UltimateChaos, NumericBalanceOptimization, NumericRandomMode, BiweeklyBalanceAdjustments,
    AddGeneratedCards, PreserveOriginalCards, ReplaceStartingCards, StarterRelics, InitialArrow, AnytimeCardEditing
}

internal sealed record GameplayOptions(bool UltimateChaos = false, bool NumericBalanceOptimization = false,
    bool NumericRandomMode = false, bool BiweeklyBalanceAdjustments = false, bool AddGeneratedCards = true,
    bool PreserveOriginalCards = false, bool ReplaceStartingCards = true, bool StarterRelics = true,
    bool InitialArrow = false, bool AnytimeCardEditing = false)
{
    internal bool Get(PlayOption key) => key switch
    {
        PlayOption.UltimateChaos => UltimateChaos,
        PlayOption.NumericBalanceOptimization => NumericBalanceOptimization,
        PlayOption.NumericRandomMode => NumericRandomMode,
        PlayOption.BiweeklyBalanceAdjustments => BiweeklyBalanceAdjustments,
        PlayOption.AddGeneratedCards => AddGeneratedCards,
        PlayOption.PreserveOriginalCards => PreserveOriginalCards,
        PlayOption.ReplaceStartingCards => ReplaceStartingCards,
        PlayOption.StarterRelics => StarterRelics,
        PlayOption.InitialArrow => InitialArrow,
        PlayOption.AnytimeCardEditing => AnytimeCardEditing,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    internal GameplayOptions Set(PlayOption key, bool on) => key switch
    {
        PlayOption.UltimateChaos => this with { UltimateChaos = on },
        PlayOption.NumericBalanceOptimization => this with { NumericBalanceOptimization = on },
        PlayOption.NumericRandomMode => this with { NumericRandomMode = on },
        PlayOption.BiweeklyBalanceAdjustments => this with { BiweeklyBalanceAdjustments = on },
        PlayOption.AddGeneratedCards => this with { AddGeneratedCards = on },
        PlayOption.PreserveOriginalCards => this with { PreserveOriginalCards = on },
        PlayOption.ReplaceStartingCards => this with { ReplaceStartingCards = on },
        PlayOption.StarterRelics => this with { StarterRelics = on },
        PlayOption.InitialArrow => this with { InitialArrow = on },
        PlayOption.AnytimeCardEditing => this with { AnytimeCardEditing = on },
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    internal GameplayOptions Normalize() => this with
    {
        ReplaceStartingCards = AddGeneratedCards && ReplaceStartingCards,
        PreserveOriginalCards = !AddGeneratedCards || PreserveOriginalCards,
        StarterRelics = AddGeneratedCards && ReplaceStartingCards && StarterRelics,
        InitialArrow = AddGeneratedCards && InitialArrow
    };
}

// Resolve aliases before sampling. SampleOnly preserves the v3 shortlist lottery.
internal sealed record PoolSource(PoolTarget Target, string[] Sources, int RandomCount = 0,
    bool SampleOnly = false)
{
    internal const string Self = "Self", All = "All";
    internal bool Valid => Target.Valid && Sources is { Length: <= 128 }
        && Sources.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 256 && id.All(c => c is >= ' ' and <= '~'))
        && Sources.Distinct(StringComparer.Ordinal).Count() == Sources.Length
        && (!Sources.Contains(All) || Sources.Length == 1 && RandomCount == 0)
        && RandomCount is >= 0 and <= 128 && (!SampleOnly || RandomCount > 0
            && (Sources.Length == 0 || RandomCount <= Sources.Length));

    internal static IEnumerable<string> AvailableIds() => ChaosRunDefinitions.SupportedPools
        .Select(ComponentProfileRequest.BuiltInId).Concat(ComponentApi.RegisteredProfiles
            .Where(p => !p.UnlockComponentRoles).Select(p => p.ProfileId)).Distinct(StringComparer.Ordinal);

    internal static IEnumerable<PoolTarget> Targets() => AvailableIds().Select(PoolTarget.FromId)
        .Where(target => target.Valid);

    internal string[] Ids() => Sources.Select(id => id == Self ? Target.ProfileId : id)
        .Distinct(StringComparer.Ordinal).ToArray();

    internal PoolSource Freeze(string seed)
    {
        if (RandomCount == 0) return this;
        var fixedIds = SampleOnly ? [] : Ids();
        var candidates = SampleOnly && Sources.Length > 0 ? Ids() : AvailableIds().Except(fixedIds, StringComparer.Ordinal);
        var ids = candidates.Where(id => ComponentApi.TryGetProfileRequest(id, false, out _))
            .OrderBy(id => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"AutoAnthony/PoolSources/v1/{seed}/{Target}/{id}"))), StringComparer.Ordinal)
            .ThenBy(id => id, StringComparer.Ordinal).Take(Math.Min(RandomCount, 128 - fixedIds.Length)).ToArray();
        return new(Target, fixedIds.Length + ids.Length == 0 ? [Self] : [.. fixedIds, .. ids]);
    }
}

internal sealed partial record GenerationPreset
{
    internal static GenerationPreset BuiltIn(string name, bool ultimate) =>
        new(name, GenerationRuleSet.Original.Exclusions.ToArray(), GenerationRuleSet.Original.Policies!, [],
            DefaultPools(ultimate), new(UltimateChaos: ultimate, InitialArrow: ultimate),
            GenerationStyle.For(ultimate), Revision: CurrentRevision);

    private static PoolSource[] DefaultPools(bool ultimate) => !ultimate ? [] :
        ChaosRunDefinitions.SupportedPools.Select(target => new PoolSource(target, [PoolSource.All])).ToArray();

    internal PoolSource Mapping(PoolTarget target) =>
        Pools?.FirstOrDefault(p => p.Target == target) ?? new(target,
            [target.Native is null && Gameplay?.UltimateChaos == true ? PoolSource.All : PoolSource.Self]);

    internal GenerationPreset WithMode(bool ultimate)
    {
        if (Gameplay!.UltimateChaos == ultimate) return this;
        return this with
        {
            Gameplay = Gameplay with { UltimateChaos = ultimate, InitialArrow = ultimate },
            Pools = DefaultPools(ultimate), Style = GenerationStyle.For(ultimate)
        };
    }

    internal GenerationPreset Resolve(IReadOnlyDictionary<PlayOption, bool> overrides)
    {
        var preset = overrides.TryGetValue(PlayOption.UltimateChaos, out var ultimate) ? WithMode(ultimate) : this;
        var options = preset.Gameplay!;
        foreach (var (key, value) in overrides) options = options.Set(key, value);
        return preset with { Gameplay = options.Normalize() };
    }

    internal GenerationPreset Freeze(string seed, ChaosPoolSnapshot.LiveRunOptions options)
    {
        var selected = WithMode(options.UltimateChaos);
        return selected with
        {
            Pools = selected.Pools!.Select(mapping => mapping.Freeze(seed)).ToArray(),
            Gameplay = (selected.Gameplay! with
            {
                NumericRandomMode = options.NumericRandomMode, NumericBalanceOptimization = options.NumericBalanceOptimization,
                ReplaceStartingCards = options.ReplaceStartingCards, PreserveOriginalCards = options.PreserveOriginalCards
            }).Normalize()
        };
    }

    internal GenerationExclusions RulesFor(PoolTarget target) =>
        GenerationExclusions.ForPreset(Rules, Policies!, Components!, target, Style);

    internal ComponentGenerationProfile Profile(PoolTarget target, bool? unlockRoles = null)
    {
        if (!ComponentApi.TryGetProfileRequest(target.ProfileId, false, out var self))
            throw new InvalidOperationException($"Missing component profile {target.ProfileId}.");
        var character = self.Character;
        var shared = new ComponentProfileRequest(self.ProfileId, character, true);
        var ultimate = unlockRoles ?? Gameplay!.UltimateChaos;
        var style = Style!;
        var mapping = Mapping(target);
        var all = mapping.Sources.Contains(PoolSource.All);
        // Reuse the registered union verbatim, including contribution order, native name reservations
        // and component-count order. Re-composing All would change the seeded shell distribution.
        var basis = ComponentApi.Resolve(ultimate ? shared : self);
        if (ultimate && all && style.SharedShell && style.SharedNames) return basis;
        var native = ComponentApi.Resolve(self);
        var ids = mapping.Ids();
        if (!ultimate && !style.SharedNames && !style.SharedShell
            && (ids.Length == 0 || ids.Length == 1 && ids[0] == self.ProfileId))
            return native;
        IComponentCatalog inventory;
        if (all)
            inventory = ComponentApi.Resolve(shared).ComponentCatalog;
        else
        {
            var sources = new List<IComponentCatalog>();
            foreach (var id in ids)
                if (ComponentApi.TryGetProfileRequest(id, false, out var request))
                    sources.Add(ComponentApi.Resolve(request).ComponentCatalog);
            if (sources.Count == 0) sources.Add(native.ComponentCatalog);
            if (!ultimate && !style.SharedShell && !style.SharedNames && sources.Count == 1
                && ReferenceEquals(sources[0], native.ComponentCatalog)) return native;
            inventory = ComponentApi.ComposeCatalog(character, sources.ToArray());
        }
        return new ComponentGenerationProfile(basis.Id, character, ultimate,
            style.SharedShell ? inventory : native.ShellCatalog, inventory,
            style.SharedNames ? inventory : native.NameCatalog,
            () => ComponentApi.CreateNativeOccurrencePolicy(inventory, ultimate),
            basis.ValuePolicy, basis.KeywordPolicy);
    }
}
