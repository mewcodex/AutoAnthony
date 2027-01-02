using ChaosCardGenerator;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor
{
    private static readonly Color Gold = new("ffda71"), Cream = new("fff2d6"), Sea = new("91d6df"), Ash = new("c3c4b9");
    private const string Common = "res://images/packed/common_ui/";
    private static Texture2D Icon(string id) => GD.Load<Texture2D>(id.StartsWith("res://") ? id : Common + id + ".png");

    private static StyleBoxFlat Ink(string fill, int x = 12, int y = 6) => new()
    {
        BgColor = new Color(fill), CornerRadiusTopLeft = 5, CornerRadiusTopRight = 5,
        CornerRadiusBottomLeft = 5, CornerRadiusBottomRight = 5,
        ContentMarginLeft = x, ContentMarginRight = x, ContentMarginTop = y, ContentMarginBottom = y
    };

    private static StyleBoxTexture Ribbon() => new()
    {
        Texture = Icon("res://images/ui/reward_screen/reward_item_button.png"), ModulateColor = new Color(0.72f, 0.8f, 0.8f),
        TextureMarginLeft = 22, TextureMarginRight = 22, TextureMarginTop = 9, TextureMarginBottom = 9,
        ContentMarginLeft = 18, ContentMarginRight = 18, ContentMarginTop = 7, ContentMarginBottom = 7
    };

    private static void Accent(Button button)
    {
        button.AddThemeStyleboxOverride("normal", Ribbon());
        button.AddThemeStyleboxOverride("hover", Ribbon());
        button.AddThemeColorOverride("font_color", Gold);
        button.MouseEntered += () => button.Modulate = new Color(1.25f, 1.25f, 1.25f);
        button.MouseExited += () => button.Modulate = Colors.White;
    }

    private static Theme EditorTheme()
    {
        var theme = new Theme
        {
            DefaultFont = PreloadManager.Cache.GetAsset<Font>("res://themes/kreon_bold_shared.tres"),
            DefaultFontSize = 24
        };
        foreach (var type in new[] { "Label", "Button", "OptionButton", "CheckButton", "CheckBox", "LineEdit", "PopupMenu" })
        {
            theme.SetColor("font_color", type, Cream);
            theme.SetColor("font_hover_color", type, Gold);
            theme.SetColor("font_pressed_color", type, Gold);
            theme.SetColor("font_outline_color", type, new Color("101315"));
            theme.SetConstant("outline_size", type, 4);
        }
        theme.SetConstant("separation", "HBoxContainer", 12);
        theme.SetConstant("separation", "VBoxContainer", 12);
        theme.SetConstant("v_separation", "PopupMenu", 10);
        theme.SetStylebox("panel", "PopupMenu", Ink("202c31"));
        theme.SetStylebox("hover", "PopupMenu", Ink("34575c"));
        foreach (var type in new[] { "Button", "OptionButton", "CheckButton", "CheckBox", "LineEdit" })
        {
            var fill = type switch { "LineEdit" => "191e21", "OptionButton" => "152327", "Button" => "26383df0", _ => "00000000" };
            theme.SetStylebox("normal", type, Ink(fill));
            theme.SetStylebox("hover", type, Ink("37575e"));
            theme.SetStylebox("pressed", type, Ink(type is "CheckButton" or "CheckBox" ? "00000000" : "32545b"));
            theme.SetStylebox("hover_pressed", type, Ink("416970"));
            var focus = Ink("00000000");
            focus.BorderColor = Gold;
            focus.BorderWidthBottom = 2;
            theme.SetStylebox("focus", type, focus);
        }
        foreach (var state in new[] { "checked", "unchecked" })
        {
            using var image = Icon(state == "checked" ? "checkbox_ticked" : "checkbox_unticked").GetImage();
            if (image is null || image.IsEmpty()) continue;
            var tick = ImageTexture.CreateFromImage(image);
            tick.SetSizeOverride(new Vector2I(40, 40));
            foreach (var type in new[] { "CheckButton", "CheckBox" }) theme.SetIcon(state, type, tick);
        }
        theme.SetStylebox("scroll", "VScrollBar", Ink("182a30", 7, 5));
        foreach (var name in new[] { "grabber", "grabber_highlight", "grabber_pressed" })
            theme.SetStylebox(name, "VScrollBar", Ink(name == "grabber" ? "c99345" : "ffd26a", 7, 16));
        return theme;
    }

    private static Label Caption(string title, int size, Color color)
    {
        var label = new Label { Text = title, MouseFilter = MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    private static void Fold(Node parent, Control body, string label, bool expanded = false)
    {
        var toggle = new Button { Alignment = HorizontalAlignment.Left };
        void Update(bool show)
        {
            body.Visible = show;
            toggle.Text = (show ? "−   " : "+   ") + label;
        }
        toggle.Pressed += () => Update(!body.Visible);
        parent.AddChild(toggle);
        parent.AddChild(body);
        Update(expanded);
    }

    private static VBoxContainer Column(Node parent, StyleBox style, float ratio = 1)
    {
        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill, SizeFlagsStretchRatio = ratio };
        panel.AddThemeStyleboxOverride("panel", style);
        parent.AddChild(panel);
        var body = new VBoxContainer();
        panel.AddChild(body);
        return body;
    }

    private static ScrollContainer Scroll(Node parent, Control contents)
    {
        var scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = SizeFlags.ExpandFill, FollowFocus = true };
        parent.AddChild(scroll);
        contents.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scroll.AddChild(contents);
        return scroll;
    }

    private readonly LineEdit _query = new() { Name = "RuleSearch", ClearButtonEnabled = true, CustomMinimumSize = new(0, 48) };
    private readonly HBoxContainer _top = new(), _filter = new(), _footer = new(), _pages = new();
    private readonly VBoxContainer _list = new() { Name = "Results" }, _navigation = new(), _heading = new();
    private readonly Label _status = Caption("", 21, Ash);
    private ScrollContainer _results = null!, _details = null!;
    private string SaveTitle => _settings.IsOriginal ? T("保存为副本", "Save as copy") : T("保存", "Save");
    protected override Control? InitialFocusedControl => _navigation.GetChildOrNull<Control>(0);

    public override void _Ready()
    {
        Name = "PresetEditor";
        Theme = EditorTheme();
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var layout = new HBoxContainer();
        AddChild(layout);
        layout.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        layout.AddThemeConstantOverride("separation", 0);

        var rail = Ink("202b30", 16, 18);
        rail.BorderWidthRight = 4;
        rail.BorderColor = new Color("3b5054");
        var side = Column(layout, rail);
        var sidebar = side.GetParent<Control>();
        sidebar.SizeFlagsHorizontal = SizeFlags.Fill;
        sidebar.CustomMinimumSize = new Vector2(288, 0);
        AddSearch(side);
        side.AddChild(new Control { CustomMinimumSize = new(0, 30) });
        side.AddChild(_navigation);
        side.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });
        foreach (var text in new[] { T("下次开局生效", "Applies next run"), T("联机采用房主预设", "Host sets the rules") })
            side.AddChild(Caption(text, 21, Ash));

        var body = Column(layout, Ink("00000000", 36, 26));
        body.AddChild(_top);
        _top.CustomMinimumSize = new(0, 63);
        var panes = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        panes.AddThemeConstantOverride("separation", 36);
        body.AddChild(panes);
        var center = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1.07f };
        panes.AddChild(center);
        center.AddChild(_filter);
        center.AddChild(_tags);
        _results = Scroll(center, _list);
        center.AddChild(_pages);
        _list.AddThemeConstantOverride("separation", 6);

        var detail = Column(panes, new StyleBoxTexture
        {
            Texture = Icon("res://images/ui/reward_screen/reward_panel.png"),
            TextureMarginLeft = 86, TextureMarginRight = 86, TextureMarginTop = 86, TextureMarginBottom = 86,
            ContentMarginLeft = 64, ContentMarginRight = 64, ContentMarginTop = 62, ContentMarginBottom = 66
        });
        detail.AddChild(_heading);
        _content = new VBoxContainer { Name = "Detail" };
        _details = Scroll(detail, _content);
        detail.AddChild(_footer);
        _footer.Alignment = BoxContainer.AlignmentMode.Center;
        body.AddChild(_status);
        var back = PreloadManager.Cache.GetScene(SceneHelper.GetScenePath("ui/back_button")).Instantiate<NBackButton>();
        back.Name = "BackButton";
        AddChild(back);
        ConnectSignals();
    }

    protected override void OnSubmenuShown() { }

    public override void OnSubmenuOpened()
    {
        _settings = GenerationRuleSettings.Load(out var failed);
        _query.Editable = !failed;
        _magnifier.Disabled = failed;
        _global = false;
        ClearTags();
        _term = _query.Text = "";
        _entries = null;
        _library = null;
        _selection = "";
        _page = 0;
        if (failed)
        {
            _status.Text = "";
            foreach (var node in new Node[] { _top, _navigation, _filter, _tags, _list, _pages }) Clear(node);
            BeginDetail(true);
            Note(T("预设读取失败。请检查用户数据中的 generation-rules.json。",
                "Cannot read generation-rules.json. Editing is disabled."));
            return;
        }
        IndexSources();
        Browse("");
    }

    private void BeginDetail(bool standalone = false)
    {
        if (standalone) Clear(_heading);
        else if (_heading.GetChildCount() > 1) _heading.GetChild<Control>(1).Hide();
        Clear(_content);
        Clear(_footer);
        _details.ScrollVertical = 0;
    }

    private void Browse(string message)
    {
        PresetBar();
        ShowList();
        if (message.Length > 0) _status.Text = message;
    }
}
