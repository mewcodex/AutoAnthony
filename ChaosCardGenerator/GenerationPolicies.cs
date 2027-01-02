using System.Text.Json.Serialization;
using static ChaosCardGenerator.CardEffectRules;
using static ChaosCardGenerator.PolicyKind;

namespace ChaosCardGenerator;

// Each built-in preset supplies complete values. Pure generator callers still choose by their legacy flag.
internal sealed record GenerationStyle(bool SharedShell, bool SharedNames, bool SharedCosts, bool SharedResources,
    bool ExtraEffects, int[] Discounts, int StrengthPercent, int StarEvery, int StarXDrop, int OstyPercent)
{
    internal bool Valid => Discounts is { Length: 0 } or { Length: 4 } && Discounts.All(x => x is >= 0 and <= 100)
        && StrengthPercent is >= 1 and <= 300 && StarEvery is >= 1 and <= 100
        && StarXDrop is >= 0 and <= 100 && OstyPercent is >= 1 and <= 500;

    internal static GenerationStyle For(bool ultimate) => ultimate
        ? GenerationRuleSet.Original.Ultimate! : GenerationRuleSet.Original.Native!;

    internal int Discount(Random random, int cost)
    {
        if (cost <= 1 || Discounts.Length == 0) return cost;
        if (random.Next(100) < Discounts[Math.Min(cost - 2, 2)]) cost--;
        if (cost > 1 && random.Next(100) < Discounts[3]) cost--;
        return cost;
    }

    internal int Reward(ComponentAtom atom, int value) =>
        StrengthPercent == 100 || !EffectBalanceModel.IsScalableReward(atom) ? value
            : Math.Max(1, (int)Math.Round(value * (StrengthPercent / 100d), MidpointRounding.AwayFromZero));
}

internal sealed record NumericDistribution(int LowChance, int MidChance, int LowEnd, int MidEnd, int HighEnd, bool ExcludeStarters = false)
{
    internal static NumericDistribution From(GenerationPolicy rule) =>
        new(rule.Values[0], rule.Values[1], rule.Values[2], rule.Values[3], rule.Values[4], rule.ExcludeStarters);

    internal bool Valid => LowChance is >= 0 and <= 100 && MidChance is >= 0 and <= 100
        && LowChance + MidChance <= 100 && LowEnd >= 0 && LowEnd <= MidEnd && MidEnd <= HighEnd && HighEnd <= 1000;

    internal int Percent(uint bucket, uint roll)
    {
        var (low, high) = bucket < LowChance * 100 ? (0, LowEnd)
            : bucket < (LowChance + MidChance) * 100 ? (LowEnd, MidEnd) : (MidEnd, HighEnd);
        return low + (int)(roll % (uint)(high - low + 1));
    }
}

internal enum PolicyKind
{
    FieldLimit, SingletonLimit, XLimit, PoolLimit, EffectLimit, FamilyWeight, VariantWeight,
    RarityCount, CostCount, NonPowerCount, PowerCount, DenseReroll, AggressiveFloor,
    UltimateBonus, AdaptiveCount, PlannedRange, LineLimit, ForceExhaust,
    NativeCount, SharedCount, DebtBonus, ConditionBonus, SkillBonus, StartingCoverage, XQuota, NumericRoll,
    FeedbackV1, OstySupport, SlySupport, DerivativeSupply, CommonProducers, StarterSupply, StarterResources,
    StarterStars, RegentFallback, PoolAttempts, FinalReferenceFree, RepairPasses, CoverageThreshold, CardBudget, EffectPrice,
    Parameter, Acceptance, FamilyBias, VariantBias, FirstEffect, RequiresEffect, AfterEffect, PoolQuota, StarterQuota, SupplyRatio, FamilyPair, VariantPair
}

