using System.Text.Json;
using static ChaosCardGenerator.PolicyKind;

namespace ChaosCardGenerator;

// Definitions are author data. Player saves contain only the selected values, scope and identity.
internal sealed record ParameterSpec(string Group, string Title, string English, string[] Fields,
    int[] Defaults, int[] Min, int[] Max, int[]? Off = null, string? Mode = null)
{
    internal int[] Inactive => Off ?? Defaults;
    internal bool Valid(int[] values) => values.Length == Defaults.Length
        && values.Select((n, i) => n >= Min[i] && n <= Max[i]).All(b => b)
        && Mode switch
        {
            "strict" => values.Zip(values.Skip(1)).All(p => p.First < p.Second),
            "weights" => values.Any(n => n > 0),
            "ordered" => values.Zip(values.Skip(1)).All(p => p.First <= p.Second),
            "sum" => values.Sum() <= 100,
            "interval" => values[0] <= values[1],
            _ => true
        };
}

internal static class GenerationParameters
{
    internal static readonly IReadOnlyDictionary<string, ParameterSpec> Specs = Load();
    private static Dictionary<string, ParameterSpec> Load()
    {
        var assembly = typeof(GenerationParameters).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith(".generation_parameters.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        return JsonSerializer.Deserialize<Dictionary<string, ParameterSpec>>(stream)!;
    }

    internal static IEnumerable<GenerationPolicy> Defaults() => Specs.Select(pair =>
        new GenerationPolicy(Parameter, pair.Value.Defaults, OriginalId: "param." + pair.Key, Key: pair.Key));

    internal static int[] Row(string key) => GenerationPolicies.Current.ValuesFor(key);
    internal static int Param(string key, int column = 0) => Row(key)[column];
    internal static bool On(string key, int column = 0) => Param(key, column) != 0;
    internal static double Factor(string key, int column = 0) => Param(key, column) / 100d;
    internal static int WeightedIndex(Random random, string key)
    {
        var weights = Row(key);
        var roll = random.Next(weights.Sum());
        for (var i = 0; i < weights.Length; i++)
            if ((roll -= weights[i]) < 0) return i;
        throw new InvalidOperationException($"Invalid weights for {key}.");
    }

    internal static int Band(int roll, string key)
    {
        var cutoffs = Row(key);
        var index = 0;
        while (index < cutoffs.Length && roll >= cutoffs[index]) index++;
        return index;
    }

    internal static int ByRarity(string key, GeneratedRarity rarity) => Param(key, (int)rarity);
}

internal sealed partial class GenerationPolicies
{
    private readonly Dictionary<string, int[]> _parameters = new(StringComparer.Ordinal);
    private readonly List<GenerationPolicy> _custom = [];
    internal int[] ValuesFor(string key) => _parameters.TryGetValue(key, out var row) ? row :
        GenerationParameters.Specs[key].Inactive;
    internal bool HasCustom => _custom.Count != 0;
    internal IEnumerable<GenerationPolicy> Quotas => _custom.Where(p => p.Kind is PoolQuota or StarterQuota or SupplyRatio);

    internal bool Accepts(Random random, IReadOnlyList<GeneratorOperation> operations,
        GeneratedRarity rarity, GeneratedCardType type, int cost)
    {
        foreach (var rule in _custom)
            if (rule.Kind == Acceptance && rule.Applies(rarity, type, cost)
                && operations.Any(op => EffectExclusion.Matches(rule.Effect!.Value, op))
                && random.Next(100) >= rule.Values[0]) return false;
        return true;
    }

    internal long AdjustWeight(long weight, PolicyKind kind, IEnumerable<ComponentAtom> candidates, IReadOnlyList<GeneratorOperation> previous,
        GeneratedRarity rarity, GeneratedCardType type, int cost)
    {
        double percent = 100;
        foreach (var rule in _custom)
            if ((rule.Kind == kind || rule.Kind == (kind == FamilyBias ? FamilyPair : VariantPair)
                && previous.Any(op => EffectExclusion.Matches(rule.Partner!.Value, op))) && rule.Applies(rarity, type, cost)
                && candidates.Any(a => EffectExclusion.Matches(rule.Effect!.Value, GenerationExclusions.Probe(a))))
                percent *= rule.Values[0] / 100d;
        return percent == 100 ? weight : (long)Math.Max(1, weight * Math.Clamp(percent, 1, 500) / 100);
    }

    internal bool AllowsSequence(IReadOnlyList<GeneratorOperation> operations)
    {
        foreach (var rule in _custom)
        {
            if (rule.Kind is not (FirstEffect or AfterEffect or RequiresEffect)) continue;
            for (var i = 0; i < operations.Count; i++)
            {
                if (!EffectExclusion.Matches(rule.Effect!.Value, operations[i])) continue;
                if (rule.Kind == FirstEffect && i != 0) return false;
                if (rule.Kind == AfterEffect && (i == 0
                    || !EffectExclusion.Matches(rule.Partner!.Value, operations[i - 1]))) return false;
                if (rule.Kind == RequiresEffect && !operations.Where((_, j) => i != j)
                    .Any(op => EffectExclusion.Matches(rule.Partner!.Value, op))) return false;
            }
        }
        return true;
    }
}
