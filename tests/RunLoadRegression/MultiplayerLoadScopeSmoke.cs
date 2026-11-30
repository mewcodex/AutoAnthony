using System.Reflection;
using AutoAnthony;
using ChaosCardGenerator;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

internal static class MultiplayerLoadScopeSmoke
{
    private const string ActiveSeed = "AA_LOAD_SCOPE_ACTIVE";
    private const string CandidateSeed = "AA_LOAD_SCOPE_CANDIDATE";
    private const string Knowledge = "{\"Schema\":2,\"OwnerNetId\":1,\"Cards\":[\"LOAD_SCOPE_KNOWLEDGE\"]}";
    private static SerializableRun? _failCanonicalization;
    private static int _decodes;

    internal static async Task Verify()
    {
        var settings = typeof(ChaosCardRegistry).Assembly.GetType("AutoAnthony.ChaosModSettings", true)!;
        foreach (var field in new[] { "_enabled", "_addGeneratedCards", "_replaceStartingCards", "_numericBalanceOptimization" })
            AccessTools.Field(settings, field).SetValue(null, true);
        foreach (var field in new[] { "_ultimateChaos", "_numericRandomMode", "_preserveOriginalCards", "_biweeklyBalanceAdjustments" })
            AccessTools.Field(settings, field).SetValue(null, false);
        var player = Player.CreateForNewRun(ModelDb.Character<Ironclad>(), UnlockState.all, 1);
        var acts = ActModel.GetRandomList(new Rng(1, "multiplayer-load-scope"), UnlockState.all, false).ToArray();
        await NGame.Instance!.StartNewSingleplayerRun(player, true, acts, [], ActiveSeed, GameMode.Standard, false);

        var initial = RunManager.Instance.ToSave(null);
        var candidate = RunManager.Instance.ToSave(null);
        var pools = ChaosRunDefinitions.GetAllCards();
        var starter = (ChaosCardModel)player.Deck.Cards[0];
        var changedPool = pools[GeneratedCharacter.Ironclad].ToArray();
        var oldDefinition = changedPool[starter.Definition.Slot];
        changedPool[starter.Definition.Slot] = oldDefinition with
        {
            Card = oldDefinition.Card with { Name = oldDefinition.Card.Name! with { English = "Candidate title" } }
        };
        var modifiedPools = pools.ToDictionary(pair => pair.Key, pair => pair.Value);
        modifiedPools[GeneratedCharacter.Ironclad] = changedPool;
        var modifierId = ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id;
        candidate.Modifiers.RemoveAll(modifier => modifier.Id == modifierId);
        var marker = ChaosPoolSnapshot.ToSerializableModifier(GeneratedCharacter.Ironclad, CandidateSeed, modifiedPools);
        marker.Props!.strings!.Add(new("SurpriseKnowledge", Knowledge));
        candidate.Modifiers.Add(marker);

        var knowledge = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.SurpriseCardKnowledge", true)!;
        string? ActiveKnowledge() => (string?)AccessTools.Method(knowledge, "ToSavePayload").Invoke(null, null);
        var initialKnowledge = ActiveKnowledge();
        var patches = new Harmony("autoanthony.tests.multiplayer-load-scope");
        patches.Patch(AccessTools.Method(typeof(ChaosPoolSnapshot), "Decode"),
            prefix: new HarmonyMethod(typeof(MultiplayerLoadScopeSmoke), nameof(CountDecode)));
        patches.Patch(AccessTools.Method(typeof(RunState), nameof(RunState.FromSerializable)),
            postfix: new HarmonyMethod(typeof(MultiplayerLoadScopeSmoke), nameof(FailIfRequested)));

        void CheckOriginal(string stage) => Check(ChaosRunDefinitions.ActiveSeed == ActiveSeed
            && ReferenceEquals(ChaosRunDefinitions.GetCards(GeneratedCharacter.Ironclad), pools[GeneratedCharacter.Ironclad])
            && ActiveKnowledge() == initialKnowledge, stage);

        var writer = new PacketWriter { WarnOnGrow = false };
        new ClientRejoinResponseMessage { serializableRun = candidate }.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer.Take(writer.BytePosition).ToArray());
        var rejoin = new ClientRejoinResponseMessage();
        rejoin.Deserialize(reader);
        CheckOriginal("unaccepted rejoin packet keeps the active pool and knowledge");
        Check(rejoin.serializableRun is { } decoded && ChaosPoolSnapshot.ReadFrom(decoded) == ChaosPoolSnapshot.ReadFrom(candidate)
            && _decodes == 0, "packet decoding preserves the marker without opening the pool payload");

        var service = DispatchProxy.Create<INetGameService, DisconnectedClient>();
        var lobby = new LoadRunLobby(service, null!, new ClientLoadJoinResponseMessage
        {
            serializableRun = candidate,
            playersAlreadyConnected = []
        });
        CheckOriginal("loaded lobby defers pool activation until the run is accepted");
        lobby.CleanUp(disconnectSession: true);
        CheckOriginal("leaving an unstarted lobby keeps the active pool and knowledge");

        _failCanonicalization = candidate;
        try
        {
            _ = RunManager.CanonicalizeSave(candidate, player.NetId);
            throw new InvalidOperationException("Canonicalization fault was not injected.");
        }
        catch (InjectedCanonicalizationException) { }
        CheckOriginal("a failed temporary canonicalization rolls back the active pool and knowledge");
        var nativeBefore = _decodes;
        _ = RunState.FromSerializable(initial);
        Check(_decodes == nativeBefore, "temporary canonicalization preserves the original run's payload cache");

        var canonicalized = RunManager.CanonicalizeSave(candidate, player.NetId);
        CheckOriginal("successful temporary canonicalization restores the active pool and knowledge");
        Check(ChaosPoolSnapshot.ReadFrom(canonicalized) is not null
            && ChaosPoolSnapshot.ReadSurpriseKnowledge(canonicalized) == Knowledge,
            "canonicalized save keeps its own pool and Surprise marker");
        nativeBefore = _decodes;
        var loaded = RunState.FromSerializable(canonicalized);
        Check(_decodes == nativeBefore && ChaosRunDefinitions.ActiveSeed == CandidateSeed
            && ((ChaosCardModel)loaded.Players.Single().Deck.Cards[0]).Generated.Name?.English == "Candidate title",
            "committed resume installs the canonicalized definitions before card materialization without another decode");
        _ = RunState.FromSerializable(initial);
        await NGame.Instance!.ReturnToMainMenu();
        GD.Print("AA_SMOKE_MULTIPLAYER_LOAD_SCOPE_PASS");
    }

    private static void CountDecode() => _decodes++;

    private static void FailIfRequested(SerializableRun save)
    {
        if (!ReferenceEquals(save, _failCanonicalization)) return;
        _failCanonicalization = null;
        throw new InjectedCanonicalizationException();
    }

    private sealed class InjectedCanonicalizationException : Exception;

    public class DisconnectedClient : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_Type" => NetGameType.Client,
            "get_NetId" => 1ul,
            "get_IsConnected" => false,
            _ when method?.ReturnType == typeof(void) => null,
            _ => throw new NotSupportedException(method?.Name)
        };
    }

    private static void Check(bool valid, string stage)
    {
        if (!valid) throw new InvalidOperationException(stage);
        GD.Print("AA_SMOKE_MULTIPLAYER_LOAD_SCOPE " + stage);
    }
}
