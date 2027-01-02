using Godot;
using HarmonyLib;
using ChaosCardGenerator;
using AutoAnthony.Multiplayer;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.ValueProps;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace AutoAnthony.Patches;

[HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayers")]
internal static class MultiplayerGenerationModePatch
{
    private const int SnapshotChunkCharacters = 24_000;
    private const int MaximumSnapshotChunks = 64;
    private const int MaximumSnapshotCharacters = SnapshotChunkCharacters * MaximumSnapshotChunks;
    private const int PreparationRetrySeconds = 10;
    private const int PreparationTimeoutSeconds = 90;
    private const int MaximumSnapshotTransfers = 3;
    private const string PreparationProtocolPrefix = "AA2:";

    private sealed class HostPreparation(
        string preparationId,
        string seed,
        List<ModifierModel> modifiers,
        ChaosPoolSnapshotModifier marker,
        IEnumerable<ulong> expectedPeers)
    {
        internal string PreparationId { get; } = preparationId;
        internal string Seed { get; } = seed;
        internal List<ModifierModel> Modifiers { get; } = modifiers;
        internal ChaosPoolSnapshotModifier Marker { get; } = marker;
        internal HashSet<ulong> ExpectedPeers { get; } = expectedPeers.ToHashSet();
        internal Dictionary<ulong, string> PeerFingerprints { get; } = new();
        internal HashSet<ulong> ReceivedPreparationPeers { get; } = new();
        internal ChaosPoolPreparationMessage Request { get; set; }
        internal string HostFingerprint { get; set; } = string.Empty;
        internal string AuthoritativePayload { get; set; } = string.Empty;
        internal ChaosGenerationProgressOverlay? Progress { get; set; }
        internal ChaosRunDefinitions.PreparedPools? Pools { get; set; }
        internal bool HostComplete { get; set; }
        internal bool Starting { get; set; }
        internal bool UsesRandomSeed { get; init; }
        internal CancellationTokenSource Lifetime { get; } = new();
        internal bool Cancelled => Lifetime.IsCancellationRequested;
    }

    private sealed class ClientPreparation(string preparationId, ChaosPoolPreparationMessage request, ulong hostId)
    {
        internal string PreparationId { get; } = preparationId;
        internal ChaosPoolPreparationMessage Request { get; } = request;
        internal ulong HostId { get; } = hostId;
        internal string Fingerprint { get; set; } = string.Empty;
        internal string PayloadFingerprint { get; set; } = string.Empty;
        internal int PayloadLength { get; set; }
        internal string?[]? Chunks { get; set; }
        internal int ReceivedChunks { get; set; }
        internal ChaosRunDefinitions.PreparedPools? Pools { get; set; }
        internal ChaosGenerationProgressOverlay? Progress { get; set; }
        internal bool RestoreStarted { get; set; }
        internal bool Complete { get; set; }
        internal bool Cancelled { get; set; }
    }

    private sealed class LobbyMessageHandlers(StartRunLobby lobby)
    {
        private HashSet<string>? _retiredClientPreparations;

        internal ClientPreparation? Client { get; set; }

        internal bool IsRetired(string preparationId) => _retiredClientPreparations?.Contains(preparationId) == true;

        internal ClientPreparation? RetireClient(string preparationId)
        {
            (_retiredClientPreparations ??= new HashSet<string>(StringComparer.Ordinal)).Add(preparationId);
            if (Client is not { } client || client.PreparationId != preparationId) return null;
            client.Cancelled = true;
            Client = null;
            return client;
        }

        internal MessageHandlerDelegate<ChaosPoolPreparationMessage> Preparation { get; } =
            (message, senderId) => ReceivePreparation(lobby, message, senderId);

        internal MessageHandlerDelegate<ChaosPoolPreparationAckMessage> Acknowledgement { get; } =
            (message, senderId) => ReceiveAcknowledgement(lobby, message, senderId);

        internal MessageHandlerDelegate<ChaosPoolSnapshotChunkMessage> SnapshotChunk { get; } =
            (message, senderId) => ReceiveSnapshotChunk(lobby, message, senderId);

        internal MessageHandlerDelegate<ChaosPoolPreparationCancelMessage> Cancellation { get; } =
            (message, senderId) => ReceiveCancellation(lobby, message, senderId);
    }

    private static readonly System.Reflection.MethodInfo BeginRunMethod =
        AccessTools.Method(typeof(StartRunLobby), "BeginRunForAllPlayers",
            [typeof(string), typeof(List<ModifierModel>)]);
    private static readonly ConditionalWeakTable<StartRunLobby, HostPreparation> HostPreparations = new();
    private static readonly ConditionalWeakTable<StartRunLobby, LobbyMessageHandlers> RegisteredHandlers = new();
    private static readonly object PreparationGate = new();
    private static int _callingOriginal;

    private static bool Prefix(StartRunLobby __instance, string seed, List<ModifierModel> modifiers)
    {
        if (!__instance.NetService.Type.IsMultiplayer() || Volatile.Read(ref _callingOriginal) > 0) return true;
        RegisterLobbyHandlers(__instance);

        // Hosts that do not add generated cards only synchronize the independent mode switches. AutoAnthony's
        // component runtime remains enabled for explicitly materialized/tinkered cards.
        if (!ChaosModSettings.EffectiveGeneratedCardsEnabled)
        {
            AddGenerationMarker(modifiers, poolSnapshot: null, generationFingerprint: null,
                enabled: ChaosModSettings.Enabled,
                addGeneratedCards: ChaosModSettings.AddGeneratedCards,
                ultimateChaos: ChaosModSettings.UltimateChaos,
                replaceStartingCards: ChaosModSettings.ReplaceStartingCards,
                numericBalanceOptimization: ChaosModSettings.NumericBalanceOptimization,
                numericRandomMode: ChaosModSettings.NumericRandomMode,
                preserveOriginalCards: ChaosModSettings.PreserveOriginalCards,
                randomCardArt: ChaosModSettings.RandomCardArt);
            return true;
        }

        HostPreparation? matchingPreparation = null;
        HostPreparation? supersededPreparation = null;
        var releaseMatchingPreparation = false;
        lock (PreparationGate)
        {
            if (HostPreparations.TryGetValue(__instance, out var existing))
            {
                if (ReferenceEquals(existing.Modifiers, modifiers)
                    && (existing.Seed == seed || existing.UsesRandomSeed && UsesRandomLobbySeed(__instance)))
                {
                    // The acknowledgement handler normally releases the run directly. This path also covers a
                    // roster change causing vanilla to re-check readiness and roll a different default seed.
                    matchingPreparation = existing;
                    releaseMatchingPreparation = CanStart(existing);
                }
                else
                {
                    existing.Lifetime.Cancel();
                    HostPreparations.Remove(__instance);
                    supersededPreparation = existing;
                }
            }
        }
        if (matchingPreparation is not null)
        {
            if (releaseMatchingPreparation)
                TryReleasePreparedRun(__instance, matchingPreparation.PreparationId);
            return false;
        }
        if (supersededPreparation is not null)
            supersededPreparation.Progress?.Dispose();

        var provisionalCharacters = ProvisionalCharacters(__instance);
        if (provisionalCharacters.Length == 0
            && __instance.Players.All(player => player.character is not RandomCharacter)
            && (ExternalComponentCharacterApi.RegisteredCharacters.Count == 0 || GenerationRuleSettings.Live.IsOriginal))
        {
            if (supersededPreparation is not null)
                BroadcastPreparationCancellation(__instance, supersededPreparation);
            // Preserve the existing behavior for lobbies made entirely of unsupported modded characters.
            AddGenerationMarker(modifiers, poolSnapshot: null, generationFingerprint: null, enabled: true,
                addGeneratedCards: true,
                ultimateChaos: ChaosModSettings.UltimateChaos,
                replaceStartingCards: ChaosModSettings.ReplaceStartingCards,
                numericBalanceOptimization: ChaosModSettings.NumericBalanceOptimization,
                numericRandomMode: ChaosModSettings.NumericRandomMode,
                preserveOriginalCards: ChaosModSettings.PreserveOriginalCards,
                randomCardArt: ChaosModSettings.RandomCardArt);
            return true;
        }
        if (provisionalCharacters.Length == 0 && __instance.Players.Any(p => p.character is RandomCharacter))
            provisionalCharacters = [GeneratedCharacter.Ironclad];

        var preparationId = PreparationProtocolPrefix + Guid.NewGuid().ToString("N");
        AddGenerationMarker(modifiers, poolSnapshot: null, generationFingerprint: null, enabled: true,
            addGeneratedCards: true,
            ultimateChaos: ChaosModSettings.UltimateChaos,
            replaceStartingCards: ChaosModSettings.ReplaceStartingCards,
            numericBalanceOptimization: ChaosModSettings.NumericBalanceOptimization,
            numericRandomMode: ChaosModSettings.NumericRandomMode,
            preserveOriginalCards: ChaosModSettings.PreserveOriginalCards,
            randomCardArt: ChaosModSettings.RandomCardArt);
        var marker = modifiers.OfType<ChaosPoolSnapshotModifier>()
            .Last(snapshot => snapshot.MultiplayerGenerationModeSpecified);
        var localLobbyId = __instance.LocalPlayer.id;
        var state = new HostPreparation(preparationId, seed, modifiers, marker,
            __instance.Players.Where(player => player.id != localLobbyId)
                .Select(player => player.id))
        {
            UsesRandomSeed = UsesRandomLobbySeed(__instance)
        };
        lock (PreparationGate)
        {
            HostPreparations.Remove(__instance);
            HostPreparations.Add(__instance, state);
        }

        var request = new ChaosPoolPreparationMessage
        {
            PreparationId = preparationId,
            Seed = seed,
            CharacterMask = EncodeCharacters(provisionalCharacters),
            AddGeneratedCards = true,
            UltimateChaos = ChaosModSettings.UltimateChaos,
            ReplaceStartingCards = ChaosModSettings.ReplaceStartingCards,
            NumericBalanceOptimization = ChaosModSettings.NumericBalanceOptimization,
            NumericRandomMode = ChaosModSettings.NumericRandomMode,
            PreserveOriginalCards = ChaosModSettings.PreserveOriginalCards,
            RandomCardArt = ChaosModSettings.RandomCardArt
        };
        state.Request = request;
        try
        {
            foreach (var peerId in state.ExpectedPeers)
                __instance.NetService.SendMessage(request, peerId);
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Could not start multiplayer pool synchronization: {exception}");
            if (supersededPreparation is not null)
                BroadcastPreparationCancellation(__instance, supersededPreparation);
            CancelHostPreparation(__instance, preparationId, "could not send the preparation request");
            return false;
        }
        ChaosDiagnostics.Trace($"[AutoAnthony] Started host-authoritative multiplayer pool preparation {preparationId}: "
                 + $"peers={state.ExpectedPeers.Count}, seed={seed}, "
                 + $"localLobby={localLobbyId}, localTransport={__instance.NetService.NetId}.");
        TaskHelper.RunSafely(PrepareHostAsync(__instance, state, provisionalCharacters, request));
        return false;
    }

    private static async Task PrepareHostAsync(StartRunLobby lobby, HostPreparation state,
        GeneratedCharacter[] provisionalCharacters, ChaosPoolPreparationMessage request)
    {
        ChaosGenerationProgressOverlay? generatedProgress = null;
        try
        {
            var options = OptionsFor(request);
            var externalOnly = provisionalCharacters.Length == 0;
            var prepared = externalOnly
                ? new ChaosRunDefinitions.PreparedPools(request.Seed, GenerationRuleSettings.Capture(request.Seed, options),
                    new Dictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>>(), null)
                : await ChaosRunDefinitions.PreparePoolsAsync(request.Seed, options, state.Lifetime.Token);
            generatedProgress = prepared.Progress;
            if (state.Cancelled) return;
            var payload = externalOnly ? ChaosPoolSnapshot.EncodeExternalOptions(request.Seed, prepared.Options)
                : ChaosPoolSnapshot.GetAuthoritativeMultiplayerPayload(provisionalCharacters,
                    request.Seed, prepared.Definitions, prepared.Options);
            var generationFingerprint = externalOnly ? ChaosPoolSnapshot.MultiplayerFingerprint(payload)
                : ChaosPoolSnapshot.MultiplayerGameplayFingerprint(prepared.Definitions);
            if (payload.Length > MaximumSnapshotCharacters)
                throw new InvalidDataException(
                    $"The authoritative multiplayer pool snapshot is too large ({payload.Length} characters).");
            lock (PreparationGate)
            {
                if (!HostPreparations.TryGetValue(lobby, out var current)
                    || !ReferenceEquals(current, state) || state.Cancelled)
                    return;
                state.Pools = prepared;
                state.HostFingerprint = generationFingerprint;
                state.AuthoritativePayload = payload;
                state.HostComplete = true;
                state.Marker.MultiplayerGenerationFingerprint = generationFingerprint;
                state.Progress = generatedProgress;
                generatedProgress = null;
            }
            state.Progress?.ShowWaitingForPlayers();
            ChaosDiagnostics.Trace($"[AutoAnthony] Host completed host-authoritative multiplayer pool preparation "
                     + $"{state.PreparationId}: fingerprint={generationFingerprint}, "
                     + $"snapshot={payload.Length} characters.");
            SendAuthoritativeSnapshot(lobby, state, payload, generationFingerprint);
            TryReleasePreparedRun(lobby, state.PreparationId);
            _ = TaskHelper.RunSafely(MonitorCompletedPreparationAsync(lobby, state));
        }
        catch (OperationCanceledException) when (state.Cancelled)
        {
            // The lobby already handled cancellation. Any unfinished candidate belongs to this lobby only.
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Host multiplayer pool preparation failed: {exception}");
            CancelHostPreparation(lobby, state.PreparationId, "host pool generation failed");
        }
        finally
        {
            generatedProgress?.Dispose();
        }
    }

    private static void ReceivePreparation(StartRunLobby lobby, ChaosPoolPreparationMessage message,
        ulong senderId)
    {
        if (lobby.NetService.Type != NetGameType.Client) return;
        if (!IsClientHost(lobby, senderId)) return;
        ClientPreparation state;
        lock (PreparationGate)
        {
            if (!RegisteredHandlers.TryGetValue(lobby, out var handlers) || handlers.IsRetired(message.PreparationId))
                return;
            if (handlers.Client is { } existing)
            {
                if (existing.PreparationId == message.PreparationId)
                {
                    if (existing.Complete || SupportsBootstrapAcknowledgement(existing.PreparationId))
                        SendAcknowledgement(lobby, existing.PreparationId, success: true,
                            existing.Complete ? existing.Fingerprint : string.Empty, string.Empty);
                    return;
                }
                handlers.RetireClient(existing.PreparationId);
                existing.Progress?.Dispose();
            }
            state = new ClientPreparation(message.PreparationId, message, senderId)
            {
                Progress = ChaosGenerationProgressOverlay.Create(1)
            };
            handlers.Client = state;
        }

        ChaosDiagnostics.Trace($"[AutoAnthony] Client received host-authoritative multiplayer pool preparation "
                 + $"{message.PreparationId} from host {senderId}; localPeer={lobby.NetService.NetId}.");
        state.Progress?.ShowReceivingSnapshot(0, 1);
        // Empty fingerprint acknowledges the bootstrap only, not installation of the authoritative pool.
        if (SupportsBootstrapAcknowledgement(state.PreparationId))
            SendAcknowledgement(lobby, state.PreparationId, success: true, string.Empty, string.Empty);
    }

    private static void ReceiveSnapshotChunk(StartRunLobby lobby, ChaosPoolSnapshotChunkMessage message,
        ulong senderId)
    {
        if (lobby.NetService.Type != NetGameType.Client || !IsClientHost(lobby, senderId)) return;
        ClientPreparation? state;
        string? payload = null;
        string? failure = null;
        lock (PreparationGate)
        {
            if (!RegisteredHandlers.TryGetValue(lobby, out var handlers) || (state = handlers.Client) is null
                || state.PreparationId != message.PreparationId || state.Complete
                || state.HostId != senderId)
                return;
            if (message.ChunkCount is < 1 or > MaximumSnapshotChunks
                || message.ChunkIndex < 0 || message.ChunkIndex >= message.ChunkCount
                || message.PayloadLength is < 1 or > MaximumSnapshotCharacters
                || message.Chunk.Length > SnapshotChunkCharacters
                || string.IsNullOrWhiteSpace(message.PayloadFingerprint)
                || string.IsNullOrWhiteSpace(message.GameplayFingerprint))
            {
                failure = "host sent malformed generated-pool snapshot metadata";
            }
            else if (state.Chunks is null)
            {
                state.Chunks = new string?[message.ChunkCount];
                state.PayloadLength = message.PayloadLength;
                state.PayloadFingerprint = message.PayloadFingerprint;
                state.Fingerprint = message.GameplayFingerprint;
            }
            else if (state.Chunks.Length != message.ChunkCount
                     || state.PayloadLength != message.PayloadLength
                     || state.PayloadFingerprint != message.PayloadFingerprint
                     || state.Fingerprint != message.GameplayFingerprint)
            {
                failure = "host changed generated-pool snapshot metadata during transfer";
            }

            if (failure is null && state.Chunks![message.ChunkIndex] is null)
            {
                state.Chunks[message.ChunkIndex] = message.Chunk;
                state.ReceivedChunks++;
            }
            if (failure is null && state.ReceivedChunks == state.Chunks!.Length && !state.RestoreStarted)
            {
                state.RestoreStarted = true;
                payload = string.Concat(state.Chunks!);
                if (payload.Length != state.PayloadLength
                    || ChaosPoolSnapshot.MultiplayerFingerprint(payload) != state.PayloadFingerprint)
                {
                    failure = "generated-pool snapshot transfer failed integrity validation";
                    payload = null;
                }
            }
        }

        if (failure is not null)
        {
            FailClientPreparation(lobby, message.PreparationId, failure);
            return;
        }
        if (state?.Chunks is { } chunks)
            state.Progress?.ShowReceivingSnapshot(state.ReceivedChunks, chunks.Length);
        if (payload is not null && state is not null)
            TaskHelper.RunSafely(RestoreClientSnapshotAsync(lobby, state, payload));
    }

    private static async Task RestoreClientSnapshotAsync(StartRunLobby lobby, ClientPreparation state,
        string payload)
    {
        try
        {
            // Schedule validation outside the callback. Only the vanilla begin-run path installs these pools.
            await Task.Yield();
            lock (PreparationGate)
            {
                if (!RegisteredHandlers.TryGetValue(lobby, out var handlers)
                    || !ReferenceEquals(handlers.Client, state))
                    return;
            }
            var characters = DecodeCharacters(state.Request.CharacterMask);
            IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> definitions;
            ChaosPoolSnapshot.LiveRunOptions options;
            if (state.Request.CharacterMask == 0)
            {
                options = ChaosPoolSnapshot.ReadExternalOptions(payload, state.Request.Seed);
                definitions = new Dictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>>();
            }
            else if (!ChaosPoolSnapshot.TryReadComplete(payload, characters, state.Request.Seed,
                         out definitions, out options, out var report, requireCurrentSchema: true))
                throw new InvalidDataException(report.Failure
                    ?? "The host-authored multiplayer snapshot was not complete.");
            var expected = OptionsFor(state.Request);
            if (options.GenerationRules is not null)
            {
                var preset = GenerationRuleSettings.ForRun(options);
                expected = expected with { AncientFuel = ChaosRunDefinitions.RollAncientFuel(state.Request.Seed,
                    new GenerationPolicies(preset.Policies!, preset.Components!, null)) };
            }
            if (options with { GenerationRules = null } != expected)
                throw new InvalidDataException("The host snapshot options differ from the lobby preparation request.");
            var fingerprint = state.Request.CharacterMask == 0 ? ChaosPoolSnapshot.MultiplayerFingerprint(payload)
                : ChaosPoolSnapshot.MultiplayerGameplayFingerprint(definitions);
            if (!string.Equals(fingerprint, state.Fingerprint, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"The restored host snapshot has gameplay fingerprint {fingerprint}, expected {state.Fingerprint}.");
            lock (PreparationGate)
            {
                if (!RegisteredHandlers.TryGetValue(lobby, out var handlers)
                    || !ReferenceEquals(handlers.Client, state))
                    return;
                state.Fingerprint = fingerprint;
                state.Pools = new ChaosRunDefinitions.PreparedPools(state.Request.Seed,
                    options, definitions, Progress: null);
                state.Complete = true;
            }
            state.Progress?.ShowWaitingForPlayers();
            ChaosDiagnostics.Trace($"[AutoAnthony] Client validated host-authored multiplayer pool snapshot "
                     + $"{state.PreparationId}: fingerprint={fingerprint}, "
                     + $"snapshot={payload.Length} characters, localPeer={lobby.NetService.NetId}, "
                     + $"host={state.HostId}.");
            SendAcknowledgement(lobby, state.PreparationId, success: true, fingerprint, string.Empty);
        }
        catch (Exception exception)
        {
            if (state.Cancelled) return;
            Log.Error($"[AutoAnthony] Client could not validate the host-authored multiplayer pool snapshot: {exception}");
            var failure = $"{exception.GetType().Name}: {exception.Message}";
            if (failure.Length > 512) failure = failure[..512];
            SendAcknowledgement(lobby, state.PreparationId, success: false, string.Empty, failure);
            CancelClientPreparation(lobby, state.PreparationId);
        }
    }

    private static ChaosPoolSnapshot.LiveRunOptions OptionsFor(ChaosPoolPreparationMessage request) =>
        new(ChaosRunDefinitions.ShouldUseAncientFuel(request.Seed), request.UltimateChaos,
            request.ReplaceStartingCards, request.NumericBalanceOptimization, request.NumericRandomMode,
            request.PreserveOriginalCards, request.RandomCardArt);

    private static void FailClientPreparation(StartRunLobby lobby, string preparationId, string failure)
    {
        Log.Error($"[AutoAnthony] Client rejected multiplayer pool snapshot {preparationId}: {failure}.");
        SendAcknowledgement(lobby, preparationId, success: false, string.Empty, failure);
        CancelClientPreparation(lobby, preparationId);
    }

    private static void SendAuthoritativeSnapshot(StartRunLobby lobby, HostPreparation state, string payload,
        string gameplayFingerprint)
    {
        var payloadFingerprint = ChaosPoolSnapshot.MultiplayerFingerprint(payload);
        var chunkCount = Math.Max(1, (payload.Length + SnapshotChunkCharacters - 1) / SnapshotChunkCharacters);
        foreach (var peerId in state.ExpectedPeers.ToArray())
        {
            if (state.PeerFingerprints.ContainsKey(peerId)) continue;
            // The lobby bootstrap can be missed if a client listener was registered late. Resend it directly
            // immediately before its ordered reliable chunks, rather than relying on an earlier broadcast.
            lobby.NetService.SendMessage(state.Request, peerId);
            for (var chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
            {
                var offset = chunkIndex * SnapshotChunkCharacters;
                var length = Math.Min(SnapshotChunkCharacters, payload.Length - offset);
                lobby.NetService.SendMessage(new ChaosPoolSnapshotChunkMessage
                {
                    PreparationId = state.PreparationId,
                    PayloadFingerprint = payloadFingerprint,
                    GameplayFingerprint = gameplayFingerprint,
                    PayloadLength = payload.Length,
                    ChunkIndex = chunkIndex,
                    ChunkCount = chunkCount,
                    Chunk = payload.Substring(offset, length)
                }, peerId);
            }
        }
        ChaosDiagnostics.Trace($"[AutoAnthony] Sent host-authored multiplayer pool snapshot {state.PreparationId} "
                 + $"in {chunkCount} reliable chunk(s) to {state.ExpectedPeers.Count} peer(s).");
    }

    private static async Task MonitorCompletedPreparationAsync(StartRunLobby lobby, HostPreparation state)
    {
        // Run only during this lobby transaction; no per-frame/combat watchdog or independent peer generation.
        var elapsed = Stopwatch.StartNew();
        var transfers = 1;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(PreparationRetrySeconds), state.Lifetime.Token);
                ulong[] missing;
                lock (PreparationGate)
                {
                    if (!HostPreparations.TryGetValue(lobby, out var current) || !ReferenceEquals(current, state)
                        || state.Cancelled || state.Starting) return;
                    missing = state.ExpectedPeers.Where(peer => !state.PeerFingerprints.ContainsKey(peer)).ToArray();
                }
                if (missing.Length == 0)
                {
                    TryReleasePreparedRun(lobby, state.PreparationId);
                    return;
                }
                if (PreparationTimedOut(lobby.NetService.IsConnected, elapsed.Elapsed.TotalSeconds))
                {
                    var stages = missing.Select(peer => $"{peer}:"
                        + (state.ReceivedPreparationPeers.Contains(peer) ? "snapshot not acknowledged" : "bootstrap not acknowledged"));
                    CancelHostPreparation(lobby, state.PreparationId,
                        $"pool synchronization timed out ({string.Join(", ", stages)})");
                    return;
                }
                if (transfers >= MaximumSnapshotTransfers) continue;
                transfers++;
                Log.Warn($"[AutoAnthony] Retrying pool synchronization {state.PreparationId} "
                    + $"for {missing.Length} unacknowledged peer(s), transfer {transfers}/{MaximumSnapshotTransfers}.");
                SendAuthoritativeSnapshot(lobby, state, state.AuthoritativePayload, state.HostFingerprint);
            }
        }
        catch (OperationCanceledException) when (state.Cancelled)
        {
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Multiplayer pool synchronization failed: {exception}");
            CancelHostPreparation(lobby, state.PreparationId, "pool synchronization failed");
        }
    }

    private static bool SupportsBootstrapAcknowledgement(string preparationId) =>
        preparationId.StartsWith(PreparationProtocolPrefix, StringComparison.Ordinal);

    private static bool PreparationTimedOut(bool connected, double elapsedSeconds) =>
        !connected || elapsedSeconds >= PreparationTimeoutSeconds;

    private static void SendAcknowledgement(StartRunLobby lobby, string preparationId, bool success,
        string fingerprint, string failure)
    {
        try
        {
            lobby.NetService.SendMessage(new ChaosPoolPreparationAckMessage
            {
                PreparationId = preparationId,
                Success = success,
                GameplayFingerprint = fingerprint,
                Failure = failure
            });
        }
        catch (Exception exception)
        {
            // A lost acknowledgement does not invalidate a verified snapshot. A repeated bootstrap can resend it.
            Log.Warn($"[AutoAnthony] Could not acknowledge pool preparation {preparationId}: {exception.Message}");
        }
    }

    private static void ReceiveAcknowledgement(StartRunLobby lobby, ChaosPoolPreparationAckMessage message,
        ulong senderId)
    {
        if (lobby.NetService.Type != NetGameType.Host) return;
        var cancel = false;
        lock (PreparationGate)
        {
            if (!HostPreparations.TryGetValue(lobby, out var state)
                || state.PreparationId != message.PreparationId
                || !state.ExpectedPeers.Contains(senderId)) return;
            if (!message.Success)
            {
                Log.Error($"[AutoAnthony] Peer {senderId} failed multiplayer pool preparation "
                          + $"{message.PreparationId}: {message.Failure}");
                cancel = true;
            }
            else if (string.IsNullOrEmpty(message.GameplayFingerprint))
            {
                // Receiving a request cannot release the lobby or trigger a false fingerprint mismatch.
                state.ReceivedPreparationPeers.Add(senderId);
                ChaosDiagnostics.Trace($"[AutoAnthony] Peer {senderId} received pool preparation {message.PreparationId}; "
                    + "waiting for snapshot installation.");
            }
            else
            {
                state.PeerFingerprints[senderId] = message.GameplayFingerprint;
                ChaosDiagnostics.Trace($"[AutoAnthony] Peer {senderId} acknowledged multiplayer pool preparation "
                         + $"{message.PreparationId} ({state.PeerFingerprints.Count}/{state.ExpectedPeers.Count}).");
            }
        }
        if (cancel)
            CancelHostPreparation(lobby, message.PreparationId, $"peer {senderId} generation failed");
        else
            TryReleasePreparedRun(lobby, message.PreparationId);
    }

    private static void ReceiveCancellation(StartRunLobby lobby, ChaosPoolPreparationCancelMessage message,
        ulong senderId)
    {
        if (lobby.NetService.Type != NetGameType.Client || !IsClientHost(lobby, senderId)) return;
        CancelClientPreparation(lobby, message.PreparationId);
    }

    private static void TryReleasePreparedRun(StartRunLobby lobby, string preparationId)
    {
        HostPreparation? state;
        string? mismatch = null;
        lock (PreparationGate)
        {
            if (!HostPreparations.TryGetValue(lobby, out state)
                || state.PreparationId != preparationId || state.Starting || state.Cancelled
                || !CanStart(state)) return;
            mismatch = state.ExpectedPeers.Select(peer => (Peer: peer,
                    Fingerprint: state.PeerFingerprints.GetValueOrDefault(peer)))
                .Where(entry => !string.Equals(entry.Fingerprint, state.HostFingerprint,
                    StringComparison.Ordinal))
                .Select(entry => $"{entry.Peer}={entry.Fingerprint}")
                .FirstOrDefault();
        }

        if (mismatch is not null)
        {
            CancelHostPreparation(lobby, preparationId,
                $"generated pool fingerprint mismatch ({mismatch}, host={state!.HostFingerprint})");
            return;
        }
        if (!lobby.IsAboutToBeginGame())
        {
            CancelHostPreparation(lobby, preparationId, "lobby readiness changed");
            return;
        }

        lock (PreparationGate)
        {
            if (!HostPreparations.TryGetValue(lobby, out var current)
                || !ReferenceEquals(current, state) || state.Starting || state.Cancelled
                || !CanStart(state)) return;
            state.Starting = true;
            state.Marker.MultiplayerGenerationFingerprint = state.HostFingerprint;
        }

        ChaosDiagnostics.Trace($"[AutoAnthony] Every peer completed matching pool preparation {preparationId}; "
                 + "broadcasting the vanilla begin-run message now.");
        InvokeOriginal(lobby, state!.Seed, state.Modifiers);
    }

    private static bool CanStart(HostPreparation state) =>
        state.HostComplete && state.ExpectedPeers.All(state.PeerFingerprints.ContainsKey);

    private static bool UsesRandomLobbySeed(StartRunLobby lobby) =>
        lobby.Seed is null && NGame.Instance?.DebugSeedOverride is null;

    private static void CancelHostPreparation(StartRunLobby lobby, string preparationId, string reason,
        bool restoreLobby = true)
    {
        HostPreparation? state;
        lock (PreparationGate)
        {
            if (!HostPreparations.TryGetValue(lobby, out state)
                || state.PreparationId != preparationId || state.Starting) return;
            state.Lifetime.Cancel();
            HostPreparations.Remove(lobby);
        }
        state.Progress?.Dispose();
        try
        {
            BroadcastPreparationCancellation(lobby, state);
        }
        finally
        {
            // A failed transport send must never prevent local input/UI from returning to the lobby.
            Log.Warn($"[AutoAnthony] Cancelled multiplayer pool preparation {preparationId}: {reason}.");
            if (restoreLobby) RestoreCancelledLobby(lobby);
        }
    }

    private static void BroadcastPreparationCancellation(StartRunLobby lobby, HostPreparation state)
    {
        if (!lobby.NetService.IsConnected) return;
        var message = new ChaosPoolPreparationCancelMessage { PreparationId = state.PreparationId };
        foreach (var peerId in state.ExpectedPeers)
        {
            try
            {
                lobby.NetService.SendMessage(message, peerId);
            }
            catch (Exception exception)
            {
                Log.Warn($"[AutoAnthony] Could not cancel pool preparation for peer {peerId}: {exception.Message}");
            }
        }
    }

    private static void CancelClientPreparation(StartRunLobby lobby, string preparationId)
    {
        ClientPreparation? state;
        lock (PreparationGate)
        {
            if (!RegisteredHandlers.TryGetValue(lobby, out var handlers)) return;
            // Cancellation can reach the lobby before the bootstrap that it invalidates.
            state = handlers.RetireClient(preparationId);
        }
        if (state is null) return;
        state.Progress?.Dispose();
        RestoreCancelledLobby(lobby);
    }

    private static void InvokeOriginal(StartRunLobby lobby, string seed, List<ModifierModel> modifiers)
    {
        Interlocked.Increment(ref _callingOriginal);
        try
        {
            BeginRunMethod.Invoke(lobby, [seed, modifiers]);
        }
        finally
        {
            Interlocked.Decrement(ref _callingOriginal);
        }
    }

    // Called before external adapters run their own high-priority start prefixes. The normal
    // activation path still owns the preparation and its cancellation/progress lifetime.
    internal static ChaosPoolSnapshot.LiveRunOptions? PeekOptions(StartRunLobby lobby, string seed)
    {
        lock (PreparationGate)
        {
            var pools = HostPreparations.TryGetValue(lobby, out var host) ? host.Pools
                : RegisteredHandlers.TryGetValue(lobby, out var handlers) ? handlers.Client?.Pools : null;
            return pools?.Seed == seed ? pools.Options : null;
        }
    }

    internal sealed record PreparedMultiplayerPools(ChaosRunDefinitions.PreparedPools? Pools, string Fingerprint,
        ChaosGenerationProgressOverlay? Progress);

    internal static PreparedMultiplayerPools? TakePreparedPools(StartRunLobby lobby)
    {
        lock (PreparationGate)
        {
            if (HostPreparations.TryGetValue(lobby, out var host))
            {
                HostPreparations.Remove(lobby);
                var progress = host.Progress;
                host.Progress = null;
                host.Lifetime.Cancel();
                return new PreparedMultiplayerPools(host.Pools, host.HostFingerprint, progress);
            }
            if (!RegisteredHandlers.TryGetValue(lobby, out var handlers) || handlers.Client is not { } client)
                return null;
            handlers.RetireClient(client.PreparationId);
            var clientProgress = client.Progress;
            client.Progress = null;
            return new PreparedMultiplayerPools(client.Pools, client.Fingerprint, clientProgress);
        }
    }

    internal static void RegisterLobbyHandlers(StartRunLobby lobby)
    {
        lock (PreparationGate)
        {
            if (RegisteredHandlers.TryGetValue(lobby, out _)) return;
            var handlers = new LobbyMessageHandlers(lobby);
            lobby.NetService.RegisterMessageHandler(handlers.Preparation);
            lobby.NetService.RegisterMessageHandler(handlers.Acknowledgement);
            lobby.NetService.RegisterMessageHandler(handlers.SnapshotChunk);
            lobby.NetService.RegisterMessageHandler(handlers.Cancellation);
            RegisteredHandlers.Add(lobby, handlers);
        }
    }

    internal static void CleanUpLobby(StartRunLobby lobby)
    {
        lock (PreparationGate)
        {
            if (RegisteredHandlers.TryGetValue(lobby, out var handlers))
            {
                RegisteredHandlers.Remove(lobby);
                if (handlers.Client is { } client)
                {
                    client.Cancelled = true;
                    client.Progress?.Dispose();
                }
                lobby.NetService.UnregisterMessageHandler(handlers.Preparation);
                lobby.NetService.UnregisterMessageHandler(handlers.Acknowledgement);
                lobby.NetService.UnregisterMessageHandler(handlers.SnapshotChunk);
                lobby.NetService.UnregisterMessageHandler(handlers.Cancellation);
            }
            if (HostPreparations.TryGetValue(lobby, out var host))
            {
                host.Lifetime.Cancel();
                host.Progress?.Dispose();
                HostPreparations.Remove(lobby);
            }
        }
    }

    internal static void OnReadyChanged(StartRunLobby lobby, bool ready, ulong playerId, bool restoreLobby = true)
    {
        if (ready || lobby.NetService.Type != NetGameType.Host) return;
        string? preparationId;
        lock (PreparationGate)
            preparationId = HostPreparations.TryGetValue(lobby, out var state) && !state.Starting
                ? state.PreparationId
                : null;
        if (preparationId is not null)
            CancelHostPreparation(lobby, preparationId, $"player {playerId} became unready", restoreLobby);
    }

    internal static void OnRemoteDisconnected(StartRunLobby lobby, ulong playerId)
    {
        lock (PreparationGate)
        {
            if (!HostPreparations.TryGetValue(lobby, out var state) || state.Starting) return;
            state.ExpectedPeers.Remove(playerId);
            state.PeerFingerprints.Remove(playerId);
            state.ReceivedPreparationPeers.Remove(playerId);
        }
    }

    internal static void OnPlayerJoined(StartRunLobby lobby)
    {
        if (lobby.NetService.Type != NetGameType.Host) return;
        string? preparationId;
        lock (PreparationGate)
            preparationId = HostPreparations.TryGetValue(lobby, out var state) && !state.Starting
                ? state.PreparationId
                : null;
        if (preparationId is not null)
            CancelHostPreparation(lobby, preparationId, "lobby roster changed");
    }

    private static GeneratedCharacter[] ProvisionalCharacters(StartRunLobby lobby) =>
        lobby.Players.Select(player => ChaosCharacterMapping.From(player.character))
            .Where(character => character.HasValue).Select(character => character!.Value)
            .Distinct().OrderBy(character => character).ToArray();

    private static int EncodeCharacters(IEnumerable<GeneratedCharacter> characters) =>
        characters.Aggregate(0, (mask, character) => mask | 1 << (int)character);

    private static GeneratedCharacter[] DecodeCharacters(int mask) =>
        Enum.GetValues<GeneratedCharacter>()
            .Where(character => character != GeneratedCharacter.Colorless && (mask & 1 << (int)character) != 0)
            .ToArray();

    private static ulong? ClientHostId(StartRunLobby lobby) =>
        lobby.NetService is INetClientGameService { NetClient: { } client } ? client.HostNetId : null;

    private static bool IsClientHost(StartRunLobby lobby, ulong senderId) =>
        ClientHostId(lobby) is { } hostId && senderId == hostId;

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static void AuditPreparationProtocol()
    {
        var request = new ChaosPoolPreparationMessage
        {
            PreparationId = "PREPARATION_AUDIT",
            Seed = "SEED_AUDIT",
            CharacterMask = EncodeCharacters([GeneratedCharacter.Ironclad, GeneratedCharacter.Regent]),
            AddGeneratedCards = true,
            UltimateChaos = true,
            ReplaceStartingCards = false,
            NumericBalanceOptimization = true,
            NumericRandomMode = true,
            PreserveOriginalCards = true,
            RandomCardArt = true
        };
        var writer = new MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter { WarnOnGrow = false };
        request.Serialize(writer);
        var reader = new MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader();
        reader.Reset(writer.Buffer);
        var restored = new ChaosPoolPreparationMessage();
        restored.Deserialize(reader);
        if (writer.BytePosition > 256
            || restored.PreparationId != request.PreparationId
            || restored.Seed != request.Seed
            || restored.CharacterMask != request.CharacterMask
            || !restored.AddGeneratedCards
            || !restored.UltimateChaos
            || restored.ReplaceStartingCards
            || !restored.NumericBalanceOptimization
            || !restored.NumericRandomMode
            || !restored.PreserveOriginalCards
            || !restored.RandomCardArt
            || !DecodeCharacters(restored.CharacterMask)
                .SequenceEqual([GeneratedCharacter.Ironclad, GeneratedCharacter.Regent]))
            throw new InvalidOperationException(
                $"Multiplayer pool-preparation message failed round-trip validation ({writer.BytePosition} bytes).");

        var chunk = new ChaosPoolSnapshotChunkMessage
        {
            PreparationId = request.PreparationId,
            PayloadFingerprint = "0123456789ABCDEF",
            GameplayFingerprint = "FEDCBA9876543210",
            PayloadLength = 48_000,
            ChunkIndex = 1,
            ChunkCount = 2,
            Chunk = new string('A', SnapshotChunkCharacters)
        };
        writer.Reset();
        chunk.Serialize(writer);
        reader.Reset(writer.Buffer);
        var restoredChunk = new ChaosPoolSnapshotChunkMessage();
        restoredChunk.Deserialize(reader);
        if (writer.BytePosition > SnapshotChunkCharacters + 256
            || restoredChunk.PreparationId != chunk.PreparationId
            || restoredChunk.PayloadFingerprint != chunk.PayloadFingerprint
            || restoredChunk.GameplayFingerprint != chunk.GameplayFingerprint
            || restoredChunk.PayloadLength != chunk.PayloadLength
            || restoredChunk.ChunkIndex != chunk.ChunkIndex
            || restoredChunk.ChunkCount != chunk.ChunkCount
            || restoredChunk.Chunk != chunk.Chunk)
            throw new InvalidOperationException(
                $"Multiplayer pool-snapshot chunk failed round-trip validation ({writer.BytePosition} bytes).");
        Log.Info("[AutoAnthony] Host-authoritative multiplayer preparation message audit passed.");
    }
#endif

    private static void RestoreCancelledLobby(StartRunLobby lobby)
    {
        // Character select disables Embark, Back and all character buttons before SetReady returns. Vanilla
        // expects BeginRunForAllPlayers to synchronously commit the run, but our host generation intentionally
        // yields frames. If a peer unreadies or disconnects during that window, merely returning here leaves the
        // host permanently ready with every useful control disabled. Reuse the screen's normal Unready path so
        // the lobby and its UI return to one coherent state.
        try
        {
            if (lobby.LobbyListener is NCharacterSelectScreen screen)
            {
                AccessTools.Method(typeof(NCharacterSelectScreen), "OnUnreadyPressed")?.Invoke(screen, [null]);
            }
            else if (lobby.LocalPlayer.isReady)
            {
                lobby.SetReady(ready: false);
            }
            Log.Warn("[AutoAnthony] Restored the multiplayer lobby after card-pool preparation was cancelled.");
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Could not restore the multiplayer lobby after generation was cancelled: {exception}");
        }
    }

    private static void AddGenerationMarker(List<ModifierModel> modifiers, string? poolSnapshot,
        string? generationFingerprint, bool enabled, bool addGeneratedCards,
        bool ultimateChaos, bool replaceStartingCards, bool numericBalanceOptimization, bool numericRandomMode,
        bool preserveOriginalCards, bool randomCardArt)
    {

        // BeginRunForAllPlayers is host-only. The marker is serialized by the vanilla lobby packet and reaches
        // StartNewMultiplayerRun on every peer before any generated pool is built.
        modifiers.RemoveAll(modifier => modifier is ChaosPoolSnapshotModifier snapshot
                                          && snapshot.MultiplayerGenerationModeSpecified);
        var marker = (ChaosPoolSnapshotModifier)ModelDb.Modifier<ChaosPoolSnapshotModifier>().ToMutable();
        marker.MultiplayerGenerationModeSpecified = true;
        marker.MultiplayerModEnabled = enabled;
        marker.MultiplayerAddGeneratedCardsSpecified = true;
        marker.MultiplayerAddGeneratedCards = addGeneratedCards;
        marker.MultiplayerUltimateChaos = ultimateChaos;
        marker.MultiplayerReplaceStartingCardsSpecified = true;
        marker.MultiplayerReplaceStartingCards = replaceStartingCards;
        marker.MultiplayerNumericBalanceOptimizationSpecified = true;
        marker.MultiplayerNumericBalanceOptimization = numericBalanceOptimization;
        marker.MultiplayerNumericRandomMode = numericRandomMode;
        marker.MultiplayerPreserveOriginalCards = preserveOriginalCards;
        marker.MultiplayerRandomCardArtSpecified = true;
        marker.MultiplayerRandomCardArt = randomCardArt;
        marker.MultiplayerBiweeklyBalanceAdjustmentsSpecified = true;
        marker.MultiplayerBiweeklyBalanceAdjustments = ChaosModSettings.BiweeklyBalanceAdjustments;
        marker.MultiplayerGenerationFingerprint = generationFingerprint ?? string.Empty;
        marker.PoolSnapshot = poolSnapshot ?? string.Empty;
        modifiers.Add(marker);
        ChaosDiagnostics.Trace($"[AutoAnthony] Host selected multiplayer generation mode: Enabled={marker.MultiplayerModEnabled}, AddGeneratedCards={marker.MultiplayerAddGeneratedCards}, UltimateChaos={marker.MultiplayerUltimateChaos}, ReplaceStartingCards={marker.MultiplayerReplaceStartingCards}, NumericBalanceOptimization={marker.MultiplayerNumericBalanceOptimization}, NumericRandom={marker.MultiplayerNumericRandomMode}, PreserveOriginal={marker.MultiplayerPreserveOriginalCards}, RandomCardArt={marker.MultiplayerRandomCardArt}, BiweeklyBalanceAdjustments={marker.MultiplayerBiweeklyBalanceAdjustments}, DeterministicFingerprint={!string.IsNullOrEmpty(marker.MultiplayerGenerationFingerprint)}, LegacyAuthoritativeSnapshot={!string.IsNullOrEmpty(marker.PoolSnapshot)}.");
    }
}