internal sealed record GenerationPolicy([property: JsonRequired] PolicyKind Kind, int[] Values,
    PoolTarget? Pool = null, GeneratedRarity? Rarity = null, int? Cost = null,
    GenerationEffect? Effect = null, bool Enabled = true, string? OriginalId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ExcludeStarters = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Waive = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GenerationEffect? Partner = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GeneratedCardType? Type = null)
{
    internal bool NeedsRarity => Kind is CardBudget or RarityCount or NonPowerCount or DenseReroll or PlannedRange or LineLimit;
    internal bool Contextual => Kind is Acceptance or FamilyBias or VariantBias or FamilyPair or VariantPair;
    internal bool NeedsEffect => Contextual || Kind is EffectLimit or ForceExhaust or EffectPrice
        or FirstEffect or RequiresEffect or AfterEffect or PoolQuota or StarterQuota or SupplyRatio;
    internal (PolicyKind, PoolTarget?, GeneratedRarity?, int?, GenerationEffect?, string?, GenerationEffect?, GeneratedCardType?)
        Identity => (Kind, Pool, Rarity, Cost, Effect, Key, Partner, Type);
    internal bool SameScope(GenerationPolicy p) => Identity == p.Identity;
    internal bool Applies(GeneratedRarity rarity, GeneratedCardType type, int cost) =>
        (Rarity is null || Rarity == rarity) && (Type is null || Type == type)
        && (Cost is null || Cost == Math.Min(4, cost));

    internal bool Valid => Enum.IsDefined(Kind) && Values is not null && (!ExcludeStarters || Kind == NumericRoll)
        && (Key is not ("FuelRoll" or "ChangeCount") || Pool is null)
        && (!Waive || Pool.HasValue) && (Kind == Parameter) == (Key is not null)
        && (Type is null || Contextual && Enum.IsDefined(Type.Value))
        && (Partner is null || Enum.IsDefined(Partner.Value)) && (Kind is RequiresEffect or AfterEffect or SupplyRatio or FamilyPair or VariantPair) == Partner.HasValue
        && (Contextual || NeedsRarity == Rarity.HasValue) && (Rarity is null || Enum.IsDefined(Rarity.Value))
        && NeedsEffect == Effect.HasValue && (Effect is null || Enum.IsDefined(Effect.Value))
        && (Kind == CostCount || Contextual && Cost.HasValue ? Cost is >= -1 and <= 4 : Cost is null)
        && (Kind switch
        {
            Parameter => GenerationParameters.Specs.TryGetValue(Key!, out var spec) && spec.Valid(Values),
            FirstEffect or RequiresEffect or AfterEffect => Values.Length == 0,
            Acceptance => Values is [>= 0 and <= 100],
            FamilyBias or VariantBias or FamilyPair or VariantPair => Values is [>= 1 and <= 500],
            SupplyRatio => Values is [>= 1 and <= 90, >= 1 and <= 90] && Effect != Partner,
            PoolQuota or StarterQuota => Values is [>= 0 and <= 90, >= 0 and <= 90]
                && Values[0] <= Values[1] && (Kind != StarterQuota || Values[0] <= 10),
            ForceExhaust or CommonProducers or StarterSupply or RegentFallback or FinalReferenceFree => Values.Length == 0,
            FeedbackV1 => Values.Length == 11 && Values[0] is >= 0 and <= 150
                && Values.Skip(1).Take(4).All(x => x is >= -1 and <= 150)
                && Values[5] is >= 1 and <= 500 && Values[6] is >= 1 and <= 1000
                && Values.Skip(7).All(x => x is >= 100 and <= 10000),
            CardBudget => Values is [>= 100 and <= 5000, >= 100 and <= 5000, >= 1 and <= 100, >= 100 and <= 250]
                && Values[0] <= Values[1],
            EffectPrice => Values is [>= 1 and <= 500],
            OstySupport or SlySupport or DerivativeSupply or StarterStars => Values is [>= 1 and <= 12],
            StarterResources => Values is [>= 0 and <= 12, >= 0 and <= 5],
            CoverageThreshold => Values is [>= 1 and <= 30, >= 1 and <= 30, >= 1 and <= 3000, >= 1 and <= 3000],
            PoolAttempts => Values is [>= 1 and <= 8],
            RepairPasses => Values is [>= 1 and <= 8, >= 1 and <= 8],
            NumericRoll => Values.Length == 5 && NumericDistribution.From(this).Valid,
            StartingCoverage => Values.Length == 2 && Values.All(v => v >= 0) && Values.Sum(v => (long)v) <= 10,
            XQuota => Values.Length == 4 && Values.All(v => v is >= 0 and <= 12)
                && Values[1] <= Values[2] && Values[3] <= Values[2],
            NativeCount or SharedCount => Values.Length == (Kind == NativeCount ? 2 : 5)
                && Values.All(v => v is >= 1 and <= 100),
            DebtBonus => Values is [>= 0 and <= 100, >= 0 and <= 100, >= 0 and <= 100, >= 1 and <= 8],
            ConditionBonus or SkillBonus => Values is [>= 1 and <= 4, >= 1 and <= 8],
            RarityCount or CostCount or NonPowerCount or PowerCount =>
                Values.Length == 5 && Values.All(v => v is >= 1 and <= 500),
            DenseReroll => Values is [>= 1 and <= 16, >= 0 and <= 100],
            AggressiveFloor => Values is [>= 0 and <= 100],
            UltimateBonus => Values is [>= 0 and <= 100, >= 0 and <= 100, >= 1 and <= 8],
            AdaptiveCount => Values is [>= 1 and <= 100, >= 1 and <= 8, >= 1 and <= 8] && Values[1] <= Values[2],
            PlannedRange => Values is [>= 1 and <= 8, >= 1 and <= 8] && Values[0] <= Values[1],
            FamilyWeight => Values is [>= 1 and <= 100],
            VariantWeight => Values.Length == 3 && Values.All(v => v is >= 1 and <= 100),
            _ => Values is [>= 1 and <= 16]
        });
}

