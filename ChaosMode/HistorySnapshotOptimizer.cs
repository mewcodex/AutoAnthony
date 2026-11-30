using System.Text.Json.Nodes;
using AutoAnthony.Patches;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace AutoAnthony;

internal sealed record HistoryOptimizationReport(
    int TotalFiles,
    int AutoAnthonyFiles,
    int OptimizedFiles,
    int AlreadyCompactFiles,
    int FailedFiles,
    long BytesBefore,
    long BytesAfter,
    bool ProfileChanged);

/// <summary>
/// Explicit migration of old generated-card snapshots. The native history writer would apply the cloud history
/// limit to each rewritten file, so update only this mod's data and retain the file's existing cloud retention.
/// </summary>
internal static class HistorySnapshotOptimizer
{
    private const int YieldEveryFiles = 4;
    private static int _running;
    private static readonly AccessTools.FieldRef<SaveManager, ISaveStore> SaveStore =
        AccessTools.FieldRefAccess<SaveManager, ISaveStore>("_saveStore");

    internal static bool IsRunning => Volatile.Read(ref _running) != 0;

    internal static bool ShouldShowForCurrentProfile() =>
        SaveManager.Instance.IsProfileInitialized
        && !ChaosModSettings.HasHistoryOptimizationRecord(SaveManager.Instance.CurrentProfileId);

    internal static async Task<HistoryOptimizationReport> OptimizeCurrentProfileAsync(
        Action<int, int>? reportProgress = null)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("History optimization is already running.");

