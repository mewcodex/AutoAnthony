using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.TestSupport;

namespace AutoAnthony;

/// <summary>A non-cancelable, upgrade-shaped before/after confirmation shown before the reward screen.</summary>
internal sealed class BalanceAdjustmentOverlay : Control, IOverlayScreen
{
    private readonly CardModel? _before;
    private readonly CardModel _after;
    private readonly string _localizationKey;
    private readonly int _current;
    private readonly int _total;
    // Vanilla selection screens complete their task on the Godot thread. Confirm() removes the overlay before
    // completing this source, so an inline continuation cannot race the old backstop and all subsequent deck/reward
    // mutations stay on the scene thread.
    private readonly TaskCompletionSource<bool> _completion = new();
    private Button? _confirm;
    private Control? _beforeHost;
    private Control? _afterHost;
    private bool _closing;
    private bool _registered;

    private BalanceAdjustmentOverlay(CardModel? before, CardModel after, string localizationKey,
        int current, int total)
    {
        _before = before;
        _after = after;
        _localizationKey = localizationKey;
        _current = current;
        _total = total;
        Name = "AutoAnthonyBalanceAdjustment";
        MouseFilter = MouseFilterEnum.Stop;
    }

    public NetScreenType ScreenType => NetScreenType.CardSelection;
    public bool UseSharedBackstop => true;
    public Control? DefaultFocusedControl => _confirm;

    internal static async Task<bool> ShowAsync(CardModel? before, CardModel after, string localizationKey,
        int current, int total)
    {
        if (TestMode.IsOn || NOverlayStack.Instance is not { } stack) return true;
        var overlay = new BalanceAdjustmentOverlay(before, after, localizationKey, current, total);
        try
        {
            // The non-card shell is safe to build before entering the scene tree. NCard.UpdateVisuals deliberately
            // does nothing until its node is ready, however, so card previews must be attached only after Push has
            // added this overlay to the live tree. Building cards before Push leaves the shared backstop visible
            // with blank previews and can look like a permanent black screen.
            overlay.BuildShell();
            stack.Push(overlay);
            overlay.PopulateCardPreviews();
            // Restoring a finished combat awaits reward preparation inside LoadRun.
            // The caller's FadeIn normally runs only AFTER LoadRun returns, so waiting for
            // confirmation under that transition deadlocks the UI. Reveal the ready room
            // through the native transition API before waiting for input. RoomFadeIn clears
            // both the full-screen shader and room fade layers, including mouse interception;
            // the caller's later FadeIn is consequently harmless. Never poll InTransition here.
            if (NGame.Instance?.Transition is { InTransition: true } transition)
                await transition.RoomFadeIn();
            ChaosDiagnostics.Trace($"[AutoAnthony] Showing balance adjustment {current}/{total}.");
            return await overlay._completion.Task;
        }
        catch (Exception exception)
        {
            if (overlay._completion.Task.IsCompletedSuccessfully && !overlay._completion.Task.Result)
                return false;
            Log.Error($"[AutoAnthony] Balance-adjustment overlay could not be shown; applying the deterministic "
                      + $"adjustment without blocking rewards: {exception}");
            return true;
        }
        finally
        {
            if (overlay._registered && IsInstanceValid(stack)) stack.Remove(overlay);
            overlay.QueueFreeSafely();
        }
    }

