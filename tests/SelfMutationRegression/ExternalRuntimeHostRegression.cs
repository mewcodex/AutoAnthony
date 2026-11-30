using System.Runtime.CompilerServices;
using AutoAnthony;
using ChaosCardGenerator;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Runs;

internal static class ExternalRuntimeHostRegression
{
    internal const string ProfileId = "test.runtime-slots";

    internal static void Run()
    {
        var catalog = CharacterComponentCatalogs.Get(GeneratedCharacter.Defect);
        ComponentApi.RegisterProfile(new ComponentProfileRequest(ProfileId, GeneratedCharacter.Defect, false),
            new ComponentGenerationProfile(ProfileId, GeneratedCharacter.Defect, false, catalog, catalog,
                catalog, () => ComponentApi.CreateNativeOccurrencePolicy(catalog), ComponentApi.DefaultValuePolicy));
        ExternalComponentCharacterApi.Register(new(ProfileId, GeneratedCharacter.Defect, "defect"));
        AutoAnthonyEditorApi.RegisterExternalCapabilities(ProfileId, ExternalEditorCapabilities.FreeformCardCreation);
        ModelDb.Inject(typeof(DefectCardPool));
        ModelDb.Inject(typeof(RuntimeSlotProbe000));
        ModelDb.Inject(typeof(RuntimeSlotProbe001));

        var active = false;
        var slotReads = 0;
        Type[] slotTypes = [typeof(RuntimeSlotProbe000), typeof(RuntimeSlotProbe001)];
        var registration = new ExternalComponentCharacterRuntimeRegistration(ProfileId, 2, slot =>
        {
            slotReads++;
            return slotTypes[slot];
        }, () => active, () => ModelDb.CardPool<DefectCardPool>());
        Reject(() => ExternalComponentCharacterApi.RegisterRuntime(registration with
        {
            CardTypeForSlot = _ => typeof(RuntimeSlotProbe000)
        }), "duplicate native card slots are rejected before publishing the host");
        Reject(() => ExternalComponentCharacterApi.RegisterRuntime(registration with
        {
            CardTypeForSlot = _ => typeof(OpenRuntimeSlotProbe<>)
        }), "open generic slots are rejected before publishing the host");
        ExternalComponentCharacterApi.RegisterRuntime(registration);
        Array.Reverse(slotTypes);
        var hosts = ExternalComponentCharacterApi.RegisteredRuntimeHosts;
        Check(ReferenceEquals(hosts, ExternalComponentCharacterApi.RegisteredRuntimeHosts),
            "runtime host enumeration reuses its published snapshot");
        var registered = hosts.Single();
        Check(registered.CardTypeForSlot(0) == typeof(RuntimeSlotProbe000) && slotReads == 2,
            "registration snapshots the validated slot types once");
        Check(ExternalComponentCharacterApi.GetActiveCardPools().Count == 0,
            "runtime host starts inactive");
        active = true;
        Check(ReferenceEquals(ExternalComponentCharacterApi.GetActiveCardPools().Single(), ModelDb.CardPool<DefectCardPool>()),
            "active pool callbacks still reflect current run state");

        var card = new GeneratedCard(2, GeneratedCardType.Skill, TargetMode.Other, GeneratedRarity.Common,
            "", [], [], Character: GeneratedCharacter.Defect);
        ChaosCardDefinition[] defs = [new(1, card, "", "", "", "", "", []),
            new(0, card with { Cost = 1 }, "", "", "", "", "", [])];
        ExternalComponentCharacterApi.InstallDefinitions(ProfileId, defs);
        var installed = ExternalComponentCharacterApi.GetDefinitions(ProfileId);
        Check(installed is IList<ChaosCardDefinition> { IsReadOnly: true } && installed[0].Card.Cost == 1,
            "installed slot order is canonical and the published list is read-only");
        Reject(() => ExternalComponentCharacterApi.InstallDefinitions(ProfileId, [defs[1]]),
            "an incomplete replacement is rejected");
        Check(ReferenceEquals(installed, ExternalComponentCharacterApi.GetDefinitions(ProfileId)),
            "an incomplete replacement leaves the active definitions intact");

        var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        AccessTools.Field(typeof(Player), "<Deck>k__BackingField").SetValue(player, new CardPile(PileType.Deck));
        var combat = new CombatState();
        var api = typeof(ExternalComponentCharacterApi);
        var create = AccessTools.Method(api, "TryCreateTriggeredCard");
        object?[] arguments = [ProfileId, 1, combat, player, null];
        Check((bool)create.Invoke(null, arguments)! && arguments[^1] is RuntimeSlotProbe001,
            "combat trigger creates the registered native card type after the caller changes its table");
        var source = ModelDb.Card<RuntimeSlotProbe001>();
        Check(source.EnergyCost.Canonical == 2, "canonical card initially uses its installed pool definition");
        var replace = AccessTools.Method(api, "TryReplaceRunPoolCard");
        Check((bool)replace.Invoke(null, [source, card with { Cost = 3 }])!, "pool mutation updates the stable native card slot");
        var revised = ExternalComponentCharacterApi.GetDefinitions(ProfileId);
        Check(revised[0].Card.Cost == 1 && revised[1].Card.Cost == 3 && installed[1].Card.Cost == 2
              && source.EnergyCost.Canonical == 3 && slotReads == 2,
            "the replacement invalidates the edited slot cache and preserves other definitions");
        VerifyExternalFreeformLifetimes(player, combat, card);
    }

