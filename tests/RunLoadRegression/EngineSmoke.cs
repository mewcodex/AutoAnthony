using Godot;
using HarmonyLib;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using AutoAnthony;
using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

[ModInitializer(nameof(Init))]
public static class EngineSmoke
{
    private static bool _started;
    private static int _generatedPools;
    private static int _cancelPreparationOnWorker;
    private static CancellationTokenSource? _workerCancellation;
    public static void Init()
    {
        GD.Print("AA_SMOKE_USER_DIR " + OS.GetUserDataDir());
        if (!OS.GetUserDataDir().Contains("AutoAnthonyV113Smoke-20261112"))
            throw new InvalidOperationException("Isolated test profile was not selected.");
        if (System.Environment.GetEnvironmentVariable("AA_SMOKE_EXTERNAL_REGISTRATION") == "1")
        {
            ExternalRegistrationRegression.Run();
            GD.Print("AA_SMOKE_EXTERNAL_REGISTRATION_PASS");
        }
        new Harmony("autoanthony.v113.engine-smoke").Patch(
            AccessTools.Method(typeof(NMainMenu), nameof(NMainMenu._Ready)),
            postfix: new HarmonyMethod(typeof(EngineSmoke), nameof(MainMenuReady)));
        new Harmony("autoanthony.v113.engine-smoke.generations").Patch(
            AccessTools.Method(typeof(ChaosRunDefinitions), "GenerateDefinitions"),
            prefix: new HarmonyMethod(typeof(EngineSmoke), nameof(PoolGenerating)));
    }
    private static void CancelPreparationFromWorker()
    {
        if (Interlocked.Exchange(ref _cancelPreparationOnWorker, 0) == 1)
            _workerCancellation!.Cancel();
    }

