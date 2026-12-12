using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using AutoAnthony.Multiplayer;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace AutoAnthony.Patches;

// QuickSL 1.9 tears down the old run before its load barrier. Stage the checkpoint while both old runs are intact,
// then let QuickSL perform its own execute, cleanup, start barriers and save setup using the staged checkpoint.
internal static class QuickSlSaveTransport
{
    private const string StageCheckpoint = "AAQSL2";
    private const string PreparedPrefix = StageCheckpoint + ":";
    private const string HarmonyId = "autoanthony.quicksl.save-transport";
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan WindowTimeout = TimeSpan.FromSeconds(20);
    private static readonly ConditionalWeakTable<INetGameService, Session> Sessions = new();
    private static MethodInfo? _execute;
    private static MethodInfo? _getSavePayload;
    private static MethodInfo? _prepareRemote;
    private static MethodInfo? _getSender;
    private static MethodInfo? _cancel;
    private static MethodInfo? _showCancelled;
    private static object? _invalidState;
    private static bool _initialized;

    internal static void Install()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            var assembly = ModManager.GetLoadedMods().FirstOrDefault(mod => mod.manifest?.id == "QuickSL")?
                .assemblies.FirstOrDefault(candidate => candidate.GetName().Name == "QuickSL");
            if (assembly is null) return;

            Type? QuickSlType(string name) => assembly.GetType("QuickSL.Core." + name);
            var service = QuickSlType("QuickSlRunSavePayloadService");
            var flow = QuickSlType("QuickSlHostFlow");
            var controller = QuickSlType("QuickSlMultiplayerController");
            var sender = QuickSlType("QuickSlNetworkSender");
            var reasons = QuickSlType("QuickSlCancelReason");
            if (service is null || flow is null || controller is null || sender is null || reasons is null) return;

            var write = AccessTools.DeclaredMethod(service, "TrySerializeRunSavePayload", [typeof(SerializableRun)]);
            var read = AccessTools.DeclaredMethod(service, "TryDeserializeRunSavePayload", [typeof(string)]);
            _prepareRemote = AccessTools.DeclaredMethod(service, "PrepareRemoteRunSaveForLocalLoadAsync",
                [typeof(SerializableRun), typeof(INetGameService)]);
            var register = AccessTools.DeclaredMethod(controller, "EnsureHandlersRegistered", Type.EmptyTypes);
            _getSavePayload = AccessTools.DeclaredPropertyGetter(controller, "SavePayload");
            _execute = AccessTools.DeclaredMethod(flow, "ExecuteApprovedHostReloadAsync",
                [typeof(INetHostGameService), typeof(uint), typeof(IReadOnlyCollection<ulong>),
                    typeof(IReadOnlyCollection<ulong>), typeof(SerializableRun), typeof(string)]);
            _getSender = AccessTools.DeclaredPropertyGetter(flow, "Sender");
            _cancel = AccessTools.DeclaredMethod(sender, "SendCancel",
                [typeof(INetHostGameService), typeof(uint), reasons, typeof(IEnumerable<ulong>), typeof(ulong)]);
            var popup = assembly.GetType("QuickSL.UI.QuickSlPopupService");
            if (popup is not null) _showCancelled = AccessTools.DeclaredMethod(popup, "ShowQuickSlCanceledAsync", [typeof(uint)]);
            if (write?.ReturnType != typeof(string) || read?.ReturnType != typeof(SerializableRun)
                || register?.ReturnType != typeof(void) || _execute?.ReturnType != typeof(Task)
                || _prepareRemote?.ReturnType != typeof(Task<SerializableRun>) || _getSavePayload is null
                || _getSender is null || _cancel is null) return;
            _invalidState = Enum.Parse(reasons, "InvalidState");