    private static void VerifyExternalFreeformLifetimes(Player player, CombatState combat, GeneratedCard definition)
    {
        var harmony = new Harmony("autoanthony.tests.external-host-lifetime");
        var quietLog = new HarmonyMethod(AccessTools.Method(typeof(ExternalRuntimeHostRegression), nameof(Skip)));
        harmony.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Logging.Logger), "GetIsRunningFromGodotEditor"), prefix: quietLog);
        harmony.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Logging.ConsoleLogPrinter), "Print"), prefix: quietLog);
        var run = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        var registry = new List<CardModel>();
        AccessTools.Field(typeof(RunState), "_allCards").SetValue(run, registry);
        AccessTools.Field(typeof(Player), "_runState").SetValue(player, run);
        AccessTools.Field(typeof(Player), "<Creature>k__BackingField").SetValue(player,
            new Creature(player, 70, 70) { CombatState = combat });
        var preview = AutoAnthonyFreeformCardApi.CreatePreview(player, ProfileId, definition, "res://fixture");
        Check(preview is RuntimeSlotProbe000 && ReferenceEquals(preview.Owner, player)
              && preview.FreeformPortraitPath == "res://fixture" && registry.Count == 0,
            "the external display-only preview uses the registered host and does not grow the run registry");

        RuntimeSlotProbe000.RejectInitialization = true;
        try
        {
            var combatRegistry = (ICollection<CardModel>)AccessTools.Field(typeof(CombatState), "_allCards").GetValue(combat)!;
            var combatCount = combatRegistry.Count;
            foreach (var forCombat in new[] { false, true })
            {
                try
                {
                    _ = forCombat ? AutoAnthonyFreeformCardApi.CreateForCombat(player, ProfileId, definition)
                        : AutoAnthonyFreeformCardApi.CreateForDeck(player, ProfileId, definition);
                    throw new InvalidOperationException("The external host did not reject initialization.");
                }
                catch (RejectedExternalHost) { }
            }
            Check(registry.Count == 0 && combatRegistry.Count == combatCount,
                "an external creation callback that throws rolls back both native registries");
            var createTrigger = AccessTools.Method(typeof(ExternalComponentCharacterApi), "TryCreateTriggeredCard");
            object?[] triggerArguments = [ProfileId, 0, combat, player, null];
            Check(!(bool)createTrigger.Invoke(null, triggerArguments)! && triggerArguments[^1] is null
                && combatRegistry.Count == combatCount,
                "an external effect host that fails in AfterCreated leaves no registered combat card");
        }
        finally { RuntimeSlotProbe000.RejectInitialization = false; }
    }

    private static bool Skip() => false;

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (ArgumentException) { Console.WriteLine("PASS " + message); return; }
        throw new InvalidOperationException(message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}

public abstract class RuntimeSlotProbe : ExternalChaosCardModel
{
    protected override string ComponentProfileId => ExternalRuntimeHostRegression.ProfileId;
    public override CardPoolModel Pool => ModelDb.CardPool<DefectCardPool>();
}

public sealed class RuntimeSlotProbe000 : RuntimeSlotProbe
{
    internal static bool RejectInitialization;
    protected override int Slot => 0;

    public override void AfterCreated()
    {
        if (RejectInitialization) throw new RejectedExternalHost();
    }
}

internal sealed class RejectedExternalHost : Exception;
public sealed class RuntimeSlotProbe001 : RuntimeSlotProbe { protected override int Slot => 1; }
public sealed class OpenRuntimeSlotProbe<T> : RuntimeSlotProbe { protected override int Slot => 0; }
