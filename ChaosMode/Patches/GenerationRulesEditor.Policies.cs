using ChaosCardGenerator;
using Godot;
using static ChaosCardGenerator.PolicyKind;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor
{
    private enum Section { Exclusions, Repeat, Count, Exhaust, Repair, Numeric, Feedback, Valuation, Components,
        Screen, ChoiceWeights, Sequence, Quotas, Shell, Source, Bias, Shape, Keywords, XConversion, Numbers, Slots, Prices, Resources, Balance, Upgrades, Fallback, Team, Changes, Names }
    private static Section GroupOf(PolicyKind kind) => kind switch
    {
        FieldLimit or SingletonLimit or XLimit or PoolLimit or EffectLimit or FamilyWeight or VariantWeight => Section.Repeat,
        Acceptance => Section.Screen,
        FamilyBias or VariantBias or FamilyPair or VariantPair => Section.ChoiceWeights,
        FirstEffect or RequiresEffect or AfterEffect => Section.Sequence,
        PoolQuota or StarterQuota or SupplyRatio => Section.Quotas,
        ForceExhaust => Section.Exhaust,
        NumericRoll => Section.Numeric,
        FeedbackV1 => Section.Feedback,
        CardBudget or EffectPrice => Section.Valuation,
        StartingCoverage or XQuota or OstySupport or SlySupport or DerivativeSupply or CommonProducers
            or StarterSupply or StarterResources or StarterStars or RegentFallback or PoolAttempts
            or FinalReferenceFree or RepairPasses or CoverageThreshold => Section.Repair,
        _ => Section.Count
    };

    private string Heading(Section section) => section switch
    {
        Section.Screen => T("成卡通过概率", "Acceptance"),
        Section.ChoiceWeights => T("条件权重", "Conditional weights"),
        Section.Sequence => T("效果顺序与前置条件", "Order and requirements"),
        Section.Quotas => T("自定义配额", "Custom quotas"),
        Section.Shell => T("牌壳与费用", "Shell and costs"),
        Section.Source => T("原生抽取偏好", "Native selection"),
        Section.Bias => T("效果搭配权重", "Pairing preferences"),
        Section.Shape => T("效果组合与触发", "Assembly and triggers"),
        Section.Keywords => T("关键词与奇巧", "Keywords and Sly"),
        Section.XConversion => T("特殊 X 转换", "Special X conversion"),
        Section.Numbers => T("数值抽取", "Sampling"),
        Section.Slots => T("衍生牌、球与变体", "Derivatives, orbs and variants"),
        Section.Prices => T("基础定价与结算预期", "Prices and expectations"),
        Section.Resources => T("资源与代价补偿", "Resources and downsides"),
        Section.Balance => T("整卡平衡与托底", "Whole-card balance"),
        Section.Upgrades => T("卡牌升级", "Upgrades"),
        Section.Fallback => T("去重、补位与恢复", "Duplicates and recovery"),
        Section.Team => T("联机专属牌", "Team cards"),
        Section.Changes => T("双周调整", "Biweekly changes"),
        Section.Names => T("命名偏好", "Naming"),
        Section.Exclusions => T("效果互斥", "Exclusions"),
        Section.Repeat => T("效果重复限制", "Repeat limits"),
        Section.Count => T("卡牌效果数量", "Effect count"),
        Section.Exhaust => T("强制消耗", "Forced Exhaust"),
        Section.Numeric => T("数值随机", "Numeric randomization"),
        Section.Feedback => T("组件频率反馈", "Component frequency feedback"),
        Section.Valuation => T("估值与预算", "Valuation and budgets"),
        Section.Repair => T("卡池修复", "Pool repair"),
        _ => T("组件参数覆写", "Component overrides")
    };

    private static GenerationPolicy? OriginalPolicy(GenerationPolicy p) =>
        GenerationRuleSet.Original.Policies!.FirstOrDefault(r => r.OriginalId == p.OriginalId);

    private static GenerationPolicy NewPolicy(PolicyKind kind) => kind switch
    {
        EffectPrice => new(kind, [100], Effect: GenerationEffect.Draw),
        Acceptance or FamilyBias or VariantBias => new(kind, [100], Effect: GenerationEffect.Draw),
        FirstEffect => new(kind, [], Effect: GenerationEffect.Draw),
        RequiresEffect or AfterEffect => new(kind, [], Effect: GenerationEffect.Draw, Partner: GenerationEffect.Block),
        SupplyRatio => new(kind, [2, 1], Effect: GenerationEffect.Draw, Partner: GenerationEffect.Block),
        FamilyPair or VariantPair => new(kind, [100], Effect: GenerationEffect.Draw, Partner: GenerationEffect.Block),
        PoolQuota => new(kind, [1, 90], Effect: GenerationEffect.Draw),
        StarterQuota => new(kind, [1, 12], Effect: GenerationEffect.Draw),
        EffectLimit => new(kind, [1], Effect: GenerationEffect.Draw),
        PlannedRange => new(kind, [1, 2], Rarity: GeneratedRarity.Basic),
        LineLimit => new(kind, [3], Rarity: GeneratedRarity.Basic),
        ForceExhaust => new(kind, [], Effect: GenerationEffect.Draw),
        _ => GenerationRuleSet.Original.Policies!.First(p => p.Kind == kind) with { OriginalId = null }
    };

    private string Rarity(GeneratedRarity rarity) => _zh
        ? new[] { "初始", "普通", "罕见", "稀有", "远古" }[(int)rarity] : rarity.ToString();
    private string Budget(int cost) => cost switch { -1 => "X", 4 => "4+", _ => cost.ToString() };

    private string KindName(PolicyKind kind) => kind switch
    {
        FeedbackV1 => T("组件分布均衡度", "Component distribution balance"),
        CardBudget => T("整卡估值预算", "Card value budget"),
        EffectPrice => T("效果估值倍率", "Effect valuation"),
        OstySupport => T("奥斯提与召唤", "Osty and Summon"),
        SlySupport => T("奇巧与弃牌", "Sly and discard"),
        DerivativeSupply => T("衍生牌供给", "Derivative supply"),
        CommonProducers => T("全池仅普通和罕见牌提供衍生牌", "Only Common and Uncommon supply derivatives"),
        StarterSupply => T("初始牌组单独保障衍生牌供给", "Require local starter derivative supply"),
        StarterResources => T("初始牌组高资源牌限制", "Expensive starter limit"),
        StarterStars => T("初始牌组星星供需", "Starter Star supply"),
        RegentFallback => T("储君起手攻防补位", "Regent starter fallback"),
        PoolAttempts => T("卡池生成尝试次数", "Pool generation attempts"),
        FinalReferenceFree => T("最后一次生成时避免衍生牌引用", "Avoid references on the last attempt"),
        RepairPasses => T("卡池修复尝试上限", "Repair attempt limits"),
        CoverageThreshold => T("初始攻防达标条件", "Starter coverage thresholds"),
        Acceptance => T("含指定效果时的通过概率", "Acceptance when present"),
        SupplyRatio => T("卡池效果配套比例", "Pool support ratio"),
        FamilyPair => T("已有搭配时的同类权重", "Family weight with companion"),
        VariantPair => T("已有搭配时的变体权重", "Variant weight with companion"),
        FamilyBias => T("同类效果整体权重", "Family weight"),
        VariantBias => T("同类中的单项权重", "Variant weight"),
        FirstEffect => T("指定效果只能在首位", "Only in first position"),
        RequiresEffect => T("必须另有指定效果", "Requires another effect"),
        AfterEffect => T("必须紧跟指定效果", "Must immediately follow"),
        PoolQuota => T("普通卡池张数", "Regular pool count"),
        StarterQuota => T("初始牌组张数", "Starter count"),
        NumericRoll => T("数值随机分布", "Numeric randomization bands"),
        StartingCoverage => T("初始牌组攻防保障", "Starter coverage"),
        XQuota => T("X 费牌数量", "X card quotas"),
        FieldLimit => T("相同效果（忽略数值）", "Same effect regardless of value"),
        SingletonLimit => T("同一种非叠加效果（如抽满手牌）", "Same non-stacking effect"),
        XLimit => T("相同形式的 X 费效果", "Same X effect shape"),
        PoolLimit => T("标记为卡池唯一的组件", "Pool-unique components"),
        EffectLimit => T("指定效果合计", "Combined limit for an effect group"),
        FamilyWeight => T("同类效果每重复一次的权重倍率", "Weight per previous family member"),
        VariantWeight => T("相同效果再次出现的权重倍率", "Repeated effect weights"),
        RarityCount => T("按稀有度调整数量权重", "Count weights by rarity"),
        CostCount => T("按费用预算调整数量权重", "Count weights by cost budget"),
        NonPowerCount => T("非能力牌的额外数量权重", "Extra non-Power count weights"),
        PowerCount => T("能力牌的额外数量权重", "Extra Power count weights"),
        DenseReroll => T("效果行数过多时重新生成", "Reroll dense cards"),
        AggressiveFloor => T("激进模式提高最低效果数量", "Aggressive mode raises the minimum"),
        UltimateBonus => T("终极混乱追加效果", "Ultimate Chaos extra effects"),
        AdaptiveCount => T("生成重复牌后提高最低效果数量", "Raise minimum after duplicate cards"),
        NativeCount => T("原卡效果数的参考权重", "Native effect count prior"),
        SharedCount => T("其他角色和终极混乱参考战士分布", "Use Ironclad prior in other and shared pools"),
        DebtBonus => T("净赚资源时追加一项效果", "Extra effect on net resource gain"),
        ConditionBonus => T("为高难度条件预留后续效果", "Payoffs for difficult conditions"),
        SkillBonus => T("为技能零费效果预留后续效果", "Follow-ups for free Skills"),
        LineLimit => T("成卡效果行数上限", "Maximum printed lines"),
        PlannedRange => T("计划效果数量范围", "Planned effect count range"),
        _ => T("强制消耗", "Forced Exhaust")
    };

    private static Section SectionOf(GenerationPolicy p) => p.Key is { } key
        ? Enum.Parse<Section>(GenerationParameters.Specs[key].Group) : GroupOf(p.Kind);

    private static IEnumerable<GenerationPolicy> Templates(Section section)
    {
        foreach (var kind in Enum.GetValues<PolicyKind>())
            if (kind != Parameter && GroupOf(kind) == section) yield return NewPolicy(kind);
        foreach (var p in GenerationRuleSet.Original.Policies!)
            if (p.Kind == Parameter && SectionOf(p) == section) yield return p with { OriginalId = null };
    }

    private string PolicyTitle(GenerationPolicy p) => p.Key is { } key
        ? T(GenerationParameters.Specs[key].Title, GenerationParameters.Specs[key].English) : KindName(p.Kind);
    private string Field(string value)
    {
        var names = value.Split('~');
        return T(names[0], names[^1]);
    }

    private string CardType(GeneratedCardType type) => !_zh ? type.ToString() :
        type == GeneratedCardType.Attack ? "攻击" : type == GeneratedCardType.Skill ? "技能" : "能力";

    private string Describe(GenerationPolicy p, bool includeScope = true)
    {
        var scope = Pool(p.Pool) + (p.Rarity is { } r ? " · " + Rarity(r) : "")
            + (p.Cost is { } c ? " · " + Budget(c) + T(" 费", " cost") : "");
        if (p.Type is { } type) scope += " · " + CardType(type);
        if (p.Waive) scope += T(" · 本池豁免", " · Exempt here");
        if (p.Key is { } key)
        {
            var spec = GenerationParameters.Specs[key];
            var summary = spec.Fields.Select((field, i) => spec.Mode == "switch"
                ? Field(field) + (p.Values[i] == 0 ? T(" 关", " off") : T(" 开", " on"))
                : Field(field) + " " + p.Values[i]);
            return (includeScope ? scope + " · " : "") + PolicyTitle(p) + " · " + string.Join(T("，", ", "), summary);
        }
        var name = p.Effect is { } effect ? Title(effect) : KindName(p.Kind);
        var v = p.Values;
        var detail = p.Kind switch
        {
            FirstEffect => T($"「{name}」只能在首位。", $"{name} must be first."),
            RequiresEffect => T($"「{name}」必须另有「{Title(p.Partner!.Value)}」。", $"{name} needs another {Title(p.Partner!.Value)}."),
            AfterEffect => T($"「{name}」必须紧跟「{Title(p.Partner!.Value)}」。", $"{name} must immediately follow {Title(p.Partner!.Value)}."),
            Acceptance or FamilyBias or VariantBias => $"{name} · {PolicyTitle(p)} {v[0]}%",
            SupplyRatio => T($"每 {v[0]} 张「{name}」至少配 {v[1]} 张「{Title(p.Partner!.Value)}」。", $"At least {v[1]} {Title(p.Partner!.Value)} per {v[0]} {name}."),
            FamilyPair or VariantPair => T($"已有「{Title(p.Partner!.Value)}」时，{name} · {PolicyTitle(p)} {v[0]}%", $"With {Title(p.Partner!.Value)} · {name} · {PolicyTitle(p)} {v[0]}%"),
            PoolQuota or StarterQuota => $"{PolicyTitle(p)} · {name} · {v[0]}–{v[1]}",
            FeedbackV1 => name + " · " + (v.Skip(1).Take(4).Any(x => x >= 0) || !v.Skip(5).SequenceEqual(
                    GenerationRuleSet.Original.Policies!.First(r => r.Kind == FeedbackV1).Values.Skip(5))
                ? T($"自定义（基准 {v[0]}）", $"Custom (base {v[0]})") : v[0].ToString()),
            EffectPrice => T($"「{name}」的估值按 {v[0]}% 计算。", $"Value {name} at {v[0]}%."),
            CardBudget => T($"整卡估值预算 · 零费 {v[0]}，一费 {v[1]}，基础范围 {v[2]}–{v[3]}%。",
                $"Card budget · 0 cost {v[0]}, 1 cost {v[1]}, base range {v[2]}–{v[3]}%."),
            OstySupport => T($"每张召唤牌最多支持 {v[0]} 张奥斯提效果牌。", $"Up to {v[0]} Osty cards per Summon card."),
            SlySupport => T($"每张弃牌效果牌最多支持 {v[0]} 张奇巧牌。", $"Up to {v[0]} Sly cards per discard card."),
            DerivativeSupply => T($"每个衍生牌产出效果最多支持 {v[0]} 次引用。", $"Up to {v[0]} references per derivative producer."),
            StarterResources => T($"初始牌组中超过 {v[1]} 费或付星的牌最多 {v[0]} 张。", $"At most {v[0]} starters above {v[1]} energy or costing Stars."),
            StarterStars => T($"初始牌组每张产星牌最多支持 {v[0]} 张付星牌。", $"Up to {v[0]} Star spenders per starter producer."),
            PoolAttempts => T($"每个卡池最多生成 {v[0]} 次。", $"Up to {v[0]} attempts per pool."),
            RepairPasses => T($"修复次数上限 · 衍生牌为池长的 {v[0]} 倍，起手为初始牌数的 {v[1]} 倍。",
                $"Repair limits · {v[0]} × pool size for derivatives, {v[1]} × starter count for starters."),
            CoverageThreshold => T($"初始攻防门槛 · 伤害 {v[0]}，格挡 {v[1]}，攻击球估值 {v[2]}，防御效果估值 {v[3]}。",
                $"Starter thresholds · damage {v[0]}, Block {v[1]}, attack orb value {v[2]}, utility value {v[3]}."),
            CommonProducers or StarterSupply or RegentFallback or FinalReferenceFree => name,
            ForceExhaust => T($"带「{name}」的攻击牌和技能牌必须消耗。", $"Attacks and Skills with {name} must Exhaust."),
            NumericRoll => T($"数值随机 · {v[0]}% 抽取原值的 0–{v[2]}%，{v[1]}% 抽取 {v[2]}–{v[3]}%，其余抽取 {v[3]}–{v[4]}%。",
                $"Random values · {v[0]}% at 0–{v[2]}%, {v[1]}% at {v[2]}–{v[3]}%, remainder at {v[3]}–{v[4]}%.")
                + (p.ExcludeStarters ? T("初始牌除外。", " Excludes starters.") : ""),
            StartingCoverage => T($"初始牌组至少 {v[0]} 张伤害牌、{v[1]} 张防御牌。",
                $"Starters include at least {v[0]} damage and {v[1]} defense cards."),
            XQuota => T($"普通 X 费最多 {v[0]} 张。角色卡池特殊 X 费 {v[1]}–{v[2]} 张，合计至少 {v[3]} 张。",
                $"Ordinary X ≤ {v[0]}. Character pools have {v[1]}–{v[2]} special X and at least {v[3]} total."),
            PoolLimit => T($"{name}每种最多出现在 {v[0]} 张牌上。", $"{name} · Up to {v[0]} cards each."),
            FieldLimit or SingletonLimit or XLimit or EffectLimit =>
                T($"{name}每张牌最多 {v[0]} 次。", $"{name} · At most {v[0]} per card."),
            DenseReroll => T($"达到 {v[0]} 行时有 {v[1]}% 概率重新生成。", $"Reroll {v[1]}% at {v[0]}+ lines."),
            FamilyWeight or AggressiveFloor => $"{name} · {v[0]}%",
            VariantWeight => name + T("（第 2、3、4+ 次）", " (2nd, 3rd, 4th+)") + " · " + string.Join("% / ", v) + "%",
            NativeCount or SharedCount => name + " · " + string.Join(" / ", v),
            DebtBonus => T($"{name} · 基础 {v[0]}%，每净赚 1 费增加 {v[1]} 个百分点，最高 {v[2]}%，总数上限 {v[3]}。",
                $"{name} · {v[0]}% + {v[1]} points per energy, max {v[2]}%, cap {v[3]}."),
            ConditionBonus or SkillBonus => T($"{name} · 预留 {v[0]} 项，总数上限 {v[1]}。",
                $"{name} · Reserve {v[0]}, cap {v[1]}."),
            LineLimit => T($"成卡最多 {v[0]} 行效果。", $"Up to {v[0]} printed lines."),
            PlannedRange => $"{name} · {v[0]}–{v[1]}",
            UltimateBonus => T($"{name} · 两次独立机会 {v[0]}% 和 {v[1]}%，最多 {v[2]} 项。",
                $"{name} · Independent {v[0]}% and {v[1]}%, cap {v[2]}."),
            AdaptiveCount => T($"每遇到 {v[0]} 次重复牌，最低数量加一。初始上限至少 {v[1]}，最高 {v[2]}。",
                $"Raise minimum every {v[0]} duplicates. Initial ceiling ≥ {v[1]}, cap {v[2]}."),
            _ => name + T("（1 至 5+ 档）", " (bands 1–5+)") + " · " + string.Join(" / ", v)
        };
        return (includeScope ? scope + " · " : "") + detail;
    }

    private OptionButton Choice(string name, string label, IEnumerable<string> items, int initial, Action<int> selected)
    {
        var row = new HBoxContainer();
        _content.AddChild(row);
        row.AddChild(new Label { Text = label });
        var choice = new OptionButton { Name = name, FitToLongestItem = false, ClipText = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddChild(choice);
        foreach (var item in items) choice.AddItem(item);
        choice.Select(initial);
        choice.ItemSelected += index => selected((int)index);
        return choice;
    }

    private LineEdit Number(Node parent, string name, string label, int? value)
    {
        var caption = Paragraph();
        caption.Text = label;
        parent.AddChild(caption);
        var input = new LineEdit { Name = name, Text = value?.ToString() ?? "", MaxLength = 5, ExpandToTextLength = false,
            CustomMinimumSize = new Vector2(91, 44), PlaceholderText = T("默认", "Auto") };
        parent.AddChild(input);
        return input;
    }

    private string[] FieldNames(PolicyKind kind) => kind switch
    {
        FeedbackV1 => [T("均衡度", "Balance"), T("分组", "By group"), T("全池", "Pool"), T("依赖", "Dependencies"), T("配套补偿", "Companions"), T("目标频率 %", "Target %"), T("平滑量（百分之一张）", "Prior (0.01 card)"), T("分组上限 %", "Group cap %"), T("全池上限 %", "Pool cap %"), T("依赖上限 %", "Dependency cap %"), T("配套上限 %", "Companion cap %")],
        CardBudget => [T("零费基准", "Zero cost"), T("一费基准", "One cost"), T("下限 %", "Min %"), T("上限 %", "Max %")],
        EffectPrice => [T("估值 %", "Value %")],
        OstySupport => [T("每张召唤支持张数", "Cards per Summon")],
        SlySupport => [T("每张弃牌支持张数", "Cards per discard")],
        DerivativeSupply => [T("每次产出支持的引用数", "References per producer")],
        CommonProducers => [],
        StarterSupply => [],
        StarterResources => [T("最多张数", "Max cards"), T("能量超过", "Energy above")],
        StarterStars => [T("每张产星支持张数", "Spenders per source")],
        RegentFallback => [],
        PoolAttempts => [T("最多次数", "Attempts")],
        FinalReferenceFree => [],
        RepairPasses => [T("衍生牌每槽", "Per pool slot"), T("起手每槽", "Per starter")],
        CoverageThreshold => [T("伤害", "Damage"), T("格挡", "Block"), T("攻击球估值", "Offensive orb value"), T("防御效果估值", "Utility value")],
        NumericRoll => [T("低档概率 %", "Low chance %"), T("中档概率 %", "Mid chance %"),
            T("低档至 %", "Low to %"), T("中档至 %", "Mid to %"), T("高档至 %", "High to %")],
        StartingCoverage => [T("伤害", "Damage"), T("防御", "Defense")],
        XQuota => [T("普通上限", "Max"), T("特殊下限", "Min special"), T("特殊上限", "Max special"), T("总下限", "Total min")],
        FirstEffect or RequiresEffect or AfterEffect or ForceExhaust => [],
        SupplyRatio => [T("每几张", "Per"), T("至少配几张", "Support")],
        PoolQuota or StarterQuota => [T("至少", "Min"), T("至多", "Max")],
        Acceptance => [T("通过概率 %", "Pass %")],
        FamilyBias or VariantBias or FamilyPair or VariantPair => [T("相对权重 %", "Relative weight %")],
        RarityCount or CostCount or NonPowerCount or PowerCount => ["1", "2", "3", "4", "5+"],
        NativeCount => [T("同稀有度", "Same rarity"), T("全库", "All")],
        SharedCount => [T("战士同稀有度", "Ironclad rarity"), T("战士全库", "All Ironclad"),
            T("本库同稀有度", "Own rarity"), T("本库全部", "Own total"), T("每档保底", "Flat weight")],
        DebtBonus => [T("基础 %", "Base %"), T("每费", "Per"), T("最高 %", "Max %"), T("上限", "Cap")],
        ConditionBonus or SkillBonus => [T("预留", "Reserve"), T("总数上限", "Cap")],
        AdaptiveCount => [T("每隔", "Every"), T("初始上限", "Start cap"), T("最高", "Cap")],
        PlannedRange => [T("最少", "Min"), T("最多", "Max")],
        UltimateBonus => [T("第一次 %", "First %"), T("第二次 %", "Second %"), T("上限", "Cap")],
        DenseReroll => [T("达到行数", "Lines"), T("重抽 %", "Reroll %")],
        VariantWeight => [T("第 2 次 %", "2nd %"), T("第 3 次 %", "3rd %"), T("第 4+ 次 %", "4th+ %")],
        FamilyWeight => [T("保留权重 %", "Weight %")],
        AggressiveFloor => [T("概率 %", "Chance %")],
        _ => [T("上限", "Limit")]
    };

    private string Guidance(PolicyKind kind) => kind switch
    {
        FeedbackV1 => T("均衡度 0–150。100 沿用原版，调高更积极补足低频效果、抑制高频效果。0 暂停全部纠偏，保留基础权重和细项。仅适用于内置频率策略。",
            "0–150. 100 is original. Higher boosts underrepresented effects and reduces overrepresented ones more strongly. 0 suspends all corrections, keeping base weights and overrides. Native feedback only."),
        CardBudget => T("100 点相当于 1 点单体伤害。两项基准均为 100–5000，零费不超过一费。下限 1–100%，上限 100–250%。仍应用费用曲线、最低效率和模式修正。停用恢复原版预算。",
            "100 points ≈ 1 single-target damage. Anchors 100–5000, zero ≤ one. Bounds 1–100% and 100–250% before cost, efficiency and mode adjustments. Off restores original budgets."),
        EffectPrice => T("1–500%，100% 保持原值。估值越高，同一收益占用预算越多。重合类别相乘后限制在 1–500%。单个组件的估值优先。只影响参与估值的效果。",
            "1–500%, 100% unchanged. Higher values consume more budget. Matching groups multiply, capped at 1–500%. Individual prices take priority. Applies to priced effects only."),
        OstySupport => T("每张含召唤效果的牌支持 1–12 张奥斯提效果牌。全池与初始牌组分别统计。",
            "1–12 Osty cards per card with Summon. Checked separately for the pool and starters."),
        SlySupport => T("每张可弃牌的牌支持 1–12 张奇巧牌。全池与初始牌组分别统计。",
            "1–12 Sly cards per card allowing discard. Checked separately for the pool and starters."),
        DerivativeSupply => T("按产出效果计数，每项支持 1–12 次引用。停用后允许共享同一来源，仍需存在兼容的产出，消耗堆引用须有保留消耗的来源。",
            "1–12 references per producing effect. Off allows sharing. Compatible sources remain required, including retained Exhaust for exhaust-pile references."),
        CommonProducers => T("停用允许任意稀有度提供衍生牌。不影响初始牌组单独检查。",
            "Off accepts any rarity for pool supply. Independent of the starter check."),
        StarterSupply => T("初始牌引用的衍生牌须能由初始牌组提供。停用仍检查全池。",
            "Starter references require local sources. Pool checks remain when disabled."),
        StarterResources => T("上限 0–12 张。能量超过所填值（0–5）、支付星星或星星 X 费都计入。",
            "0–12 starters above the energy threshold (0–5) or paying Stars, including Star X."),
        StarterStars => T("储君或终极混乱的每张产星初始牌支持 1–12 张付星初始牌。",
            "Regent or Ultimate Chaos. Allow 1–12 Star spenders per Star producer."),
        RegentFallback => T("常规修复失败时，允许用零费一星的 8 伤害或 7 格挡牌补位，仍遵守资源限制。",
            "Allow a 0-energy 1-Star card with 8 damage or 7 Block after ordinary repair fails. Resource limits still apply."),
        PoolAttempts => T("含首次生成，范围 1–8。停用仅生成一次。重试可能增加开局时间。",
            "1–8 including the first attempt. Off generates once. Retries can slow startup."),
        FinalReferenceFree => T("仅有一次尝试时，首次生成即生效。",
            "Applies immediately if only one attempt is allowed."),
        RepairPasses => T("各 1–8，乘以对应牌数得到总次数，衍生牌修复至少尝试 8 次。停用仅检查和绑定，保留独立的储君补位。",
            "1–8 times the corresponding pool size, minimum 8 for derivatives. Off keeps checks, binding and the separate Regent fallback."),
        CoverageThreshold => T("伤害和格挡门槛各 1–30，其他两项估值为 1–3000。仅用于计算初始攻防牌数。停用恢复原版门槛。",
            "Damage and Block 1–30, other values 1–3000. Used to count eligible starters. Off restores original thresholds."),
        NumericRoll => T("需开启玩法选项中的「数值随机」。成卡后按原值百分比抽取，升级和机制上限仍生效。概率合计不超过 100，各档上限依次不降低，最高 1000。过低会导致初始攻防保障无法满足，建议排除初始牌。",
            "Enable numeric randomization in Gameplay. Rolls after assembly, subject to upgrade and safety limits. Chances total ≤100, ordered bands ≤1000. Very low values can prevent starter coverage. Exclude starters to avoid this."),
        StartingCoverage => T("仅替换初始牌时使用，两项合计不超过 10。", "Only for replaced starters. Sum ≤ 10."),
        XQuota => T("每项 0–12，总下限不能高于特殊上限。无色仅限制普通 X 费。",
            "0–12 each. Total minimum ≤ special maximum. Only ordinary cap applies to Colorless."),
        FirstEffect or RequiresEffect or AfterEffect => T("按结算效果顺序检查。依赖绑定与目标要求始终有效。", "Checks operation order. Required links and targets still apply."),
        SupplyRatio => T("两项 1–90。按生成池中的卡牌数计算，同一张牌可兼有两类效果。", "1–90 each. Count cards, including those with both effects."),
        PoolQuota or StarterQuota => T("按牌统计，每张计一次。仅普通生成池。初始下限最多 10，全池下限最多 90。过严可能导致生成失败。", "Count regular cards once each. Starter minimum ≤10, pool minimum ≤90. Tight quotas may fail."),
        Acceptance => T("0–100%。按成卡模板费筛选，含指定效果时额外独立判定。不会取消其他检查。", "0–100%. Independent test by template cost when the effect is present."),
        FamilyBias or VariantBias or FamilyPair or VariantPair => T("1–500%。按抽取时的费用预算和牌类匹配。多项相乘。", "1–500%. Based on sampling budget and type. Matching weights multiply."),
        ForceExhaust => T("能力牌除外。停用后仍可能随机获得消耗。", "Powers are exempt. Random Exhaust is independent."),
        RarityCount or CostCount or NonPowerCount or PowerCount => T(
            "每档 1–500，100 为原始权重的 100%。从卡池最少效果数起逐档增加，第五档含更多。各项倍率相乘。",
            "1–500 per band. 100 is neutral. Starts at the catalog minimum, last band includes higher counts. Weights multiply."),
        LineLimit => T("1–16 行，按原版中文效果分行统计。过低可能导致无法生成合法卡池。",
            "1–16 effect lines using original Chinese line breaks. Tight limits can prevent a legal pool."),
        NativeCount => T("按原卡数量加权。分别设置相同稀有度与全库的每张参考权重（1–100）。停用后各档等权。",
            "Weights per native card of the same rarity and across all rarities (1–100). Off gives equal bands."),
        SharedCount => T("替代原卡参考权重。依次为战士同稀有度、战士全库、本库同稀有度、本库全部、每档保底（1–100）。",
            "Replaces native prior. Ironclad same rarity/all, own same rarity/all, flat addition (1–100)."),
        DebtBonus => T("前三项范围 0–100，计划总数上限 1–8。", "First three values 0–100, total cap 1–8."),
        ConditionBonus or SkillBonus => T("预留 1–4 项，总数上限 1–8。仍需补全必要的触发效果。",
            "Reserve 1–4, total cap 1–8. Required trigger payoffs still apply."),
        PlannedRange => T("1–8 项。仅调整初始计划。触发后续、补偿和应急生成可能改变实际数量。",
            "1–8 planned effects. Linked effects, compensation and emergency cards can change the final count."),
        DenseReroll => T("按成卡显示行数判断（1–16 行，概率 0–100%）。", "Printed lines 1–16, chance 0–100%."),
        UltimateBonus => T("两次概率各 0–100%，上限 1–8 项。", "Two chances of 0–100%, cap 1–8."),
        AdaptiveCount => T("每隔 1–100 次重复，数量上限 1–8。", "Interval 1–100 duplicates, caps 1–8."),
        FamilyWeight or VariantWeight => T("范围 1–100%。100% 表示不降低权重。", "1–100%. 100% keeps the original weight."),
        AggressiveFloor => T("每张牌独立判定，概率 0–100%。", "Rolled per card, 0–100%."),
        SingletonLimit => T("上限 1–16。每张牌结算后只能前往一个位置，此限制始终有效。",
            "Limit 1–16. A card can still have only one destination after resolution."),
        _ => T("上限 1–16。其他重复限制与必要机制仍生效。", "Limit 1–16. Other limits and required mechanics still apply.")
    };

    private static TItem[] Change<TItem>(TItem[] source, int index, TItem? updated) where TItem : class
    {
        var result = source.ToList();
        if (index < 0) result.Add(updated!);
        else if (updated is null) result.RemoveAt(index);
        else result[index] = updated;
        return result.ToArray();
    }

    private void EditPolicy(int index, GenerationPolicy p)
    {
        BeginDetail();
        var bar = new HBoxContainer();
        _content.AddChild(bar);
        var (enabled, pool, pools) = ScopeBar(bar, p.Enabled, p.Pool);
        if (p.Key is "FuelRoll" or "ChangeCount") pool.Disabled = true;
        var templates = Templates(SectionOf(p)).ToArray();
        if (index < 0 && templates.Length > 1)
            Choice("Kind", T("规则类型", "Type"), templates.Select(PolicyTitle),
                Array.FindIndex(templates, t => t.Kind == p.Kind && t.Key == p.Key),
                i =>
                {
                    var template = templates[i];
                    var global = template.Key is "FuelRoll" or "ChangeCount";
                    EditPolicy(index, template with
                    {
                        Pool = global ? null : p.Pool, Enabled = p.Enabled, Waive = !global && p.Waive
                    });
                });

        var spec = p.Key is { } key ? GenerationParameters.Specs[key] : null;
        var hint = Paragraph();
        hint.Text = spec is null ? Guidance(p.Kind) : spec.Off is null
            ? T("停用时使用原版参数。", "Uses original values when disabled.")
            : T("停用时取消这项调节。", "Disables this adjustment.");
        if (spec?.Mode == "weights") hint.Text += T(" 至少有一项权重大于零。", " At least one positive weight.");
        if (spec?.Mode == "ordered") hint.Text += T(" 数值须从小到大。", " Use nondecreasing values.");
        if (spec?.Mode == "strict") hint.Text += T(" 各项必须依次增大。", " Use strictly increasing values.");
        if (spec?.Mode == "interval") hint.Text += T(" 下限不得超过上限。", " Min must not exceed max.");
        if (spec?.Mode == "sum") hint.Text += T(" 合计不得超过 100。", " Total must not exceed 100.");

        if (spec?.Mode == "ordered")
            hint.Text += T(" 相邻两项的差值是该档概率，剩余概率归最后一档。", "Differences give the bucket chances. The remainder goes to the final bucket.");


        var preview = Paragraph();
        var error = Paragraph();
        var actions = new HBoxContainer();
        var save = new Button { Name = "Save", Text = SaveTitle, CustomMinimumSize = new Vector2(146, 50) };
        Accent(save);
        actions.AddChild(save);
        var values = new VBoxContainer();
        var inputs = new List<LineEdit>();
        var fields = spec?.Fields.Select(Field).ToArray() ?? FieldNames(p.Kind);
        var switches = new List<CheckButton>();
        var feedback = p.Kind == FeedbackV1;
        var details = new VBoxContainer();
        if (feedback)
        {
            var main = new HBoxContainer();
            values.AddChild(main);
            inputs.Add(Number(main, "Value0", fields[0], p.Values[0]));
            var more = Switch("FeedbackDetails", T("高级设置", "Advanced"), false, main);
            more.Toggled += on => details.Visible = on;
            details.Visible = false;
            var help = Paragraph();
            help.Text = T("前四项留空跟随均衡度，填 0–150 可单独覆盖。配套补偿为 0 时不参与比较。目标频率 1–500%，平滑量 1–1000（50 表示半张牌）。权重上限各 100–10000%。",
                "First four fields follow the index when blank. Override at 0–150. Zero excludes companion boosts. Target 1–500%, prior 1–1000 (50 = half a card), caps 100–10000%.");
            details.AddChild(help);
        }
        if (!feedback && fields.Length > 5)
            Fold(values, details, T($"详细参数 · {fields.Length} 项", $"Parameters · {fields.Length}"),
                fields.Any(field => _term.Length > 0 && Contains(field, _term)));
        else values.AddChild(details);
        foreach (var group in fields.Skip(inputs.Count).Chunk(spec is not null ? 1 : 2))
        {
            var row = new HBoxContainer();
            details.AddChild(row);
            foreach (var label in group)
            {
                if (spec?.Mode == "switch")
                {
                    var i = switches.Count;
                    switches.Add(Switch("Flag" + i, label, p.Values[i] != 0, row));
                    continue;
                }
                var value = p.Values[inputs.Count];
                var pos = inputs.Count;
                var input = Number(row, "Value" + pos, label, value < 0 ? null : value);
                inputs.Add(input);
                if (spec is not null)
                {
                    input.MaxLength = 8;
                    row.AddChild(new Label { Text = $"  {spec.Min[pos]}–{spec.Max[pos]}  " + T("原版 ", "Original ") + spec.Defaults[pos] });
                }
            }
        }
        void Refresh()
        {
            p = p with { Values = switches.Count > 0 ? switches.Select(s => s.ButtonPressed ? 1 : 0).ToArray() : inputs.Select((input, i) =>
                feedback && i is >= 1 and <= 4 && input.Text.Length == 0 ? -1 :
                int.TryParse(input.Text, out var n) && n >= 0 ? n : -2).ToArray() };
            error.Text = p.Valid ? "" : T("请检查数值范围和上下限。", "Check ranges and limits.");
            preview.Text = p.Valid && spec is null ? Describe(p) : "";
            if (p.Pool.HasValue && p.Valid)
            {
                var global = p with { Pool = null };
                var inherits = _settings.Current(CurrentName).Policies!.Where((_, i) => i != index)
                    .Any(o => o.Enabled && global.SameScope(o));
                preview.Text = ScopePreview(p.Enabled, p.Waive, inherits, preview.Text);
            }
            preview.Visible = preview.Text.Length > 0;
        }
        var waive = Switch("Waive", T("仅本池豁免同一条全局规则", "Exempt this pool from the same global rule"), p.Waive);
        waive.Visible = p.Pool.HasValue;
        waive.Toggled += on => { p = p with { Waive = on }; Refresh(); };
        foreach (var input in inputs) input.TextChanged += _ => Refresh();
        foreach (var flag in switches) flag.Toggled += _ => Refresh();
        enabled.Toggled += on => { p = p with { Enabled = on }; Refresh(); };
        pool.ItemSelected += i =>
        {
            waive.Visible = pools[i].HasValue;
            if (!waive.Visible) waive.ButtonPressed = false;
            p = p with { Pool = pools[i] }; Refresh();
        };
        var pickers = new List<OptionButton>();
        if (p.Effect is { } effect)
            EffectPicker("Effect", T("效果", "Effect"), effect, e => p = p with { Effect = e }, pickers, save, preview, Refresh);
        if (p.Partner is { } partner)
            EffectPicker("Partner", T("配套效果", "Partner"), partner, e => p = p with { Partner = e }, pickers, save, preview, Refresh);
        if (p.Contextual)
        {
            var types = Enum.GetValues<GeneratedCardType>();
            var rarities = Enum.GetValues<GeneratedRarity>();
            Choice("Type", T("牌类", "Type"), [T("不限", "Any"), .. types.Select(CardType)],
                p.Type is { } type ? Array.IndexOf(types, type) + 1 : 0,
                i => { p = p with { Type = i == 0 ? null : types[i-1] }; Refresh(); });
            Choice("Rarity", T("稀有度", "Rarity"), [T("不限", "Any"), .. rarities.Select(Rarity)],
                p.Rarity is { } r ? Array.IndexOf(rarities, r) + 1 : 0,
                i => { p = p with { Rarity = i == 0 ? null : rarities[i-1] }; Refresh(); });
            Choice("Cost", T("费用", "Cost"), [T("不限", "Any"), .. Enumerable.Range(-1, 6).Select(Budget)],
                p.Cost + 2 ?? 0, i => { p = p with { Cost = i == 0 ? null : i-2 }; Refresh(); });
        }
        else if (p.Rarity is { } rarity)
            Choice("Rarity", T("稀有度", "Rarity"), Enum.GetValues<GeneratedRarity>().Select(Rarity), (int)rarity,
                i => { p = p with { Rarity = (GeneratedRarity)i }; Refresh(); });
        if (!p.Contextual && p.Cost is { } cost)
            Choice("Cost", T("费用预算", "Budget"), Enumerable.Range(-1, 6).Select(Budget), cost + 1,
                i => { p = p with { Cost = i - 1 }; Refresh(); });
        _content.AddChild(values);
        if (p.Kind == NumericRoll)
        {
            var exclude = Switch("ExcludeStarters", T("排除初始牌", "Exclude starters"), p.ExcludeStarters);
            exclude.Toggled += on => { p = p with { ExcludeStarters = on }; Refresh(); };
        }
        _content.AddChild(preview);
        _content.AddChild(hint);
        _content.AddChild(error);
        _footer.AddChild(actions);
        void Commit(GenerationPolicy? updated)
        {
            var slot = _settings.Current(CurrentName);
            if (updated is not null && slot.Policies!.Where((_, i) => i != index).Any(updated.SameScope))
            {
                error.Text = T("已有相同范围的规则，请编辑已有条目。", "This rule already exists for the selected scope.");
                return;
            }
            if (index < 0) _selection = "EditPolicy" + slot.Policies!.Length;
            SaveOptions(slot with { Policies = Change(slot.Policies!, index, updated) });
        }
        save.Pressed += () => { Refresh(); if (p.Valid) Commit(p); };
        if (OriginalPolicy(p) is { } original && !IsDefault(p, original))
            ActionButton(actions, "Reset", T("恢复默认", "Restore default"), () => Commit(original));
        else if (index >= 0 && p.OriginalId is null)
            ActionButton(actions, "Delete", T("删除规则", "Delete rule"), () => Commit(null));
        if (index >= 0 && p.Key is not ("FuelRoll" or "ChangeCount"))
            ActionButton(actions, "CopyRule", T("复制到卡池", "Copy to pool"), () =>
            {
                var existing = _settings.Current(CurrentName).Policies!;
                var available = pools.FirstOrDefault(target => target.HasValue
                    && !existing.Any((p with { Pool = target }).SameScope));
                if (available is null)
                {
                    error.Text = T("所有卡池已有对应条目。", "Every pool has this rule.");
                    return;
                }
                BeginDetail(true);
                _heading.AddChild(Caption(Heading(SectionOf(p)), 30, Gold));
                EditPolicy(-1, p with { Pool = available, OriginalId = null, Enabled = true, Waive = false });
            });
        ActionButton(actions, "Cancel", T("取消", "Cancel"), () => Browse(""));
        Refresh();
    }
}