[HarmonyPatch(typeof(StartRunLobby), MethodType.Constructor,
    [typeof(GameMode), typeof(bool), typeof(INetGameService), typeof(IStartRunLobbyListener), typeof(int)])]
internal static class MultiplayerPreparationLobbyConstructionPatch
{
    // Install at the native lobby lifecycle boundary, before any join/readiness callback can send preparation.
    // Existing initialization hooks remain idempotent for alternate entry paths and other lobby patches.
    private static void Postfix(StartRunLobby __instance) =>
        MultiplayerGenerationModePatch.RegisterLobbyHandlers(__instance);
}

[HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.AddLocalHostPlayer))]
internal static class MultiplayerPreparationHostLobbyRegistrationPatch
{
    private static void Postfix(StartRunLobby __instance) =>
        MultiplayerGenerationModePatch.RegisterLobbyHandlers(__instance);
}

[HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.InitializeFromMessage))]
internal static class MultiplayerPreparationClientLobbyRegistrationPatch
{
    private static void Postfix(StartRunLobby __instance) =>
        MultiplayerGenerationModePatch.RegisterLobbyHandlers(__instance);
}

[HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.CleanUp))]
internal static class MultiplayerPreparationLobbyCleanupPatch
{
    private static void Prefix(StartRunLobby __instance) =>
        MultiplayerGenerationModePatch.CleanUpLobby(__instance);
}

