using System.Collections.Generic;
using AutoAnthony;
using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace ApiContractSmoke;

/// <summary>Public API examples linked from the Wiki. This project is never loaded by the game.</summary>
public static class IntegrationExamples
{
    // Call after ModelDb initialization. The registry describes built-in slots, not the reward pool.
    public static (GeneratedCharacter Pool, int Slot, bool MultiplayerOnly)? Locate(CardModel card)
    {
        if (!ChaosCardRegistry.TryGetGeneratedCardSlot(card.Id, out var pool, out var slot))
            return null;

        return (pool, slot, card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly);
    }

    // A native variable can feed multiple operations. Keep each occurrence and its local slot.
    public static IEnumerable<(int Index, string Slot, NativeCardVariableBinding Binding)> Bindings(
        NativeCardDecomposition recipe)
    {
        for (var i = 0; i < recipe.Components.Count; i++)
            foreach (var (slot, argument) in recipe.Components[i].Arguments)
                foreach (var binding in argument.NativeBindings ?? [])
                    yield return (i, slot, binding);
    }

    // Keep the entire definition, including execution-only selectors after the visible recipe.
    public static GeneratedCard? ReadDefinition(string nativeId,
        IReadOnlyDictionary<string, string>? templateBindings = null)
    {
        var recipe = NativeCardDecompositionApi.Resolve(nativeId, templateBindings);
        if (recipe?.ExecutionSupport != NativeCardExecutionSupport.ExecutableRecipe)
            return null;

        return NativeCardDecompositionApi.TryCreateDefinition(recipe.CatalogId, out var card, out _)
            ? card : null;
    }
}
