using ChaosCardGenerator;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace AutoAnthony.Patches;

// Enter before adapters read the mode switches and launch their generation workers.
// AsyncLocal follows Task.Run without changing the generator API or affecting menu previews.
internal sealed class ExternalGenerationScope : IDisposable
{
    private static (string Seed, string Payload)? _externalSnapshot;
    private readonly RandomCardGenerator.ProfileResolver? _previous = RandomCardGenerator.RunProfiles.Value;

    internal static void Reset() => _externalSnapshot = null;

    internal ExternalGenerationScope(string seed, ChaosPoolSnapshot.LiveRunOptions? options, bool externalOnly)
    {
        Reset();
        if (options is not { GenerationRules: not null } active) return;
        var preset = GenerationRuleSettings.ForRun(active);
        if (externalOnly)
            _externalSnapshot = (seed, ChaosPoolSnapshot.EncodeExternalOptions(seed, active));
        RandomCardGenerator.RunProfiles.Value = request =>
        {
            if (!ComponentApi.TryGetProfileRequest(request.ProfileId, false, out var registered)
                || registered.Character != request.Character) return null;
            var target = PoolTarget.FromId(request.ProfileId);
            return (preset.RulesFor(target), preset.Profile(target, request.UnlockComponentRoles));
        };
    }

    public void Dispose() => RandomCardGenerator.RunProfiles.Value = _previous;

    internal static void AttachSnapshot(SerializableRun save)
    {
        if (_externalSnapshot is not { } current || current.Seed != save.SerializableRng.Seed) return;
        _ = ChaosPoolSnapshot.ExtractFrom(save);
        save.Modifiers.Add(ChaosPoolSnapshot.CreateSerializableModifier(current.Payload));
    }
}

[HarmonyPatch(typeof(NGame), nameof(NGame.StartNewSingleplayerRun))]
internal static class ExternalSingleplayerGenerationPatch
{
    [HarmonyPriority(Priority.First + 100)]
    private static void Prefix(Player player, string seed, out ExternalGenerationScope? __state)
    {
        __state = null;
        if (ChaosCharacterMapping.From(player.Character).HasValue || ComponentApi.RegisteredProfiles.Count == 0)
        {
            ExternalGenerationScope.Reset();
            return;
        }
        var local = ComponentRunSettingsApi.Local;
        __state = new(seed, local.Enabled && local.AddGeneratedCards
            ? GenerationRuleSettings.Capture(seed, new(ChaosRunDefinitions.ShouldUseAncientFuel(seed),
                local.UltimateChaos, local.ReplaceStartingCards, local.NumericBalanceOptimization,
                local.NumericRandomMode, local.PreserveOriginalCards, local.RandomCardArt)) : null, true);
    }

    private static void Finalizer(ExternalGenerationScope? __state) => __state?.Dispose();
}

[HarmonyPatch(typeof(NGame), nameof(NGame.StartNewMultiplayerRun))]
internal static class ExternalMultiplayerGenerationPatch
{
    [HarmonyPriority(Priority.First + 100)]
    private static void Prefix(StartRunLobby lobby, string seed, out ExternalGenerationScope? __state)
    {
        __state = null;
        // The base adapter re-enters NGame once after installing its prepared pools.
        if (RandomCardGenerator.RunProfiles.Value is not null || ComponentApi.RegisteredProfiles.Count == 0) return;
        __state = new(seed, MultiplayerGenerationModePatch.PeekOptions(lobby, seed),
            lobby.Players.All(p => !ChaosCharacterMapping.From(p.character).HasValue));
    }

    private static void Finalizer(ExternalGenerationScope? __state) => __state?.Dispose();
}

[HarmonyPatch(typeof(RunState), nameof(RunState.FromSerializable))]
internal static class ExternalLoadGenerationPatch
{
    [HarmonyPriority(Priority.First + 100)]
    private static void Prefix(SerializableRun save, out ExternalGenerationScope? __state)
    {
        __state = null;
        if (ComponentApi.RegisteredProfiles.Count == 0) return;
        var characters = ChaosCharacterMapping.From(save);
        if (characters.Length == save.Players.Count)
        {
            ExternalGenerationScope.Reset();
            return;
        }
        var seed = save.SerializableRng.Seed ?? string.Empty;
        var payload = ChaosPoolSnapshot.ReadFrom(save);
        __state = new(seed, string.IsNullOrEmpty(payload) ? null : ChaosPoolSnapshot.ReadLiveRunOptions(payload, seed),
            characters.Length == 0);
    }

    private static void Finalizer(ExternalGenerationScope? __state) => __state?.Dispose();
}