[HarmonyPatch(typeof(StartRunLobby), "HandlePlayerReadyMessage")]
internal static class MultiplayerPreparationReadyChangePatch
{
    private static void Postfix(StartRunLobby __instance, LobbyPlayerSetReadyMessage message, ulong senderId) =>
        MultiplayerGenerationModePatch.OnReadyChanged(__instance, message.ready, senderId);
}

[HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.SetReady))]
internal static class MultiplayerPreparationLocalReadyChangePatch
{
    private static void Postfix(StartRunLobby __instance, bool ready)
    {
        if (!ready && __instance.NetService.Type == NetGameType.Host)
            // The native local button handler restores its own controls after SetReady returns.
            MultiplayerGenerationModePatch.OnReadyChanged(__instance, ready, __instance.NetService.NetId,
                restoreLobby: false);
    }
}

[HarmonyPatch(typeof(StartRunLobby), "OnDisconnectedFromClientAsHost")]
internal static class MultiplayerPreparationDisconnectPatch
{
    private static void Prefix(StartRunLobby __instance, ulong playerId) =>
        MultiplayerGenerationModePatch.OnRemoteDisconnected(__instance, playerId);
}

[HarmonyPatch(typeof(StartRunLobby), "HandlePlayerJoinedMessage")]
internal static class MultiplayerPreparationJoinPatch
{
    private static void Postfix(StartRunLobby __instance) =>
        MultiplayerGenerationModePatch.OnPlayerJoined(__instance);
}

