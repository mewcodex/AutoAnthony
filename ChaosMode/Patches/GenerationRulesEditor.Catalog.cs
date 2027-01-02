using ChaosCardGenerator;
using Godot;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor
{
    private enum TaskPage { Presets, Sources, Components, Rules, Gameplay, Advanced }

    private sealed record Entry(TaskPage Page, Section? Group, string Id, string Name, string Scope,
        string Summary, Action Edit, string State = "", string Default = "", string Keywords = "",
        GenerationEffect? First = null, GenerationEffect? Second = null, string? Picture = null, Art? Card = null,
        string? Role = null, LibraryItem? Component = null, bool Edited = false);

    private string PageName(TaskPage page) => page switch
    {
        TaskPage.Presets => T("预设管理", "Presets"),
        TaskPage.Sources => T("卡池", "Card pools"),
        TaskPage.Components => T("组件", "Components"),
        TaskPage.Rules => T("生成规则", "Rules"),
        TaskPage.Gameplay => T("玩法", "Gameplay"),
        _ => T("高级参数", "Advanced")
    };

    private string Category(Entry e) => e.Group is { } section ? Heading(section) : PageName(e.Page);
    private string Inherit => T("沿用全局", "Inherits global");
    private string DefaultLabel => T("默认", "Default");
    private string Changed => T("已修改", "Modified");
    private string Off => T("已停用", "Disabled");
    private static bool IsDefault(GenerationPolicy p, GenerationPolicy? original) =>
        original is not null && p with { Values = original.Values } == original && p.Values.SequenceEqual(original.Values);

    private string RuleState(bool enabled, bool waive, bool inherited, bool custom, bool same) =>
        !enabled ? inherited ? Off + " · " + Inherit : Off :
        waive ? T("本池豁免", "Exempt") : custom ? T("自定义", "Custom") : same ? DefaultLabel : Changed;

    private string Scope(PoolTarget? target, IEnumerable<PoolTarget?> exceptions)
    {
        if (target is not null) return Pool(target);
        var names = string.Join(T("、", ", "), exceptions.Distinct().Select(Pool));
        return names.Length == 0 ? Pool(null) : T($"全部卡池（{names}除外）", $"All except {names}");
    }

    private IEnumerable<Entry> Rules(GenerationPreset preset)
    {
        foreach (var (r, i) in preset.Rules.Select((r, i) => (r, i)))
        {
            var original = GenerationRuleSet.OriginalOf(r);
            var same = r == original;
            var others = preset.Rules.Where(o => o.Enabled && o.SamePair(r));
            var scope = Scope(r.Pool, others.Where(o => o.Waive).Select(o => o.Pool));
            var state = RuleState(r.Enabled, r.Waive, r.Pool.HasValue && others.Any(o => !o.Pool.HasValue),
                original is null, same);
            yield return new(TaskPage.Rules, Section.Exclusions, "EditRule" + i,
                Title(r.Left) + " · " + Title(r.Right), scope, Describe(r, false), () => Edit(i, r), state,
                same || original is null ? "" : Describe(original), RelationName(r.Relation), r.Left, r.Right,
                Role: r.Pool?.ProfileId ?? GlobalScope, Edited: !same);
        }
        var policies = preset.Policies!;
        var byIdentity = policies.Where(p => p.Enabled).ToLookup(p => (p with { Pool = null }).Identity);
        foreach (var (p, i) in policies.Select((p, i) => (p, i)))
        {
            var group = SectionOf(p);
            var page = group >= Section.Shell ? TaskPage.Advanced : TaskPage.Rules;
            var original = OriginalPolicy(p);
            var same = IsDefault(p, original);
            var groupRules = byIdentity[(p with { Pool = null }).Identity];
            var global = groupRules.FirstOrDefault(o => o.Pool is null);
            var scope = Scope(p.Pool, groupRules.Where(o => o.Pool.HasValue).Select(o => o.Pool));
            if (p.Rarity is { } rarity) scope += " · " + Rarity(rarity);
            if (p.Cost is { } cost) scope += " · " + Budget(cost) + T(" 费", " cost");
            if (p.Type is { } type) scope += " · " + CardType(type);
            var state = RuleState(p.Enabled, p.Waive, p.Pool.HasValue && global is not null, original is null, same);
            var baseline = p.Pool.HasValue && global is not null ? global : original;
            var name = p.Effect is { } effect ? Title(effect) : PolicyTitle(p);
            if (p.Partner is { } partner) name += " · " + Title(partner);
            var description = Describe(p with { Waive = false }, false);
            if (p.Key is { } key)
            {
                var spec = GenerationParameters.Specs[key];
                var active = !p.Enabled && p.Pool.HasValue && global is not null ? global.Values
                    : !p.Enabled || p.Waive ? spec.Inactive : p.Values;
                var before = baseline?.Values ?? spec.Defaults;
                string Format(int value) => spec.Mode == "switch" ? OnOff(value != 0) : value.ToString();
                description = string.Join("\n", spec.Fields.Select((field, n) => Field(field) + "    " +
                    (before[n] != active[n] ? Format(before[n]) + " → " : "") + Format(active[n])));
            }
            else if (p.Waive && p.Enabled) description = T("该卡池不应用此规则。", "This rule does not apply in this pool.");
            else if (!p.Enabled && p.Pool.HasValue && global is not null) description = Describe(global, false);
            yield return new(page, group, "EditPolicy" + i, name, scope, description, () => EditPolicy(i, p), state,
                same || baseline is null || p.Key is not null || !p.Enabled && global is not null ? "" : Describe(baseline),
                PolicyTitle(p) + " " + string.Join(" ", p.Key is { } id ? GenerationParameters.Specs[id].Fields : FieldNames(p.Kind)), p.Effect, p.Partner,
                Role: p.Pool?.ProfileId ?? GlobalScope, Edited: !same);
        }
    }

    // Show possible source membership without sampling a seed or changing the run snapshot.
    private Dictionary<string, (string Label, string Keywords)> ComponentScopes(GenerationPreset effective)
    {
        var scopes = new Dictionary<string, List<(string Name, bool Random)>>();
        var catalogs = new Dictionary<string, HashSet<string>>();
        HashSet<string> Members(string id)
        {
            if (catalogs.TryGetValue(id, out var cached)) return cached;
            if (!ComponentApi.TryGetProfileRequest(id, false, out var profile)) return [];
            return catalogs[id] = Ids(ComponentApi.Resolve(profile).ComponentCatalog);
        }
        static HashSet<string> Ids(IComponentCatalog catalog) =>
            catalog.Atoms.Select(a => a.SemanticId).OfType<string>().ToHashSet();
        var targets = PoolSource.Targets().ToArray();
        foreach (var pool in targets)
        {
            var map = effective.Mapping(pool);
            var ids = map.Ids();
            var fixedIds = map.SampleOnly ? [] : ids;
            var certain = map.RandomCount == 0 ? Ids(effective.Profile(pool).ComponentCatalog)
                : fixedIds.SelectMany(Members).ToHashSet();
            var draw = map.SampleOnly && ids.Length > 0 ? ids : PoolSource.AvailableIds().Except(fixedIds);
            var candidates = map.RandomCount == 0 ? [] : draw.Where(id =>
                ComponentApi.TryGetProfileRequest(id, false, out _)).ToArray();
            var possible = candidates.SelectMany(Members).ToHashSet();
            if (map.RandomCount >= candidates.Length) certain.UnionWith(possible);
            if (certain.Count + possible.Count == 0) certain = Members(pool.ProfileId);
            foreach (var id in certain.Union(possible))
            {
                if (!scopes.TryGetValue(id, out var names)) scopes[id] = names = [];
                names.Add((Pool(pool), !certain.Contains(id)));
            }
        }
        return scopes.ToDictionary(pair => pair.Key, pair =>
        {
            var all = pair.Value.Count == targets.Length && pair.Value.All(p => !p.Random);
            var label = all ? Pool(null) : string.Join(T("、", ", "), pair.Value.Select(p =>
                p.Name + (p.Random ? T("（随机）", " (random)") : "")));
            var keywords = string.Join(" ", pair.Value.Select(p => p.Name + T("卡池", " pool")));
            return (label, keywords);
        });
    }

    private IEnumerable<Entry> Components(GenerationPreset preset, GenerationPreset effective)
    {
        var scopes = ComponentScopes(effective);
        var existing = preset.Components!;
        var indices = existing.Select((c, i) => (c.Id, i)).ToDictionary(x => x.Id, x => x.i);
        foreach (var id in Library.Keys.Union(indices.Keys))
        {
            var index = indices.GetValueOrDefault(id, -1);
            var c = index < 0 ? new ComponentOverride(id, []) : existing[index];
            var item = Library.GetValueOrDefault(id);
            var membership = scopes.GetValueOrDefault(id);
            var scope = item is null ? T("未加载 · 保留覆写", "Unavailable · kept")
                : membership.Label ?? T("未选用此来源", "Unused source");
            var state = index < 0 ? DefaultLabel : !c.Enabled ? Off : !c.Available ? T("排除", "Excluded") : Changed;
            var info = item is null ? Describe(c) : ComponentEffect(item, c);
            if (item is not null)
            {
                info += T("\n\n权重    ", "\n\nWeight    ") + (c.Weight == 100 ? "100%" : $"100% → {c.Weight}%");
                foreach (var v in item.Slots)
                {
                    var val = c.Values.FirstOrDefault(x => x.Slot == v.Id);
                    info += T("\n基础值    ", "\nBase    ") + v.Value + (val?.Base is { } b ? " → " + b : "");
                    if (val?.Minimum is not null || val?.Maximum is not null)
                        info += $"   ({val?.Minimum?.ToString() ?? "…"}–{val?.Maximum?.ToString() ?? "…"})";
                }
                if (c.Valuation is { } price) info += T($"\n估值    {price}%", $"\nValue    {price}%");
                if (c.PerCard is { } card) info += T($"\n每牌最多    {card} 次", $"\nPer card    {card}");
                if (c.PerPool is { } pool) info += T($"\n每池最多    {pool} 张", $"\nPer pool    {pool}");
                if (c.OriginalChance is { } keep) info += T($"\n保留原值    {keep}%", $"\nOriginal    {keep}%");
                if (c.Values.Any(v => item.Slots.All(s => s.Id != v.Slot)))
                    info += T("\n未匹配的参数已保留", "\nUnmatched values retained");
            }
            yield return new(TaskPage.Components, null, "Component" + id, item?.Origin ?? id,
                scope, info, () => EditComponent(index, c), state, Keywords: item is null ? id : $"{item.Search} {membership.Keywords}", Card: item?.Art,
                Role: item?.ProfileId, Component: item, Edited: index >= 0);
        }
    }

    private IEnumerable<Entry> Catalog()
    {
        var preset = _settings.Current(CurrentName);
        var effective = preset.Resolve(ChaosModSettings.Shortcuts);
        foreach (var row in Rules(preset)) yield return row;
        foreach (var row in Components(preset, effective)) yield return row;
        foreach (var target in PoolSource.Targets().Union(preset.Pools!.Select(p => p.Target)))
        {
            var mapping = preset.Mapping(target);
            var actual = effective.Mapping(target);
            var summary = SourceSummary(mapping);
            if (SourceSummary(actual) != summary) summary += T("\n快捷覆写后    ", "\nEffective    ") + SourceSummary(actual);
            yield return new(TaskPage.Sources, null, "Map" + target, Pool(target), T("组件来源", "Component sources"),
                summary, () => EditSource(preset, mapping), Picture: target.Native is null ? null : target.Native == GeneratedCharacter.Colorless
                    ? "card/energy_colorless" : "res://images/ui/top_panel/character_icon_" + target.ToString().ToLowerInvariant() + ".png");
        }
        var gameplay = Enum.GetValues<PlayOption>().Where(k => k != PlayOption.AnytimeCardEditing || ChaosSettingsToggle.IsCardTinkeringLoaded);
        yield return new(TaskPage.Gameplay, null, "Gameplay", T("玩法选项", "Play options"), CurrentName,
            string.Join("\n", gameplay.Select(k => OptionTitle(k) + "    " + OnOff(preset.Gameplay!.Get(k))
                + (ChaosModSettings.Shortcuts.ContainsKey(k) || preset.Gameplay.Get(k) != effective.Gameplay!.Get(k)
                    ? T("  →  实际 ", "  →  Effective ") + OnOff(effective.Gameplay!.Get(k)) : ""))), Gameplay);
        var style = preset.Style!;
        yield return new(TaskPage.Gameplay, null, "Parameters", T("生成方式", "Generation style"), CurrentName,
            T($"来源库牌型    {OnOff(style.SharedShell)}\n来源库命名    {OnOff(style.SharedNames)}\n跨职业费用    {OnOff(style.SharedCosts)}\n蓝星费用    {OnOff(style.SharedResources)}\n追加效果    {OnOff(style.ExtraEffects)}\n高费随机减费    {OnOff(style.Discounts.Length > 0)}\n可缩放收益    {style.StrengthPercent}%\n奥斯提权重    {style.OstyPercent}%",
              $"Source shells    {OnOff(style.SharedShell)}\nSource names    {OnOff(style.SharedNames)}\nShared cost    {OnOff(style.SharedCosts)}\nStar costs    {OnOff(style.SharedResources)}\nExtra effects    {OnOff(style.ExtraEffects)}\nDiscount    {OnOff(style.Discounts.Length > 0)}\nRewards    {style.StrengthPercent}%\nOsty    {style.OstyPercent}%"), Parameters);
    }
}
