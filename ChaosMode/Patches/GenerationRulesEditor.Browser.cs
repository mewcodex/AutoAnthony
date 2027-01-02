using ChaosCardGenerator;
using Godot;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor
{
    private const int PageSize = 30;
    private Entry[]? _entries;
    private TaskPage _task = TaskPage.Rules;
    private Section _rules = Section.Exclusions, _advanced = Section.Shell;
    private int _page;
    private string _selection = "", _term = "";
    private Button? _selected;

    private static string Symbol(TaskPage page) => page switch
    {
        TaskPage.Presets => "top_bar/top_bar_deck",
        TaskPage.Sources => "top_bar/top_bar_map",
        TaskPage.Components => "map/icons/map_chest",
        TaskPage.Rules => "top_bar/top_bar_floor",
        TaskPage.Gameplay => "map/icons/map_rest",
        _ => "top_bar/top_bar_settings"
    };

    private void Navigate(TaskPage task)
    {
        _task = task;
        _global = false;
        ClearFilters();
    }

    private void Navigation(bool searching)
    {
        Clear(_navigation);
        foreach (var task in Enum.GetValues<TaskPage>())
        {
            var active = !searching && _task == task;
            var tab = new Button { Name = "Nav" + task, Text = "  " + PageName(task), Icon = Icon(Symbol(task)),
                ExpandIcon = true, Alignment = HorizontalAlignment.Left, CustomMinimumSize = new(0, 62) };
            tab.AddThemeConstantOverride("icon_max_width", 44);
            tab.AddThemeFontSizeOverride("font_size", 26);
            if (active) Accent(tab);
            else tab.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
            tab.Pressed += () => Navigate(task);
            _navigation.AddChild(tab);
        }
    }

    private void Filter(Section section, Entry[] matches)
    {
        var groups = Enum.GetValues<Section>().Where(s => s != Section.Components &&
            (s >= Section.Shell) == (_task == TaskPage.Advanced)).ToArray();
        var choice = new OptionButton { Name = "Category", SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FitToLongestItem = false, ClipText = true };
        foreach (var g in groups)
        {
            var count = matches.Count(e => e.Group == g);
            choice.AddItem($"{Heading(g)}   {count}");
        }
        choice.Select(Array.IndexOf(groups, section));
        choice.ItemSelected += i =>
        {
            if (_task == TaskPage.Advanced) _advanced = groups[i];
            else _rules = groups[i];
            ClearTags();
            RefreshFilters();
        };
        _filter.AddChild(choice);
        ActionButton(_filter, "Add" + section, T("＋ 添加规则", "+ Add rule"), () =>
        {
            BeginDetail(true);
            _heading.AddChild(Caption(Heading(section), 30, Gold));
            if (section == Section.Exclusions) Edit(-1, new(GenerationEffect.ImmediateDraw, GenerationEffect.NextTurnDraw));
            else
            {
                var kind = section switch
                {
                    Section.Repeat => PolicyKind.EffectLimit,
                    Section.Count => PolicyKind.PlannedRange,
                    Section.Valuation => PolicyKind.EffectPrice,
                    _ => Templates(section).First().Kind
                };
                EditPolicy(-1, kind == PolicyKind.Parameter ? Templates(section).First() : NewPolicy(kind));
            }
        });
    }

    private void ShowList()
    {
        _status.Text = _settings.IsOriginal ? T("内置预设 · 修改时另存副本", "Built-in preset · Changes are saved to a copy") : "";
        var searching = _global;
        UpdateSearchMode();
        Navigation(searching);
        foreach (var node in new Node[] { _filter, _tags, _list, _pages }) Clear(node);
        _selected = null;
        _results.ScrollVertical = 0;
        BeginDetail(true);
        if (!searching && _task == TaskPage.Presets)
        {
            _tags.Hide();
            Manage();
            return;
        }
        var section = _task == TaskPage.Advanced ? _advanced : _rules;
        var catalog = _entries ??= Catalog().ToArray();
        var matches = Search(catalog);
        Entry[] rows;
        if (_global)
        {
            _filter.AddChild(Caption(T("全局搜索", "Search all"), 28, Gold));
            CategoryFilter(matches);
            rows = matches.Where(e => _category is null || Category(e) == _category).ToArray();
            ActionButton(_filter, "ExitGlobal", T("返回当前页", "Back to page"), ToggleGlobal);
        }
        else
        {
            if (_task is TaskPage.Rules or TaskPage.Advanced) Filter(section, matches);
            else _filter.AddChild(Caption(PageName(_task), 30, Gold));
            rows = matches.Where(e => e.Group is null || e.Group == section).ToArray();
        }
        rows = QuickFilters(rows);
        _filter.AddChild(Caption(T($"{rows.Length} 项", $"{rows.Length} items"), 21, Ash));
        if (rows.Length == 0)
        {
            _list.AddChild(Caption(T("没有匹配的条目", "No entries"), 25, Ash));
            return;
        }
        var position = Array.FindIndex(rows, e => e.Id == _selection);
        _page = position >= 0 ? position / PageSize : Math.Min(_page, (rows.Length - 1) / PageSize);
        if (rows.Length > PageSize)
        {
            void Go(int delta) { _selection = ""; _page += delta; ShowList(); }
            if (_page > 0) ActionButton(_pages, "Previous", T("上一页", "Previous"), () => Go(-1));
            _pages.AddChild(Caption($"{_page + 1}  /  {(rows.Length + PageSize - 1) / PageSize}", 22, Ash));
            if ((_page + 1) * PageSize < rows.Length) ActionButton(_pages, "Next", T("下一页", "Next"), () => Go(1));
        }
        foreach (var row in rows.Skip(_page * PageSize).Take(PageSize))
        {
            var button = RowButton(row);
            _list.AddChild(button);
            button.Pressed += () => SelectEntry(row, button);
            if (row.Id == _selection || position < 0 && _selected is null) SelectEntry(row, button);
        }
        if (_selected is { } focus && position >= 0)
            Callable.From(() => { if (IsInstanceValid(focus) && focus.IsInsideTree()) _results.EnsureControlVisible(focus); }).CallDeferred();
    }

    private Button RowButton(Entry entry)
    {
        var row = new Button { Name = entry.Page == TaskPage.Components || entry.Page == TaskPage.Sources && entry.Picture is null ? "Item" + _list.GetChildCount() : entry.Id,
            CustomMinimumSize = new(0, 96), ToggleMode = true };
        row.AddThemeStyleboxOverride("normal", Ink("202a30c8"));
        row.AddThemeStyleboxOverride("pressed", Ribbon());
        row.AddThemeStyleboxOverride("hover_pressed", Ribbon());
        var card = Illustrations(entry).FirstOrDefault();
        if (card is not null)
        {
            var portrait = Portrait(card, 90);
            row.AddChild(portrait);
            portrait.Position = new Vector2(26, 13);
            portrait.Size = portrait.CustomMinimumSize;
        }
        var box = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        row.AddChild(box);
        box.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        box.OffsetLeft = card is null ? 24 : 132;
        box.OffsetRight = -24;
        box.Alignment = BoxContainer.AlignmentMode.Center;
        box.AddThemeConstantOverride("separation", 3);
        var component = entry.Page == TaskPage.Components;
        var name = Caption(component ? entry.Summary.Split('\n')[0] : entry.Name, 26, Cream);
        var subtitle = entry.Component is { } item
            ? ComponentSubtitle(entry, item)
            : Category(entry) + "   ·   " + entry.Scope;
        var info = Caption(subtitle +
            (entry.State is "" || entry.State == DefaultLabel ? "" : "   ·   " + entry.State), 21, Sea);
        foreach (var label in new[] { name, info })
        {
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            label.ClipText = true;
            box.AddChild(label);
        }
        row.Toggled += on => name.AddThemeColorOverride("font_color", on ? Gold : Cream);
        return row;
    }

    private IEnumerable<Art> Illustrations(Entry entry)
    {
        if (entry.Card is not null) return [entry.Card];
        var first = entry.First is { } a ? _art[a] : [];
        var second = entry.Second is { } b ? _art[b] : [];
        return first.Take(1).Concat(second).Concat(first.Skip(1)).Distinct().Take(2);
    }

    private static Control Portrait(Art card, float width)
    {
        var holder = new Control { CustomMinimumSize = new(width, width * .76f), MouseFilter = MouseFilterEnum.Ignore };
        foreach (var path in new[] { card.Path, "card/card_portrait_border_skill_s" })
        {
            var image = new TextureRect { Texture = Icon(path), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                MouseFilter = MouseFilterEnum.Ignore };
            holder.AddChild(image);
            image.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            if (path != card.Path)
            {
                image.OffsetLeft = image.OffsetTop = -width * .04f;
                image.OffsetRight = width * .04f;
                image.OffsetBottom = width * .085f;
            }
        }
        return holder;
    }

    private void SelectEntry(Entry entry, Button button)
    {
        if (_selected != null) _selected.ButtonPressed = false;
        _selected = button;
        button.ButtonPressed = true;
        _selection = entry.Id;
        BeginDetail(true);
        var title = new HBoxContainer();
        _heading.AddChild(title);
        var icon = entry.Picture ?? (entry.First is GenerationEffect.GainMaxHp or GenerationEffect.Vitality
            ? "top_bar/top_bar_heart" : Symbol(entry.Page));
        title.AddChild(new TextureRect { Texture = Icon(icon), CustomMinimumSize = new(66, 66),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
        var name = Caption(entry.Name, 31, Gold);
        name.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        name.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        title.AddChild(name);
        var context = entry.Component is { } component ? Classification(component) : Category(entry) + "   ·   " + entry.Scope;
        var category = Caption(context +
            (entry.State == DefaultLabel ? "   ·   " + DefaultLabel : ""), 23, Sea);
        category.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _heading.AddChild(category);
        _heading.AddChild(new Control { CustomMinimumSize = new(0, 4) });
        var examples = Illustrations(entry).ToArray();
        if (examples.Length > 0)
        {
            var gallery = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
            gallery.AddThemeConstantOverride("separation", 32);
            _content.AddChild(new Control { CustomMinimumSize = new(0, 15) });
            _content.AddChild(gallery);
            foreach (var art in examples)
            {
                var column = new VBoxContainer();
                gallery.AddChild(column);
                column.AddChild(Portrait(art, entry.Component is not null ? 184 : examples.Length == 1 ? 270 : 220));
                if (entry.Card is not null) continue;
                var caption = Caption(art.Name, 23, Ash);
                caption.HorizontalAlignment = HorizontalAlignment.Center;
                caption.ClipText = true;
                column.AddChild(caption);
            }
            _content.AddChild(new Control { CustomMinimumSize = new(0, 10) });
        }
        if (entry.State.Length > 0 && entry.State != DefaultLabel) _content.AddChild(Caption(entry.State, 23, Gold));
        if (entry.Default.Length > 0)
        {
            var original = Paragraph();
            original.Text = T("原设置    ", "Baseline    ") + entry.Default;
            original.AddThemeColorOverride("font_color", Ash);
            _content.AddChild(original);
        }
        var description = Paragraph();
        description.Text = entry.Summary;
        description.AddThemeFontSizeOverride("font_size", 26);
        description.AddThemeConstantOverride("line_spacing", 8);
        if (entry.Group >= Section.Shell && entry.Summary.Count(c => c == '\n') >= 5)
            Fold(_content, description, T("详细参数", "Parameters"), _term.Length > 0 && Contains(entry.Summary, _term)
                || entry.State != DefaultLabel);
        else _content.AddChild(description);
        if (entry.Component is { } item) ComponentSources(item, entry.Scope);
        ActionButton(_footer, "EditEntry", entry.Page == TaskPage.Components && entry.State == DefaultLabel
            ? T("覆写组件", "Override") : T("编辑", "Edit"), entry.Edit);
    }

    private void Manage()
    {
        _filter.AddChild(Caption(T("管理预设", "Manage presets"), 30, Gold));
        if (!_settings.IsOriginal)
        {
            ActionButton(_list, "RenamePreset", T("重命名", "Rename"), () => NamePreset(false));
            ActionButton(_list, "DeletePreset", T("删除当前预设", "Delete preset"), ConfirmDelete);
        }
        ActionButton(_list, "Import", T("导入预设", "Import"), () => ChooseFile(null));
        ActionButton(_list, "Export", T("导出当前预设", "Export current"), () => ChooseFile([_settings.Current(CurrentName)]));
        ActionButton(_list, "ExportMany", T("批量导出", "Batch export"), SelectExports);
        var title = Caption(CurrentName, 32, Gold);
        title.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _heading.AddChild(title);
        var slot = _settings.Current(CurrentName);
        Note(T($"互斥规则    {slot.Rules.Length}\n其他规则与参数    {slot.Policies!.Length}\n组件覆写    {slot.Components!.Length}",
            $"Exclusions    {slot.Rules.Length}\nPolicies and parameters    {slot.Policies!.Length}\nOverrides    {slot.Components!.Length}"));
        foreach (var key in ChaosModSettings.Shortcuts.Keys)
            Note(OptionTitle(key) + T("    快捷覆写    ", "    Override    ") + OnOff(ChaosModSettings.EffectiveOptions.Get(key)));
    }
}