    private void BuildShell()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var center = new CenterContainer();
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(1120, 760) };
        center.AddChild(panel);
        var margin = new MarginContainer();
        foreach (var side in new[] { "margin_left", "margin_right", "margin_top", "margin_bottom" })
            margin.AddThemeConstantOverride(side, 28);
        panel.AddChild(margin);
        var column = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        column.AddThemeConstantOverride("separation", 14);
        margin.AddChild(column);

        var titleText = new LocString("main_menu_ui", "AUTO_ANTHONY_BALANCE_ADJUSTMENT_TITLE");
        titleText.Add("current", _current);
        titleText.Add("total", _total);
        var title = new Label
        {
            Text = titleText.GetFormattedText(),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        title.AddThemeFontSizeOverride("font_size", 34);
        title.AddThemeColorOverride("font_color", Colors.White);
        title.AddThemeColorOverride("font_outline_color", Colors.Black);
        title.AddThemeConstantOverride("outline_size", 6);
        column.AddChild(title);
        var explanation = new Label
        {
            Text = Text(_localizationKey),
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        explanation.AddThemeFontSizeOverride("font_size", 22);
        explanation.AddThemeColorOverride("font_color", Colors.White);
        explanation.AddThemeColorOverride("font_outline_color", Colors.Black);
        explanation.AddThemeConstantOverride("outline_size", 4);
        column.AddChild(explanation);

        var cards = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            CustomMinimumSize = new Vector2(1000, 540)
        };
        cards.AddThemeConstantOverride("separation", 80);
        column.AddChild(cards);
        if (_before is not null)
        {
            _beforeHost = CreateCardHost();
            cards.AddChild(_beforeHost);
        }
        var arrow = new Label
        {
            Text = _before is null ? "+" : "→",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            CustomMinimumSize = new Vector2(90, 500)
        };
        arrow.AddThemeFontSizeOverride("font_size", 64);
        arrow.AddThemeColorOverride("font_color", Colors.White);
        arrow.AddThemeColorOverride("font_outline_color", Colors.Black);
        arrow.AddThemeConstantOverride("outline_size", 6);
        cards.AddChild(arrow);
        _afterHost = CreateCardHost();
        cards.AddChild(_afterHost);

        _confirm = new Button
        {
            Text = Text("AUTO_ANTHONY_BALANCE_ADJUSTMENT_CONFIRM"),
            CustomMinimumSize = new Vector2(310, 60),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter
        };
        _confirm.AddThemeFontSizeOverride("font_size", 24);
        _confirm.Pressed += Confirm;
        column.AddChild(_confirm);
    }

    private void PopulateCardPreviews()
    {
        if (!IsInsideTree() || !IsNodeReady())
            throw new InvalidOperationException("The balance-adjustment overlay was not ready after being pushed.");
        if (_before is not null && _beforeHost is not null)
            AttachCardPreview(_beforeHost, _before);
        if (_afterHost is null)
            throw new InvalidOperationException("The balance-adjustment result preview host was not constructed.");
        AttachCardPreview(_afterHost, _after);
    }

    public override void _Ready()
    {
        _confirm?.CallDeferred(Control.MethodName.GrabFocus);
    }

    private static Control CreateCardHost() => new() { CustomMinimumSize = new Vector2(340, 500) };

    private static void AttachCardPreview(Control host, CardModel model)
    {
        var cardNode = NCard.Create(model);
        if (cardNode is null) return;
        var holder = NPreviewCardHolder.Create(cardNode, showHoverTips: true, scaleOnHover: false);
        if (holder is null) return;
        holder.SetCardScale(Vector2.One * 0.82f);
        holder.Position = new Vector2(170, 250);
        host.AddChild(holder);
        // Adding the holder to the live host makes both it and NCard ready synchronously. This explicit refresh is
        // required because NCard._Ready() reloads its art/frame but does not populate description and cost text.
        cardNode.UpdateVisuals(PileType.Deck, CardPreviewMode.Normal);
    }

    private void Confirm()
    {
        if (_closing || _completion.Task.IsCompleted) return;
        _closing = true;
        if (_confirm is not null) _confirm.Disabled = true;
        MouseFilter = MouseFilterEnum.Ignore;
        Visible = false;
        var stack = NOverlayStack.Instance;
        if (stack is not null) stack.Remove(this);
        _completion.TrySetResult(true);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event.IsActionPressed("ui_cancel")) GetViewport().SetInputAsHandled();
    }

    public void AfterOverlayOpened()
    {
        _registered = true;
        Visible = true;
    }

    public void AfterOverlayClosed()
    {
        _registered = false;
        if (!_closing) _completion.TrySetResult(false);
    }
    public void AfterOverlayShown()
    {
        Visible = true;
        _confirm?.CallDeferred(Control.MethodName.GrabFocus);
    }
    public void AfterOverlayHidden() => Visible = false;

    public override void _ExitTree()
    {
        // Scene teardown must never leave the reward coroutine awaiting a vanished node.
        _completion.TrySetResult(false);
    }

    private static string Text(string key) => new LocString("main_menu_ui", key).GetFormattedText();
}
