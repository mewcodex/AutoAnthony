using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoAnthony;
using ChaosCardGenerator;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;

internal static class SelectiveRunRestoreSmoke
{
    private const string PoolSeed = "AA_SELECTIVE_RESTORE_V114";
    private const string RunSeed = "AA_SELECTIVE_RESTORE_ENDLESS_LOOP";
    private const string RecoveredName = "恢复测试";
    private static readonly ConcurrentQueue<GeneratedCharacter> GeneratedPools = new();
    private static int _decodes;

    internal static async Task Verify(Func<Task> continueRun, bool cold)
    {
        var settings = typeof(ChaosCardRegistry).Assembly.GetType("AutoAnthony.ChaosModSettings", true)!;
        foreach (var field in new[] { "_enabled", "_addGeneratedCards", "_replaceStartingCards", "_numericBalanceOptimization" })
            AccessTools.Field(settings, field).SetValue(null, true);
        foreach (var field in new[] { "_ultimateChaos", "_numericRandomMode", "_preserveOriginalCards", "_biweeklyBalanceAdjustments" })
            AccessTools.Field(settings, field).SetValue(null, false);
        var hooks = new Harmony("autoanthony.tests.selective-restore");
        hooks.Patch(AccessTools.Method(typeof(ChaosPoolSnapshot), "Decode"),
            prefix: new HarmonyMethod(typeof(SelectiveRunRestoreSmoke), nameof(Decoding)));
        hooks.Patch(AccessTools.Method(typeof(ChaosRunDefinitions), "GenerateCardCandidates"),
            prefix: new HarmonyMethod(typeof(SelectiveRunRestoreSmoke), nameof(Generating)));

        if (cold)
        {
            await continueRun().WaitAsync(TimeSpan.FromSeconds(45));
            CheckRestoredIdentity();
            Check(GeneratedPools.IsEmpty && _decodes == 1,
                "a fresh process reads the persisted recovery once without generating a pool");
            await NGame.Instance!.ReturnToMainMenu();
            GD.Print("AA_SMOKE_SELECTIVE_RESTORE_COLD_PASS");
            return;
        }

        var player = Player.CreateForNewRun(ModelDb.Character<Ironclad>(), UnlockState.all, 1);
        var acts = ActModel.GetRandomList(new Rng(1, "selective-restore"), UnlockState.all, false).ToArray();
        await NGame.Instance!.StartNewSingleplayerRun(player, true, acts, [], PoolSeed, GameMode.Standard, false);
        var damagedSlot = ((ChaosCardModel)player.Deck.Cards[0]).Definition.Slot;
        var save = RunManager.Instance.ToSave(null);
        var payload = ChaosPoolSnapshot.ReadFrom(save) ?? throw new InvalidOperationException("Missing live pool snapshot.");
        var original = Decode(payload);
        var edited = original.DeepClone();
        var pools = edited["pools"]!.AsArray();
        var ironclad = pools.Single(pool => pool!["character"]!.GetValue<int>() == (int)GeneratedCharacter.Ironclad)!;
        var cards = ironclad["cards"]!.AsArray();
        var damaged = cards.Single(card => card!["slot"]!.GetValue<int>() == damagedSlot)!;
        damaged["card"]!["name"]!["chinese"] = RecoveredName;
        damaged["card"]!["name"]!["english"] = "Recovered Name";
        damaged["runtimeSpecs"] = new JsonArray();
        damaged["portraitVariantId"] = "$original";
        damaged["portraitVariantPath"] = null;
        var duplicate = cards.First(card => card!["slot"]!.GetValue<int>() != damagedSlot)!.DeepClone();
        duplicate["card"]!["name"]!["chinese"] = "不应被采用";
        duplicate["card"]!["name"]!["english"] = "Rejected Duplicate";
        cards.Add(duplicate);
        pools.Insert(1, new JsonObject { ["character"] = "unreadable", ["cards"] = null });
        var corruptPayload = Encode(edited);
        var strict = AccessTools.Method(typeof(ChaosPoolSnapshot), "TryReadComplete");
        object?[] strictArgs = [corruptPayload, new[] { GeneratedCharacter.Ironclad }, PoolSeed, null, null, null, true];
        Check(!(bool)strict.Invoke(null, strictArgs)!, "an incomplete or duplicate host snapshot fails strict validation");

        var marker = save.Modifiers.Single(modifier => modifier.Id == ModelDb.Modifier<ChaosPoolSnapshotModifier>().Id);
        var strings = marker.Props!.strings!;
        var oldPayloadIndex = strings.FindIndex(property => property.name == "PoolSnapshot");
        strings[oldPayloadIndex] = new("PoolSnapshot", corruptPayload);
        save.SerializableRng.Seed = RunSeed;
        await NGame.Instance!.ReturnToMainMenu();

        var manager = SaveManager.Instance;
        var native = (RunSaveManager)AccessTools.Field(typeof(SaveManager), "_runSaveManager").GetValue(manager)!;
        await native.SaveRun(save, isMultiplayer: false);
        AccessTools.Field(typeof(NMainMenu), "_readRunSaveResult").SetValue(NGame.Instance!.MainMenu, manager.LoadRunSave());
        ClearCounters();
        await continueRun().WaitAsync(TimeSpan.FromSeconds(45));
        CheckRestoredIdentity();
        Check(GeneratedPools.SequenceEqual(new[] { GeneratedCharacter.Ironclad }) && _decodes == 1,
            "a damaged starter prepares just its own deterministic fallback pool and decodes the payload once");

        var repairedSave = manager.LoadRunSave().SaveData
            ?? throw new InvalidOperationException("Native Continue failed to save its reload count.");
        var repairedPayload = ChaosPoolSnapshot.ReadFrom(repairedSave);
        Check(repairedPayload is not null && repairedPayload != corruptPayload,
            "native Continue persisted the recovered snapshot without a room transition");
        CheckIntactDefinitions(original, Decode(repairedPayload!), damagedSlot);
        Check(repairedSave.SerializableRng.Seed == RunSeed,
            "the native gameplay seed did not change during recovery");

        ClearCounters();
        _ = RunState.FromSerializable(repairedSave);
        Check(_decodes == 0 && GeneratedPools.IsEmpty,
            "reusing the cached payload skips decompression even when the gameplay seed differs");
        await NGame.Instance!.ReturnToMainMenu();

        ClearCounters();
        await continueRun().WaitAsync(TimeSpan.FromSeconds(45));
        CheckRestoredIdentity();
        Check(GeneratedPools.IsEmpty && _decodes == 0,
            "returning to the menu reuses the repaired payload without regeneration or decompression");
        await NGame.Instance!.ReturnToMainMenu();
        GD.Print("AA_SMOKE_SELECTIVE_RESTORE_PASS");
    }

