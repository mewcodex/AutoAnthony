using ChaosCardGenerator;
using Godot;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor
{
    private const string GlobalScope = "";
    private readonly HBoxContainer _tags = new() { Name = "QuickFilters" };
    private readonly Button _magnifier = new() { Name = "GlobalSearch", CustomMinimumSize = new(52, 50) };
    private bool _global, _changedOnly;
    private string? _category, _role, _kind, _effectType;

    private void AddSearch(Node side)
    {
        var line = new HBoxContainer();
        line.AddThemeConstantOverride("separation", 6);
        side.AddChild(line);
        _query.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _query.AddThemeFontSizeOverride("font_size", 22);
        _query.TextChanged += input =>
        {
            if (!_query.Editable) return;
            _term = input.Trim();
            RefreshFilters();
        };
        line.AddChild(_query);
        line.AddChild(_magnifier);
        _magnifier.Draw += () =>
        {
            var center = _magnifier.Size / 2 - new Vector2(3, 3);
            var color = _global || _magnifier.IsHovered() ? Gold : Cream;
            _magnifier.DrawArc(center, 10, 0, Mathf.Tau, 40, color, 3, true);
            _magnifier.DrawLine(center + new Vector2(7, 7), center + new Vector2(16, 16), color, 4, true);
        };
        _magnifier.Pressed += ToggleGlobal;
    }

    private void UpdateSearchMode()
    {
        _query.Editable = _global || _task != TaskPage.Presets;
        _query.PlaceholderText = _global ? T("全局搜索", "Search all") :
            _query.Editable ? T("筛选当前列表", "Filter list") : T("全局搜索 →", "Search all →");
        _magnifier.TooltipText = _global ? T("返回当前页", "Back to page") : T("全局搜索", "Search all pages");
        _magnifier.AddThemeStyleboxOverride("normal", _global ? Ribbon() : Ink("26383df0"));
        _magnifier.QueueRedraw();
    }

    private void ToggleGlobal()
    {
        _global = !_global;
        ClearTags();
        RefreshFilters();
        if (_query.Editable) _query.GrabFocus();
    }

    private void ClearTags()
    {
        _role = _category = _kind = _effectType = null;
        _changedOnly = false;
    }

    private void ClearFilters()
    {
        _query.Text = _term = "";
        ClearTags();
        RefreshFilters();
    }

    private void RefreshFilters()
    {
        _selection = "";
        _page = 0;
        ShowList();
    }

    private Entry[] Search(Entry[] catalog)
    {
        var candidates = _global ? catalog : catalog.Where(e => e.Page == _task).ToArray();
        if (_term.Length == 0) return candidates;
        var words = _term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(word => (word,
                aliases: _sources.Keys.Where(effect => Matches(effect, word)).ToHashSet())).ToArray();
        int Score(Entry e)
        {
            var score = 0;
            foreach (var (word, aliases) in words)
            {
                if (e.First is { } first && !e.Second.HasValue && Contains(Title(first), word)) continue;
                if (Contains(e.Name, word)) score++;
                else if (Contains(e.Summary, word) || Contains(e.Keywords, word)) score += 2;
                else if (Contains(Category(e), word) || Contains(e.Scope, word) ||
                    Contains(e.State, word) || Contains(PageName(e.Page), word)) score += 3;
                else if (e.First is { } a && aliases.Contains(a) || e.Second is { } b && aliases.Contains(b)) score += 4;
                else return -1;
            }
            return score;
        }
        return candidates.Select(e => (Entry: e, Score: Score(e))).Where(r => r.Score >= 0)
            .OrderBy(r => r.Score).Select(r => r.Entry).ToArray();
    }

    private string CategoryTitle(ComponentCategory type) => type switch
    {
        ComponentCategory.Trigger => T("触发", "Trigger"),
        ComponentCategory.Damage => T("伤害", "Damage"),
        ComponentCategory.Defense => T("防御", "Defense"),
        ComponentCategory.Resource => T("资源", "Resource"),
        ComponentCategory.CardManipulation => T("卡牌操作", "Card handling"),
        ComponentCategory.Status => T("状态", "Status"),
        ComponentCategory.Orb => T("充能球", "Orb"),
        ComponentCategory.Summon => T("召唤", "Summon"),
        ComponentCategory.Growth => T("成长", "Growth"),
        ComponentCategory.Keyword => T("关键词", "Keyword"),
        ComponentCategory.Modifier => T("修饰", "Modifier"),
        ComponentCategory.Negative => T("负面", "Negative"),
        _ => T("其他", "Other")
    };

    private void Facet(Node parent, string name, string title, string? selected, IEnumerable<string?> values,
        Func<string, string> label, Action<string?> set)
    {
        var counts = values.OfType<string>().GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        if (selected is null && counts.Count <= 1) return;
        var keys = counts.Keys.ToList();
        // Keep an active choice removable even when a subsequent edit or keyword leaves no match.
        if (selected is not null && !counts.ContainsKey(selected)) keys.Add(selected);
        var choice = new OptionButton { Name = name, FitToLongestItem = false, ClipText = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new(120, 46) };
        choice.AddThemeFontSizeOverride("font_size", 22);
        choice.AddItem(title);
        foreach (var key in keys) choice.AddItem($"{label(key)}   {counts.GetValueOrDefault(key)}");
        choice.Select(selected is null ? 0 : keys.IndexOf(selected) + 1);
        if (selected is not null) choice.AddThemeColorOverride("font_color", Gold);
        choice.ItemSelected += i =>
        {
            set(i == 0 ? null : keys[(int)i - 1]);
            RefreshFilters();
        };
        parent.AddChild(choice);
    }

    private void CategoryFilter(Entry[] matches) =>
        Facet(_filter, "ResultCategory", T("全部分类", "All categories"), _category,
            matches.Select(Category), s => s, value => { ClearTags(); _category = value; });

    private Entry[] QuickFilters(Entry[] matches)
    {
        bool Role(Entry e) => _role is null || e.Role == _role;
        bool Kind(Entry e) => _kind is null || e.Component?.Kind.ToString() == _kind;
        bool Effect(Entry e) => _effectType is null || e.Component?.Category?.ToString() == _effectType;
        bool Edited(Entry e) => !_changedOnly || e.Edited;
        if (!_global || _category is not null)
        {
            var components = _global ? _category == PageName(TaskPage.Components) : _task == TaskPage.Components;
            if (components)
                matches = matches.OrderBy(e => e.Component?.RoleOrder ?? int.MaxValue)
                    .ThenBy(e => _term.Length == 0 ? e.Component?.Kind : null)
                    .ThenBy(e => _term.Length == 0 ? e.Component?.Category : null).ToArray();
            Facet(_tags, "FilterRole", components ? T("全部角色", "All characters") : T("适用卡池", "Rule scope"),
                _role, matches.Where(e => Kind(e) && Effect(e) && Edited(e)).Select(e => e.Role),
                s => s == GlobalScope ? T("全局规则", "Global") : SourceName(s), s => _role = s);
            if (components)
            {
                Facet(_tags, "FilterKind", T("组件类型", "Component type"), _kind,
                    matches.Where(e => Role(e) && Effect(e) && Edited(e)).Select(e => e.Component?.Kind.ToString()),
                    s => KindTitle(Enum.Parse<ComponentKind>(s)), s => _kind = s);
                Facet(_tags, "FilterEffect", T("效果分类", "Effect category"), _effectType,
                    matches.Where(e => Role(e) && Kind(e) && Edited(e)).Select(e => e.Component?.Category?.ToString()),
                    s => CategoryTitle(Enum.Parse<ComponentCategory>(s)), s => _effectType = s);
            }
        }
        var rows = matches.Where(e => Role(e) && Kind(e) && Effect(e)).ToArray();
        var changes = rows.Count(e => e.Edited);
        if (_changedOnly || changes > 0 && changes < rows.Length)
        {
            var button = new Button { Name = "ChangedOnly", ToggleMode = true, ButtonPressed = _changedOnly,
                Text = T($"仅已修改   {changes}", $"Edited   {changes}") };
            button.AddThemeFontSizeOverride("font_size", 22);
            if (_changedOnly) button.AddThemeColorOverride("font_pressed_color", Gold);
            button.Pressed += () => { _changedOnly = !_changedOnly; RefreshFilters(); };
            _tags.AddChild(button);
        }
        if (_changedOnly || _category is not null || _role is not null || _kind is not null || _effectType is not null)
            ActionButton(_tags, "ClearFilters", T("清除", "Clear"), ClearFilters);
        _tags.Visible = _tags.GetChildCount() > 0;
        return rows.Where(Edited).ToArray();
    }
}