internal sealed record ComponentValue(string Slot, int? Base = null, int? Minimum = null, int? Maximum = null)
{
    internal bool Valid => !string.IsNullOrWhiteSpace(Slot) && Slot.Length <= 128
        && Base is not (< 1 or > 999) && Minimum is not (< 1 or > 999) && Maximum is not (< 1 or > 999)
        && !(Minimum > Maximum);
}

// Id is the component library's stable semantic ID. Missing packages or slots are not format errors.
internal sealed record ComponentOverride(string Id, ComponentValue[] Values, int Weight = 100,
    bool Enabled = true, bool Available = true, int? Valuation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OriginalChance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PerCard = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PerPool = null)
{
    internal bool Valid => !string.IsNullOrWhiteSpace(Id) && Id.Length <= 512 && Valuation is not (< 1 or > 500)
        && OriginalChance is not (< 0 or > 100) && PerCard is not (< 1 or > 20)
        && PerPool is not (< 1 or > 100) && Weight is >= 1 and <= 1000
        && Values is { Length: <= 64 } && Values.All(v => v is { Valid: true })
        && Values.DistinctBy(v => v.Slot).Count() == Values.Length;
}

// Compiled once per pool. Exact pool settings override global settings on the same axis.
// No game state, counters or changes to the source records are shared across rolls.
internal sealed partial class GenerationPolicies
{
    internal static readonly GenerationPolicies Default = new(GenerationRuleSet.Original.Policies!, [], null);
    private readonly Dictionary<(PolicyKind, GeneratedRarity?, int?), int[]> _values = new();
    private readonly Dictionary<GenerationEffect, int> _limits = new();
    private readonly Dictionary<GenerationEffect, int> _prices = new();
    private readonly HashSet<GenerationEffect> _exhaust = new();
    private readonly HashSet<GenerationEffect> _restrictedExhaust = new();
    private readonly Dictionary<string, ComponentOverride> _components;
    private readonly int _fieldLimit, _singletonLimit, _xLimit;
    internal int PoolMaximum { get; }
    internal NumericDistribution? Numeric { get; }

    internal GenerationPolicies(GenerationPolicy[] rules, ComponentOverride[] components, PoolTarget? pool)
    {
        var selected = rules.Where(p => p.Enabled && (p.Pool is null || p.Pool == pool)).ToArray();
        var local = selected.Where(p => p.Pool.HasValue).Select(p => (p with { Pool = null }).Identity).ToHashSet();
        foreach (var rule in selected.Where(p => p.Pool.HasValue || !local.Contains(p.Identity)))
        {
            if (rule.Kind == Parameter)
            {
                var key = rule.Key!;
                _parameters[key] = rule.Waive ? GenerationParameters.Specs[key].Inactive : rule.Values;
                continue;
            }
            if (rule.Waive) continue;
            if (rule.Kind > Parameter)
            {
                _custom.Add(rule);
                continue;
            }
            if (rule.Kind == ForceExhaust)
            {
                var effect = rule.Effect!.Value;
                if (effect is GenerationEffect.Heal or GenerationEffect.GainMaxHp or GenerationEffect.Gold
                    or GenerationEffect.Potion or GenerationEffect.Reward or GenerationEffect.PermanentGrowth
                    or GenerationEffect.OtherRestricted)
                    _restrictedExhaust.Add(effect);
                else _exhaust.Add(effect);
            }
            else if (rule.Kind == EffectPrice) _prices[rule.Effect!.Value] = rule.Values[0];
            else if (rule.Kind == NumericRoll) Numeric = NumericDistribution.From(rule);
            else if (rule.Kind == EffectLimit) _limits[rule.Effect!.Value] = rule.Values[0];
            else _values[(rule.Kind, rule.Rarity, rule.Cost)] = rule.Values;
        }
        foreach (var effect in _prices.Where(p => p.Value == 100).Select(p => p.Key).ToArray())
            _prices.Remove(effect);
        _fieldLimit = Get(FieldLimit)?[0] ?? int.MaxValue;
        _singletonLimit = Get(SingletonLimit)?[0] ?? int.MaxValue;
        _xLimit = Get(XLimit)?[0] ?? int.MaxValue;
        PoolMaximum = Get(PoolLimit)?[0] ?? int.MaxValue;
        _components = components.Where(c => c.Enabled).ToDictionary(c => c.Id, StringComparer.Ordinal);
    }

