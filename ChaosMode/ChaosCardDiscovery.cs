using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;

namespace AutoAnthony;

internal static class ChaosCardDiscovery
{
    internal static void ResetGeneratedCardsForNewRun()
    {
        if (SaveManager.Instance is not { } saveManager
            || saveManager.Progress.DiscoveredCards is not ISet<ModelId> discovered)
            return;

        // Starting a run already persists progress as part of the normal run-save transaction. Writing the
        // profile here created a second synchronous cloud save immediately before that transaction and could
        // overlap the main-menu abandon/load path. The in-memory reset is sufficient for the new run, and the
        // ordinary save commits it atomically with the run.
        foreach (var character in ChaosRunDefinitions.SupportedPools)
        foreach (var type in ChaosCardRegistry.TypesFor(character))
            discovered.Remove(ModelDb.GetId(type));
    }
}