    private static void CheckRestoredIdentity()
    {
        Check(ChaosRunDefinitions.ActiveSeed == PoolSeed
              && RunManager.Instance.DebugOnlyGetState()!.Rng.StringSeed == RunSeed,
            "the saved card pool and gameplay each retain their own seed");
        var player = RunManager.Instance.DebugOnlyGetState()!.Players.Single();
        var recovered = player.Deck.Cards.OfType<ChaosCardModel>()
            .SingleOrDefault(card => card.Generated.Name?.Chinese == RecoveredName);
        Check(recovered?.Generated.Name?.English == "Recovered Name"
              && recovered.Definition.PortraitVariantId == "$original",
            "a rejected definition retains the saved bilingual card name and portrait variant");
    }

    private static void CheckIntactDefinitions(JsonNode original, JsonNode repaired, int damagedSlot)
    {
        var restored = repaired["pools"]!.AsArray().ToDictionary(pool => pool!["character"]!.GetValue<int>());
        foreach (var pool in original["pools"]!.AsArray())
        {
            var character = pool!["character"]!.GetValue<int>();
            var actual = restored[character]!["cards"]!.AsArray().ToDictionary(card => card!["slot"]!.GetValue<int>());
            foreach (var card in pool["cards"]!.AsArray())
            {
                var slot = card!["slot"]!.GetValue<int>();
                if (character == (int)GeneratedCharacter.Ironclad && slot == damagedSlot) continue;
                if (!JsonNode.DeepEquals(card, actual[slot]))
                {
                    var fields = card.AsObject().Where(field => !JsonNode.DeepEquals(field.Value, actual[slot]![field.Key]))
                        .Select(field => field.Key);
                    throw new InvalidOperationException($"An intact saved definition changed: "
                        + $"{(GeneratedCharacter)character}/{slot} ({string.Join(", ", fields)}).");
                }
            }
        }
        GD.Print("AA_SMOKE_SELECTIVE_RESTORE all intact serialized definitions are identical, including the first of duplicate entries");
    }

    private static void ClearCounters()
    {
        GeneratedPools.Clear();
        Volatile.Write(ref _decodes, 0);
    }

    private static void Decoding() => Interlocked.Increment(ref _decodes);
    private static void Generating(GeneratedCharacter character) => GeneratedPools.Enqueue(character);
    private static JsonNode Decode(string payload)
    {
        using var buffer = new MemoryStream(Convert.FromBase64String(payload[4..]));
        using var zipped = new GZipStream(buffer, CompressionMode.Decompress);
        return JsonNode.Parse(zipped)!;
    }

    private static string Encode(JsonNode node)
    {
        using var buffer = new MemoryStream();
        using (var zipped = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(zipped, node);
        return "AA1:" + Convert.ToBase64String(buffer.ToArray());
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        GD.Print("AA_SMOKE_SELECTIVE_RESTORE " + message);
    }
}
