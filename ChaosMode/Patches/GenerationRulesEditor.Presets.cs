using ChaosCardGenerator;
using Godot;

namespace AutoAnthony.Patches;

internal sealed partial class GenerationRulesEditor
{
    private string OriginalName => T("原版", "Original");
    private string UltimateName => T("终极混乱", "Ultimate Chaos");
    private string CurrentName => _settings.IsUltimate ? UltimateName
        : _settings.IsOriginal ? OriginalName : _settings.Presets[_settings.Active].Name;

    private void Apply(GenerationRuleSettings next, string message)
    {
        if (!next.Save())
        {
            Browse(T("保存失败，已有预设未更改。", "Could not save the preset."));
            return;
        }
        _settings = next;
        _entries = null;
        Browse(message);
    }

    private void PresetBar()
    {
        var bar = _top;
        Clear(bar);
        bar.AddChild(Caption(T("生成预设", "Presets"), 34, Gold));
        var slots = new OptionButton { Name = "Presets", SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FitToLongestItem = false, ClipText = true, CustomMinimumSize = new Vector2(170, 0) };
        bar.AddChild(slots);
        slots.AddItem(OriginalName);
        slots.AddItem(UltimateName);
        foreach (var slot in _settings.Presets) slots.AddItem(slot.Name);
        slots.Select(_settings.SelectedIndex);
        slots.ItemSelected += i => Apply(_settings with { Active = i == 0 ? -1 : i == 1 ? -2 : (int)i - 2 },
            T("已切换规则集。", "Rule set changed. "));
        ActionButton(bar, "CopyPreset", T("创建副本", "Duplicate"), () => NamePreset(true));
        ActionButton(bar, "SaveEffective", T("另存当前配置", "Save effective preset"), () => NamePreset(true, effective: true));
        bar.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = .42f });
    }

    private void NamePreset(bool copy, bool effective = false, GenerationPreset? replacement = null)
    {
        BeginDetail(true);
        _content.AddChild(new Label { Text = copy ? T("为副本命名", "Name your copy") : T("重命名预设", "Rename preset") });
        if (effective)
        {
            var note = Paragraph();
            note.Text = T("包含快捷选项的实际结果。保留随机来源设置，另存后切换到新副本。",
                "Includes effective shortcuts. Random sources stay random. Switches to the saved copy.");
            _content.AddChild(note);
        }
        var field = new LineEdit
        {
            Name = "PresetName", MaxLength = 48,
            Text = copy ? _settings.NewName(CurrentName[..Math.Min(CurrentName.Length, 40)] + T(" 副本", " copy")) : CurrentName
        };
        _content.AddChild(field);
        var error = Paragraph();
        _content.AddChild(error);
        void Confirm()
        {
            var input = field.Text;
            var name = input.Trim();
            if (!_settings.NameAvailable(name, copy ? -1 : _settings.Active))
            {
                error.Text = T("请输入未使用的名称，不能留空或使用内置名称。", "Choose a unique name other than a built-in name.");
                return;
            }
            var next = replacement is not null
                ? new GenerationRuleSettings([.. _settings.Presets, replacement with { Name = name }], _settings.Presets.Length)
                : copy ? _settings.Copy(name, effective)
                : _settings.Replace(_settings.Presets[_settings.Active] with { Name = name });
            Apply(next, copy ? T("已切换至副本，可以直接编辑。", "Copy ready to edit. ")
                : T("已重命名。", "Renamed. "));
        }
        field.TextSubmitted += _ => Confirm();
        var actions = new HBoxContainer();
        _content.AddChild(actions);
        ActionButton(actions, "ConfirmName", copy ? T("创建并使用", "Create and use") : T("保存", "Save"), Confirm);
        ActionButton(actions, "Cancel", T("取消", "Cancel"), () => Browse(""));
        field.GrabFocus();
        field.SelectAll();
    }

    private void ConfirmDelete()
    {
        BeginDetail(true);
        var prompt = Paragraph();
        prompt.Text = T($"删除「{CurrentName}」并切换到原版？此操作无法撤销。",
            $"Delete “{CurrentName}” and switch to Original? This cannot be undone.");
        _content.AddChild(prompt);
        ActionButton(_content, "Cancel", T("取消", "Cancel"), () => Browse(""));
        ActionButton(_content, "ConfirmDelete", T("确认删除", "Delete preset"), () =>
            Apply(new(_settings.Presets.Where((_, i) => i != _settings.Active).ToArray(), -1),
                T("已删除预设。", "Deleted. ")));
    }

    private void SelectExports()
    {
        BeginDetail(true);
        var boxes = new List<CheckBox>();
        GenerationPreset[] slots = [GenerationRuleSettings.Original.Current(OriginalName),
            GenerationRuleSettings.Ultimate.Current(UltimateName), .. _settings.Presets];
        var bar = new HBoxContainer();
        _content.AddChild(bar);
        ActionButton(bar, "SelectAll", T("全选", "Select all"), () =>
        {
            foreach (var box in boxes) box.ButtonPressed = true;
        });
        var export = new Button { Name = "ExportSelected", Text = T("导出所选", "Export selected") };
        bar.AddChild(export);
        export.Pressed += () => ChooseFile(slots.Where((_, i) => boxes[i].ButtonPressed).ToArray());
        ActionButton(bar, "Cancel", T("返回", "Back"), () => Browse(""));
        for (var i = 0; i < slots.Length; i++)
        {
            var box = new CheckBox { Name = $"ExportSlot{i}", Text = slots[i].Name,
                ButtonPressed = i == _settings.SelectedIndex, ClipText = true };
            box.Toggled += _ => export.Disabled = !boxes.Any(b => b.ButtonPressed);
            _content.AddChild(box);
            boxes.Add(box);
        }
    }

    private void ChooseFile(GenerationPreset[]? selection)
    {
        var dialog = new FileDialog
        {
            Name = "PresetFiles", Access = FileDialog.AccessEnum.Filesystem,
            FileMode = selection is null ? FileDialog.FileModeEnum.OpenFiles : FileDialog.FileModeEnum.SaveFile,
            Title = selection is null ? T("导入一个或多个预设文件", "Import one or more files")
                : T("导出预设", "Export presets"),
            Filters = ["*.json ; AutoAnthony"], CurrentDir = OS.GetSystemDir(OS.SystemDir.Documents)
        };
        AddChild(dialog);
        dialog.Canceled += dialog.QueueFree;
        if (selection is null)
        {
            dialog.FilesSelected += paths =>
            {
                dialog.QueueFree();
                try
                {
                    var next = _settings.Import(paths);
                    var count = next.Presets.Length - _settings.Presets.Length;
                    Apply(next, T($"已导入 {count} 个预设。同名预设另存为副本。", $"Imported {count}. Existing presets were kept. "));
                }
                catch (Exception)
                {
                    Browse(T("导入失败，请检查文件格式和版本。所有预设保持不变。",
                        "Import failed. Check the files and version. No presets changed. "));
                }
            };
        }
        else
        {
            dialog.CurrentFile = "AutoAnthony-presets.json";
            dialog.FileSelected += path =>
            {
                dialog.QueueFree();
                try
                {
                    if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Choose a JSON file.");
                    System.IO.File.WriteAllText(path, GenerationRuleSettings.Export(selection));
                    Browse(T($"已导出 {selection.Length} 个预设。", $"Exported {selection.Length} preset(s). "));
                }
                catch (Exception)
                {
                    Browse(T("无法导出，请选择可写入的 .json 文件。", "Choose a writable .json file. "));
                }
            };
        }
        dialog.PopupCenteredRatio(0.7f);
    }
}