/// <summary>
/// StartRunLobby transports the host snapshot through its modifier list, but the standard character-select
/// listener deliberately discards all modifiers before it calls NGame.StartNewMultiplayerRun. Capture only our
/// transient carrier immediately before the listener sees the list, then reattach it at NGame. This also keeps
/// vanilla's standard-run "modifiers list is not empty" error from firing on every AutoAnthony multiplayer run.
/// </summary>
[HarmonyPatch(typeof(StartRunLobby), "BeginRunLocally")]
internal static class MultiplayerGenerationMarkerTransportPatch
{
    private sealed class PendingMarker(ChaosPoolSnapshotModifier marker)
    {
        internal ChaosPoolSnapshotModifier Marker { get; } = marker;
    }

    private static readonly ConditionalWeakTable<StartRunLobby, PendingMarker> Pending = new();
    private static readonly object Gate = new();

    private static void Prefix(StartRunLobby __instance, ref List<ModifierModel> modifiers)
    {
        var marker = modifiers.OfType<ChaosPoolSnapshotModifier>()
            .LastOrDefault(snapshot => snapshot.MultiplayerGenerationModeSpecified);
        if (marker is null) return;

        lock (Gate)
        {
            Pending.Remove(__instance);
            Pending.Add(__instance, new PendingMarker(marker));
        }
        modifiers = modifiers.Where(modifier => modifier != marker).ToList();
        ChaosDiagnostics.Trace($"[AutoAnthony] Captured the multiplayer generation carrier before the lobby listener; authoritativeSnapshot={!string.IsNullOrEmpty(marker.PoolSnapshot)}.");
    }

    internal static bool TryTake(StartRunLobby lobby, out ChaosPoolSnapshotModifier? marker)
    {
        lock (Gate)
        {
            if (!Pending.TryGetValue(lobby, out var pending))
            {
                marker = null;
                return false;
            }
            Pending.Remove(lobby);
            marker = pending.Marker;
            return true;
        }
    }
}

[HarmonyPatch(typeof(NMainMenu), "AbandonRun")]
internal static class ChaosAbandonRunCleanupPatch
{
    private static Exception? Finalizer(Exception? __exception)
    {
        // RunManager.ToSave must still see the active generated pools while the abandoned run is written to
        // history. Clear them only after the original method has finished, including its cloud-save work, so
        // main-menu UI and later profile operations cannot observe a stale run-scoped cache.
        ChaosRunDefinitions.DeactivateRun();
        return __exception;
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.InitIds))]
[HarmonyAfter("ActLikeIt2")]
internal static class ChaosModelDbReadyPatch
{
    private static void Postfix()
    {
        QuickSlSaveTransport.Install();
        // Library preview is deterministic and independent of the selected run modes.
        using var generationMode = ChaosModSettings.OverrideGenerationMode(false);
        try
        {
            EnsureLibraryCardsInModelDb();
            _ = ModelDb.Modifier<BalanceAdjustmentModifier>().Id;
            ChaosRunDefinitions.ActivateLibraryPreview();
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
            StartupDevelopmentAudit.Run();
#endif
        }
        catch (Exception exception)
        {
            Log.Error($"[AutoAnthony] Startup initialization failed without blocking game startup: {exception}");
        }
        finally
        {
            ChaosRunDefinitions.DeactivateRun();
        }
    }

    private static void EnsureLibraryCardsInModelDb()
    {
        var ancientFuel = ModelDb.Card<AncientFuel>();
        var cards = ModelDb.AllCards.ToList();

        // ModelDb.AllCards is cached from the currently visible character pools. Those pools are deliberately
        // swapped only while a chaos run is active, so a cache made on the title screen otherwise contains no
        // generated cards and every in-run library tab becomes empty. Keep a stable union instead: vanilla cards
        // remain available outside runs, while all six generated families are available to the in-run filters.
        foreach (var character in ChaosRunDefinitions.SupportedPools)
        foreach (var type in ChaosCardRegistry.TypesFor(character))
            cards.Add(ModelDb.GetById<CardModel>(ModelDb.GetId(type)));
        cards.Add(ancientFuel);

        AccessTools.Field(typeof(ModelDb), "_allCards").SetValue(null, cards.Distinct().ToArray());
    }
}

[HarmonyPatch(typeof(NGame), nameof(NGame.StartNewSingleplayerRun))]
internal static class SeedBeforeSingleplayerPatch
{
    private static int _callingOriginal;

    private static bool Prefix(
        NGame __instance,
        Player player,
        bool shouldSave,
        IReadOnlyList<ActModel> acts,
        ref IReadOnlyList<ModifierModel> modifiers,
        string seed,
        GameMode gameMode,
        bool isCustomGame,
        int ascensionLevel,
        DateTimeOffset? dailyTime,
        ref Task<RunState> __result)
    {
        if (Volatile.Read(ref _callingOriginal) > 0) return true;
        modifiers = BalanceAdjustmentModifier.Configure(modifiers,
            ChaosModSettings.Enabled && ChaosModSettings.BiweeklyBalanceAdjustments);
        if (!ChaosModSettings.EffectiveGeneratedCardsEnabled)
        {
            SurpriseCardKnowledge.BeginNewRun();
            ChaosRunDefinitions.DeactivateRun();
            return true;
        }
        var generatedCharacter = ChaosCharacterMapping.From(player.Character);
        if (!generatedCharacter.HasValue)
        {
            SurpriseCardKnowledge.BeginNewRun();
            ChaosRunDefinitions.DeactivateRun();
            if (ChaosModSettings.EffectiveUltimateChaos) UltimateChaosStarters.Grant(player);
            return true;
        }

        __result = StartAfterGeneration(__instance, generatedCharacter.Value, player, shouldSave, acts,
            modifiers, seed, gameMode, isCustomGame, ascensionLevel, dailyTime);
        return false;
    }