    private static async Task VerifyDetachedPreparation()
    {
        var definitionsType = typeof(ChaosRunDefinitions);
        var snapshotType = typeof(ChaosPoolSnapshot);
        var optionsType = AccessTools.Inner(snapshotType, "LiveRunOptions");
        var poolMethod = AccessTools.Method(definitionsType, "PreparePoolsAsync");
        var before = ChaosRunDefinitions.GetAllCards();
        var oldActive = ChaosRunDefinitions.ActiveCharacters.ToArray();
        var oldSeed = ChaosRunDefinitions.ActiveSeed;
        void AssertUnchanged()
        {
            var current = ChaosRunDefinitions.GetAllCards();
            if (current.Any(pair => !ReferenceEquals(pair.Value, before[pair.Key]))
                || !oldActive.SequenceEqual(ChaosRunDefinitions.ActiveCharacters)
                || oldSeed != ChaosRunDefinitions.ActiveSeed)
                throw new InvalidOperationException("Detached preparation changed installed run state.");
        }

        var cancelledSeed = "AA_STABILITY_CANCELLED_PREPARATION";
        var readySeed = "AA_STABILITY_NEXT_PREPARATION";
        var options = Activator.CreateInstance(optionsType, [false, true, true, true, false, true, true])!;
        var hooks = new Harmony("autoanthony.engine-smoke.cancel-generation");
        hooks.Patch(AccessTools.Method(definitionsType, "GenerateCardCandidates"),
            prefix: new HarmonyMethod(typeof(EngineSmoke), nameof(CancelPreparationFromWorker)));
        using var cancelledLifetime = new CancellationTokenSource();
        _workerCancellation = cancelledLifetime;
        Volatile.Write(ref _cancelPreparationOnWorker, 1);
        var cancelled = (Task)poolMethod.Invoke(null, [cancelledSeed, options, cancelledLifetime.Token])!;
        var next = (Task)poolMethod.Invoke(null, [readySeed, options, CancellationToken.None])!;
        try
        {
            await cancelled;
            throw new InvalidOperationException("Cancelled generation returned a candidate.");
        }
        catch (OperationCanceledException) when (cancelledLifetime.IsCancellationRequested)
        {
            AssertUnchanged();
        }
        finally
        {
            hooks.Unpatch(AccessTools.Method(definitionsType, "GenerateCardCandidates"), HarmonyPatchType.Prefix, hooks.Id);
            _workerCancellation = null;
        }

        await next;
        var prepared = next.GetType().GetProperty("Result")!.GetValue(next)!;
        using var overlay = (IDisposable?)AccessTools.Property(prepared.GetType(), "Progress").GetValue(prepared);
        var pools = (IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>>)
            AccessTools.Property(prepared.GetType(), "Definitions").GetValue(prepared)!;
        AssertUnchanged();

        object? Call(Type owner, string name, params object?[] args) =>
            AccessTools.Method(owner, name).Invoke(null, args);
        GeneratedCharacter[] provisional = [GeneratedCharacter.Ironclad, GeneratedCharacter.Fool];
        var payload = (string)Call(snapshotType, "GetAuthoritativeMultiplayerPayload", provisional, readySeed,
            pools, options)!;
        object?[] readArgs = [payload, provisional, readySeed, null, null, null, true];
        if (!(bool)Call(snapshotType, "TryReadComplete", readArgs)! || !Equals(readArgs[4], options))
            throw new InvalidOperationException("Detached multiplayer snapshot did not preserve generation options.");
        var restored = (IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>>)readArgs[3]!;
        var beforeHash = (string)Call(snapshotType, "MultiplayerGameplayFingerprint", pools)!;
        var restoredHash = (string)Call(snapshotType, "MultiplayerGameplayFingerprint", restored)!;
        CheckPoolLayout(restored);
        if (restoredHash != beforeHash)
            throw new InvalidOperationException("Detached multiplayer snapshot changed gameplay.");
        AssertUnchanged();

        var priorState = Call(definitionsType, "CaptureRuntimeState");
        var player = Player.CreateForNewRun(ModelDb.Character<Fool>(), UnlockState.all, 1);
        if (player.Deck.Cards.Any(card => card is ChaosCardModel))
            throw new InvalidOperationException("The detached preparation changed which starting cards were constructed.");
        try
        {
            Call(definitionsType, "InstallPreparedPools", new[] { GeneratedCharacter.Fool }, prepared);
            if (!ChaosRunDefinitions.ActiveCharacters.SequenceEqual([GeneratedCharacter.Fool])
                || ChaosRunDefinitions.ActiveSeed != readySeed || !ChaosRunDefinitions.ActiveRandomCardArt
                || !ChaosRunDefinitions.ActivePreserveOriginalCards || !ChaosRunDefinitions.ActiveUltimateChaos)
                throw new InvalidOperationException("Prepared pools did not install the final roster and options.");
            Call(definitionsType.Assembly.GetType("AutoAnthony.Patches.PreparedStartingDeck", true)!, "Refresh", player);
            if (player.Deck.Cards.OfType<ChaosCardModel>().Count() != ChaosRunDefinitions.BasicCountFor(GeneratedCharacter.Fool))
                throw new InvalidOperationException("Prepared multiplayer players did not receive generated starters.");
            var reused = (Task)poolMethod.Invoke(null, [readySeed, options, CancellationToken.None])!;
            await reused;
            var reusedResult = reused.GetType().GetProperty("Result")!.GetValue(reused)!;
            if (AccessTools.Property(reusedResult.GetType(), "Progress").GetValue(reusedResult) is IDisposable repeatedOverlay)
            {
                repeatedOverlay.Dispose();
                throw new InvalidOperationException("The installed random-art pool should be reused even without art variants.");
            }
        }
        finally
        {
            Call(definitionsType, "RestoreRuntimeState", priorState);
        }
        AssertUnchanged();
        GD.Print($"AA_SMOKE_DETACHED_PREPARATION_PASS cancelled worker, queued retry, wire validation and install, gameplay={restoredHash}");
    }