        try
        {
            var saveManager = SaveManager.Instance;
            if (!saveManager.IsProfileInitialized)
                throw new InvalidOperationException("The current save profile is not initialized.");

            var profileId = saveManager.CurrentProfileId;
            var store = SaveStore(saveManager);
            var relativeDirectory = RunHistorySaveManager.GetHistoryPath(profileId);
            var historyDirectory = new DirectoryInfo(ProjectSettings.GlobalizePath(store.GetFullPath(relativeDirectory)));
            var files = historyDirectory.Exists
                ? historyDirectory.EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
                    .Where(file => file.Extension.Equals(".run", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(file => file.Name, StringComparer.Ordinal).ToArray()
                : [];
            var snapshotId = ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id.ToString();

            var autoAnthony = 0;
            var optimized = 0;
            var alreadyCompact = 0;
            var failed = 0;
            long bytesBefore = 0;
            long bytesAfter = 0;
            reportProgress?.Invoke(0, files.Length);

            bool IsCurrentProfile() => ReferenceEquals(saveManager, SaveManager.Instance)
                && saveManager.IsProfileInitialized && saveManager.CurrentProfileId == profileId
                && RunHistorySaveManager.GetHistoryPath(profileId) == relativeDirectory;

            for (var index = 0; index < files.Length; index++)
            {
                if (!IsCurrentProfile()) break;
                var file = files[index];
                try
                {
                    file.Refresh();
                    var before = file.Length;
                    var lastWrite = file.LastWriteTimeUtc;
                    var text = await File.ReadAllTextAsync(file.FullName);
                    if (!IsCurrentProfile()) break;

                    if (ReadSnapshot(text, snapshotId) is { } snapshot)
                    {
                        autoAnthony++;
                        if (Compact(snapshot, snapshotId) is { } json)
                        {
                            file.Refresh();
                            if (file.Length != before || file.LastWriteTimeUtc != lastWrite
                                || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                                throw new IOException("History file changed during optimization.");

                            AtomicTextFile.Write(file.FullName, json);
                            file.Refresh();
                            bytesBefore += before;
                            bytesAfter += file.Length;
                            optimized++;
                            if (store is CloudSaveStore cloud)
                                await SyncCloud(cloud, relativeDirectory, file.Name);
                        }
                        else
                        {
                            alreadyCompact++;
                        }
                    }
                }
                catch (Exception exception)
                {
                    failed++;
                    Log.Warn($"[AutoAnthony] Could not optimize old run history {file.Name}: {exception.Message}");
                }

                reportProgress?.Invoke(index + 1, files.Length);
                // Yield for all scanned files, including histories with no AutoAnthony data or nothing to shrink.
                if ((index + 1) % YieldEveryFiles == 0 && index + 1 < files.Length)
                    await NextProcessFrame();
            }

            var profileChanged = !IsCurrentProfile();
            if (failed == 0 && !profileChanged)
                ChaosModSettings.MarkHistoryOptimizationComplete(profileId);
            return new HistoryOptimizationReport(files.Length, autoAnthony, optimized, alreadyCompact,
                failed, bytesBefore, bytesAfter, profileChanged);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private sealed record SnapshotDocument(JsonObject Root, JsonArray Modifiers, JsonObject Slot, string Payload);

    private static SnapshotDocument? ReadSnapshot(string text, string snapshotId)
    {
        if (!text.Contains(snapshotId, StringComparison.Ordinal)
            || !text.Contains(ChaosPoolSnapshot.Prefix, StringComparison.Ordinal))
            return null;

        if (JsonNode.Parse(text) is not JsonObject root || root["modifiers"] is not JsonArray modifiers)
            return null;
        var marker = modifiers.OfType<JsonObject>().LastOrDefault(modifier => StringValue(modifier["id"]) == snapshotId);
        var slots = (marker?["props"] as JsonObject)?["strings"] as JsonArray;
        var slot = slots?.OfType<JsonObject>().FirstOrDefault(property =>
            StringValue(property["name"]) == ChaosPoolSnapshot.PayloadProperty);
        var payload = StringValue(slot?["value"]);
        return payload?.StartsWith(ChaosPoolSnapshot.Prefix, StringComparison.Ordinal) == true
            ? new SnapshotDocument(root, modifiers, slot!, payload) : null;
    }

    private static string? Compact(SnapshotDocument snapshot, string snapshotId)
    {
        var root = snapshot.Root;
        if (StringValue(root["seed"]) is not { Length: > 0 } seed || root["players"] is not JsonArray players)
            throw new InvalidDataException("Run history has no seed or player list.");

        var characters = new List<ModelId>(players.Count);
        var finalDeckIds = new HashSet<ModelId>();
        foreach (var entry in players)
        {
            if (entry is not JsonObject player || StringValue(player["character"]) is not { Length: > 0 } character
                || player["deck"] is not JsonArray deck)
                throw new InvalidDataException("Run history does not contain a complete final deck.");

            characters.Add(ModelId.Deserialize(character));
            foreach (var card in deck)
            {
                if (card is not JsonObject saved || StringValue(saved["id"]) is not { Length: > 0 } cardId)
                    throw new InvalidDataException("The final deck contains an unreadable card identity.");
                finalDeckIds.Add(ModelId.Deserialize(cardId));
            }
        }

        var activeCharacters = ChaosCharacterMapping.FromIds(characters);
        if (activeCharacters.Length == 0)
            throw new InvalidDataException("Run history has no supported generated-card character.");
        if (!ChaosPoolSnapshot.TryCompactHistorySnapshot(snapshot.Payload, activeCharacters, seed,
                finalDeckIds, out var compact, out _, out _, out var failure))
        {
            if (failure is not null) throw new InvalidDataException(failure);
            return null;
        }

        // Preserve the original game schema and any other data the native typed writer might drop.
        if (compact is not null)
        {
            snapshot.Slot["value"] = compact.Props!.strings!
                .Single(property => property.name == ChaosPoolSnapshot.PayloadProperty).value;
        }
        else
        {
            RemoveUnusedSnapshots(snapshot.Modifiers, snapshotId);
        }
        return root.ToJsonString();
    }

    private static void RemoveUnusedSnapshots(JsonArray modifiers, string snapshotId)
    {
        for (var index = modifiers.Count - 1; index >= 0; index--)
        {
            if (modifiers[index] is not JsonObject marker || StringValue(marker["id"]) != snapshotId
                || marker["props"] is not JsonObject props || props["strings"] is not JsonArray slots)
                continue;

            for (var slot = slots.Count - 1; slot >= 0; slot--)
                if (slots[slot] is JsonObject value && StringValue(value["name"]) == ChaosPoolSnapshot.PayloadProperty)
                    slots.RemoveAt(slot);

            if (slots.Count == 0) props.Remove("strings");
            if (props.Count == 0) marker.Remove("props");
            if (marker.Count == 1) modifiers.RemoveAt(index);
        }
    }

    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static async Task SyncCloud(CloudSaveStore cloud, string directory, string fileName)
    {
        var relativePath = Path.Combine(directory, fileName).Replace(Path.DirectorySeparatorChar, '/');
        try
        {
            var persisted = cloud.IsFilePersisted(relativePath);
            await cloud.OverwriteCloudWithLocal(relativePath, forgetImmediately: !persisted);
        }
        catch (Exception exception)
        {
            Log.Warn($"[AutoAnthony] Optimized local history {fileName}, but cloud synchronization failed: {exception.Message}");
        }
    }

#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static void AuditIsolation()
    {
        var snapshotId = ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id.ToString();
        string Envelope(string id, string property) =>
            $$$"""{"modifiers":[{"id":"{{{id}}}","props":{"strings":[{"name":"{{{property}}}","value":"AA1:test"}]}}]}""";
        if (ReadSnapshot(Envelope(snapshotId, "PoolSnapshot"), snapshotId) is null
            || ReadSnapshot(Envelope("MODIFIER.OTHER_MOD", "PoolSnapshot"), snapshotId) is not null
            || ReadSnapshot(Envelope(snapshotId, "Other"), snapshotId) is not null)
            throw new InvalidOperationException("Run-history optimization ownership filter audit failed.");
    }
#endif

    private static async Task NextProcessFrame()
    {
        if (Engine.GetMainLoop() is SceneTree tree)
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        else
            await Task.Yield();
    }
}
