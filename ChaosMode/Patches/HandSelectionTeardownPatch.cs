using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace AutoAnthony.Patches;

[HarmonyPatch(typeof(NPlayerHand), nameof(NPlayerHand._ExitTree))]
internal static class HandSelectionTeardownPatch
{
    private static void Prefix(ref TaskCompletionSource<IEnumerable<CardModel>>? ____selectionCompletionSource)
    {
        var pending = ____selectionCompletionSource;
        if (pending is null || pending.Task.IsCompleted
            || (!ChaosModSettings.Enabled && !ChaosRunDefinitions.IsRunActive)) return;

        // Native _ExitTree would resolve this inline. SelectCards still sees itself inside the tree then
        // and attempts to rearrange children while Godot is removing them. Preserve the native empty result
        // and let that continuation run after the old hand has left the tree.
        ____selectionCompletionSource = null;
        Callable.From(() => { pending.TrySetResult(Array.Empty<CardModel>()); }).CallDeferred();
    }
}
