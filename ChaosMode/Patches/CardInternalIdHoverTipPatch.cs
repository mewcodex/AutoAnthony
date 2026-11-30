using HarmonyLib;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;

namespace AutoAnthony.Patches;

[HarmonyPatch(typeof(CardModel), nameof(CardModel.HoverTips), MethodType.Getter)]
internal static class CardInternalIdHoverTipPatch
{
    private static void Postfix(CardModel __instance, ref IEnumerable<IHoverTip> __result)
    {
        if (CreateTip(__instance) is { } tip) __result = __result.Append(tip);
    }

    internal static HoverTip? CreateTip(CardModel card) => ChaosModSettings.ShowCardInternalIds
        ? new HoverTip(
            new LocString("main_menu_ui", "AUTO_ANTHONY_CARD_INTERNAL_ID_HOVER_TITLE"),
            card.Id.Entry)
        {
            ShouldOverrideTextOverflow = true
        }
        : null;
}
