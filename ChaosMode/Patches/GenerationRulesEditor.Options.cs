using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Localization;
using Godot;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor
{
    private string OnOff(bool value) => value ? T("开", "On") : T("关", "Off");

    private string OptionTitle(PlayOption key) => key switch
    {
        PlayOption.UltimateChaos => UltimateName,
        PlayOption.NumericBalanceOptimization => T("数值平衡优化", "Balanced values"),
        PlayOption.NumericRandomMode => T("数值随机", "Numeric randomization"),
        PlayOption.BiweeklyBalanceAdjustments => T("双周平衡调整", "Biweekly balance adjustments"),
        PlayOption.AddGeneratedCards => T("添加生成牌", "Generated cards"),
        PlayOption.PreserveOriginalCards => T("保留原版卡牌", "Keep original cards"),
        PlayOption.ReplaceStartingCards => T("替换初始牌", "Replace starters"),
        PlayOption.StarterRelics => T("适配初始牌相关遗物", "Adapt starter relics"),
        PlayOption.InitialArrow => T("战斗开始时补足一个箭槽", "Start combat with at least one arrow"),
        _ => T("随时编辑卡牌", "Anytime card editing")
    };

    private void Note(string value)
    {
        var label = Paragraph();
        label.Text = value;
        _content.AddChild(label);
    }

    private void SaveOptions(GenerationPreset updated)
    {
        if (_settings.IsOriginal)
            NamePreset(true, replacement: updated);
        else
            Apply(_settings.Replace(updated), T("已保存。", "Saved. "));
    }

    private HBoxContainer Actions(Action save, Action? back = null)
    {
        var bar = new HBoxContainer();
        _footer.AddChild(bar);
        ActionButton(bar, "Save", _settings.IsOriginal ? T("保存为副本", "Save as copy") : T("保存", "Save"), save);
        ActionButton(bar, "Cancel", T("返回", "Back"), back ?? (() => Browse("")));
        return bar;
    }

    private readonly Dictionary<string, string> _profileNames = new(StringComparer.Ordinal);

    private string SourceName(string id)
    {
        if (id == PoolSource.Self) return T("自身", "Self");
        if (id == PoolSource.All) return T("全部来源", "All");
        if (!ComponentApi.TryGetProfileRequest(id, false, out var request)) return id + T("（未加载）", " (unavailable)");
        if (ComponentProfileRequest.BuiltInId(request.Character) == id) return NativePool(request.Character);
        if (_profileNames.TryGetValue(id, out var label)) return label;
        var registration = ExternalComponentCharacterApi.RegisteredCharacters.FirstOrDefault(r => r.ProfileId == id);
        var shortId = id.Split(':')[^1];
        foreach (var key in new[] { shortId, registration?.EnergyIconPrefix })
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var character = ModelDb.AllCharacters.FirstOrDefault(c =>
                c.Id.Entry.Equals(key, StringComparison.OrdinalIgnoreCase));
            var entry = character?.Id.Entry ?? key.ToUpperInvariant();
            if (LocString.Exists("characters", entry + ".title"))
                return _profileNames[id] = new LocString("characters", entry + ".title").GetFormattedText();
        }
        return _profileNames[id] = shortId.Capitalize();
    }

    private string SourceSummary(PoolSource mapping)
    {
        var sources = string.Join(T("、", ", "), mapping.Sources.Select(SourceName));
        if (mapping.RandomCount == 0) return sources;
        var draw = T($"随机 {mapping.RandomCount} 个", $"{mapping.RandomCount} random");
        if (mapping.Sources.Length == 0) return draw;
        return mapping.SampleOnly ? draw + T("（候选）", " from ") + sources : sources + " + " + draw;
    }

    private void EditSource(GenerationPreset preset, PoolSource mapping)
    {
        BeginDetail();
        var own = mapping.Target.ProfileId;
        var mode = mapping.RandomCount > 0 ? (mapping.SampleOnly ? 4 : 3) : mapping.Sources.Contains(PoolSource.All) ? 2 :
            mapping.Ids().SequenceEqual([own]) ? 0 : 1;
        var options = new VBoxContainer();
        var countRow = new HBoxContainer();
        var sourceHelp = Paragraph();
        void Update()
        {
            options.Visible = mode is 1 or 3 or 4;
            sourceHelp.Visible = mode is 3 or 4;
            countRow.Visible = mode is 3 or 4;
        }
        Choice("SourceMode", Pool(mapping.Target), [T("自身", "Self"), T("指定来源（可多选）", "Selected sources"),
            T("全部来源", "All"), T("指定来源 + 随机追加", "Selected + random"), T("仅从候选中随机抽取", "Sample shortlist")], mode, i => { mode = i; Update(); });
        sourceHelp.Text = T("随机追加会保留勾选的角色，从其余已加载角色中不重复抽取，数量不足时取全部剩余角色。仅从候选抽取时，勾选项是候选范围，留空表示全部。开局确定，续局沿用。无可用来源时使用自身。",
            "Random additions keep checked sources, then draw up to the requested number from the rest without duplicates. Shortlist mode draws only from checked sources (empty = all). Fixed at run start. Falls back to Self.");
        _content.AddChild(sourceHelp);
        _content.AddChild(countRow);
        var count = Number(countRow, "RandomCount", T("抽取来源数", "Number of sources"), Math.Max(1, mapping.RandomCount));
        _content.AddChild(options);
        var selected = mapping.Ids();
        var boxes = new Dictionary<string, CheckBox>();
        foreach (var id in PoolSource.AvailableIds().Concat(selected).Where(id => id != PoolSource.All).Distinct())
        {
            var box = new CheckBox { Name = "Source" + boxes.Count,
                Text = id == own ? Pool(mapping.Target) + T("（自身）", " (Self)") : SourceName(id),
                ButtonPressed = selected.Contains(id) };
            options.AddChild(box);
            boxes[id] = box;
        }
        Update();
        var error = Paragraph();
        _content.AddChild(error);
        Actions(() =>
        {
            var picked = boxes.Where(x => x.Value.ButtonPressed).Select(x => x.Key).ToArray();
            var n = int.TryParse(count.Text, out var parsed) ? parsed : 0;
            if (mode == 1 && picked.Length == 0 || mode is 3 or 4 && (n is < 1 or > 128 || mode == 4 && picked.Length > 0 && n > picked.Length))
            {
                error.Text = T("请选择来源，或检查随机抽取数量。", "Select sources or check the number to draw.");
                return;
            }
            var result = preset.Pools!.Where(p => p.Target != mapping.Target).ToList();
            if (mode == 0 && mapping.Target.Native is null && preset.Gameplay!.UltimateChaos)
                result.Add(new(mapping.Target, [PoolSource.Self]));
            if (mode != 0) result.Add(new(mapping.Target, mode == 2 ? [PoolSource.All] : picked, mode is 3 or 4 ? n : 0, mode == 4));
            SaveOptions(preset with { Pools = result.ToArray() });
        });
    }

    private CheckButton Switch(string name, string title, bool active, Node? parent = null)
    {
        var button = new CheckButton { Name = name, Text = title, ButtonPressed = active,
            SizeFlagsHorizontal = SizeFlags.ExpandFill };
        (parent ?? _content).AddChild(button);
        return button;
    }

    private void Gameplay()
    {
        BeginDetail();
        var preset = _settings.Current(CurrentName);

        Note(T("终极混乱整组切换会重设来源、生成参数和初始箭槽。只混合组件可直接编辑卡池来源。",
            "Switching Ultimate resets sources, style and arrows. To just mix components, edit Sources."));
        var checks = new Dictionary<PlayOption, CheckButton>();
        var states = new Dictionary<PlayOption, Label>();
        GenerationPreset Read()
        {
            var changed = preset.WithMode(checks[PlayOption.UltimateChaos].ButtonPressed);
            var gameplay = changed.Gameplay!;
            foreach (var (key, box) in checks) gameplay = gameplay.Set(key, box.ButtonPressed);
            return changed with { Gameplay = gameplay };
        }
        void Preview()
        {
            var actual = Read().Resolve(ChaosModSettings.Shortcuts).Gameplay!;
            foreach (var (key, label) in states)
                label.Text = (ChaosModSettings.Shortcuts.ContainsKey(key) ? T("覆写 · ", "Override · ") : T("生效 · ", "Effective · "))
                    + OnOff(actual.Get(key));
        }
        foreach (var key in Enum.GetValues<PlayOption>())
        {
            if (key == PlayOption.AnytimeCardEditing && !ChaosSettingsToggle.IsCardTinkeringLoaded) continue;
            var row = new HBoxContainer();
            _content.AddChild(row);
            checks[key] = Switch("Play" + key, OptionTitle(key), preset.Gameplay!.Get(key), row);
            row.AddChild(states[key] = new Label());
            checks[key].Toggled += on =>
            {
                if (key == PlayOption.UltimateChaos) checks[PlayOption.InitialArrow].ButtonPressed = on;
                Preview();
            };
        }
        Preview();
        Actions(() => SaveOptions(Read()));
    }

    private void Parameters()
    {
        BeginDetail();
        var preset = _settings.Current(CurrentName);
        var style = preset.Style!;
        Note(T("以下参数随预设保存。终极混乱的角色平衡、升级和关键词仍由玩法选项中的模式决定。",
            "Style is saved in the preset. Ultimate gameplay controls character balancing, upgrades and keywords."));
        var shell = Switch("SharedShell", T("按来源库选取卡牌外形和效果数量分布", "Use source shells and count distribution"), style.SharedShell);
        var naming = Switch("SharedNames", T("使用来源库命名", "Use source name corpus"), style.SharedNames);
        var costs = Switch("SharedCosts", T("采用跨职业费用分布", "Use shared cost distribution"), style.SharedCosts);
        var resources = Switch("SharedResources", T("所有职业可抽到蓝星费用", "Star costs for all characters"), style.SharedResources);
        var extra = Switch("ExtraEffects", T("允许终极混乱的追加效果规则", "Enable the extra effect rule"), style.ExtraEffects);
        var discount = Switch("Discount", T("高费牌随机减费（最低 1 费）", "Discount high costs down to 1"), style.Discounts.Length > 0);
        HBoxContainer Row()
        {
            var row = new HBoxContainer();
            _content.AddChild(row);
            return row;
        }
        var discountRow = new VBoxContainer();
        _content.AddChild(discountRow);
        var pairs = new[] { new HBoxContainer(), new HBoxContainer() };
        foreach (var pair in pairs) discountRow.AddChild(pair);
        var discounts = style.Discounts.Length == 0 ? GenerationStyle.For(true).Discounts : style.Discounts;
        var discountInputs = new[] { T("2 费 %", "2 %"), T("3 费 %", "3 %"), T("4+ 费 %", "4+ %"), T("再减 %", "Again %") }
            .Select((title, i) => Number(pairs[i / 2], "Discount" + i, title, discounts[i])).ToArray();
        discountRow.Visible = discount.ButtonPressed;
        discount.Toggled += on => discountRow.Visible = on;
        var weights = Row();
        var strength = Number(weights, "Strength", T("可缩放收益 %", "Reward %"), style.StrengthPercent);
        var osty = Number(weights, "Osty", T("奥斯提相关权重 %", "Osty weight %"), style.OstyPercent);
        var stars = Row();
        var every = Number(stars, "StarEvery", T("非初始牌蓝星概率 1 /", "Star chance 1 /"), style.StarEvery);
        var drop = Number(Row(), "StarXDrop", T("取消蓝星 X 费 %", "Drop Star X %"), style.StarXDrop);

        var error = Paragraph();
        _content.AddChild(error);
        static int Value(LineEdit input) => int.TryParse(input.Text, out var n) ? n : -1;
        Actions(() =>
        {
            var next = new GenerationStyle(shell.ButtonPressed, naming.ButtonPressed, costs.ButtonPressed,
                resources.ButtonPressed, extra.ButtonPressed, discount.ButtonPressed ? discountInputs.Select(Value).ToArray() : [],
                Value(strength), Value(every), Value(drop), Value(osty));
            if (!next.Valid)
            {
                error.Text = T("概率 0–100，收益 1–300，奥斯提权重 1–500，分母 1–100。",
                    "Check probabilities (0–100), reward 1–300, Osty 1–500 and denominator 1–100.");
                return;
            }
            SaveOptions(preset with { Style = next });
        });
    }
}
