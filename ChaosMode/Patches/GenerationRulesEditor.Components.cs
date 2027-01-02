using ChaosCardGenerator;
using Godot;
using MegaCrit.Sts2.Core.Modding;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor
{
    private sealed record Art(string Name, string Path);
    private readonly Dictionary<GenerationEffect, Art[]> _art = new();

    private static IEnumerable<ComponentProfileRequest> Profiles() =>
        ChaosRunDefinitions.SupportedPools.Select(pool => new ComponentProfileRequest(pool, false))
            .Concat(ComponentApi.RegisteredProfiles).Distinct();

    private Art? Illustration(ComponentProfileRequest profile, IroncladCardRecipe? card)
    {
        if (card is null || profile.ProfileId != ComponentProfileRequest.BuiltInId(profile.Character)) return null;
        var path = $"res://images/atlases/card_atlas.sprites/{profile.Character.ToString().ToLowerInvariant()}/{card.Id.ToSnakeCase()}.tres";
        if (!ResourceLoader.Exists(path)) return null;
        var title = _zh ? card.ChineseTitle : card.EnglishTitle;
        return new(string.IsNullOrEmpty(title) ? card.Id.Capitalize() : title, path);
    }

    private enum ComponentKind { Action, Condition, Event, Modifier, PowerRule }

    private string KindTitle(ComponentKind kind) => kind switch
    {
        ComponentKind.Condition => T("条件", "Condition"),
        ComponentKind.Event => T("事件触发", "Event trigger"),
        ComponentKind.Modifier => T("修饰", "Modifier"),
        ComponentKind.PowerRule => T("能力规则", "Power rule"),
        _ => T("行为", "Action")
    };

    // A conditional trigger can be either a predicate or a timed event. A modifier can
    // also carry a trigger for its multiplier without becoming a standalone event.
    private static ComponentKind KindOf(GeneratorOperation operation, OperationRuntimeSpec spec) => operation.Scope switch
    {
        OperationScope.Modifier => ComponentKind.Modifier,
        OperationScope.AbilityRule => ComponentKind.PowerRule,
        _ when spec.Condition is not null => ComponentKind.Condition,
        _ when spec.Trigger is not null => ComponentKind.Event,
        OperationScope.ConditionalTrigger => ComponentKind.Condition,
        OperationScope.AbilityTrigger => ComponentKind.Event,
        _ => ComponentKind.Action
    };

    // Trigger and Modifier describe the component's role, not its payload. Respect
    // package effect categories and refine generic entries using existing semantic flags.
    private static ComponentCategory? EffectOf(ComponentCategory category, OperationRuntimeSpec spec)
    {
        if (category is not (ComponentCategory.Trigger or ComponentCategory.Modifier or ComponentCategory.Utility))
            return category;
        if (spec.Flags.Contains("damage_budget_effect") || spec.Flags.Contains("printed_damage_value"))
            return ComponentCategory.Damage;
        if (spec.Flags.Contains("immediate_block_gain")) return ComponentCategory.Defense;
        if (spec.Flags.Contains("orb_reference")) return ComponentCategory.Orb;
        if (spec.Flags.Contains("summon_reference")) return ComponentCategory.Summon;
        if (spec.Flags.Contains("max_hp_reference")) return ComponentCategory.Growth;
        if (spec.Flags.Contains("cost_wording") || spec.Flags.Contains("effect_family_stars")) return ComponentCategory.Resource;
        if (spec.Flags.Contains("effect_family_draw") || spec.Flags.Contains(ComponentSemanticFlags.SelfCardMovement))
            return ComponentCategory.CardManipulation;
        if (spec.Flags.Contains("apply_status_reference")) return ComponentCategory.Status;
        return category == ComponentCategory.Utility ? category : null;
    }

    private (string Name, string Keywords) Provider(ComponentProfileRequest profile)
    {
        var prefix = profile.ProfileId.Split(':')[0];
        var mods = ModManager.GetLoadedMods();
        var manifest = mods.FirstOrDefault(m => string.Equals(m.manifest?.id, prefix, StringComparison.OrdinalIgnoreCase))?.manifest;
        if (manifest is null)
        {
            var host = ExternalComponentCharacterApi.RegisteredRuntimeHosts.FirstOrDefault(h => h.ProfileId == profile.ProfileId);
            if (host is not null)
                manifest = mods.FirstOrDefault(m => m.assemblies.Contains(host.CardTypeForSlot.Method.Module.Assembly))?.manifest;
        }
        if (manifest is null) return (T($"未标明（{prefix}）", $"Unspecified ({prefix})"), prefix);
        var name = manifest.id == "AutoAnthony" ? T("东尼算法", "Auto-Anthonyology") : manifest.name;
        return (string.IsNullOrWhiteSpace(name) ? manifest.id ?? prefix : name, $"{manifest.id} {manifest.name}");
    }

    private sealed record LibraryItem(string Origin, string Effect, GeneratorOperation Operation, Art? Art,
        string Search, CardTinkeringEditableValue[] Slots, string ProfileId, int RoleOrder, ComponentKind Kind,
        ComponentCategory? Category, string Mod, string[] Cards)
    {
        internal string Caption => Origin + " · " + Effect;
    }

    private string Classification(LibraryItem item) => KindTitle(item.Kind) +
        (item.Category is { } effect ? "   ·   " + CategoryTitle(effect) : "");

    private string ComponentSubtitle(Entry entry, LibraryItem item)
    {
        var parts = new List<string>();
        if (_global && _category is null) parts.Add(PageName(TaskPage.Components));
        parts.Add(_role is not null && item.Cards.Length > 0 ? item.Cards[0] : entry.Name);
        if (_kind is null) parts.Add(KindTitle(item.Kind));
        if (_effectType is null && item.Category is { } category) parts.Add(CategoryTitle(category));
        return string.Join("   ·   ", parts.Distinct());
    }

    private void ComponentSources(LibraryItem item, string scope)
    {
        var sources = Caption(T($"适用卡池    {scope}\n来源 Mod    {item.Mod}",
            $"Card pools    {scope}\nSource mod    {item.Mod}"), 22, Ash);
        sources.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        sources.AddThemeConstantOverride("line_spacing", 6);
        _content.AddChild(sources);
        var count = item.Cards.Length;
        var cards = count == 0 ? T("未标明", "Unspecified") : string.Join(T("、", ", "), item.Cards);
        var label = Caption(cards, 22, Ash);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        if (count > 4)
            Fold(_content, label, T($"来源卡牌（{count} 张）", $"Source cards ({count})"),
                _term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(word => Contains(cards, word)));
        else
        {
            label.Text = T("来源卡牌    ", "Source cards    ") + cards;
            _content.AddChild(label);
        }
    }

    private string RenderEffect(GeneratorOperation operation) => (_zh ? CardDescriptionRenderer.Render([operation])
        : EnglishCardDescriptionRenderer.Render([operation])).Replace('\n', ' ');

    private string ComponentEffect(LibraryItem item, ComponentOverride overrides)
    {
        if (!overrides.Enabled || overrides.Values.Length == 0) return item.Effect;
        var preview = item.Operation;
        foreach (var slot in item.Slots)
            if (overrides.Values.FirstOrDefault(v => v.Slot == slot.Id)?.Base is { } value &&
                CardTinkeringApi.TrySetEditableValue(preview, slot.Id, value, out var updated))
                preview = updated;
        return RenderEffect(preview);
    }

    private Dictionary<string, LibraryItem>? _library;
    private Dictionary<string, LibraryItem> Library => _library ??= BuildLibrary();

    private Dictionary<string, LibraryItem> BuildLibrary()
    {
        var entries = new Dictionary<string, LibraryItem>(StringComparer.Ordinal);
        var profiles = Profiles().ToArray();
        var roles = profiles.Select(p => p.ProfileId).Distinct().ToList();
        foreach (var profile in profiles)
        {
            var role = SourceName(profile.ProfileId);
            var provider = Provider(profile);
            var catalog = ComponentApi.Resolve(profile).ComponentCatalog;
            // The generator keeps one prototype per structural field. Search by every original
            // card containing that field, even if the prototype carries another card's semantic ID.
            var sources = catalog.Recipes.SelectMany(r => r.Atoms.Select(a => (a.SchemaKey, Recipe: r)))
                .ToLookup(pair => pair.SchemaKey, pair => pair.Recipe);
            var keys = catalog.Atoms.Where(a => a.SemanticId is not null).DistinctBy(a => a.SemanticId)
                .ToDictionary(a => a.SemanticId!, a => a.SchemaKey, StringComparer.Ordinal);
            foreach (var item in CardTinkeringApi.GetComponentPrototypes(profile))
            {
                if (!keys.TryGetValue(item.Id, out var key) || entries.ContainsKey(item.Id)) continue;
                var originals = sources[key].DistinctBy(r => r.Id)
                    .OrderByDescending(r => r.Atoms.Any(a => a.SemanticId == item.Id)).ToArray();
                var source = originals.FirstOrDefault();
                var aliases = string.Join(" ", originals.Select(r => $"{r.ChineseTitle} {r.EnglishTitle} {r.Id}"));
                string CardTitle(IroncladCardRecipe r)
                {
                    var title = _zh ? r.ChineseTitle : r.EnglishTitle;
                    return string.IsNullOrWhiteSpace(title) ? r.Id.Capitalize() : title;
                }
                var cards = originals.Select(CardTitle).Distinct().ToArray();
                var effect = RenderEffect(item.Operation);
                var spec = OperationRuntimeSpecCompiler.GetOrCompile(item.Operation);
                var kind = KindOf(item.Operation, spec);
                var category = EffectOf(item.Category, spec);
                var caption = role + " · " + (source is null ? KindTitle(kind) : CardTitle(source));
                var slots = CardTinkeringApi.GetEditableValues(item.Operation).Where(v => !v.IsXOffset).ToArray();
                var search = $"{role} {profile.ProfileId} {provider.Name} {provider.Keywords} {effect} {aliases} {item.Id} {KindTitle(kind)}" +
                    (category is { } type ? " " + CategoryTitle(type) : "");
                entries.Add(item.Id, new(caption, effect, item.Operation, Illustration(profile, source),
                    search, slots, profile.ProfileId, roles.IndexOf(profile.ProfileId), kind, category, provider.Name, cards));
            }
        }
        return entries;
    }

    private string Describe(ComponentOverride c)
    {
        var item = Library.GetValueOrDefault(c.Id);
        var title = item?.Caption ?? T($"未加载 · 跳过应用 · {c.Id}", $"Unavailable · skipped · {c.Id}");
        var summary = c.Available ? T($"权重 {c.Weight}%", $"Weight {c.Weight}%") : T("不参与生成", "Excluded");
        if (c.PerCard is int card) summary += T($" · 每牌至多 {card} 次", $" · Per card {card}");
        if (c.PerPool is int pool) summary += T($" · 每池至多 {pool} 张", $" · Per pool {pool}");
        if (c.OriginalChance is int keep) summary += T($" · 保留原值 {keep}%", $" · Original {keep}%");
        if (c.Valuation is { } price) summary += T($" · 估值 {price}%", $" · Value {price}%");
        foreach (var v in c.Values)
        {
            if (item is null || !item.Slots.Any(s => s.Id == v.Slot))
                summary += T($" · 未匹配 {v.Slot}", $" · Missing {v.Slot}");
            if (v.Base is { } b) summary += T($" · 基础值 {b}", $" · Base {b}");
            if (v.Minimum is not null || v.Maximum is not null)
                summary += $" · {v.Minimum?.ToString() ?? "…"}–{v.Maximum?.ToString() ?? "…"}";
        }
        return title + " · " + summary;
    }

    private void EditComponent(int index, ComponentOverride c)
    {
        BeginDetail();
        var slot = _settings.Current(CurrentName);
        var item = Library.GetValueOrDefault(c.Id);
        var title = Paragraph();
        title.Text = item is null ? Describe(c) : ComponentEffect(item, c);
        _content.AddChild(title);
        var bar = new HBoxContainer();
        _content.AddChild(bar);
        var enabled = new CheckButton { Name = "Enabled", Text = T("启用覆写", "Use override"), ButtonPressed = c.Enabled };
        bar.AddChild(enabled);
        var available = new CheckButton { Name = "Available", Text = T("参与生成", "In pool"), ButtonPressed = c.Available };
        bar.AddChild(available);
        var weightRow = new HBoxContainer();
        _content.AddChild(weightRow);
        var weight = Number(weightRow, "Weight", T("权重 %（原 100）", "Weight % (base 100)"), c.Weight);
        var more = new VBoxContainer();
        var priceRow = new HBoxContainer();
        more.AddChild(priceRow);
        var keep = Number(priceRow, "KeepChance", T("保留原值 %", "Keep original %"), c.OriginalChance);
        var limits = new HBoxContainer();
        more.AddChild(limits);
        var perCard = Number(limits, "PerCard", T("每牌最多次数", "Max per card"), c.PerCard);
        var perPool = Number(limits, "PerPool", T("每池最多张数", "Max cards per pool"), c.PerPool);
        var ranges = Paragraph();
        ranges.Text = T("原值保留 0–100%，每牌 1–20 次，每池 1–100 张。留空沿用默认值。",
            "Keep 0–100%, 1–20 per card, 1–100 per pool. Blank for defaults.");
        more.AddChild(ranges);
        var valuation = Number(priceRow, "Valuation", T("估值 %", "Value %"), c.Valuation);
        var hint = Paragraph();
        hint.Text = T("估值 1–500%，留空跟随效果类别。权重 1–1000%，基础值及上下限 1–999。",
            "Value 1–500%, blank follows effect pricing. Weight 1–1000%, base and limits 1–999.");
        more.AddChild(hint);
        var inputs = new List<(string Id, LineEdit Base, LineEdit Min, LineEdit Max)>();
        foreach (var value in item?.Slots ?? [])
        {
            var row = new HBoxContainer();
            _content.AddChild(row);
            var old = c.Values.FirstOrDefault(v => v.Slot == value.Id);
            var i = inputs.Count;
            var label = item!.Slots.Length == 1 ? T("基础值", "Base") : T($"第 {i + 1} 项", $"#{i + 1}");
            var original = Number(row, "Base" + i, label + T($"（原 {value.Value}）", $" ({value.Value})"), old?.Base);
            var bounds = new HBoxContainer();
            _content.AddChild(bounds);
            inputs.Add((value.Id, original, Number(bounds, "Min" + i, T("最低", "Min"), old?.Minimum),
                Number(bounds, "Max" + i, T("最高", "Max"), old?.Maximum)));
        }
        Fold(_content, more, T("估值与出现限制", "Valuation and limits"),
            c.OriginalChance.HasValue || c.Valuation.HasValue || c.PerCard.HasValue || c.PerPool.HasValue);
        if (c.Values.Any(v => inputs.All(input => input.Id != v.Slot)))
        {
            var warning = Paragraph();
            warning.Text = T("未匹配的参数将保留，加载对应组件后生效。", "Unmatched parameters are kept for the matching component.");
            _content.AddChild(warning);
        }
        var error = Paragraph();
        _content.AddChild(error);
        var actions = new HBoxContainer();
        _footer.AddChild(actions);
        void Commit(ComponentOverride? updated) =>
            SaveOptions(slot with { Components = Change(slot.Components!, index, updated) });
        static int? Read(LineEdit input) => input.Text.Length == 0 ? null : int.TryParse(input.Text, out var n) ? n : -1;
        ActionButton(actions, "Save", SaveTitle, () =>
        {
            var values = c.Values.ToList();
            foreach (var input in inputs)
            {
                var value = new ComponentValue(input.Id, Read(input.Base), Read(input.Min), Read(input.Max));
                var pos = values.FindIndex(v => v.Slot == input.Id);
                if (value is { Base: null, Minimum: null, Maximum: null })
                {
                    if (pos >= 0) values.RemoveAt(pos);
                }
                else if (pos >= 0) values[pos] = value;
                else values.Add(value);
            }
            var updated = c with { Enabled = enabled.ButtonPressed, Available = available.ButtonPressed,
                OriginalChance = Read(keep), PerCard = Read(perCard), PerPool = Read(perPool),
                Weight = Read(weight) ?? 100, Valuation = Read(valuation), Values = values.ToArray() };
            if (!updated.Valid) error.Text = T("请检查数值范围和上下限。", "Check values and limits.");
            else Commit(updated);
        });
        if (index >= 0) ActionButton(actions, "Delete", T("移除覆写", "Remove override"), () => Commit(null));
        ActionButton(actions, "Cancel", T("取消", "Cancel"), () => Browse(""));
    }
}