    private static async Task<RunState> StartAfterGeneration(
        NGame game,
        GeneratedCharacter generatedCharacter,
        Player player,
        bool shouldSave,
        IReadOnlyList<ActModel> acts,
        IReadOnlyList<ModifierModel> modifiers,
        string seed,
        GameMode gameMode,
        bool isCustomGame,
        int ascensionLevel,
        DateTimeOffset? dailyTime)
    {
        SurpriseCardKnowledge.BeginNewRun();
        ChaosGenerationProgressOverlay? generationProgress = null;
        try
        {
            generationProgress = await ChaosRunDefinitions.ActivateAsync(generatedCharacter, seed);
        }
        catch (Exception exception)
        {
            // Run generation is optional mod work performed before the vanilla async start. Never fault that outer
            // task: NCharacterSelect has already entered its transition state and does not recover from an exception,
            // which presents as a permanent black screen. ActivateAsync has restored the prior runtime state; make
            // this one run vanilla and retain the full exception in the log.
            ChaosRunDefinitions.DeactivateRun();
            Log.Error($"[AutoAnthony] Card-pool generation failed; starting this run with original card pools instead: {exception}");
        }
        using var progress = generationProgress;
        if (ChaosRunDefinitions.IsRunActive)
        {
            ChaosCardDiscovery.ResetGeneratedCardsForNewRun();
            ChaosPoolSnapshot.PrimeRunPayload(ChaosRunDefinitions.ActiveCharacters,
                ChaosRunDefinitions.ActiveSeed, ChaosRunDefinitions.GetAllCards());
            ChaosDiagnostics.Trace($"[AutoAnthony] Activated singleplayer generated-card pools: "
                     + $"character={generatedCharacter}, seed={ChaosRunDefinitions.ActiveSeed}, "
                     + $"UltimateChaos={ChaosRunDefinitions.ActiveUltimateChaos}, "
                     + $"ReplaceStartingCards={ChaosRunDefinitions.ActiveReplaceStartingCards}, "
                     + $"NumericBalanceOptimization={ChaosRunDefinitions.ActiveNumericBalanceOptimization}, "
                     + $"NumericRandom={ChaosRunDefinitions.ActiveNumericRandomMode}, "
                     + $"PreserveOriginal={ChaosRunDefinitions.ActivePreserveOriginalCards}.");
        }

        // The overlay describes AutoAnthony's generation work, not the remainder of vanilla's run-start task.
        // Release it before optional act-selection frameworks can present an interactive route choice.
        generationProgress?.Dispose();
        generationProgress = null;

        Task<RunState> originalTask;
        Interlocked.Increment(ref _callingOriginal);
        try
        {
            PreparedStartingDeck.Refresh(player);
            if (ChaosRunDefinitions.IsRunActive && ChaosRunDefinitions.ActiveUltimateChaos)
                UltimateChaosStarters.Grant(player);
            originalTask = game.StartNewSingleplayerRun(player, shouldSave, acts, modifiers, seed, gameMode,
                isCustomGame, ascensionLevel, dailyTime);
        }
        finally
        {
            Interlocked.Decrement(ref _callingOriginal);
        }
        var runState = await originalTask;
        SurpriseCardKnowledge.RecordOwnedCards(runState);
        return runState;
    }
}

internal static class ChaosCharacterMapping
{
    internal static GeneratedCharacter? From(CharacterModel character) => character switch
    {
        Ironclad => GeneratedCharacter.Ironclad,
        Silent => GeneratedCharacter.Silent,
        Defect => GeneratedCharacter.Defect,
        Necrobinder => GeneratedCharacter.Necrobinder,
        Regent => GeneratedCharacter.Regent,
        Fool => GeneratedCharacter.Fool,
        _ => null
    };

    internal static GeneratedCharacter[] From(SerializableRun save) =>
        FromIds(save.Players.Select(player => player.CharacterId));

    internal static GeneratedCharacter[] From(RunHistory history) =>
        FromIds(history.Players.Select(player => player.Character));

    internal static GeneratedCharacter[] FromIds(IEnumerable<ModelId?> ids) => ids
        .Select(id => id == ModelDb.Character<Ironclad>().Id ? GeneratedCharacter.Ironclad
            : id == ModelDb.Character<Silent>().Id ? GeneratedCharacter.Silent
            : id == ModelDb.Character<Defect>().Id ? GeneratedCharacter.Defect
            : id == ModelDb.Character<Necrobinder>().Id ? GeneratedCharacter.Necrobinder
            : id == ModelDb.Character<Regent>().Id ? GeneratedCharacter.Regent
            : id == ModelDb.Character<Fool>().Id ? GeneratedCharacter.Fool
            : (GeneratedCharacter?)null)
        .Where(character => character.HasValue).Select(character => character!.Value)
        .Distinct().OrderBy(character => character).ToArray();
}

[HarmonyPatch(typeof(NGame), nameof(NGame.StartNewMultiplayerRun))]
internal static class SeedBeforeMultiplayerPatch
{
    private static int _callingOriginal;

    private static bool Prefix(
        NGame __instance,
        List<Player> players,
        StartRunLobby lobby,
        bool shouldSave,
        IReadOnlyList<ActModel> acts,
        IReadOnlyList<ModifierModel> modifiers,
        string seed,
        int ascensionLevel,
        DateTimeOffset? dailyTime,
        ref Task<RunState> __result)
    {
        if (Volatile.Read(ref _callingOriginal) > 0) return true;
        IReadOnlyList<ModifierModel> effectiveModifiers = modifiers;
        if (!modifiers.OfType<ChaosPoolSnapshotModifier>()
                .Any(snapshot => snapshot.MultiplayerGenerationModeSpecified)
            && MultiplayerGenerationMarkerTransportPatch.TryTake(lobby, out var transportedMarker)
            && transportedMarker is not null)
        {
            effectiveModifiers = modifiers.Append(transportedMarker).ToArray();
            ChaosDiagnostics.Trace("[AutoAnthony] Reattached the host multiplayer generation carrier at NGame run creation.");
        }
        __result = StartAfterGeneration(__instance, players, lobby, shouldSave, acts, effectiveModifiers, seed, ascensionLevel,
            dailyTime);
        return false;
    }

    private static async Task<RunState> StartAfterGeneration(
        NGame game,
        List<Player> players,
        StartRunLobby lobby,
        bool shouldSave,
        IReadOnlyList<ActModel> acts,
        IReadOnlyList<ModifierModel> modifiers,
        string seed,
        int ascensionLevel,
        DateTimeOffset? dailyTime)
    {
        SurpriseCardKnowledge.BeginNewRun();
        var generationMarker = modifiers.OfType<ChaosPoolSnapshotModifier>()
            .LastOrDefault(snapshot => snapshot.MultiplayerGenerationModeSpecified);
        var enabled = generationMarker?.MultiplayerModEnabled ?? ChaosModSettings.Enabled;
        var addGeneratedCards = generationMarker?.MultiplayerAddGeneratedCardsSpecified == true
            ? generationMarker.MultiplayerAddGeneratedCards
            : generationMarker is null ? ChaosModSettings.AddGeneratedCards : true;
        var ultimateChaos = generationMarker?.MultiplayerUltimateChaos
                            ?? ChaosModSettings.EffectiveUltimateChaos;
        var replaceStartingCards = generationMarker?.MultiplayerReplaceStartingCardsSpecified == true
            ? generationMarker.MultiplayerReplaceStartingCards
            : generationMarker is null ? ChaosModSettings.ReplaceStartingCards : true;
        var numericBalanceOptimization = generationMarker?.MultiplayerNumericBalanceOptimizationSpecified == true
            ? generationMarker.MultiplayerNumericBalanceOptimization
            : generationMarker is null ? ChaosModSettings.EffectiveNumericBalanceOptimization : true;
        var numericRandomMode = generationMarker?.MultiplayerNumericRandomMode
                                ?? ChaosModSettings.EffectiveNumericRandomMode;
        var preserveOriginalCards = generationMarker?.MultiplayerPreserveOriginalCards
                                    ?? ChaosModSettings.PreserveOriginalCards;
        var randomCardArt = generationMarker?.MultiplayerRandomCardArtSpecified == true
            ? generationMarker.MultiplayerRandomCardArt
            : ChaosModSettings.RandomCardArt;
        var biweeklyBalanceAdjustments = generationMarker?.MultiplayerBiweeklyBalanceAdjustmentsSpecified == true
            ? generationMarker.MultiplayerBiweeklyBalanceAdjustments
            : ChaosModSettings.BiweeklyBalanceAdjustments;
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        if (generationMarker is not null && enabled != ChaosModSettings.Enabled)
            Log.Info($"[AutoAnthony] Using host multiplayer enabled setting instead of the local setting: Enabled={enabled}.");
        if (generationMarker?.MultiplayerAddGeneratedCardsSpecified == true
            && addGeneratedCards != ChaosModSettings.AddGeneratedCards)
            Log.Info($"[AutoAnthony] Using host multiplayer card-pool setting instead of the local setting: AddGeneratedCards={addGeneratedCards}.");
        if (generationMarker is not null && ultimateChaos != ChaosModSettings.UltimateChaos)
            Log.Info($"[AutoAnthony] Using host multiplayer generation mode instead of the local setting: UltimateChaos={ultimateChaos}.");
        if (generationMarker?.MultiplayerReplaceStartingCardsSpecified == true
            && replaceStartingCards != ChaosModSettings.ReplaceStartingCards)
            Log.Info($"[AutoAnthony] Using host multiplayer starting-card setting instead of the local setting: ReplaceStartingCards={replaceStartingCards}.");
        if (generationMarker?.MultiplayerNumericBalanceOptimizationSpecified == true
            && numericBalanceOptimization != ChaosModSettings.NumericBalanceOptimization)
            Log.Info($"[AutoAnthony] Using host multiplayer numeric setting instead of the local setting: NumericBalanceOptimization={numericBalanceOptimization}.");
#endif
        var characters = lobby.Players.Select(player => ChaosCharacterMapping.From(player.character))
            .Where(character => character.HasValue).Select(character => character!.Value).ToArray();
        var preparedPools = MultiplayerGenerationModePatch.TakePreparedPools(lobby);
        using var preparedProgress = preparedPools?.Progress;
        ChaosGenerationProgressOverlay? generationProgress = preparedProgress;
        if (enabled && addGeneratedCards && characters.Length > 0 && preparedPools?.Pools is { } prepared)
        {
            if (!string.Equals(seed, prepared.Seed, StringComparison.Ordinal)
                || !string.IsNullOrWhiteSpace(generationMarker?.MultiplayerGenerationFingerprint)
                && !string.Equals(preparedPools.Fingerprint, generationMarker.MultiplayerGenerationFingerprint,
                    StringComparison.Ordinal))
                throw new InvalidDataException(
                    "The prepared host multiplayer pools differ from the seed or fingerprint in the begin-run marker.");
            ChaosRunDefinitions.InstallPreparedPools(characters, prepared);
            ChaosDiagnostics.Trace($"[AutoAnthony] Activated host-authored multiplayer pools without peer regeneration: "
                     + $"gameplay={preparedPools.Fingerprint}, cards={prepared.Definitions.Values.Sum(cards => cards.Count)}.");
        }
        else if (enabled && addGeneratedCards && characters.Length > 0
            && !string.IsNullOrEmpty(generationMarker?.PoolSnapshot))
        {
            var hostPayload = generationMarker.PoolSnapshot;
            var reboundPayload = ChaosPoolSnapshot.RebindMultiplayerActiveCharacters(hostPayload, characters, seed);
            if (!ChaosPoolSnapshot.TryReadComplete(reboundPayload, characters, seed,
                    out var definitions, out var snapshotOptions, out var report, requireCurrentSchema: true))
                throw new InvalidDataException(
                    $"The authoritative multiplayer pool snapshot is incomplete: {report.Failure}");
            ChaosRunDefinitions.InstallPreparedPools(characters,
                new ChaosRunDefinitions.PreparedPools(seed, snapshotOptions, definitions, Progress: null));
            ChaosDiagnostics.Trace($"[AutoAnthony] Restored host-authoritative multiplayer pools: "
                + $"fingerprint={ChaosPoolSnapshot.MultiplayerFingerprint(hostPayload)}, cards={report.RestoredCards}.");
        }
        else if (enabled && addGeneratedCards && characters.Length > 0)
        {
            generationProgress = await ChaosRunDefinitions.ActivateAsync(characters, seed, ultimateChaos,
                replaceStartingCards, numericBalanceOptimization, numericRandomMode, preserveOriginalCards,
                randomCardArt);
            // Older peers may not support the host-authored snapshot protocol. Keep deterministic regeneration as
            // a compatibility path, then verify the lightweight begin-run fingerprint below.
            if (!string.IsNullOrWhiteSpace(generationMarker?.MultiplayerGenerationFingerprint))
            {
                var localFingerprint = ChaosPoolSnapshot.MultiplayerGameplayFingerprint(
                    ChaosRunDefinitions.GetAllCards());
                if (!string.Equals(localFingerprint, generationMarker.MultiplayerGenerationFingerprint,
                        StringComparison.Ordinal))
                    throw new InvalidDataException(
                        $"Generated multiplayer card pools differ from the host (host={generationMarker.MultiplayerGenerationFingerprint}, local={localFingerprint}). Ensure every player uses the same AutoAnthony version and gameplay component mods.");
                ChaosDiagnostics.Trace($"[AutoAnthony] Verified deterministic multiplayer pools: fingerprint={localFingerprint}.");
            }
            else
                Log.Warn("[AutoAnthony] The host did not provide a generated-pool fingerprint; using deterministic peer generation for compatibility with an older version.");
        }
        using var progress = generationProgress;
        if (enabled && addGeneratedCards && ChaosRunDefinitions.IsRunActive)
        {
            ChaosCardDiscovery.ResetGeneratedCardsForNewRun();
            ChaosPoolSnapshot.PrimeRunPayload(ChaosRunDefinitions.ActiveCharacters,
                ChaosRunDefinitions.ActiveSeed, ChaosRunDefinitions.GetAllCards());
            ChaosDiagnostics.Trace($"[AutoAnthony] Activated multiplayer generated-card pools for [{string.Join(", ", ChaosRunDefinitions.ActiveCharacters)}] with seed {ChaosRunDefinitions.ActiveSeed}.");
        }
        else
        {
            ChaosRunDefinitions.DeactivateRun();
            ChaosDiagnostics.Trace("[AutoAnthony] Multiplayer card-pool replacement is disabled for this run.");
        }
        // As in singleplayer, the generated-pool overlay must not survive into vanilla's async room/act entry.
        // Besides preventing stale black screens, this lets optional route selectors receive mouse input.
        generationProgress?.Dispose();
        generationProgress = null;

        Task<RunState> originalTask;
        Interlocked.Increment(ref _callingOriginal);
        try
        {
            var runModifiers = modifiers.Where(modifier => modifier is not ChaosPoolSnapshotModifier snapshot
                                                            || !snapshot.MultiplayerGenerationModeSpecified)
                .ToArray();
            runModifiers = BalanceAdjustmentModifier.Configure(runModifiers,
                enabled && biweeklyBalanceAdjustments).ToArray();
            var sharedStarters = enabled && addGeneratedCards && (characters.Length == 0
                ? ultimateChaos : ChaosRunDefinitions.IsRunActive && ChaosRunDefinitions.ActiveUltimateChaos);
            foreach (var player in players)
            {
                PreparedStartingDeck.Refresh(player);
                if (sharedStarters) UltimateChaosStarters.Grant(player);
            }
            originalTask = game.StartNewMultiplayerRun(players, lobby, shouldSave, acts, runModifiers, seed, ascensionLevel,
                dailyTime);
        }
        finally
        {
            Interlocked.Decrement(ref _callingOriginal);
        }
        var runState = await originalTask;
        SurpriseCardKnowledge.RecordOwnedCards(runState);
        return runState;
    }
}

