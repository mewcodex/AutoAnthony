using System.Text.Json;
using System.Text.Json.Serialization;

using System.Runtime.CompilerServices;
using static ChaosCardGenerator.CardEffectRules;

namespace ChaosCardGenerator;

// Pool identity is independent of the balance archetype. Keep v1-v5 enum strings and seed keys.
[JsonConverter(typeof(PoolTargetConverter))]
internal readonly record struct PoolTarget
{
    internal GeneratedCharacter? Native { get; }
    internal string ProfileId { get; }
    internal bool Valid => ProfileId is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(ProfileId)
        && ProfileId.All(c => c is >= ' ' and <= '~') && ProfileId is not ("Self" or "All");

    private PoolTarget(string id, GeneratedCharacter? native) => (ProfileId, Native) = (id, native);
    public static implicit operator PoolTarget(GeneratedCharacter value) =>
        new(ComponentProfileRequest.BuiltInId(value), value);

    internal static PoolTarget FromId(string id)
    {
        foreach (var character in Enum.GetValues<GeneratedCharacter>())
            if (ComponentProfileRequest.BuiltInId(character) == id) return character;
        return new(id, null);
    }

    public override string ToString() => Native?.ToString() ?? ProfileId;
}

internal sealed class PoolTargetConverter : JsonConverter<PoolTarget>
{
    public override PoolTarget Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("Invalid pool target.");
        var name = reader.GetString()!;
        if (name.StartsWith("profile:", StringComparison.Ordinal))
        {
            var target = PoolTarget.FromId(name[8..]);
            if (target.Valid && target.Native is null) return target;
        }
        else if (Enum.TryParse<GeneratedCharacter>(name, true, out var native)
            && native.ToString().Equals(name, StringComparison.OrdinalIgnoreCase)) return native;
        throw new JsonException("Invalid pool target.");
    }

    public override void Write(Utf8JsonWriter writer, PoolTarget value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Native?.ToString() ?? "profile:" + value.ProfileId);
}

// Persist effect groups, never translated text, card names or executable predicates.
internal enum GenerationEffect
{
    FillHand, Draw, ImmediateDraw, NextTurnDraw, GainMaxHp, Heal, Vitality, CombatGrowth,
    PreventDraw, DrawTrigger, ExhaustAction, ReferencedUpgrade, EmptyDraw, NeedsDrawPile,
    EmptyHand, NeedsHand, ClearHand, ExistingHand, KillOsty, SummonOsty, Restricted,
    CopyToDiscard, CopySadness, ReturnSelf, TopSelf, Repeated, DoubleNext, TurnEnd,
    Energy, Stars, TurnLocal, SelfExhaust, Negative, TriggerOrPayoff, SevereDownside,
    Damage, Block, Gold, Potion, Reward, PermanentGrowth, OtherRestricted,
}

internal enum ExclusionRelation { SameCard, NonPower, SameResolution, Triggered, TriggerChain, LaterThisTurn, UntilRefill, ImmediatelyAfter }

// Internal scheduling preserves the original rejection point and seeded draw order.
// These hints belong only to the embedded preset, never to player imports.
internal enum Screening { Pair, Assembly, Shape, Projected, Owner, Linked, AvoidLink, Candidate }

