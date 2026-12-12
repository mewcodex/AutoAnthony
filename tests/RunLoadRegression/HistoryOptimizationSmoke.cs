using System.IO.Compression;
using System.Text.Json.Nodes;
using AutoAnthony;
using ChaosCardGenerator;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

internal static class HistoryOptimizationSmoke
{
    internal static async Task Verify(SceneTree tree)
    {
        const int profileA = 241;
        const int profileB = 242;
        const string mainFile = "9900000010.run";
        const string seed = "AA_HISTORY_OPTIMIZATION_NATIVE";
        var saveManager = SaveManager.Instance;
        var initialProfile = saveManager.CurrentProfileId;
        var optimizer = typeof(ChaosCardRegistry).Assembly.GetType("AutoAnthony.HistorySnapshotOptimizer", true)!;
        var settings = typeof(ChaosCardRegistry).Assembly.GetType("AutoAnthony.ChaosModSettings", true)!;
        var records = (Dictionary<int, string>)AccessTools.Field(settings, "_historyOptimizationSignatures").GetValue(null)!;
        var run = AccessTools.Method(optimizer, "OptimizeCurrentProfileAsync");
        var visible = AccessTools.Method(optimizer, "ShouldShowForCurrentProfile");
        var created = new List<string>();
        var frame = 0;
        void OnFrame() => frame++;
        tree.ProcessFrame += OnFrame;

        string FilePath(string fileName) => ProjectSettings.GlobalizePath(
            saveManager.GetProfileScopedPath(Path.Combine("saves", "history", fileName)));

        string WriteProfileFile(string fileName, string content)
        {
            var path = FilePath(fileName);
            File.WriteAllText(path, content);
            created.Add(path);
            return path;
        }

        async Task<object> Optimize(Action<int, int>? progress = null)
        {
            var task = (Task)run.Invoke(null, [progress])!;
            await task.WaitAsync(TimeSpan.FromSeconds(40));
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }

        try
        {
            var card = ChaosCardRegistry.Canonical(GeneratedCharacter.Regent, 0);
            var pools = ChaosRunDefinitions.GetAllCards();
            var marker = ChaosPoolSnapshot.ToSerializableModifier(GeneratedCharacter.Regent, seed, pools);
            var snapshotId = marker.Id!.ToString();
            var nativeHistory = new RunHistory
            {
                SchemaVersion = 8, Seed = seed, StartTime = 9900000010,
                Players = [new RunHistoryPlayer
                {
                    Character = ModelDb.Character<Regent>().Id, Id = 1,
                    Deck = [new SerializableCard { Id = card.Id, CurrentUpgradeLevel = 1 }]
                }],
                Modifiers = [marker]
            };
            var input = JsonNode.Parse(SaveManager.ToJson(nativeHistory))!.AsObject();
            input["other_mod_future_data"] = new JsonObject { ["title"] = "保留", ["values"] = new JsonArray(3, 7) };
            input["modifiers"]!.AsArray().Add(new JsonObject { ["id"] = "MODIFIER.OTHER_MOD", ["future"] = true });
            var full = input.ToJsonString();
            var foreign = new JsonObject
            {
                ["comment"] = snapshotId + " PoolSnapshot AA1:fake",
                ["modifiers"] = new JsonArray(new JsonObject { ["id"] = "MODIFIER.OTHER_MOD" })
            }.ToJsonString();

            saveManager.InitProfileId(profileB);
            var profileBPath = WriteProfileFile(mainFile, foreign);
            saveManager.InitProfileId(profileA);
            records.Remove(profileA);
            records[profileB] = "legacy-hash";
            var main = WriteProfileFile(mainFile, full);
            var foreignPaths = Enumerable.Range(1, 6)
                .Select(index => WriteProfileFile($"99000000{index:00}.run", foreign)).ToArray();

            var activeA = (bool)visible.Invoke(null, [])!;
            var partial = await Optimize((current, _) =>
            {
                if (current == 4) saveManager.InitProfileId(profileB);
            });
            Check(activeA && Read<bool>(partial, "ProfileChanged") && !records.ContainsKey(profileA)
                  && !(bool)visible.Invoke(null, [])! && File.ReadAllText(main) == full
                  && File.ReadAllText(profileBPath) == foreign,
                "switching profiles stops the scan without changing either same-named file or hiding the new profile's action incorrectly");

            saveManager.InitProfileId(profileA);
            var frameAtFourth = -1;
            var frameAtFifth = -1;
            var compacted = await Optimize((current, _) =>
            {
                if (current == 4) frameAtFourth = frame;
                if (current == 5) frameAtFifth = frame;
            });
            Check(frameAtFifth > frameAtFourth && frameAtFourth >= 0, "the scan yields to a frame across skipped histories");
            Check(Read<int>(compacted, "OptimizedFiles") == 1 && Read<int>(compacted, "FailedFiles") == 0
                  && Read<long>(compacted, "BytesAfter") < Read<long>(compacted, "BytesBefore")
                  && foreignPaths.All(path => File.ReadAllText(path) == foreign),
                "only AutoAnthony history is rewritten and the full snapshot shrinks");
            var output = JsonNode.Parse(File.ReadAllText(main))!.AsObject();
            var savedPayload = SnapshotValue(output).GetValue<string>();
            var kept = Decode(savedPayload)["pools"]!.AsArray().Sum(pool => pool!["cards"]!.AsArray().Count);
            Check(kept == 1, "the compact snapshot retains exactly the generated card in the final deck");
            output["modifiers"]![0]!["props"]!["strings"]![0]!["value"] =
                input["modifiers"]![0]!["props"]!["strings"]![0]!["value"]!.GetValue<string>();
            Check(JsonNode.DeepEquals(input, output) && output["schema_version"]!.GetValue<int>() == 8,
                "the native history schema, deck and unknown data are preserved");
            var loadedHistory = saveManager.LoadRunHistory(mainFile);
            Check(loadedHistory.Success && loadedHistory.SaveData?.Players.Single().Deck.Single().Id == card.Id,
                "the native loader can migrate and read the compact legacy envelope");

            var finished = await Optimize();
            Check(Read<int>(finished, "OptimizedFiles") == 0 && Read<int>(finished, "AlreadyCompactFiles") == 1
                  && !(bool)visible.Invoke(null, [])!,
                "repeating optimization preserves the compact file and the completion flag hides the action");

            var noGeneratedCards = input.DeepClone();
            noGeneratedCards["players"]![0]!["deck"] = new JsonArray(new JsonObject
                { ["id"] = ModelDb.Card<MegaCrit.Sts2.Core.Models.Cards.StrikeRegent>().Id.ToString() });
            var noSnapshotPath = WriteProfileFile("9900000014.run", noGeneratedCards.ToJsonString());
            noGeneratedCards["modifiers"]![0]!["props"]!["strings"]!.AsArray().Add(new JsonObject
                { ["name"] = "future_metadata", ["value"] = "keep me" });
            var withMetadataPath = WriteProfileFile("9900000015.run", noGeneratedCards.ToJsonString());
            var emptyDecks = await Optimize();
            var noSnapshot = JsonNode.Parse(File.ReadAllText(noSnapshotPath))!["modifiers"]!.AsArray();
            var keptMetadata = JsonNode.Parse(File.ReadAllText(withMetadataPath))!["modifiers"]!.AsArray();
            var metadata = keptMetadata[0]!["props"]!["strings"]!.AsArray().Single();
            Check(Read<int>(emptyDecks, "OptimizedFiles") == 2 && noSnapshot.Count == 1 && keptMetadata.Count == 2
                  && noSnapshot[0]!["id"]!.GetValue<string>() == "MODIFIER.OTHER_MOD"
                  && metadata!["name"]!.GetValue<string>() == "future_metadata"
                  && metadata["value"]!.GetValue<string>() == "keep me",
                "histories without generated cards drop only the unused snapshot and retain other modifier data");

            // Previous code recalculated a signature on SaveRunHistory and re-saved the settings file even
            // though the settings row only checked whether the profile had a completion record.
            var storage = ModStorage.For("AutoAnthony");
            var settingsPath = Path.Combine((string)AccessTools.Field(typeof(ModStorage), "_dataDir").GetValue(storage)!,
                "settings.json");
            var settingsBeforeSave = File.ReadAllText(settingsPath);
            var settingsWriteTime = File.GetLastWriteTimeUtc(settingsPath);
            var ordinary = new RunHistory { Seed = "AA_NATIVE_UNMODDED_HISTORY_WRITE", StartTime = 9900000011 };
            created.Add(FilePath("9900000011.run"));
            saveManager.SaveRunHistory(ordinary);
            Check(File.ReadAllText(settingsPath) == settingsBeforeSave && File.GetLastWriteTimeUtc(settingsPath) == settingsWriteTime,
                "adding a native history does not rewrite AutoAnthony settings");

            var corrupt = input.DeepClone();
            corrupt["modifiers"]![0]!["props"]!["strings"]![0]!["value"] = "AA1:not valid base64";
            var corruptJson = corrupt.ToJsonString();
            var corruptPath = WriteProfileFile("9900000012.run", corruptJson);
            var corruptCard = input.DeepClone();
            var partialSnapshot = Decode(SnapshotValue(corruptCard).GetValue<string>());
            var damagedPool = partialSnapshot["pools"]!.AsArray().Single(pool =>
                pool!["character"]!.GetValue<int>() == (int)GeneratedCharacter.Regent);
            damagedPool!["cards"]![0]!["card"] = false;
            corruptCard["modifiers"]![0]!["props"]!["strings"]![0]!["value"] = Encode(partialSnapshot);
            var corruptCardJson = corruptCard.ToJsonString();
            var corruptCardPath = WriteProfileFile("9900000013.run", corruptCardJson);
            var recovery = await Optimize();
            Check(Read<int>(recovery, "FailedFiles") == 2 && File.ReadAllText(corruptPath) == corruptJson
                  && File.ReadAllText(corruptCardPath) == corruptCardJson,
                "a broken payload and a single damaged final-deck definition both keep their original files");
            GD.Print("AA_SMOKE_HISTORY_OPTIMIZATION_PASS");
        }
        finally
        {
            tree.ProcessFrame -= OnFrame;
            saveManager.InitProfileId(initialProfile);
            foreach (var path in created) File.Delete(path);
        }
    }

    private static JsonNode SnapshotValue(JsonNode history) => history["modifiers"]![0]!["props"]!["strings"]![0]!["value"]!;

    private static JsonNode Decode(string payload)
    {
        using var zipped = new MemoryStream(Convert.FromBase64String(payload[4..]));
        using var data = new GZipStream(zipped, CompressionMode.Decompress);
        return JsonNode.Parse(data)!;
    }

    private static string Encode(JsonNode snapshot)
    {
        using var output = new MemoryStream();
        using (var compressed = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            System.Text.Json.JsonSerializer.Serialize(compressed, snapshot);
        return "AA1:" + Convert.ToBase64String(output.ToArray());
    }

    private static T Read<T>(object value, string property) => (T)value.GetType().GetProperty(property)!.GetValue(value)!;

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        GD.Print("AA_SMOKE_HISTORY_OPTIMIZATION " + description);
    }
}
