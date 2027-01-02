using ChaosCardGenerator;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Localization;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor : NSubmenu
{
    private readonly bool _zh = LocManager.Instance.Language is "zhs" or "zht";
    private readonly Dictionary<GenerationEffect, string[]> _sources = new();
    private VBoxContainer _content = null!;
    private GenerationRuleSettings _settings = GenerationRuleSettings.Original;

    private string T(string zh, string en) => _zh ? zh : en;

    internal static Control CreateEntry(Action open)
    {
        var entry = new HBoxContainer { Name = "GenerationRules", Theme = EditorTheme() };
        var summary = Caption("", 27, Cream);
        summary.Name = "Effective";
        summary.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        summary.ClipText = true;
        entry.AddChild(summary);
        ActionButton(entry, "OpenRules", LocManager.Instance.Language is "zhs" or "zht" ? "编辑预设" : "Edit presets", open);
        return entry;
    }

    internal static void RefreshSummary(Label label, bool inRun)
    {
        var slot = GenerationRuleSettings.Live;
        var zh = LocManager.Instance.Language is "zhs" or "zht";
        var title = slot.IsUltimate ? (zh ? "终极混乱" : "Ultimate Chaos")
            : slot.IsOriginal ? (zh ? "原版" : "Original") : slot.Presets[slot.Active].Name;
        var count = ChaosModSettings.Shortcuts.Count;
        var summary = inRun
            ? (zh ? $"下局预设：{title}" : $"Next run preset: {title}")
            : (zh ? $"生成预设：{title}" : $"Generation preset: {title}");
        label.Text = "  " + summary +
            (count == 0 ? "" : zh ? $"    ·    {count} 项快捷覆写" : $"    ·    {count} overrides");
        label.TooltipText = label.Text;
    }

    private void IndexSources()
    {
        var catalogs = Profiles().Select(p => (Profile: p, Catalog: ComponentApi.Resolve(p).ComponentCatalog)).ToArray();
        _art.Clear();
        foreach (var effect in Enum.GetValues<GenerationEffect>())
        {
            var recipes = catalogs.SelectMany(c => c.Catalog.Recipes
                .Where(r => r.Atoms.Any(a => EffectExclusion.Matches(effect, GenerationExclusions.Probe(a))))
                .Select(r => (c.Profile, Card: r))).ToArray();
            _art[effect] = recipes.Select(pair => Illustration(pair.Profile, pair.Card)).OfType<Art>().Distinct().Take(4).ToArray();
            _sources[effect] = recipes.SelectMany(pair => new[] { pair.Card.ChineseTitle, pair.Card.EnglishTitle, pair.Card.Id })
                .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToArray();
        }
    }

    private string Title(GenerationEffect effect) => effect switch
    {
        GenerationEffect.Damage => T("直接伤害", "Direct damage"),
        GenerationEffect.Block => T("获得格挡", "Gain Block"),
        GenerationEffect.Gold => T("获得金币", "Gain gold"),
        GenerationEffect.Potion => T("获得药水", "Gain potions"),
        GenerationEffect.Reward => T("增加卡牌奖励", "Extra card rewards"),
        GenerationEffect.PermanentGrowth => T("永久提升此牌伤害或格挡", "Permanent damage or Block growth"),
        GenerationEffect.OtherRestricted => T("其他受限效果（含 99 层状态）", "Other restricted effects (including 99 stacks)"),
        GenerationEffect.FillHand => T("抽满手牌", "Draw to full hand"),
        GenerationEffect.Draw => T("抽牌效果", "All draw effects"),
        GenerationEffect.ImmediateDraw => T("即时抽牌", "Immediate draw"),
        GenerationEffect.NextTurnDraw => T("下回合抽牌", "Next-turn draw"),
        GenerationEffect.GainMaxHp => T("永久增加最大生命值", "Permanent Max HP gain"),
        GenerationEffect.Heal => T("回复生命", "Healing"),
        GenerationEffect.Vitality => T("回复生命或增加最大生命值", "Healing or Max HP gain"),
        GenerationEffect.CombatGrowth => T("本场战斗提升此牌伤害", "Combat damage growth"),
        GenerationEffect.PreventDraw => T("本回合不能再抽牌", "No more draw this turn"),
        GenerationEffect.DrawTrigger => T("本回合每当抽牌时", "On draw this turn"),
        GenerationEffect.ExhaustAction => T("消耗卡牌的效果", "Exhaust cards"),
        GenerationEffect.ReferencedUpgrade => T("升级指定牌或此牌", "Upgrade referenced card or self"),
        GenerationEffect.EmptyDraw => T("抽牌堆为空才能打出", "Requires empty draw pile"),
        GenerationEffect.NeedsDrawPile => T("需要抽牌堆中已有牌", "Needs cards in draw pile"),
        GenerationEffect.EmptyHand => T("手牌为空时", "If hand is empty"),
        GenerationEffect.NeedsHand => T("需要手牌的效果", "Requires cards in hand"),
        GenerationEffect.ClearHand => T("消耗所有手牌", "Exhaust all hand cards"),
        GenerationEffect.ExistingHand => T("使用现有手牌", "Use existing hand cards"),
        GenerationEffect.KillOsty => T("杀死奥斯提", "Kill Osty"),
        GenerationEffect.SummonOsty => T("召唤奥斯提", "Summon Osty"),
        GenerationEffect.Restricted => T("受限效果", "Restricted effects"),
        GenerationEffect.CopyToDiscard => T("复制此牌至弃牌堆", "Copy self to discard"),
        GenerationEffect.CopySadness => T("将悲伤变为此牌的复制品", "Transform Sadness into a copy"),
        GenerationEffect.ReturnSelf => T("打出后此牌回手", "Return self to hand on play"),
        GenerationEffect.TopSelf => T("打出后此牌置于抽牌堆顶", "Put self on top on play"),
        GenerationEffect.Repeated => T("可重复触发的条件", "Recurring trigger"),
        GenerationEffect.DoubleNext => T("下回合攻击伤害翻倍", "Double attack damage next turn"),
        GenerationEffect.TurnEnd => T("回合结束时", "At turn end"),
        GenerationEffect.Energy => T("立即获得能量", "Gain energy immediately"),
        GenerationEffect.Stars => T("获得蓝星", "Gain stars"),
        GenerationEffect.TurnLocal => T("仅本回合有效的效果", "This-turn effects"),
        GenerationEffect.SelfExhaust => T("此牌被消耗时", "When this card is exhausted"),
        GenerationEffect.TriggerOrPayoff => T("触发条件或其触发的效果", "Trigger or its payoff"),
        GenerationEffect.SevereDownside => T("未格挡即死、禁格挡或碎屑填手", "Lethal drawback, no Block or Debris"),
        GenerationEffect.Negative => T("负面效果", "Negative effects"),
        _ => throw new ArgumentOutOfRangeException(nameof(effect))
    };

    private string Pool(PoolTarget? pool) => pool switch
    {
        null => T("全部卡池", "All pools"),
        { Native: { } native } => NativePool(native),
        { } target => SourceName(target.ProfileId)
    };

    private string NativePool(GeneratedCharacter pool) => pool switch
    {
        GeneratedCharacter.Ironclad => T("战士", "Ironclad"),
        GeneratedCharacter.Silent => T("猎手", "Silent"),
        GeneratedCharacter.Defect => T("故障机器人", "Defect"),
        GeneratedCharacter.Necrobinder => T("死灵契约师", "Necrobinder"),
        GeneratedCharacter.Regent => T("储君", "Regent"),
        GeneratedCharacter.Colorless => T("无色", "Colorless"),
        GeneratedCharacter.Fool => T("愚者", "Fool"),
        _ => throw new ArgumentOutOfRangeException(nameof(pool))
    };

    private static bool Contains(string caption, string query) =>
        caption.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (caption.Contains("生命上限") || caption.Contains("最大生命") || caption.Contains("Max HP", StringComparison.OrdinalIgnoreCase)
            || caption.Contains("Max_HP", StringComparison.OrdinalIgnoreCase) || caption.Contains("GainMaxHp"))
        && "最大生命值 生命上限 永久生命值 Max HP MaxHP".Contains(query, StringComparison.OrdinalIgnoreCase);

    private bool Matches(GenerationEffect effect, string query) =>
        Contains(Title(effect), query)
        || effect == GenerationEffect.Restricted && Contains(Title(GenerationEffect.GainMaxHp), query)
        || _sources.TryGetValue(effect, out var names)
            && names.Any(name => Contains(name, query));

    private string RelationName(ExclusionRelation relation) => relation switch
    {
        ExclusionRelation.SameCard => T("同一张牌", "Same card"),
        ExclusionRelation.NonPower => T("同一张攻击牌或技能牌", "Same Attack or Skill"),
        ExclusionRelation.SameResolution => T("同一次结算", "Same resolution"),
        ExclusionRelation.Triggered => T("直接触发", "Direct trigger"),
        ExclusionRelation.TriggerChain => T("直接或间接触发", "Direct or indirect trigger"),
        ExclusionRelation.LaterThisTurn => T("本回合先后出现", "Later this turn"),
        ExclusionRelation.ImmediatelyAfter => T("紧接出现", "Immediately after"),
        ExclusionRelation.UntilRefill => T("补充手牌之前", "Until hand replenishment"),
        _ => throw new ArgumentOutOfRangeException(nameof(relation))
    };

    private string Describe(EffectExclusion rule, bool includePool = true)
    {
        var prefix = includePool ? Pool(rule.Pool) + " · " : "";
        var left = Title(rule.Left);
        var right = Title(rule.Right);
        if (rule.Relation == ExclusionRelation.SameCard && rule.Left == GenerationEffect.FillHand
            && rule.Right == GenerationEffect.Draw)
            return prefix + T("抽满手牌不能与其他抽牌效果出现在同一张牌上。",
                "Draw to full hand cannot appear with other draw effects.");
        var sentence = rule.Relation switch
        {
            ExclusionRelation.ImmediatelyAfter => T($"「{left}」之后不能紧接「{right}」。",
                $"“{right}” cannot immediately follow “{left}”."),
            ExclusionRelation.Triggered => T($"「{left}」不能直接触发「{right}」。", $"“{left}” cannot directly trigger “{right}”."),
            ExclusionRelation.TriggerChain => T($"「{left}」不能直接或间接触发「{right}」。",
                $"“{left}” cannot trigger “{right}”, even indirectly."),
            ExclusionRelation.LaterThisTurn => T($"「{left}」之后不能再有「{right}」，跨回合触发除外。",
                $"No “{right}” after “{left}”, except multi-turn triggers."),
            ExclusionRelation.UntilRefill => T($"「{left}」之后，补充手牌前不能有「{right}」。",
                $"After “{left}”, no “{right}” until cards return to hand."),
            _ when rule.Left == rule.Right => T($"{RelationName(rule.Relation)}中最多有一项「{left}」。",
                $"{RelationName(rule.Relation)} · At most one “{left}”."),
            _ => T($"「{left}」和「{right}」不能出现在{RelationName(rule.Relation)}中。",
                $"{RelationName(rule.Relation)} · “{left}” and “{right}” cannot appear together.")
        };
        return prefix + sentence;
    }

    private static Label Paragraph() => new() { AutowrapMode = TextServer.AutowrapMode.WordSmart,
        SizeFlagsHorizontal = SizeFlags.ExpandFill };

    private static void Clear(Node node)
    {
        foreach (var child in node.GetChildren())
        {
            node.RemoveChild(child);
            child.QueueFree();
        }
    }

    private static void ActionButton(Node parent, string name, string title, Action action)
    {
        var button = new Button { Name = name, Text = title, CustomMinimumSize = new Vector2(
            name is "EditEntry" or "OpenRules" ? 214 : 106, name is "EditEntry" or "OpenRules" ? 58 : 48) };
        if (name is "Save" or "OpenRules" or "ConfirmName" or "CopyPreset" or "EditEntry")
            Accent(button);
        parent.AddChild(button);
        button.Pressed += action;
    }

    private (CheckButton, OptionButton, PoolTarget?[]) ScopeBar(HBoxContainer bar, bool active, PoolTarget? current)
    {
        var enabled = new CheckButton { Name = "Enabled", Text = T("启用", "Enabled"), ButtonPressed = active };
        bar.AddChild(enabled);
        bar.AddChild(new Label { Text = T("适用卡池", "Applies to") });
        var targets = PoolSource.Targets().ToList();
        if (current is { } saved && !targets.Contains(saved)) targets.Add(saved);
        PoolTarget?[] pools = [null, .. targets.Select(target => (PoolTarget?)target)];
        var pool = new OptionButton { Name = "Pool", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        foreach (var value in pools) pool.AddItem(Pool(value));
        pool.Select(Array.IndexOf(pools, current));
        bar.AddChild(pool);

        return (enabled, pool, pools);
    }

    private void EffectPicker(string name, string label, GenerationEffect initial, Action<GenerationEffect> select,
        List<OptionButton> pickers, Button save, Label preview, Action Refresh)
    {
        var row = new HBoxContainer();
        _content.AddChild(row);
        row.AddChild(new Label { Text = label });
        var search = new LineEdit { Name = name + "Search", ClearButtonEnabled = true,
            PlaceholderText = T("按原卡或效果搜索", "Find card or effect"), SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddChild(search);
        var choice = new OptionButton { Name = name, SizeFlagsStretchRatio = 1.6f, FitToLongestItem = false, ClipText = true, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddChild(choice);
        pickers.Add(choice);
        void Pick(long _)
        {
            select((GenerationEffect)choice.GetSelectedId());
            Refresh();
        }
        void Filter(string query)
        {
            var previous = choice.ItemCount == 0 ? (int)initial : choice.GetSelectedId();
            choice.Clear();
            foreach (var effect in _sources.Keys.Where(effect => Matches(effect, query.Trim())))
                choice.AddItem(Title(effect), (int)effect);
            if (choice.ItemCount == 0)
            {
                choice.AddItem(T("无匹配效果", "No matching effects"));
                choice.Disabled = true;
            }
            else
            {
                choice.Disabled = false;
                choice.Select(Math.Max(0, choice.GetItemIndex(previous)));
                Pick(choice.Selected);
            }
            save.Disabled = pickers.Any(button => button.Disabled);
            preview.Visible = !save.Disabled;
        }
        choice.ItemSelected += Pick;
        search.TextChanged += Filter;
        Filter("");
    }

    private string ScopePreview(bool enabled, bool waive, bool inherits, string summary)
    {
        if (!enabled) return inherits ? Off + " · " + Inherit : Off + " · " + summary;
        if (!waive) return summary;
        return inherits ? T("本池豁免 · 不应用对应的全局规则。", "Exempt from the global rule.")
            : T("保存后没有对应的全局规则可豁免。", "No corresponding global rule will remain after saving.");
    }

    private void Edit(int index, EffectExclusion rule)
    {
        BeginDetail();
        var bar = new HBoxContainer();
        _content.AddChild(bar);
        var (enabled, pool, pools) = ScopeBar(bar, rule.Enabled, rule.Pool);
        var relationRow = new HBoxContainer();
        _content.AddChild(relationRow);
        relationRow.AddChild(new Label { Text = T("互斥关系", "Exclude within") });
        var relation = new OptionButton { Name = "Relation", FitToLongestItem = false, ClipText = true, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        foreach (var item in Enum.GetValues<ExclusionRelation>()) relation.AddItem(RelationName(item), (int)item);
        relation.Select((int)rule.Relation);
        relationRow.AddChild(relation);
        var preview = Paragraph();
        var error = Paragraph();
        var actions = new HBoxContainer();
        var save = new Button { Name = "Save", Text = SaveTitle, CustomMinimumSize = new Vector2(146, 50) };
        Accent(save);
        actions.AddChild(save);
        void Refresh()
        {
            error.Text = "";
            var explain = new[] { rule.Left, rule.Right }.Contains(GenerationEffect.Draw)
                ? T("抽牌效果包括即时抽牌和下回合抽牌。", "All draw effects include immediate and next-turn draw.")
                : "";
            if (rule.Left == GenerationEffect.FillHand || rule.Right == GenerationEffect.FillHand)
                explain += T("即时抽牌包含抽满手牌。重复次数由重复限制决定。",
                    "Immediate draw includes drawing to full hand. Repeat limits also apply.");
            if (rule.Left == GenerationEffect.Restricted || rule.Right == GenerationEffect.Restricted)
                explain += T("受限效果含治疗、最大生命、永久成长等。消耗要求见强制消耗规则。",
                    "Restricted effects include healing, Max HP and permanent growth. See the Exhaust rules.");
            if (rule.Left == GenerationEffect.CombatGrowth || rule.Right == GenerationEffect.CombatGrowth)
                explain += T("本场战斗提升此牌伤害仍需已有伤害，且不能用于消耗牌。",
                    "Combat damage growth still requires damage and a card without Exhaust.");
            preview.Text = Describe(rule) + (explain.Length == 0 ? "" : "\n" + explain);
            if (rule.Pool.HasValue)
            {
                var inherits = _settings.Rules.Where((_, i) => i != index)
                    .Any(other => other.Enabled && !other.Pool.HasValue && rule.SamePair(other));
                preview.Text = ScopePreview(rule.Enabled, rule.Waive, inherits, preview.Text);
            }
            else if (!rule.Enabled) preview.Text = Off + " · " + preview.Text;
        }

        var pickers = new List<OptionButton>();
        void Picker(string name, string label, GenerationEffect initial, Action<GenerationEffect> select) =>
            EffectPicker(name, label, initial, select, pickers, save, preview, Refresh);

        relation.ItemSelected += i => { rule = rule with { Relation = (ExclusionRelation)i }; Refresh(); };
        var waive = Switch("Waive", T("仅本池豁免这组全局互斥", "Exempt this pool from the global exclusion"), rule.Waive);
        waive.Visible = rule.Pool.HasValue;
        waive.Toggled += on => { rule = rule with { Waive = on }; Refresh(); };
        pool.ItemSelected += i =>
        {
            waive.Visible = pools[i].HasValue;
            if (!waive.Visible) waive.ButtonPressed = false;
            rule = rule with { Pool = pools[i] }; Refresh();
        };
        enabled.Toggled += value => { rule = rule with { Enabled = value }; Refresh(); };
        Picker("Left", T("效果一", "Effect 1"), rule.Left, value => rule = rule with { Left = value });
        Picker("Right", T("效果二", "Effect 2"), rule.Right, value => rule = rule with { Right = value });
        _content.AddChild(preview);
        _content.AddChild(error);
        _footer.AddChild(actions);

        void Commit(EffectExclusion? replacement)
        {
            var rules = _settings.Rules.ToList();
            if (replacement is not null && rules.Where((_, i) => i != index).Any(existing =>
                    existing.Pool == replacement.Pool && existing.SamePair(replacement)))
            {
                error.Text = T("此卡池已有相同的互斥规则，请编辑已有规则。", "This pair already exists in this pool. Edit its rule instead.");
                return;
            }
            if (index < 0) rules.Add(replacement!);
            else if (replacement is null) rules.RemoveAt(index);
            else rules[index] = replacement;
            var slot = _settings.Current(CurrentName) with { Rules = rules.ToArray() };
            if (index < 0) _selection = "EditRule" + (rules.Count - 1);
            SaveOptions(slot);
        }

        save.Pressed += () => Commit(rule);
        if (GenerationRuleSet.OriginalOf(rule) is { } original && original != rule)
            ActionButton(actions, "Reset", T("恢复默认", "Restore default"), () => Commit(original));
        else if (index >= 0 && rule.OriginalId is null)
            ActionButton(actions, "Delete", T("删除规则", "Delete rule"), () => Commit(null));
        ActionButton(actions, "Cancel", T("取消", "Cancel"), () => Browse(""));
    }
}