// Only the preset declares which pairs are forbidden. Both editors and default API callers use it.
internal sealed record GenerationRuleSet(IReadOnlyList<EffectExclusion> Exclusions,
    IReadOnlyDictionary<string, Screening>? Screening = null, GenerationPolicy[]? Policies = null,
    GenerationStyle? Native = null, GenerationStyle? Ultimate = null)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal static readonly GenerationRuleSet Original = LoadOriginal();

    private static GenerationRuleSet LoadOriginal()
    {
        var assembly = typeof(GenerationRuleSet).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(name =>
            name.EndsWith("generation_rules_original.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("Missing original generation rules.");
        var original = JsonSerializer.Deserialize<GenerationRuleSet>(stream, Json);
        if (original?.Policies is { } policies)
            original = original with { Policies = [.. policies, .. GenerationParameters.Defaults()] };
        var ids = new HashSet<string>();
        if (original?.Exclusions is null || original.Native is not { Valid: true }
            || original.Ultimate is not { Valid: true }
            || original.Policies is null || original.Policies.Any(p => !p.Valid
                || string.IsNullOrWhiteSpace(p.OriginalId) || !ids.Add(p.OriginalId)) || original.Exclusions.Any(rule =>
                string.IsNullOrWhiteSpace(rule.OriginalId) || !ids.Add(rule.OriginalId))
            || original.Screening?.Keys.Any(key => !ids.Contains(key)) == true)
            throw new InvalidDataException("Original generation rules require unique IDs.");
        return original;
    }

    internal static EffectExclusion? OriginalOf(EffectExclusion rule) =>
        rule.OriginalId is null ? null : Original.Exclusions.FirstOrDefault(r => r.OriginalId == rule.OriginalId);

    internal static GenerationRuleSet WithChanges(EffectExclusion[] changes) =>
        new(Original.Exclusions.Select(rule => changes.FirstOrDefault(r => r.OriginalId == rule.OriginalId) ?? rule)
            .Concat(changes.Where(rule => rule.OriginalId is null)).ToArray());
}

internal sealed record EffectExclusion([property: JsonRequired] GenerationEffect Left,
    [property: JsonRequired] GenerationEffect Right,
    PoolTarget? Pool = null, bool Enabled = true, string? OriginalId = null,
    ExclusionRelation Relation = ExclusionRelation.SameCard,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Waive = false)
{
    internal static bool Matches(GenerationEffect effect, GeneratorOperation op) => effect switch
    {
        GenerationEffect.Damage => IsEnemyDamage(op),
        GenerationEffect.Block => op.Template == "N:B",
        GenerationEffect.Gold or GenerationEffect.Potion or GenerationEffect.Reward
            or GenerationEffect.PermanentGrowth or GenerationEffect.OtherRestricted =>
                RestrictedGroup(op) == effect,
        GenerationEffect.FillHand => op.Template == "CL:DrawToFullHand",
        GenerationEffect.Draw => IsCardDrawEffect(op),
        GenerationEffect.ImmediateDraw => IsImmediateDrawEffect(op),
        GenerationEffect.NextTurnDraw => op.Template == "N:NextTurnDraw",
        GenerationEffect.GainMaxHp => op.Template == "I:GainMaxHp",
        GenerationEffect.Heal => op.Template is "N:Heal" or "N_HEAL",
        GenerationEffect.Vitality => IsHealingOrMaxHp(op),
        GenerationEffect.CombatGrowth => IsCombatBaseDamageIncrease(op),
        GenerationEffect.PreventDraw => op.Template == "I:PreventDrawThisTurn",
        GenerationEffect.DrawTrigger => op.Template == "C:untilTurnEndCardDrawn",
        GenerationEffect.ExhaustAction => IsExhaustAction(OperationRuntimeSpecCompiler.GetOrCompile(op)),
        GenerationEffect.ReferencedUpgrade => IsReferencedUpgrade(OperationRuntimeSpecCompiler.GetOrCompile(op)),
        GenerationEffect.EmptyDraw => op.Template == "C:playableIfDrawPileEmpty",
        GenerationEffect.NeedsDrawPile => RequiresCardsFromEmptyZone(op, "draw"),
        GenerationEffect.EmptyHand => op.Template == "CL:IfHandEmpty",
        GenerationEffect.NeedsHand => RequiresCardsFromEmptyZone(op, "hand"),
        GenerationEffect.ClearHand => IsExhaustAllHand(op),
        GenerationEffect.ExistingHand => RequiresExistingHandCards(op),
        GenerationEffect.KillOsty => op.Template == "NCR:KillOsty",
        GenerationEffect.SummonOsty => op.Template is "NCR:Summon" or "NCR:SummonX",
        GenerationEffect.Restricted => IsRestrictedEffect(op),
        GenerationEffect.CopyToDiscard => IsCopyThisCardToDiscard(op),
        GenerationEffect.CopySadness => op.Template == "F:TransformSadnessToCopy",
        GenerationEffect.ReturnSelf => op.Template == "R:ReturnThisToHand",
        GenerationEffect.TopSelf => op.Template == "R:PutThisOnDraw",
        GenerationEffect.Repeated => IsRepeatedTriggerOrCondition(op),
        GenerationEffect.DoubleNext => op.Template == "I:DoubleAttackDamageNextTurn",
        GenerationEffect.TurnEnd => IsTurnEndTrigger(op),
        GenerationEffect.Energy => IsImmediateEnergyGainOperation(op),
        GenerationEffect.Stars => IsStarGainOperation(op),
        GenerationEffect.TurnLocal => IsTurnLocalEffect(op),
        GenerationEffect.SelfExhaust => IsSelfExhaustEventTrigger(op),
        GenerationEffect.Negative => IsNegativeEffect(op),
        GenerationEffect.TriggerOrPayoff => TriggerNeedsLinkedEffect(op) || op.Parameters.ContainsKey("triggerIndex"),
        GenerationEffect.SevereDownside => IsExtremeLifecycleDownside(op),
        _ => throw new ArgumentOutOfRangeException(nameof(effect))
    };

    internal static GenerationEffect? RestrictedGroup(GeneratorOperation op) => !IsRestrictedEffect(op) ? null :
        op.Template switch
        {
            "CL:GainGold" or "A:ProxyAtomic_Royalties" => GenerationEffect.Gold,
            "CL:ProxyAtomic_Alchemize" => GenerationEffect.Potion,
            "I:AddCardReward" => GenerationEffect.Reward,
            "D:IncreaseThisCardBlockRun" or "NCR:IncreaseThisCardDamageRun" => GenerationEffect.PermanentGrowth,
            "N:Heal" or "N_HEAL" => GenerationEffect.Heal,
            "I:GainMaxHp" => GenerationEffect.GainMaxHp,
            _ => GenerationEffect.OtherRestricted
        };

    internal bool IsSymmetric => Relation is ExclusionRelation.SameCard or ExclusionRelation.NonPower
        or ExclusionRelation.SameResolution;

    internal bool SamePair(EffectExclusion other) => Relation == other.Relation
        && (Left == other.Left && Right == other.Right || IsSymmetric && Left == other.Right && Right == other.Left);

    internal Screening Screen
    {
        get
        {
            if (GenerationRuleSet.OriginalOf(this) is { } original && original.Left == Left
                && original.Right == Right && original.Relation == Relation
                && GenerationRuleSet.Original.Screening?.TryGetValue(OriginalId!, out var screen) == true) return screen;
            return Relation switch
            {
                ExclusionRelation.SameCard => Screening.Pair,
                ExclusionRelation.Triggered or ExclusionRelation.TriggerChain => Screening.Owner,
                ExclusionRelation.NonPower => Screening.Shape,
                _ => Screening.Assembly
            };
        }
    }

    internal bool Conflicts(GeneratorOperation first, GeneratorOperation second) =>
        Matches(Left, first) && Matches(Right, second)
        || IsSymmetric && Matches(Right, first) && Matches(Left, second);

    internal bool Allows(IReadOnlyList<GeneratorOperation> ops)
    {
        if (ops.Count < 2) return true;
        if (Relation == ExclusionRelation.UntilRefill) return AllowsUntilRefill(ops);
        for (var i = 1; i < ops.Count; i++)
        {
            var effect = ops[i];
            if (IsSymmetric)
            {
                var left = Matches(Left, effect);
                var right = Matches(Right, effect);
                if (!left && !right) continue;
                for (var j = 0; j < i; j++)
                    if ((left && Matches(Right, ops[j]) || right && Matches(Left, ops[j]))
                        && (Relation != ExclusionRelation.SameResolution || ExecutionGroup(ops, i) == ExecutionGroup(ops, j)))
                        return false;
                continue;
            }
            if (!Matches(Right, effect)) continue;
            if (Relation == ExclusionRelation.ImmediatelyAfter)
            {
                if (Matches(Left, ops[i - 1])) return false;
                continue;
            }
            if (Relation == ExclusionRelation.LaterThisTurn)
            {
                for (var j = 0; j < i; j++)
                    if (Matches(Left, ops[j]) && !HasMultiTurnTriggerOwner(ops, i)) return false;
                continue;
            }
            var chain = Relation == ExclusionRelation.TriggerChain;
            var owner = effect.Parameters.GetValueOrDefault("triggerIndex", -1);
            if (chain && (IsDependencyPrefix(ops[i - 1]) || owner < 0 && ops[i - 1].Template == "CL:IfHandEmpty")
                && Matches(Left, ops[i - 1])) return false;
            var child = i;
            while (owner >= 0 && owner < child)
            {
                if (Matches(Left, ops[owner])) return false;
                if (!chain) break;
                child = owner;
                owner = ops[child].Parameters.GetValueOrDefault("triggerIndex", -1);
            }
        }
        return true;
    }

    private bool AllowsUntilRefill(IReadOnlyList<GeneratorOperation> ops)
    {
        if (!ops.Any(op => Matches(Left, op))) return true;
        var clearedGroups = new HashSet<int>();
        var immediate = false;
        for (var i = 0; i < ops.Count; i++)
        {
            var group = ResolutionGroup(ops, i);
            var later = HasMultiTurnTriggerOwner(ops, i);
            if ((clearedGroups.Contains(group) || immediate && !later) && Matches(Right, ops[i])) return false;
            if (ReplenishesHand(ops[i]))
            {
                clearedGroups.Remove(group);
                if (!later) immediate = false;
            }
            if (!Matches(Left, ops[i])) continue;
            clearedGroups.Add(group);
            if (!later) immediate = true;
        }
        return true;
    }
}

internal sealed class GenerationExclusions
{
    internal GenerationStyle? Style { get; private init; }
    internal GenerationPolicies Policies { get; private init; } = GenerationPolicies.Default;
    internal static readonly GenerationExclusions None = new([]) { Policies = new([], [], null) };

    private static EffectExclusion[] Effective(IEnumerable<EffectExclusion> rules, PoolTarget pool)
    {
        var selected = rules.Where(r => r.Enabled && (r.Pool is null || r.Pool == pool)).ToArray();
        var exceptions = selected.Where(r => r.Waive && r.Pool == pool).ToArray();
        return selected.Where(r => !r.Waive && (r.Pool.HasValue || !exceptions.Any(r.SamePair))).ToArray();
    }

    internal static GenerationExclusions ForPreset(IEnumerable<EffectExclusion> rules, GenerationPolicy[] policies,
        ComponentOverride[] components, PoolTarget pool,
        GenerationStyle? style = null) =>
        new(Effective(rules, pool))
        {
            Style = style,
            Policies = new(policies, components, pool)
        };
    internal static readonly GenerationExclusions Default = new(GenerationRuleSet.Original.Exclusions
        .Where(rule => rule.Enabled && rule.Pool is null).ToArray());
    private readonly EffectExclusion[] _assembly;
    private readonly EffectExclusion[] _shape;
    private readonly (EffectExclusion Rule, Screening Screen)[] _early;
    private readonly EffectExclusion[] _projected;
    private readonly EffectExclusion[] _avoidLink;
    private static readonly ConditionalWeakTable<ComponentAtom, GeneratorOperation> Probes = new();

    internal static GeneratorOperation Probe(ComponentAtom atom) => Probes.GetValue(atom, static a =>
        new GeneratorOperation(a.Template, a.Scope, string.Empty, new Dictionary<string, int>(),
            a.CardReference == CardReferenceRequirement.ThisCard ? "thisCard" : null,
            a.RequiresSingleTarget, RuntimeSpec: OperationRuntimeSpecCompiler.GetOrCompile(a)));

    private GenerationExclusions(EffectExclusion[] rules)
    {
        var plan = rules.Select(rule => (Rule: rule, rule.Screen)).ToArray();
        _assembly = plan.Where(p => p.Screen is not (Screening.Shape or Screening.Candidate))
            .Select(p => p.Rule).ToArray();
        _shape = plan.Where(p => p.Screen == Screening.Shape).Select(p => p.Rule).ToArray();
        _early = plan.Where(p => p.Screen is Screening.Pair or Screening.Owner or Screening.Linked
            or Screening.AvoidLink or Screening.Candidate).ToArray();
        _projected = plan.Where(p => p.Screen == Screening.Projected).Select(p => p.Rule).ToArray();
        _avoidLink = plan.Where(p => p.Screen == Screening.AvoidLink).Select(p => p.Rule).ToArray();
    }

    internal static GenerationExclusions ForPool(IEnumerable<EffectExclusion> rules, PoolTarget pool) =>
        new(Effective(rules, pool));

    internal static bool OriginalConflict(IReadOnlyList<GeneratorOperation> ops, ComponentAtom atom, string id) =>
        GenerationRuleSet.Original.Exclusions.Any(r => r.Enabled && r.OriginalId == id
            && ops.Any(op => r.Conflicts(op, Probe(atom))));

    internal static bool OriginalAllows(IReadOnlyList<GeneratorOperation> ops, params string[] ids) =>
        GenerationRuleSet.Original.Exclusions.All(r => !r.Enabled || !ids.Contains(r.OriginalId) || r.Allows(ops));

    internal bool Conflicts(IReadOnlyList<GeneratorOperation> previous, ComponentAtom candidate)
    {
        if (previous.Count == 0) return false;
        var probe = Probe(candidate);
        var last = previous[^1];
        var needsPayoff = TriggerNeedsLinkedEffect(last);
        foreach (var (rule, screen) in _early)
        {
            if (rule.Relation == ExclusionRelation.SameCard)
            {
                var left = EffectExclusion.Matches(rule.Left, probe);
                var right = EffectExclusion.Matches(rule.Right, probe);
                if (!left && !right) continue;
                for (var j = 0; j < previous.Count; j++)
                    if (left && EffectExclusion.Matches(rule.Right, previous[j])
                        || right && EffectExclusion.Matches(rule.Left, previous[j])) return true;
            }
            else if (screen == Screening.Candidate)
            {
                if (rule.Conflicts(last, probe)) return true;
            }
            else if (screen == Screening.Linked)
            {
                if (EffectExclusion.Matches(rule.Right, probe) && EffectBalanceModel.LinkedTrigger(previous) is { } trigger
                    && EffectExclusion.Matches(rule.Left, trigger))
                    return true;
            }
            else if ((needsPayoff
                    || rule.Relation == ExclusionRelation.TriggerChain && IsDependencyPrefix(last))
                && rule.Conflicts(last, probe)) return true;
        }
        return false;
    }

    internal bool AvoidLink(IReadOnlyList<GeneratorOperation> ops, ComponentAtom atom)
    {
        foreach (var rule in _avoidLink)
            if (EffectExclusion.Matches(rule.Right, Probe(atom))
                && EffectBalanceModel.LinkedTrigger(ops) is { } owner && EffectExclusion.Matches(rule.Left, owner))
                return true;
        return false;
    }

    internal bool NeedsProjection(IReadOnlyList<GeneratorOperation> ops, ComponentAtom atom)
    {
        foreach (var rule in _projected)
        {
            if (rule.IsSymmetric && EffectExclusion.Matches(rule.Left, Probe(atom))) return true;
            for (var i = 0; i < ops.Count; i++)
                if (EffectExclusion.Matches(rule.Left, ops[i])) return true;
        }
        return false;
    }

    internal bool AllowsProjection(IReadOnlyList<GeneratorOperation> ops) => _projected.All(r => r.Allows(ops));

    internal bool AllowsShape(IReadOnlyList<GeneratorOperation> ops, GeneratedCardType type) =>
        _shape.All(r => r.Relation == ExclusionRelation.NonPower && type == GeneratedCardType.Power || r.Allows(ops));

    internal bool Allows(IReadOnlyList<GeneratorOperation> ops)
    {
        foreach (var rule in _assembly)
            if (!rule.Allows(ops)) return false;
        return true;
    }
}