    internal int[]? Get(PolicyKind kind, GeneratedRarity? rarity = null, int? cost = null) =>
        _values.GetValueOrDefault((kind, rarity, cost));

    // Synchronous valuation calls are deeply nested across fitting, upgrades and repair.
    // Always restore the previous pool, including on a rejected card or a nested generation.
    [ThreadStatic] private static GenerationPolicies? _current;
    internal static GenerationPolicies Current => _current ?? Default;
    internal readonly struct Scope : IDisposable
    {
        private readonly GenerationPolicies? _previous;
        internal Scope(GenerationPolicies policies) { _previous = _current; _current = policies; }
        public void Dispose() => _current = _previous;
    }

    internal int SupportGap(PolicyKind kind, int consumers, int producers) =>
        Get(kind) is { } ratio ? consumers - producers * ratio[0] : 0;

    internal int[] Thresholds => Get(CoverageThreshold) ?? Default.Get(CoverageThreshold)!;
    internal int ResourceLimit => Get(StarterResources)?[0] ?? int.MaxValue;
    internal int[] Budget(GeneratedRarity rarity) =>
        Get(CardBudget, rarity) ?? Default.Get(CardBudget, rarity) ?? Default.Get(CardBudget, GeneratedRarity.Common)!;

    internal double PriceFactor(GeneratorOperation operation)
    {
        if (Find(operation.LocalizationId)?.Valuation is { } percent) return percent / 100d;
        if (_prices.Count == 0) return 1d;
        var factor = 1d;
        foreach (var (group, scale) in _prices)
            if (EffectExclusion.Matches(group, operation)) factor *= scale / 100d;
        return Math.Clamp(factor, 0.01d, 5d);
    }

    internal double PriceFactor(ComponentAtom atom) =>
        Find(atom.SemanticId)?.Valuation is { } percent ? percent / 100d :
            _prices.Count == 0 ? 1d : PriceFactor(GenerationExclusions.Probe(atom));

    internal bool ForcesExhaust(IReadOnlyList<GeneratorOperation> operations)
    {
        if (_restrictedExhaust.Count > 0)
            foreach (var op in operations)
                if (EffectExclusion.RestrictedGroup(op) is { } group && _restrictedExhaust.Contains(group)) return true;
        foreach (var effect in _exhaust)
            foreach (var op in operations)
                if (EffectExclusion.Matches(effect, op)) return true;
        return false;
    }

    // A card instance cannot move to two different destinations after resolving.
    private int Limit(string key) => key == "self:destination" ? 1 : _singletonLimit;

    internal bool BlocksSingleton(IReadOnlyList<GeneratorOperation> previous, ComponentAtom atom)
    {
        if (_singletonLimit == 1) return WouldDuplicateCardUniqueEffect(previous, atom);
        return CardUniqueEffectKey(atom) is { } key && previous.Count(o => CardUniqueEffectKey(o) == key) >= Limit(key);
    }

    internal bool BlocksRepeat(IReadOnlyList<GeneratorOperation> previous, ComponentAtom atom)
    {
        if (Find(atom.SemanticId)?.PerCard is int max && previous.Count(o => o.LocalizationId == atom.SemanticId) >= max) return true;
        if (FieldOccurrenceCount(previous, atom) >= _fieldLimit) return true;
        if (XRequirement(atom) != XResourceRequirement.None && previous.Count(o =>
                XRequirement(o) != XResourceRequirement.None && HasSameXEffectKind(o, atom)) >= _xLimit) return true;
        foreach (var (effect, limit) in _limits)
            if (EffectExclusion.Matches(effect, GenerationExclusions.Probe(atom))
                && previous.Count(o => EffectExclusion.Matches(effect, o)) >= limit) return true;
        return false;
    }