[HarmonyPatch(typeof(ColorfulPhilosophers), "GenerateInitialOptions")]
internal static class ColorfulPhilosophersChaosPoolPatch
{
    private static readonly System.Reflection.MethodInfo OfferRewardsMethod =
        AccessTools.Method(typeof(ColorfulPhilosophers), "OfferRewards", [typeof(CardPoolModel)]);

    private static bool Prefix(ColorfulPhilosophers __instance, ref IReadOnlyList<EventOption> __result)
    {
        if (!ChaosRunDefinitions.IsRunActive || __instance.Owner is not { } owner) return true;

        // Character.CardPool is replaced with its generated counterpart during a run. The vanilla event compares
        // those generated pools against a hard-coded list of vanilla pool instances and consequently finds no
        // matches. Rebuild the same ordered choices entirely in generated-pool space.
        var unlocked = owner.UnlockState.CharacterCardPools.ToHashSet();
        var ownPool = owner.Character.CardPool;
        var options = OrderedChaosPools()
            .Where(pool => pool != ownPool && unlocked.Contains(pool))
            .Select(pool => new EventOption(__instance,
                () => OfferRewards(__instance, pool),
                "COLORFUL_PHILOSOPHERS.pages.INITIAL.options." + pool.EnergyColorName.ToUpperInvariant()))
            .ToList();
        while (options.Count > Math.Min(3, options.Count))
            options.RemoveAt(__instance.Rng.NextInt(options.Count));
        __result = options;
        return false;
    }

    private static IEnumerable<CardPoolModel> OrderedChaosPools()
    {
        yield return ModelDb.CardPool<ChaosNecrobinderCardPool>();
        yield return ModelDb.CardPool<ChaosIroncladCardPool>();
        yield return ModelDb.CardPool<ChaosRegentCardPool>();
        yield return ModelDb.CardPool<ChaosSilentCardPool>();
        yield return ModelDb.CardPool<ChaosDefectCardPool>();
        yield return ModelDb.CardPool<ChaosFoolCardPool>();
        foreach (var pool in ExternalComponentCharacterApi.GetActiveCardPools())
            yield return pool;
    }

    private static Task OfferRewards(ColorfulPhilosophers instance, CardPoolModel pool) =>
        (Task)(OfferRewardsMethod.Invoke(instance, [pool])
            ?? throw new InvalidOperationException("Colorful Philosophers reward task was null."));
}

[HarmonyPatch(typeof(TheFutureOfPotions), "get_PotionToCardType")]
internal static class FutureOfPotionsChaosRewardCoveragePatch
{
    internal const int RequiredChoices = 3;

    internal static CardType? SelectAvailableType(IReadOnlyDictionary<CardType, int> counts,
        CardType requested, bool allowPower, int minimum = RequiredChoices)
    {
        var allowed = allowPower
            ? new[] { CardType.Attack, CardType.Skill, CardType.Power }
            : new[] { CardType.Attack, CardType.Skill };
        if (allowed.Contains(requested) && counts.GetValueOrDefault(requested) >= minimum)
            return requested;
        return allowed.Where(type => counts.GetValueOrDefault(type) >= minimum)
            .Select(type => (CardType?)type).FirstOrDefault();
    }

    private static void Postfix(TheFutureOfPotions __instance,
        Dictionary<PotionModel, CardType> __result)
    {
        if (!ChaosRunDefinitions.IsRunActive || __instance.Owner is not { } owner) return;
        var pool = owner.Character.CardPool;
        var builtIn = pool is ChaosIroncladCardPool or ChaosSilentCardPool or ChaosDefectCardPool
            or ChaosNecrobinderCardPool or ChaosRegentCardPool or ChaosFoolCardPool;
        // Keep the pre-existing external-pool policy; external integrations are outside this focused fix.
        var minimum = builtIn ? RequiredChoices : 1;
        // Vanilla offers three distinct cards. The first candidate is blacklisted before selecting the next,
        // so mere non-emptiness does not establish that this rarity/type can satisfy the event's contract.
        var counts = pool.GetUnlockedCards(owner.UnlockState, owner.RunState.CardMultiplayerConstraint)
            .Where(card => !builtIn || card.IsAllowedInRun(owner.RunState)).DistinctBy(card => card.Id)
            .GroupBy(card => (card.Rarity, card.Type))
            .ToDictionary(group => group.Key, group => group.Count());
        foreach (var potion in __result.Keys.ToArray())
        {
            var rarity = potion.Rarity switch
            {
                MegaCrit.Sts2.Core.Entities.Potions.PotionRarity.Rare
                    or MegaCrit.Sts2.Core.Entities.Potions.PotionRarity.Event => CardRarity.Rare,
                MegaCrit.Sts2.Core.Entities.Potions.PotionRarity.Uncommon => CardRarity.Uncommon,
                _ => CardRarity.Common
            };
            var typeCounts = counts.Where(pair => pair.Key.Rarity == rarity)
                .ToDictionary(pair => pair.Key.Type, pair => pair.Value);
            var allowPower = potion.Rarity is not (MegaCrit.Sts2.Core.Entities.Potions.PotionRarity.Common
                or MegaCrit.Sts2.Core.Entities.Potions.PotionRarity.Token);
            var fallback = SelectAvailableType(typeCounts, __result[potion], allowPower, minimum);
            if (fallback is null)
            {
                Log.Error($"[AutoAnthony] The Future of Potions found no {rarity} type with {minimum} distinct cards in the active generated pool.");
                continue;
            }
            if (fallback.Value == __result[potion]) continue;
            Log.Warn($"[AutoAnthony] The Future of Potions replaced insufficient {rarity} {__result[potion]} "
                     + $"with {fallback} for the active generated pool.");
            __result[potion] = fallback.Value;
        }
    }
}

[HarmonyPatch(typeof(RunState), nameof(RunState.FromSerializable))]
internal static class SeedBeforeLoadPatch
{
    private static void Prefix(SerializableRun save)
    {
        // RunState.FromSerializable can be called repeatedly with the same SerializableRun (combat checkpoint,
        // return-to-menu, then Continue). Loading must not consume the marker from that shared object.
        var snapshot = ChaosPoolSnapshot.ReadFrom(save);
        if (!CanonicalizedMultiplayerSnapshotPatch.IsCanonicalizing)
            SurpriseCardKnowledge.RestoreFrom(save, ChaosPoolSnapshot.ReadSurpriseKnowledge(save));
        var characters = ChaosCharacterMapping.From(save);
        if (characters.Length == 0)
        {
            ChaosRunDefinitions.DeactivateRun();
            return;
        }

        var containsPoolManagedGeneratedCards = string.IsNullOrWhiteSpace(snapshot)
            && save.Players.SelectMany(player => player.Deck)
            .Any(card => card.Id is { } id && ChaosCardRegistry.IsGeneratedCardId(id)
                         && !IsStandaloneFreeformCard(card));
        if (!RequiresGeneratedPoolActivation(snapshot, containsPoolManagedGeneratedCards))
        {
            ChaosRunDefinitions.DeactivateRun();
            ChaosDiagnostics.Trace("[AutoAnthony] Restored a vanilla run because the save contains neither an "
                     + "AutoAnthony pool snapshot nor pool-managed generated card IDs.");
            return;
        }

        // SaveRun internally materializes a temporary RunState from the SerializableRun it has just created.
        // Check its exact cached payload before opening gzip. The pool seed can legitimately differ from
        // the current gameplay seed after an Endless loop.
        if (ChaosRunDefinitions.IsRunActive
            && ChaosRunDefinitions.ActiveCharacters.SequenceEqual(characters)
            && ChaosPoolSnapshot.IsCachedRunPayload(characters, ChaosRunDefinitions.ActiveSeed,
                ChaosRunDefinitions.GetAllCards(), snapshot))
            return;
        if (CanonicalizedMultiplayerSnapshotPatch.TryInstall(save, characters, snapshot)) return;

        var runtimeSeed = save.SerializableRng.Seed ?? string.Empty;
        var report = ChaosRunDefinitions.ActivateFromRunSave(characters, runtimeSeed, snapshot);
        var seed = ChaosRunDefinitions.ActiveSeed;
        var pools = ChaosRunDefinitions.GetAllCards();
        if (report.RegeneratedCards == 0 && report.Failure is null)
            ChaosPoolSnapshot.PrimeRunPayload(characters, seed, pools, snapshot);
        else
            // Native Continue re-saves this SerializableRun to increment NumReloads. Carry the repaired marker
            // through that existing write so returning to the menu immediately cannot undo recovery.
            ChaosPoolSnapshot.WriteRecoveredPayload(save, characters, seed, pools);
        ChaosDiagnostics.Trace($"[AutoAnthony] Restored generated-card pools for [{string.Join(", ", characters)}]: "
            + (string.Equals(runtimeSeed, seed, StringComparison.Ordinal)
                ? string.Empty
                : $"runtimeSeed={runtimeSeed}, poolSeed={seed}, ")
            + $"savedVersion={report.SavedVersion}, currentVersion={ChaosPoolSnapshot.ModVersion}, "
            + $"kept={report.RestoredCards}, regenerated={report.RegeneratedCards}"
            + (report.Failure is null ? string.Empty : $", note={report.Failure}"));
    }

    internal static bool RequiresGeneratedPoolActivation(string? snapshot, bool containsGeneratedCards) =>
        !string.IsNullOrWhiteSpace(snapshot) || containsGeneratedCards;

    internal static bool IsStandaloneFreeformCard(SerializableCard card) =>
        card.Props?.strings?.Any(property =>
            property.name == nameof(ChaosCardModel.FreeformDefinitionPayload)
            && !string.IsNullOrWhiteSpace(property.value)) == true;

    private static void Postfix(RunState __result)
    {
        // The marker only transports the compact pool snapshot. Keep it in the SerializableRun for any later
        // reload of that object, but remove its mutable model from ordinary runtime modifier hooks and UI.
        var modifiers = __result.Modifiers.Where(modifier => modifier is not ChaosPoolSnapshotModifier).ToArray();
        if (modifiers.Length != __result.Modifiers.Count)
            AccessTools.Property(typeof(RunState), nameof(RunState.Modifiers)).SetValue(__result, modifiers);
    }
}