    private static void PoolGenerating() => _generatedPools++;
    private static void MainMenuReady(NMainMenu __instance)
    {
        if (_started) return;
        _started = true;
        _ = Run(__instance.GetTree());
    }
    private static async Task Run(SceneTree tree)
    {
        try
        {
            await tree.ToSignal(tree.CreateTimer(1), SceneTreeTimer.SignalName.Timeout);
            await WaitForMenuAssets(tree);
            var expectedFile = System.IO.Path.Combine(OS.GetUserDataDir(), "aa-0160-load-expected.json");
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_VERIFY_MIGRATED_SETTINGS") == "1")
                VerifySettingsMigration();
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_CARD_PRESENTATION") == "1")
            {
                await CardPresentationSmoke.Verify(tree);
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_NATIVE_PRELOAD") == "1")
            {
                await VerifyNativePreload(tree);
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_HISTORY_ONLY") == "1")
            {
                HistorySmoke.Verify(tree);
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_HISTORY_OPTIMIZATION") == "1")
            {
                await HistoryOptimizationSmoke.Verify(tree);
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_BALANCE_CHECKPOINT") == "1")
            {
                await BalanceCheckpointSmoke.Verify(tree, Continue, PoolFingerprint, DeckProjection);
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_SELECTIVE_RESTORE") == "1")
            {
                await SelectiveRunRestoreSmoke.Verify(Continue,
                    System.Environment.GetEnvironmentVariable("AA_SMOKE_SELECTIVE_RESTORE_COLD") == "1");
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_MULTIPLAYER_LOAD_SCOPE") == "1")
            {
                await MultiplayerLoadScopeSmoke.Verify();
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_LOAD_ONLY") == "1")
            {
                var expected = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    System.IO.File.ReadAllText(expectedFile))!;
                var generationsBeforeContinue = _generatedPools;
                await Continue();
                if (_generatedPools != generationsBeforeContinue)
                    throw new InvalidOperationException("Continuing a complete same-version snapshot regenerated pools.");
                CheckLoaded(expected["pool"], expected["deck"], "fresh process",
                    expected.TryGetValue("deckRows", out var rawRows) ? JsonSerializer.Deserialize<string[]>(rawRows) : null);
                await NGame.Instance!.ReturnToMainMenu();
                GD.Print("AA_SMOKE_FRESH_LOAD_PASS");
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("AA_SMOKE_VERIFY_DETACHED_PREPARATION") == "1")
                await VerifyDetachedPreparation();
            var settings = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.ChaosModSettings", true)!;
            foreach (var field in new[] { "_enabled", "_addGeneratedCards", "_replaceStartingCards", "_numericBalanceOptimization" })
                AccessTools.Field(settings, field).SetValue(null, true);
            AccessTools.Field(settings, "_showCardInternalIds").SetValue(null, true);
            foreach (var field in new[] { "_ultimateChaos", "_numericRandomMode", "_preserveOriginalCards", "_biweeklyBalanceAdjustments" })
                AccessTools.Field(settings, field)?.SetValue(null, false);
            var cases = new (CharacterModel Character, bool Ultimate)[] {
                (ModelDb.Character<Ironclad>(), false), (ModelDb.Character<Silent>(), false),
                (ModelDb.Character<Defect>(), false), (ModelDb.Character<Necrobinder>(), false),
                (ModelDb.Character<Regent>(), false), (ModelDb.Character<Fool>(), false),
                (ModelDb.Character<Regent>(), true), (ModelDb.Character<Fool>(), true) };
            var completedCases = new List<string>();
            foreach (var (character, ultimate) in cases)
            {
                if (System.Environment.GetEnvironmentVariable("AA_SMOKE_FOOL_ONLY") == "1" && character is not Fool) continue;
                if (System.Environment.GetEnvironmentVariable("AA_SMOKE_ULTIMATE_ONLY") == "1" && !ultimate) continue;
                await WaitForMenuAssets(tree);
                AccessTools.Field(settings, "_ultimateChaos").SetValue(null, ultimate);
                var player = Player.CreateForNewRun(character, UnlockState.all, 1);
                var discovered = (ISet<ModelId>)SaveManager.Instance.Progress.DiscoveredCards;
                var previouslySeenFool = ModelDb.GetId(ChaosCardRegistry.FoolTypes[^1]);
                var previouslySeenNative = player.Deck.Cards[0].Id;
                discovered.Add(previouslySeenFool);
                discovered.Add(previouslySeenNative);
                var acts = ActModel.GetRandomList(new Rng(1, "smoke"), UnlockState.all, false).ToArray();
                var run = await NGame.Instance!.StartNewSingleplayerRun(player, true, acts, [],
                    "AA_V113_SMOKE_" + character.Id.Entry, GameMode.Standard, false);
                if (discovered.Contains(previouslySeenFool) || !discovered.Contains(previouslySeenNative))
                    throw new InvalidOperationException("New-run discovery reset did not distinguish Fool and native cards.");
                CheckPreparedPools();
                if (player.Deck.Cards.OfType<ChaosCardModel>().Count() != ChaosRunDefinitions.BasicCountFor(
                    player.Deck.Cards.OfType<ChaosCardModel>().First().Generated.Character))
                    throw new InvalidOperationException("Incomplete starter deck for " + character.Id);
                foreach (var card in player.Deck.Cards.OfType<ChaosCardModel>())
                {
                    var description = card.GetDescriptionForPile(PileType.Deck);
                    if (description.Contains(":diff()") || description.Contains(":energyIcons()"))
                        throw new InvalidOperationException("Unresolved description for " + card.Id);
                    var tips = card.HoverTips.ToArray();
                    if (!tips.Any(tip => tip.Id.StartsWith(
                            "LocString with Title=main_menu_ui.AUTO_ANTHONY_CARD_INTERNAL_ID_HOVER_TITLE")))
                        throw new InvalidOperationException("Missing internal-ID tooltip for " + card.Id);
                    if (ultimate && !tips.Any(tip => tip.Id.Contains("_MODE_HOVER_TITLE")))
                        throw new InvalidOperationException("Missing generation-mode tooltip for " + card.Id);
                }
                GD.Print("AA_SMOKE_RUN_PASS " + character.Id + " deck=" + player.Deck.Cards.Count);
                var upgraded = player.Deck.Cards.OfType<ChaosCardModel>().First(card => card.IsUpgradable);
                upgraded.UpgradeInternal();
                upgraded.FinalizeUpgradeInternal();
                if (character is Fool) upgraded.ExtraAim = 3;
                await SaveManager.Instance.SaveRun(null);
                var pool = PoolFingerprint();
                var deckRows = DeckProjection(player);
                var deck = Digest(string.Join("\n", deckRows));
                System.IO.File.WriteAllText(expectedFile, JsonSerializer.Serialize(
                    new Dictionary<string, string> { ["pool"] = pool, ["deck"] = deck,
                        ["deckRows"] = JsonSerializer.Serialize(deckRows) }));
                await NGame.Instance.ReturnToMainMenu();
                await Continue();
                CheckLoaded(pool, deck, character.Id.ToString(), deckRows);
                await NGame.Instance.ReturnToMainMenu();
                completedCases.Add($"{character.Id.Entry}/{(ultimate ? "ultimate" : "normal")}");
            }
            GD.Print($"AA_SMOKE_PASS all {completedCases.Count} selected cases: {string.Join(", ", completedCases)}");
            tree.Quit();
        }
        catch (Exception exception)
        {
            GD.PrintErr("AA_SMOKE_FAIL " + exception);
            tree.Quit(1);
        }
    }

    private static async Task VerifyNativePreload(SceneTree tree)
    {
        const string autoAnthonyHarmonyId = "autoanthony.v111";
        new Harmony(autoAnthonyHarmonyId).UnpatchAll(autoAnthonyHarmonyId);
        if (Harmony.HasAnyPatches(autoAnthonyHarmonyId))
            throw new InvalidOperationException("The native preload control still has AutoAnthony patches.");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await WaitForMenuAssets(tree);
            var player = Player.CreateForNewRun(ModelDb.Character<Fool>(), UnlockState.all, 1);
            var acts = ActModel.GetRandomList(new Rng(1, "smoke"), UnlockState.all, false).ToArray();
            GD.Print("AA_SMOKE_NATIVE_PRELOAD_BEGIN " + attempt);
            await NGame.Instance!.StartNewSingleplayerRun(player, false, acts, [], "AA_V113_SMOKE_FOOL",
                GameMode.Standard, false);
            if (player.Deck.Cards.Any(card => card is ChaosCardModel))
                throw new InvalidOperationException("The native preload control was given generated cards.");
            await NGame.Instance.ReturnToMainMenu();
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        GD.Print("AA_SMOKE_NATIVE_PRELOAD_PASS");
    }

    private static void VerifySettingsMigration()
    {
        var settings = AutoAnthonySettingsApi.Current;
        if (settings.Enabled || !settings.AddGeneratedCards || !settings.ShowCardInternalIds)
            throw new InvalidOperationException("Legacy settings did not preserve the persisted switches.");
        var settingsType = typeof(ChaosCardModel).Assembly.GetType("AutoAnthony.ChaosModSettings", true)!;
        AccessTools.Method(settingsType, "Save").Invoke(null, []);
        var storage = ModStorage.For("AutoAnthony");
        var directory = (string)AccessTools.Field(typeof(ModStorage), "_dataDir").GetValue(storage)!;
        using var document = JsonDocument.Parse(storage.ReadText("settings.json")
            ?? throw new InvalidOperationException("Migrated settings missing from ModStorage."));
        if (document.RootElement.GetProperty("Enabled").GetBoolean()
            || !document.RootElement.GetProperty("ShowCardInternalIds").GetBoolean()
            || System.IO.Directory.EnumerateFiles(directory, "settings.json.*.tmp").Any())
            throw new InvalidOperationException("Atomic settings replacement did not write the normalized settings or left a staging file.");
        GD.Print("AA_SMOKE_SETTINGS_MIGRATION_PASS");
    }

    private static void CheckPoolLayout(IReadOnlyDictionary<GeneratedCharacter, IReadOnlyList<ChaosCardDefinition>> pools)
    {
        if (pools.Count != 7 || pools.Values.Sum(pool => pool.Count) != 649)
            throw new InvalidOperationException("Expected 606 regular and 43 multiplayer slots across seven pools.");
        foreach (var character in Enum.GetValues<GeneratedCharacter>())
        {
            var regularCount = ChaosRunDefinitions.CountFor(character);
            var multiplayerCount = character switch { GeneratedCharacter.Colorless => 12, GeneratedCharacter.Fool => 6, _ => 5 };
            var slots = pools[character];
            if (slots.Count != regularCount + multiplayerCount || slots.Count != ChaosCardRegistry.TypesFor(character).Count
                || slots.Where((definition, index) => definition.Slot != index || definition.Card.Character != character).Any())
                throw new InvalidOperationException("Incorrect slot ownership or count in " + character);
        }
    }

    private static void CheckPreparedPools()
    {
        var pools = ChaosRunDefinitions.GetAllCards();
        CheckPoolLayout(pools);
        foreach (var (character, definitions) in pools)
        {
            foreach (var definition in definitions) CardTemplateValidator.Validate(definition.Card);
            // Multiplayer-only cards must not satisfy a dependency in the solo pool.
            var cards = definitions.Take(ChaosRunDefinitions.CountFor(character)).Select(definition => definition.Card).ToArray();
            if (cards.Select(GeneratedCardEffectIdentity.Signature).Distinct(StringComparer.Ordinal).Count() != cards.Length
                || cards.Select(GeneratedCardEffectIdentity.TemplateSignature).Distinct(StringComparer.Ordinal).Count() != cards.Length)
                throw new InvalidOperationException("Duplicate effects/templates in " + character);
            OstyPoolConstraintResolver.Audit(cards);
            SlyPoolConstraintResolver.Audit(cards);
            DerivativePoolConstraintResolver.Audit(cards);
            if (character == GeneratedCharacter.Colorless) continue;
            var starters = cards.Where(card => card.Rarity == GeneratedRarity.Basic).ToArray();
            if (starters.Count(StartingPoolConstraintResolver.CountsAsDamage) < 4
                || starters.Count(StartingPoolConstraintResolver.CountsAsDefense) < 4
                || starters.Count(StartingPoolConstraintResolver.IsHighResourceCard) > 2)
                throw new InvalidOperationException("Invalid starter combat coverage/costs for " + character
                    + $": damage={starters.Count(StartingPoolConstraintResolver.CountsAsDamage)}, "
                    + $"defense={starters.Count(StartingPoolConstraintResolver.CountsAsDefense)}, "
                    + $"highResource={starters.Count(StartingPoolConstraintResolver.IsHighResourceCard)}, "
                    + $"size={starters.Length}");
            OstyPoolConstraintResolver.Audit(starters);
            SlyPoolConstraintResolver.Audit(starters);
            DerivativePoolConstraintResolver.Audit(starters, restrictProducersToCommonAndUncommon: false);
            if ((character == GeneratedCharacter.Regent || cards.Any(card => card.UnifiedChaos))
                && starters.Count(StartingPoolConstraintResolver.ConsumesStars)
                    > starters.Count(StartingPoolConstraintResolver.ProducesStars))
                throw new InvalidOperationException("Unsupported starter Star costs for " + character);
        }
        GD.Print("AA_SMOKE_POOL_PASS seven pools / 606 regular + 43 multiplayer cards, upgrades, uniqueness, starter coverage and support");
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string PoolFingerprint() => Digest(string.Join("\n", ChaosRunDefinitions.GetAllCards()
        .OrderBy(pair => pair.Key).SelectMany(pair => pair.Value.OrderBy(card => card.Slot)
            .Select(card => pair.Key + ":" + JsonSerializer.Serialize(card)))));

    private static string[] DeckProjection(Player owner) => owner.Deck.Cards.Select(card =>
        card.Id + ":" + card.CurrentUpgradeLevel + ":" + card.EnergyCost.GetWithModifiers(CostModifiers.None)
        + ":" + card.BaseStarCost + ":" + string.Join(",", card.Keywords.Order())
        + ":" + card.GetDescriptionForPile(PileType.Deck)
        + ":" + (card is ChaosCardModel chaos
            ? CardTinkeringApi.SerializeCard(chaos.Generated) + ":extraAim=" + chaos.ExtraAim : "native")).ToArray();

    // Returning to the menu schedules another Common preload. Starting the next automated
    // run immediately can overlap that work in Godot's headless material storage.
    private static async Task WaitForMenuAssets(SceneTree tree)
    {
        while (NAssetLoader.Instance.IsProcessing())
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
    }

    private static async Task Continue()
    {
        var game = NGame.Instance ?? throw new InvalidOperationException("Missing game before Continue");
        await WaitForMenuAssets(game.GetTree());
        var menu = game.MainMenu ?? throw new InvalidOperationException("Missing main menu before Continue");
        await (Task)AccessTools.Method(typeof(NMainMenu), "OnContinueButtonPressedAsync").Invoke(menu, [])!;
        if (RunManager.Instance.DebugOnlyGetState() is null || game.MainMenu is not null)
            throw new InvalidOperationException("Native Continue did not enter the saved run");
    }

    private static void CheckLoaded(string expectedPool, string expectedDeck, string label, string[]? expectedRows)
    {
        if (!ChaosRunDefinitions.IsRunActive || PoolFingerprint() != expectedPool)
            throw new InvalidOperationException(label + ": generated pool changed during load");
        var owner = RunManager.Instance.DebugOnlyGetState()!.Players.Single();
        var rows = DeckProjection(owner);
        if (Digest(string.Join("\n", rows)) != expectedDeck)
        {
            if (expectedRows is not null)
            {
                var firstChange = Enumerable.Range(0, Math.Max(rows.Length, expectedRows.Length))
                    .First(index => expectedRows.ElementAtOrDefault(index) != rows.ElementAtOrDefault(index));
                GD.PrintErr($"AA_SMOKE_DECK_DIFF slot={firstChange}\nexpected={expectedRows.ElementAtOrDefault(firstChange)}\nactual={rows.ElementAtOrDefault(firstChange)}");
            }
            throw new InvalidOperationException(label + ": deck/upgrades/costs/descriptions changed during load");
        }
        foreach (var card in owner.Deck.Cards)
            if (card.GetDescriptionForPile(PileType.Deck).Contains(":diff()"))
                throw new InvalidOperationException(label + ": unbound dynamic variable after load");
        GD.Print("AA_SMOKE_LOAD_PASS " + label + " pool=" + expectedPool[..16] + " deck=" + expectedDeck[..16]);
    }
}