    internal bool AllowsRepeats(IReadOnlyList<GeneratorOperation> ops)
    {
        if (_components.Count > 0 && ops.Any(op => Find(op.LocalizationId)?.PerCard is int max
            && ops.Count(other => other.LocalizationId == op.LocalizationId) > max)) return false;
        if (_fieldLimit == 2 ? !HasAtMostTwoOfEachField(ops)
                : ops.GroupBy(FieldKey).Any(g => g.Count() > _fieldLimit)) return false;
        if (_singletonLimit == 1 ? !HasNoDuplicateCardUniqueEffects(ops)
                : ops.GroupBy(CardUniqueEffectKey).Any(g => g.Key is { } key && g.Count() > Limit(key))) return false;
        if (_xLimit == 1 ? !HasNoDuplicateXEffectKinds(ops)
                : ops.Where(o => XRequirement(o) != XResourceRequirement.None)
                    .GroupBy(XEffectKindKey).Any(g => g.Count() > _xLimit)) return false;
        foreach (var (effect, limit) in _limits)
            if (ops.Count(o => EffectExclusion.Matches(effect, o)) > limit) return false;
        return true;
    }

    internal int CountWeight(PolicyKind kind, int rank, GeneratedRarity? rarity = null, int? cost = null) =>
        Get(kind, rarity, cost)?[rank] ?? 100;

    internal bool AllowsLines(GeneratedCard card) => Get(LineLimit, card.Rarity) is not { } v
        || CardDescriptionRenderer.Render(card.Operations).Count(c => c == '\n') < v[0];

    internal bool Reroll(Random random, GeneratedRarity rarity, int lines) =>
        Get(DenseReroll, rarity) is { } v && lines >= v[0] && random.Next(100) < v[1];

    internal int Bonus(Random random, int count, bool ultimate)
    {
        if (!ultimate || Get(UltimateBonus) is not { } v) return count;
        if (random.Next(100) < v[0]) count++;
        if (random.Next(100) < v[1]) count++;
        return Math.Min(v[2], count);
    }

    private ComponentOverride? Find(string? id) => id is null ? null : _components.GetValueOrDefault(id);
    internal int? KeepChance(ComponentAtom atom) => Find(atom.SemanticId)?.OriginalChance;

    internal string? SourceId(string? id) => id is not null && Find(id) is not null && ComponentLocalizationApi.TryGet(id, out _) ? id : null;

    internal bool AtCapacity(string? id, Dictionary<string, int> counts) =>
        Find(id)?.PerPool is int max && counts.GetValueOrDefault("component:" + id) >= max;

    internal bool ReserveSources(IEnumerable<GeneratorOperation> operations, Dictionary<string, int> counts, bool commit)
    {
        if (_components.Count == 0) return true;
        foreach (var id in operations.Select(op => op.LocalizationId).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (Find(id)?.PerPool is not int maximum) continue;
            var key = "component:" + id;
            var used = counts.GetValueOrDefault(key);
            if (used >= maximum) return false;
            if (commit) counts[key] = used + 1;
        }
        return true;
    }

    internal int FallbackValue(string id, string slot, int original)
    {
        if (!Available(id)) throw new InvalidOperationException($"Preset disabled fallback {id}.");
        var field = Find(id)?.Values.FirstOrDefault(v => v.Slot == slot);
        return Math.Clamp(field?.Base ?? original, field?.Minimum ?? 1, field?.Maximum ?? 999);
    }

    internal bool Available(ComponentAtom atom) => Available(atom.SemanticId);
    internal bool Available(string? id) => Find(id)?.Available != false;
    internal int Weight(ComponentAtom atom) => Find(atom.SemanticId)?.Weight ?? 100;
    internal int FamilyWeightPercent(IEnumerable<ComponentAtom> family) =>
        _components.Count == 0 ? 100 : (int)Math.Round(family.Average(Weight));

    internal ComponentAtom Prepare(ComponentAtom atom) => Adjust(atom, true);
    internal ComponentAtom BoundSample(ComponentAtom atom) => Adjust(atom, false);

    private ComponentAtom Adjust(ComponentAtom atom, bool beforeSampling)
    {
        if (Find(atom.SemanticId) is not { Values.Length: > 0 } settings) return atom;
        foreach (var value in settings.Values)
        {
            var slot = OperationRuntimeSpecCompiler.ExplicitFixedValueSlots(atom)
                .FirstOrDefault(s => s.Id == value.Slot);
            if (slot is null) continue;
            var current = slot.BaseValue + slot.Offset;
            var next = beforeSampling ? value.Base ?? current :
                Math.Clamp(current, value.Minimum ?? int.MinValue, value.Maximum ?? int.MaxValue);
            if (next != current) atom = ComponentAssemblyGenerator.ReplaceAtomFixedValue(atom, value.Slot, next);
        }
        return atom;
    }
}