/// <summary>
/// The load lobby carries serializable IDs, so it can wait to activate definitions until the run starts.
/// Keep the longer join window for a host that needed to migrate a generated save.
/// </summary>
[HarmonyPatch(typeof(LoadRunLobby), MethodType.Constructor,
    [typeof(INetGameService), typeof(ILoadRunLobbyListener), typeof(SerializableRun)])]
internal static class MultiplayerLoadLobbySnapshotPatch
{
    private static void Postfix(LoadRunLobby __instance)
    {
        if (!string.IsNullOrEmpty(ChaosPoolSnapshot.ReadFrom(__instance.Run)))
            __instance.ClientResponseTimeout = Math.Max(__instance.ClientResponseTimeout, 60_000);
    }
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.ToSave))]
internal static class SaveGeneratedPoolPatch
{
    private static void Postfix(ref SerializableRun __result)
    {
        AttachSnapshot(__result);
    }

    internal static void AttachSnapshot(SerializableRun save) => AttachSnapshot(save,
        ChaosRunDefinitions.IsRunActive ? SurpriseCardKnowledge.ToSavePayload() : null);

    internal static void AttachSnapshot(SerializableRun save, string? surpriseKnowledge)
    {
        var characters = ChaosRunDefinitions.ActiveCharacters;
        if (characters.Count == 0)
        {
            ExternalGenerationScope.AttachSnapshot(save);
            return;
        }
        // Defensive replacement keeps repeated ToSave calls and combat replays from accumulating markers.
        _ = ChaosPoolSnapshot.ExtractFrom(save);
        save.Modifiers.Add(ChaosPoolSnapshot.ToCachedSerializableModifier(characters,
            ChaosRunDefinitions.ActiveSeed, ChaosRunDefinitions.GetAllCards(),
            surpriseKnowledge));
    }
}

/// <summary>
/// The live SerializableRun carries all six generated pools so continuing and multiplayer reconnects remain
/// authoritative. Run history is immutable and only renders the players' final decks, so replace that full marker
/// at the dedicated history-save boundary with a sparse marker containing exactly those referenced definitions.
/// </summary>
[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveRunHistory))]
internal static class CompactGeneratedPoolHistoryPatch
{
    private static void Prefix(RunHistory history)
    {
        try
        {
            var snapshotId = ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id;
            if (!history.Modifiers.Any(modifier => modifier.Id == snapshotId)) return;

            var activeCharacters = ChaosCharacterMapping.From(history);
            if (activeCharacters.Length == 0 || !ChaosRunDefinitions.IsRunActive
                                             || ChaosRunDefinitions.ActiveSeed != history.Seed) return;

            var finalDeckIds = history.Players
                .SelectMany(player => player.Deck)
                .Select(card => card.Id)
                .Where(id => id is not null)
                .Select(id => id!)
                .Distinct()
                .ToArray();
            var compact = ChaosPoolSnapshot.ToHistorySerializableModifier(activeCharacters, history.Seed,
                ChaosRunDefinitions.GetAllCards(), finalDeckIds, out var savedCardCount);

            history.Modifiers.RemoveAll(modifier => modifier.Id == snapshotId);
            if (compact is not null) history.Modifiers.Add(compact);
            ChaosDiagnostics.Trace($"[AutoAnthony] Compacted run-history snapshot to {savedCardCount} generated final-deck card definitions "
                     + $"across {history.Players.Count} player(s).");
        }
        catch (Exception exception)
        {
            // History creation must never prevent a run from ending. The original full snapshot remains attached
            // because replacement happens only after the compact payload has been built successfully.
            Log.Warn($"[AutoAnthony] Could not compact the run-history snapshot; preserving the full snapshot: {exception}");
        }
    }
}

/// <summary>
/// Load the host's definitions only while native canonicalization materializes cards. Carry them with the
/// resulting save, then restore the previous runtime pools even if canonicalization fails or the lobby is closed.
/// </summary>
[HarmonyPatch(typeof(RunManager), nameof(RunManager.CanonicalizeSave))]
internal static class CanonicalizedMultiplayerSnapshotPatch
{
    private sealed record PreparedSave(string Payload, ChaosRunDefinitions.RuntimePoolState State);

    private static readonly ConditionalWeakTable<SerializableRun, PreparedSave> PreparedSaves = new();
    [ThreadStatic] private static int _canonicalizationDepth;

    internal static bool IsCanonicalizing => _canonicalizationDepth > 0;

    private static void Prefix(out ChaosRunDefinitions.RuntimePoolState __state)
    {
        __state = ChaosRunDefinitions.CaptureRuntimeState();
        _canonicalizationDepth++;
    }

    private static void Postfix(SerializableRun save, SerializableRun __result)
    {
        if (!ChaosRunDefinitions.IsRunActive)
        {
            if (ChaosCharacterMapping.From(save).Length == 0 && ChaosPoolSnapshot.ReadFrom(save) is { Length: > 0 } payloadOnly)
            {
                _ = ChaosPoolSnapshot.ExtractFrom(__result);
                __result.Modifiers.Add(ChaosPoolSnapshot.CreateSerializableModifier(payloadOnly));
            }
            return;
        }
        SaveGeneratedPoolPatch.AttachSnapshot(__result, ChaosPoolSnapshot.ReadSurpriseKnowledge(save));
        var payload = ChaosPoolSnapshot.ReadFrom(__result)!;
        PreparedSaves.AddOrUpdate(__result, new PreparedSave(payload, ChaosRunDefinitions.CaptureRuntimeState()));
    }

    private static void Finalizer(ChaosRunDefinitions.RuntimePoolState? __state)
    {
        if (__state is null) return;
        try
        {
            ChaosRunDefinitions.RestoreRuntimeState(__state);
        }
        finally
        {
            _canonicalizationDepth--;
        }
    }

    internal static bool TryInstall(SerializableRun save, IReadOnlyList<GeneratedCharacter> characters, string? payload)
    {
        if (payload is null || !PreparedSaves.TryGetValue(save, out var prepared)
            || !string.Equals(payload, prepared.Payload, StringComparison.Ordinal)
            || !prepared.State.ActiveCharacters.SequenceEqual(characters)) return false;
        ChaosRunDefinitions.RestoreRuntimeState(prepared.State);
        return true;
    }
}

[HarmonyPatch(typeof(CardPileCmd), nameof(CardPileCmd.Add),
    [typeof(IEnumerable<CardModel>), typeof(CardPile), typeof(CardPilePosition), typeof(AbstractModel),
        typeof(bool), typeof(bool)])]
internal static class SurpriseModeTrackSeenCardsPatch
{
    private static void Postfix(ref Task<IReadOnlyList<CardPileAddResult>> __result)
    {
        __result = RecordAfterAdd(__result);
    }

    private static async Task<IReadOnlyList<CardPileAddResult>> RecordAfterAdd(
        Task<IReadOnlyList<CardPileAddResult>> task)
    {
        var results = await task;
        SurpriseCardKnowledge.RecordSuccessfulAdds(results);
        if (ChaosModSettings.SurpriseModePro)
        {
            // The pile node may have rendered once before the successful add was recorded. Refresh cards already
            // visible on the combat table so their cost appears immediately; the Pro description remains concealed
            // by the NCard.UpdateVisuals postfix.
            foreach (var result in results)
            {
                if (!result.success || !ChaosCardRegistry.IsGeneratedCardId(result.cardAdded.Id)) continue;
                var node = NCard.FindOnTable(result.cardAdded);
                node?.UpdateVisuals(result.cardAdded.Pile?.Type ?? result.targetPile, CardPreviewMode.Normal);
            }
        }
        return results;
    }
}

internal static class CharacterPoolPatchRouting
{
    private static readonly object PoolCacheGate = new();
    private static readonly Dictionary<GeneratedCharacter, CardModel[]> StartingDeckCache = [];
    private static readonly Dictionary<(GeneratedCharacter Character, bool ReplaceStartingCards,
        bool PreserveOriginalCards, bool IncludeMultiplayer), CardModel[]> PoolContentsCache = [];

    internal static bool ReplacePool<TPool>(ref CardPoolModel result) where TPool : CardPoolModel
    {
        if (!ChaosRunDefinitions.IsRunActive) return true;
        result = ModelDb.CardPool<TPool>();
        return false;
    }

    internal static bool ReplaceStartingDeck(GeneratedCharacter character,
        ref IEnumerable<CardModel> result)
    {
        if (!ChaosRunDefinitions.IsCharacterRunActive(character)
            || !ChaosRunDefinitions.ActiveReplaceStartingCards)
            return true;
        lock (PoolCacheGate)
        {
            if (!StartingDeckCache.TryGetValue(character, out var cards))
            {
                cards = Enumerable.Range(0, ChaosRunDefinitions.BasicCountFor(character))
                    .Select(slot => ChaosCardRegistry.Canonical(character, slot)).ToArray();
                StartingDeckCache.Add(character, cards);
            }
            result = cards;
        }
        return false;
    }

    internal static CardModel[] CachedPoolContents(GeneratedCharacter character,
        bool replaceStartingCards, bool preserveOriginalCards, bool includeMultiplayer, Func<CardModel[]> factory)
    {
        var key = (character, replaceStartingCards, preserveOriginalCards, includeMultiplayer);
        lock (PoolCacheGate)
        {
            if (PoolContentsCache.TryGetValue(key, out var cached)) return cached;
            var created = factory();
            PoolContentsCache.Add(key, created);
            return created;
        }
    }

    internal static CardPoolModel ActivePoolFor(CardPoolModel pool)
    {
        if (!ChaosRunDefinitions.IsRunActive) return pool;
        return pool switch
        {
            IroncladCardPool => ModelDb.CardPool<ChaosIroncladCardPool>(),
            SilentCardPool => ModelDb.CardPool<ChaosSilentCardPool>(),
            DefectCardPool => ModelDb.CardPool<ChaosDefectCardPool>(),
            NecrobinderCardPool => ModelDb.CardPool<ChaosNecrobinderCardPool>(),
            RegentCardPool => ModelDb.CardPool<ChaosRegentCardPool>(),
            FoolCardPool => ModelDb.CardPool<ChaosFoolCardPool>(),
            _ => pool
        };
    }

    /// <summary>
    /// Multiplayer rewards may deserialize CardCreationOptions that captured a vanilla character-pool model
    /// before the authoritative chaos snapshot was activated. Character.CardPool is patched correctly afterward,
    /// but the already-captured object remains vanilla and CardFactory consequently offers original cards. Rebind
    /// every stale character pool at the final GetPossibleCards boundary; this also covers rerolls and rewards
    /// reconstructed from SerializableReward without changing Colorless, Curse, Token, or event-only pools.
    /// </summary>
    internal static void NormalizeCapturedPools(CardCreationOptions options)
    {
        if (!ChaosRunDefinitions.IsRunActive) return;
        var pools = options.CardPools;
        foreach (var pool in pools)
        {
            if (ReferenceEquals(pool, ActivePoolFor(pool))) continue;
            // WithCardPools materializes its input before changing the source collection.
            options.WithCardPools(pools.Select(ActivePoolFor));
            ChaosDiagnostics.Trace("[AutoAnthony] Rebound stale character card pool(s) in CardCreationOptions to the active chaos pools.");
            return;
        }
    }
}

[HarmonyPatch(typeof(CardCreationOptions), nameof(CardCreationOptions.GetPossibleCards))]
internal static class CapturedRewardPoolPatch
{
    private static void Prefix(CardCreationOptions __instance) => CharacterPoolPatchRouting.NormalizeCapturedPools(__instance);
}

[HarmonyPatch(typeof(Ironclad), nameof(Ironclad.CardPool), MethodType.Getter)]
internal static class IroncladPoolPatch
{
    private static bool Prefix(ref CardPoolModel __result) =>
        CharacterPoolPatchRouting.ReplacePool<ChaosIroncladCardPool>(ref __result);
}

[HarmonyPatch(typeof(Ironclad), nameof(Ironclad.StartingDeck), MethodType.Getter)]
internal static class IroncladStartingDeckPatch
{
    private static bool Prefix(ref IEnumerable<CardModel> __result) =>
        CharacterPoolPatchRouting.ReplaceStartingDeck(GeneratedCharacter.Ironclad, ref __result);
}

[HarmonyPatch(typeof(Silent), nameof(Silent.CardPool), MethodType.Getter)]
internal static class SilentPoolPatch
{
    private static bool Prefix(ref CardPoolModel __result) =>
        CharacterPoolPatchRouting.ReplacePool<ChaosSilentCardPool>(ref __result);
}

[HarmonyPatch(typeof(Silent), nameof(Silent.StartingDeck), MethodType.Getter)]
internal static class SilentStartingDeckPatch
{
    private static bool Prefix(ref IEnumerable<CardModel> __result) =>
        CharacterPoolPatchRouting.ReplaceStartingDeck(GeneratedCharacter.Silent, ref __result);
}

[HarmonyPatch(typeof(Defect), nameof(Defect.CardPool), MethodType.Getter)]
internal static class DefectPoolPatch
{
    private static bool Prefix(ref CardPoolModel __result) =>
        CharacterPoolPatchRouting.ReplacePool<ChaosDefectCardPool>(ref __result);
}

[HarmonyPatch(typeof(Defect), nameof(Defect.StartingDeck), MethodType.Getter)]
internal static class DefectStartingDeckPatch
{
    private static bool Prefix(ref IEnumerable<CardModel> __result) =>
        CharacterPoolPatchRouting.ReplaceStartingDeck(GeneratedCharacter.Defect, ref __result);
}

