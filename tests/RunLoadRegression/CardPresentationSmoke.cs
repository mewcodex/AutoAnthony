using System.Collections;
using AutoAnthony;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using MegaCrit.Sts2.Core.Saves;

internal static class CardPresentationSmoke
{
    private static CardModel? _trackedCard;
    private static int _hoverTipsRead;

    internal static async Task Verify(SceneTree tree)
    {
        var assembly = typeof(ChaosCardModel).Assembly;
        var settings = assembly.GetType("AutoAnthony.ChaosModSettings", true)!;
        void SetFlag(string field, bool value) => AccessTools.Field(settings, field).SetValue(null, value);
        SetFlag("_surpriseMode", false);
        SetFlag("_surpriseModeLite", false);
        SetFlag("_surpriseModePro", false);
        SetFlag("_showCardInternalIds", false);

        var generated = ModelDb.GetById<CardModel>(ModelDb.GetId(ChaosCardRegistry.Types[0]));
        var fuel = ModelDb.Card<AncientFuel>();
        var discovered = (ISet<ModelId>)SaveManager.Instance.Progress.DiscoveredCards;
        discovered.Remove(generated.Id);
        discovered.Remove(fuel.Id);
        var library = NCardLibrary.Create() ?? throw new InvalidOperationException("Card library scene is unavailable.");
        tree.Root.AddChild(library);
        var grid = library.GetNode<NCardLibraryGrid>("%CardGrid");
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        grid.RefreshVisibility();
        var visibility = AccessTools.Method(typeof(NCardLibraryGrid), "GetCardVisibility");
        Check((ModelVisibility)visibility.Invoke(grid, [generated])! == ModelVisibility.NotSeen
              && (ModelVisibility)visibility.Invoke(grid, [fuel])! == ModelVisibility.NotSeen,
            "library keeps generated slots and Ancient Fuel unlocked and undiscovered");

        var node = NCard.Create(generated, ModelVisibility.NotSeen)!;
        grid.AddChild(node);
        node.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
        var energyIcon = node.GetNode<CanvasItem>("%EnergyIcon");
        var energyLabel = node.GetNode<CanvasItem>("%EnergyLabel");
        var starIcon = node.GetNode<CanvasItem>("%StarIcon");
        var starLabel = node.GetNode<CanvasItem>("%StarLabel");
        Check(!energyIcon.Visible && !energyLabel.Visible && !starIcon.Visible && !starLabel.Visible,
            "an unseen generated library card hides both cost areas");
        node.OnReturnedFromPool();
        node.Model = ModelDb.Card<CloakOfStars>();
        node.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
        Check(energyIcon.Visible && energyLabel.Visible && starIcon.Visible && starLabel.Visible,
            "reusing the same pooled node restores both visible cost labels");

        SetFlag("_surpriseModePro", true);
        node.Model = generated;
        node.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
        var description = node.GetNode<MegaRichTextLabel>("%DescriptionLabel");
        Check(!energyIcon.Visible && description.Text.Contains("？？？"),
            "Pro hides the cost and description of an undiscovered card");
        discovered.Add(generated.Id);
        node.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
        Check(energyIcon.Visible && energyLabel.Visible && description.Text.Contains("？？？"),
            "Pro reveals the cost but keeps the description hidden once discovered");
        discovered.Remove(generated.Id);

        var owner = new Control();
        tree.Root.AddChild(owner);
        _trackedCard = generated;
        _hoverTipsRead = 0;
        var harmony = new Harmony("autoanthony.tests.presentation");
        var getter = AccessTools.PropertyGetter(typeof(CardModel), nameof(CardModel.HoverTips));
        harmony.Patch(getter, prefix: new HarmonyMethod(typeof(CardPresentationSmoke), nameof(CountHoverTips)));
        try
        {
            var ui = assembly.GetType("AutoAnthony.Patches.SurpriseModeUi", true)!;
            var show = AccessTools.Method(ui, "ShowConcealedHoverTips");
            var activeTips = (IDictionary)AccessTools.Field(typeof(NHoverTipSet), "_activeHoverTips").GetValue(null)!;
            Check((bool)show.Invoke(null, [owner, generated, null])! && !activeTips.Contains(owner),
                "a hidden card suppresses the native hover panel when IDs are disabled");
            Check(_hoverTipsRead == 0, "a concealed hover never asks the model for its full tips");
            SetFlag("_showCardInternalIds", true);
            Check((bool)show.Invoke(null, [owner, generated, null])! && activeTips[owner] is NHoverTipSet,
                "optional ID tip still displays on a hidden card");
            Check(_hoverTipsRead == 0, "displaying the optional ID still skips the full tip set");
            SetFlag("_showCardInternalIds", false);
            Check((bool)show.Invoke(null, [owner, generated, null])! && !activeTips.Contains(owner),
                "disabling IDs removes the existing ID panel");
        }
        finally
        {
            harmony.Unpatch(getter, HarmonyPatchType.Prefix, harmony.Id);
            owner.QueueFree();
            library.QueueFree();
        }
        GD.Print("AA_SMOKE_CARD_PRESENTATION_PASS");
    }

    private static void CountHoverTips(CardModel __instance)
    {
        if (ReferenceEquals(__instance, _trackedCard)) _hoverTipsRead++;
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        GD.Print("AA_SMOKE_PRESENTATION " + message);
    }
}