            var harmony = new Harmony(HarmonyId);
            harmony.Patch(register, postfix: Hook(nameof(RegisterAfterQuickSl)));
            harmony.Patch(read, prefix: Hook(nameof(ConsumeCheckpoint)));
            harmony.Patch(_prepareRemote, prefix: Hook(nameof(ReusePreparedCheckpoint)));
            harmony.Patch(_execute, prefix: Hook(nameof(StageBeforeExecute)));
            // Install the placeholder producer last, once the consumer and the host bridge are available.
            harmony.Patch(write, prefix: Hook(nameof(DeferSerialization)));
        }
        catch (Exception error)
        {
            new Harmony(HarmonyId).UnpatchAll(HarmonyId);
            Log.Warn($"[AutoAnthony] Could not install QuickSL save transport compatibility: {error}");
        }

        static HarmonyMethod Hook(string name) => new(typeof(QuickSlSaveTransport), name);
    }

    private static void RegisterAfterQuickSl(object __instance)
    {
        var net = RunManager.Instance.NetService;
        if (net is INetHostGameService or INetClientGameService)
            _ = Sessions.GetValue(net, service => new Session(service,
                service is INetClientGameService ? _getSavePayload!.Invoke(__instance, null) : null));
    }

    private static bool DeferSerialization(SerializableRun __0, ref string? __result)
    {
        if (string.IsNullOrEmpty(ChaosPoolSnapshot.ReadFrom(__0))) return true;
        __result = StageCheckpoint;
        return false;
    }

    private static bool StageBeforeExecute(object __instance, INetHostGameService __0, uint __1,
        IReadOnlyCollection<ulong> __2, IReadOnlyCollection<ulong> __3, SerializableRun __4, string __5, ref Task __result)
    {
        if (__5 != StageCheckpoint) return true;
        __result = StageThenExecute(__instance, __0, __1, __2, __3, __4);
        return false;
    }

    private static async Task StageThenExecute(object flow, INetHostGameService host, uint requestId,
        IReadOnlyCollection<ulong> peers, IReadOnlyCollection<ulong> players, SerializableRun save)
    {
        var session = Sessions.GetValue(host, static net => new Session(net));
        var run = RunManager.Instance.DebugOnlyGetState();
        var location = run?.RunLocation;
        var transfer = new Outgoing(requestId, peers);
        if (session.Outgoing is not null || run is null)
        {
            Cancel(flow, host, requestId, peers);
            return;
        }

        session.Outgoing = transfer;
        try
        {
            try
            {
                await SendCheckpoint(host, transfer, save);
                if (!ReferenceEquals(RunManager.Instance.NetService, host) || !host.IsConnected
                    || !ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), run) || !Equals(run.RunLocation, location)
                    || peers.Any(peer => !host.ConnectedPeers.Any(connected => connected.peerId == peer)))
                    throw new InvalidOperationException("The room or connected players changed during the checkpoint transfer.");
            }
            catch (Exception error)
            {
                Log.Warn($"[AutoAnthony] QuickSL cancelled before reloading either side: {error.Message}");
                Cancel(flow, host, requestId, peers);
                return;
            }

            var reference = PreparedPrefix + requestId.ToString(CultureInfo.InvariantCulture);
            await (Task)_execute!.Invoke(flow, [host, requestId, peers, players, save, reference])!;
        }
        finally
        {
            session.Outgoing = null;
        }
    }

    private static async Task SendCheckpoint(INetHostGameService host, Outgoing transfer, SerializableRun save)
    {
        var started = Stopwatch.GetTimestamp();
        var (data, decodedBytes) = QuickSlCheckpointPayload.Encode(JsonSerializationUtility.ToJson(save));
        var hash = SHA256.HashData(data);
        var count = QuickSlCheckpointPayload.ChunkCount(data.Length);
        for (var first = 0; first < count; first += QuickSlCheckpointPayload.WindowChunks)
        {
            var end = Math.Min(count, first + QuickSlCheckpointPayload.WindowChunks);
            var acknowledged = transfer.BeginWindow(end);
            for (var index = first; index < end; index++)
            {
                var offset = index * QuickSlSaveChunk.ChunkBytes;
                var message = new QuickSlSaveChunk
                {
                    RequestId = transfer.RequestId, TotalBytes = data.Length, DecodedBytes = decodedBytes,
                    Index = index, Hash = hash,
                    Data = data.AsSpan(offset, Math.Min(QuickSlSaveChunk.ChunkBytes, data.Length - offset)).ToArray()
                };
                foreach (var peer in transfer.Peers) host.SendMessage(message, peer);
            }

            var remaining = TransferTimeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero || !await acknowledged.WaitAsync(remaining < WindowTimeout ? remaining : WindowTimeout))
                throw new InvalidOperationException("A peer did not accept the QuickSL checkpoint.");
        }
    }

    private static void Cancel(object flow, INetHostGameService host, uint requestId, IReadOnlyCollection<ulong> peers)
    {
        if (!host.IsConnected) return;
        var cancellation = new QuickSlSaveProgress { RequestId = requestId, ReceivedChunks = QuickSlSaveProgress.Cancelled };
        foreach (var peer in peers)
        {
            if (!host.ConnectedPeers.Any(connected => connected.peerId == peer)) continue;
            try { host.SendMessage(cancellation, peer); }
            catch (Exception error) { Log.Warn($"[AutoAnthony] Could not release a peer's QuickSL checkpoint: {error.Message}"); }
        }
        _cancel!.Invoke(_getSender!.Invoke(flow, null), [host, requestId, _invalidState, peers, 0ul]);
        if (_showCancelled?.Invoke(null, [requestId]) is Task popup) TaskHelper.RunSafely(popup);
    }

    private static bool ConsumeCheckpoint(string __0, ref SerializableRun? __result)
    {
        if (__0?.StartsWith(PreparedPrefix, StringComparison.Ordinal) != true) return true;

        __result = null;
        var net = RunManager.Instance.NetService;
        if (uint.TryParse(__0.AsSpan(PreparedPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var requestId)
            && Sessions.TryGetValue(net, out var session) && session.Incoming is { } checkpoint && checkpoint.RequestId == requestId)
        {
            session.Incoming = null;
            if (checkpoint.IsCurrentRun()) __result = session.PreparedForLoad = checkpoint.PreparedSave;
        }
        return false;
    }

    private static bool ReusePreparedCheckpoint(SerializableRun __0, INetGameService __1,
        ref Task<SerializableRun?> __result)
    {
        if (!Sessions.TryGetValue(__1, out var session) || session.PreparedForLoad is not { } prepared
            || !ReferenceEquals(prepared, __0)) return true;

        session.PreparedForLoad = null;
        __result = Task.FromResult<SerializableRun?>(__0);
        return false;
    }

    private sealed class Outgoing(uint requestId, IReadOnlyCollection<ulong> peers)
    {
        private readonly HashSet<ulong> _awaiting = [];
        private TaskCompletionSource<bool> _acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _windowEnd;
        internal uint RequestId { get; } = requestId;
        internal IReadOnlyCollection<ulong> Peers { get; } = peers;

        internal Task<bool> BeginWindow(int end)
        {
            _windowEnd = end;
            _awaiting.UnionWith(Peers);
            _acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _acknowledged.Task;
        }

        internal void Acknowledge(QuickSlSaveProgress progress, ulong peer)
        {
            if (progress.RequestId != RequestId || !_awaiting.Contains(peer)) return;
            if (progress.ReceivedChunks == QuickSlSaveProgress.Cancelled) Abort();
            else if (progress.ReceivedChunks == _windowEnd && _awaiting.Remove(peer) && _awaiting.Count == 0)
                _acknowledged.TrySetResult(true);
        }

        internal void Abort() => _acknowledged.TrySetResult(false);
    }

    private sealed class Incoming(QuickSlSaveChunk first, RunState run)
    {
        private readonly RunLocation _location = run.RunLocation;
        private readonly int _totalBytes = first.TotalBytes;
        private readonly int _decodedBytes = first.DecodedBytes;
        private readonly byte[] _hash = first.Hash;
        private byte[] _data = new byte[first.TotalBytes];
        internal uint RequestId { get; } = first.RequestId;
        internal int ReceivedChunks { get; private set; }
        internal int ChunkCount { get; } = QuickSlCheckpointPayload.ChunkCount(first.TotalBytes);
        internal SerializableRun? Save { get; private set; }
        internal SerializableRun? PreparedSave { get; set; }

        internal bool IsCurrentRun() => ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), run) && run.RunLocation.Equals(_location);

        internal bool Append(QuickSlSaveChunk chunk, ulong player)
        {
            if (chunk.Index != ReceivedChunks || ReceivedChunks >= ChunkCount || _totalBytes != chunk.TotalBytes
                || _decodedBytes != chunk.DecodedBytes || !_hash.AsSpan().SequenceEqual(chunk.Hash)) return false;
            var offset = chunk.Index * QuickSlSaveChunk.ChunkBytes;
            if (chunk.Data.Length != Math.Min(QuickSlSaveChunk.ChunkBytes, _data.Length - offset)) return false;
            chunk.Data.AsSpan().CopyTo(_data.AsSpan(offset));
            if (++ReceivedChunks < ChunkCount) return true;

            if (!QuickSlCheckpointPayload.TryDecode(_data, _decodedBytes, _hash, out var json)) return false;
            _data = [];
            var loaded = JsonSerializationUtility.FromJson<SerializableRun>(json);
            if (!loaded.Success || loaded.SaveData is not { } save || !save.Players.Any(entry => entry.NetId == player)
                || string.IsNullOrEmpty(ChaosPoolSnapshot.ReadFrom(save))) return false;
            Save = save;
            return true;
        }
    }

    private sealed class Session
    {
        private readonly INetGameService _net;
        private readonly object? _savePayload;
        internal Incoming? Incoming { get; set; }
        internal Outgoing? Outgoing { get; set; }
        internal SerializableRun? PreparedForLoad { get; set; }

        internal Session(INetGameService net, object? savePayload = null)
        {
            _net = net;
            _savePayload = savePayload;
            net.RegisterMessageHandler<QuickSlSaveProgress>(OnProgress);
            if (net is INetClientGameService) net.RegisterMessageHandler<QuickSlSaveChunk>(OnChunk);
            if (net is INetHostGameService host) host.ClientDisconnected += OnPeerDisconnect;
            net.Disconnected += OnDisconnect;
        }

        private bool FromHost(ulong sender) => _net is INetClientGameService client && client.NetClient?.HostNetId == sender;

        private void OnProgress(QuickSlSaveProgress progress, ulong sender)
        {
            if (_net is INetHostGameService) Outgoing?.Acknowledge(progress, sender);
            else if (FromHost(sender) && progress.ReceivedChunks == QuickSlSaveProgress.Cancelled
                && Incoming?.RequestId == progress.RequestId) Incoming = null;
        }

        private void OnChunk(QuickSlSaveChunk chunk, ulong sender)
        {
            if (!FromHost(sender) || !ReferenceEquals(RunManager.Instance.NetService, _net)) return;
            if (chunk.Index == 0 && RunManager.Instance.DebugOnlyGetState() is { } run
                && chunk.TotalBytes is > 0 and <= QuickSlCheckpointPayload.MaxBytes
                && chunk.DecodedBytes is >= 0 and <= QuickSlCheckpointPayload.MaxBytes)
            {
                Incoming = new Incoming(chunk, run);
                _ = Expire(chunk.RequestId);
            }

            var receipt = new QuickSlSaveProgress { RequestId = chunk.RequestId, ReceivedChunks = QuickSlSaveProgress.Cancelled };
            if (Incoming is { } incoming && incoming.RequestId == chunk.RequestId && incoming.IsCurrentRun()
                && incoming.Append(chunk, _net.NetId))
            {
                if (incoming.ReceivedChunks == incoming.ChunkCount)
                {
                    TaskHelper.RunSafely(PrepareCheckpoint(incoming));
                    return;
                }
                if (incoming.ReceivedChunks % QuickSlCheckpointPayload.WindowChunks != 0) return;
                receipt.ReceivedChunks = incoming.ReceivedChunks;
            }
            else if (Incoming?.RequestId == chunk.RequestId) Incoming = null;

            _net.SendMessage(receipt);
        }

        private async Task PrepareCheckpoint(Incoming checkpoint)
        {
            // QuickSL merges local rewards and canonicalizes the save before it enters its load barrier.
            // Do that before the final receipt so a failed guest cannot leave the host mid-reload.
            try
            {
                checkpoint.PreparedSave = await (Task<SerializableRun?>)_prepareRemote!.Invoke(
                    _savePayload, [checkpoint.Save, _net])!;
            }
            catch (Exception error)
            {
                Log.Warn($"[AutoAnthony] QuickSL could not prepare the received checkpoint: {error.GetBaseException().Message}");
            }

            if (!ReferenceEquals(Incoming, checkpoint) || !_net.IsConnected) return;
            bool ready = checkpoint.PreparedSave is not null && ReferenceEquals(RunManager.Instance.NetService, _net)
                && checkpoint.IsCurrentRun();
            if (!ready) Incoming = null;
            _net.SendMessage(new QuickSlSaveProgress
            {
                RequestId = checkpoint.RequestId,
                ReceivedChunks = ready ? checkpoint.ReceivedChunks : QuickSlSaveProgress.Cancelled
            });
        }

        private async Task Expire(uint requestId)
        {
            await Task.Delay(TransferTimeout + WindowTimeout);
            if (Incoming?.RequestId == requestId) Incoming = null;
        }

        private void OnPeerDisconnect(ulong peer, NetErrorInfo _)
        {
            if (Outgoing is { } outgoing && outgoing.Peers.Contains(peer)) outgoing.Abort();
        }

        private void OnDisconnect(NetErrorInfo _)
        {
            Incoming = null;
            PreparedForLoad = null;
            Outgoing?.Abort();
            _net.UnregisterMessageHandler<QuickSlSaveProgress>(OnProgress);
            if (_net is INetClientGameService) _net.UnregisterMessageHandler<QuickSlSaveChunk>(OnChunk);
            if (_net is INetHostGameService host) host.ClientDisconnected -= OnPeerDisconnect;
            _net.Disconnected -= OnDisconnect;
            Sessions.Remove(_net);
        }
    }
}