[HarmonyPatch(typeof(Necrobinder), nameof(Necrobinder.CardPool), MethodType.Getter)]
internal static class NecrobinderPoolPatch
{
    private static bool Prefix(ref CardPoolModel __result) =>
        CharacterPoolPatchRouting.ReplacePool<ChaosNecrobinderCardPool>(ref __result);
}

[HarmonyPatch(typeof(Necrobinder), nameof(Necrobinder.StartingDeck), MethodType.Getter)]
internal static class NecrobinderStartingDeckPatch
{
    private static bool Prefix(ref IEnumerable<CardModel> __result) =>
        CharacterPoolPatchRouting.ReplaceStartingDeck(GeneratedCharacter.Necrobinder, ref __result);
}

[HarmonyPatch(typeof(Regent), nameof(Regent.CardPool), MethodType.Getter)]
internal static class RegentPoolPatch
{
    private static bool Prefix(ref CardPoolModel __result) =>
        CharacterPoolPatchRouting.ReplacePool<ChaosRegentCardPool>(ref __result);
}

[HarmonyPatch(typeof(Regent), nameof(Regent.StartingDeck), MethodType.Getter)]
internal static class RegentStartingDeckPatch
{
    private static bool Prefix(ref IEnumerable<CardModel> __result) =>
        CharacterPoolPatchRouting.ReplaceStartingDeck(GeneratedCharacter.Regent, ref __result);
}

[HarmonyPatch(typeof(CardPoolModel), nameof(CardPoolModel.AllCards), MethodType.Getter)]
internal static class ColorlessPoolContentsPatch
{
    private static bool Prefix(CardPoolModel __instance, ref IEnumerable<CardModel> __result)
    {
        if (!ChaosRunDefinitions.IsRunActive) return true;
        var includeMultiplayer = RunManager.Instance.DebugOnlyGetState()?.Players.Count > 1;
        if (__instance is ColorlessCardPool)
        {
            var preserveOriginalCards = ChaosRunDefinitions.ActivePreserveOriginalCards;
            __result = CharacterPoolPatchRouting.CachedPoolContents(GeneratedCharacter.Colorless,
                replaceStartingCards: true, preserveOriginalCards, includeMultiplayer, () =>
                {
                    var generatedColorless = VisibleTypes(GeneratedCharacter.Colorless, includeMultiplayer)
                        .Select(type => ModelDb.GetById<CardModel>(ModelDb.GetId(type)));
                    return preserveOriginalCards
                        ? generatedColorless.Concat(
                                ChaosRunDefinitions.OriginalCardsForPreservedPool(GeneratedCharacter.Colorless))
                            .ToArray()
                        : generatedColorless.ToArray();
                });
            return false;
        }

        var character = __instance switch
        {
            ChaosIroncladCardPool => GeneratedCharacter.Ironclad,
            ChaosSilentCardPool => GeneratedCharacter.Silent,
            ChaosDefectCardPool => GeneratedCharacter.Defect,
            ChaosNecrobinderCardPool => GeneratedCharacter.Necrobinder,
            ChaosRegentCardPool => GeneratedCharacter.Regent,
            ChaosFoolCardPool => GeneratedCharacter.Fool,
            _ => (GeneratedCharacter?)null
        };
        if (character is null) return true;

        var replaceStartingCards = ChaosRunDefinitions.ActiveReplaceStartingCards;
        var preserveOriginalCardsForCharacter = ChaosRunDefinitions.ActivePreserveOriginalCards;
        __result = CharacterPoolPatchRouting.CachedPoolContents(character.Value, replaceStartingCards,
            preserveOriginalCardsForCharacter, includeMultiplayer, () =>
            {
                var firstGeneratedSlot = replaceStartingCards
                    ? 0
                    : ChaosRunDefinitions.BasicCountFor(character.Value);
                var generated = VisibleTypes(character.Value, includeMultiplayer).Skip(firstGeneratedSlot)
                    .Select(type => ModelDb.GetById<CardModel>(ModelDb.GetId(type)))
                    // Preserving the original non-Basic pool is a replacement policy for Ancients, not an additive one:
                    // character rewards and Ancient relics use the two vanilla Ancients, while generated Ancient slots
                    // remain unavailable implementation placeholders for the fixed registry/snapshot schema.
                    .Where(card => !preserveOriginalCardsForCharacter || card.Rarity != CardRarity.Ancient);
                var originalBasic = replaceStartingCards
                    ? Enumerable.Empty<CardModel>()
                    : OriginalBasicCards(character.Value);
                var originalNonBasic = preserveOriginalCardsForCharacter
                    ? OriginalNonBasicCards(character.Value)
                    : Enumerable.Empty<CardModel>();
                return originalBasic.Concat(generated).Concat(originalNonBasic).ToArray();
            });
        return false;
    }

    private static IEnumerable<Type> VisibleTypes(GeneratedCharacter character, bool includeMultiplayer) =>
        includeMultiplayer ? ChaosCardRegistry.TypesFor(character)
            : ChaosCardRegistry.TypesFor(character).Take(ChaosRunDefinitions.CountFor(character));

    private static IEnumerable<CardModel> OriginalBasicCards(GeneratedCharacter character) => (character switch
        {
            GeneratedCharacter.Ironclad => ModelDb.CardPool<IroncladCardPool>().AllCards,
            GeneratedCharacter.Silent => ModelDb.CardPool<SilentCardPool>().AllCards,
            GeneratedCharacter.Defect => ModelDb.CardPool<DefectCardPool>().AllCards,
            GeneratedCharacter.Necrobinder => ModelDb.CardPool<NecrobinderCardPool>().AllCards,
            GeneratedCharacter.Regent => ModelDb.CardPool<RegentCardPool>().AllCards,
            GeneratedCharacter.Fool => ModelDb.CardPool<FoolCardPool>().AllCards,
            _ => Array.Empty<CardModel>()
        }).Where(card => card.Rarity == CardRarity.Basic
                         && card.MultiplayerConstraint != CardMultiplayerConstraint.MultiplayerOnly);

    private static IEnumerable<CardModel> OriginalNonBasicCards(GeneratedCharacter character) =>
        ChaosRunDefinitions.OriginalCardsForPreservedPool(character)
            .Where(card => card.Rarity != CardRarity.Basic);
}

[HarmonyPatch(typeof(CardModel), nameof(CardModel.Title), MethodType.Getter)]
internal static class ChaosCardTitlePatch
{
    private static bool Prefix(CardModel __instance, ref string __result)
    {
        if (__instance is not ChaosCardModel chaosCard) return true;
        __result = chaosCard.DynamicTitle;
        return false;
    }
}

[HarmonyPatch(typeof(NCardLibrary), nameof(NCardLibrary._Ready))]
internal static class ChaosCardLibraryPoolPatch
{
    private static readonly System.Reflection.FieldInfo PoolFiltersField = AccessTools.Field(typeof(NCardLibrary), "_poolFilters");
    private static readonly System.Reflection.FieldInfo IroncladFilterField = AccessTools.Field(typeof(NCardLibrary), "_ironcladFilter");
    private static readonly System.Reflection.FieldInfo SilentFilterField = AccessTools.Field(typeof(NCardLibrary), "_silentFilter");
    private static readonly System.Reflection.FieldInfo DefectFilterField = AccessTools.Field(typeof(NCardLibrary), "_defectFilter");
    private static readonly System.Reflection.FieldInfo NecrobinderFilterField = AccessTools.Field(typeof(NCardLibrary), "_necrobinderFilter");
    private static readonly System.Reflection.FieldInfo RegentFilterField = AccessTools.Field(typeof(NCardLibrary), "_regentFilter");
    private static readonly System.Reflection.FieldInfo FoolFilterField = AccessTools.Field(typeof(NCardLibrary), "_foolFilter");
    private static readonly System.Reflection.FieldInfo ColorlessFilterField = AccessTools.Field(typeof(NCardLibrary), "_colorlessFilter");
    private static readonly System.Reflection.FieldInfo AncientsFilterField = AccessTools.Field(typeof(NCardLibrary), "_ancientsFilter");

    private static void Postfix(NCardLibrary __instance)
    {
        var filters = (Dictionary<NCardPoolFilter, Func<CardModel, bool>>)PoolFiltersField.GetValue(__instance)!;
        var ironcladFilter = (NCardPoolFilter)IroncladFilterField.GetValue(__instance)!;
        var silentFilter = (NCardPoolFilter)SilentFilterField.GetValue(__instance)!;
        var defectFilter = (NCardPoolFilter)DefectFilterField.GetValue(__instance)!;
        var necrobinderFilter = (NCardPoolFilter)NecrobinderFilterField.GetValue(__instance)!;
        var regentFilter = (NCardPoolFilter)RegentFilterField.GetValue(__instance)!;
        var foolFilter = (NCardPoolFilter)FoolFilterField.GetValue(__instance)!;
        var colorlessFilter = (NCardPoolFilter)ColorlessFilterField.GetValue(__instance)!;
        var ancientsFilter = (NCardPoolFilter)AncientsFilterField.GetValue(__instance)!;
        filters[ironcladFilter] = card => MatchesCharacterPool(card, typeof(ChaosIroncladCardPool), typeof(IroncladCardPool));
        filters[silentFilter] = card => MatchesCharacterPool(card, typeof(ChaosSilentCardPool), typeof(SilentCardPool));
        filters[defectFilter] = card => MatchesCharacterPool(card, typeof(ChaosDefectCardPool), typeof(DefectCardPool));
        filters[necrobinderFilter] = card => MatchesCharacterPool(card, typeof(ChaosNecrobinderCardPool), typeof(NecrobinderCardPool));
        filters[regentFilter] = card => MatchesCharacterPool(card, typeof(ChaosRegentCardPool), typeof(RegentCardPool));
        filters[foolFilter] = card => MatchesCharacterPool(card, typeof(ChaosFoolCardPool), typeof(FoolCardPool));
        filters[colorlessFilter] = card => ChaosCardLibraryRules.IsColorlessTabCard(card,
            ChaosRunDefinitions.IsRunActive, ChaosRunDefinitions.ActivePreserveOriginalCards);
        // Hide only the ten original Ancients from the five replaced character pools. Event-pool Ancients such
        // as Apparition are not replaced by this mod and must remain visible beside the generated set.
        var useGeneratedCharacterAncients = ChaosRunDefinitions.IsRunActive
            ? !ChaosRunDefinitions.ActivePreserveOriginalCards
            : ChaosModSettings.EffectiveGeneratedCardsEnabled && !ChaosModSettings.PreserveOriginalCards;
        filters[ancientsFilter] = card =>
            ChaosCardLibraryRules.IsAncientTabCard(card, useGeneratedCharacterAncients);
    }

    private static bool MatchesCharacterPool(CardModel card, Type generatedPool, Type originalPool)
    {
        var pool = card.Pool;
        if (!ChaosRunDefinitions.IsRunActive) return originalPool.IsInstanceOfType(pool);
        if (generatedPool.IsInstanceOfType(pool))
            return (!ChaosRunDefinitions.ActivePreserveOriginalCards || card.Rarity != CardRarity.Ancient)
                && (ChaosRunDefinitions.ActiveReplaceStartingCards || card.Rarity != CardRarity.Basic);
        if (!originalPool.IsInstanceOfType(pool)) return false;
        return card.Rarity == CardRarity.Basic
            ? !ChaosRunDefinitions.ActiveReplaceStartingCards
            : ChaosRunDefinitions.ActivePreserveOriginalCards;
    }
}

[HarmonyPatch(typeof(NCardLibraryGrid), nameof(NCardLibraryGrid.RefreshVisibility))]
internal static class ChaosCardLibraryVisibilityPatch
{
    private static void Postfix(List<CardModel> ____allCards, HashSet<ModelId> ____unlockedCards)
    {
        // Generated slots do not belong to the vanilla epoch progression, and Ancient Fuel is an always-unlocked
        // easter-egg token. Do not mark them discovered: the vanilla NotSeen state and discovery history still apply.
        foreach (var card in ____allCards)
            if (ChaosCardLibraryRules.IsAlwaysUnlocked(card))
                ____unlockedCards.Add(card.Id);
    }
}

internal static class ChaosCardLibraryRules
{
    internal static bool IsAlwaysUnlocked(CardModel card) => card is ChaosCardModel or AncientFuel;

    internal static bool IsColorlessTabCard(CardModel card, bool generatedRunActive, bool preserveOriginalCards)
    {
        // Generated Colorless cards share the native pool, unlike generated character cards.
        // Registration keeps old saves/history readable; it must not make these cards visible in a vanilla run.
        if (card is ChaosColorlessCardModel) return generatedRunActive;
        return card.Pool is ColorlessCardPool && (!generatedRunActive || preserveOriginalCards);
    }

    internal static bool IsAncientTabCard(CardModel card, bool replaceCharacterAncients)
    {
        if (card.Rarity != CardRarity.Ancient) return false;
        if (card is ChaosCardModel) return replaceCharacterAncients;
        var vanillaCharacterAncient = card.Pool is IroncladCardPool or SilentCardPool or DefectCardPool
            or NecrobinderCardPool or RegentCardPool or FoolCardPool;
        return !vanillaCharacterAncient || !replaceCharacterAncients;
    }
}
