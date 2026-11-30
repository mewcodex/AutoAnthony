using AutoAnthony;
using ChaosCardGenerator;
using HarmonyLib;
using MegaCrit.Sts2.Core.HoverTips;

internal static class ComponentRoutesRegression
{
    internal static async Task Run(Func<GeneratedCard, ChaosCardModel> create, Func<ChaosCardModel, Task> play)
    {
        const string opcode = "route_probe";
        const string package = "route_probe:runtime";
        var fallback = new Handler();
        var exact = new Handler();
        ComponentRuntimeApi.Register(opcode, "", fallback);
        Reject(() => ComponentRuntimeApi.RegisterPackage(package,
            [new(opcode, "exact", exact), new(opcode, "", fallback)]));
        Check(ComponentRuntimeApi.RegisteredRoutes.Count == 1 && !ComponentRuntimeApi.RegisteredPackages.Contains(package),
            "a runtime route conflict leaves the entire batch unregistered");
        Check(ComponentRuntimeApi.HasRoute(opcode, "unregistered") && !ComponentRuntimeApi.RegistrationsFrozen,
            "route discovery includes the opcode-wide default without freezing registration");
        ComponentRuntimeApi.RegisterPackage(package, [new(opcode, "exact", exact)]);
        Check(ComponentRuntimeApi.RegisteredPackages.SequenceEqual([package]), "runtime package IDs are queryable");

        var specificTips = new Tips();
        var defaultTips = new Tips();
        ComponentPresentationApi.Register(opcode, "", defaultTips);
        Reject(() => ComponentPresentationApi.RegisterPackage("route_probe:tips",
            [new(opcode, "exact", specificTips), new(opcode, "", defaultTips)]));
        Check(ComponentPresentationApi.RegisteredRoutes.Count == 1
              && ComponentPresentationApi.RegisteredPackages.Count == 0,
            "a presentation conflict leaves the entire batch unregistered");
        ComponentPresentationApi.RegisterPackage("route_probe:tips", [new(opcode, "exact", specificTips)]);

        GeneratedCard Definition(string variant, RuntimeValueSlot count, int cost = 1)
        {
            var spec = new OperationRuntimeSpec(OperationRuntimeSpec.CurrentSchemaVersion, opcode, variant, "self",
                "none", "none", "none", [], [new("amount", 3), count]);
            var operation = new GeneratorOperation("route_probe:operation", OperationScope.NonTargeted, "",
                new Dictionary<string, int>(), RuntimeSpec: spec, LocalizedText: new("测试。", "Test."));
            return new GeneratedCard(cost, GeneratedCardType.Skill, TargetMode.Other, GeneratedRarity.Common,
                "", [], [operation], Character: GeneratedCharacter.Defect);
        }

        var fixedDefinition = Definition("exact", new("count", 2));
        var fixedCard = create(fixedDefinition with
        {
            Upgrade = new CardUpgradePlan(1, [new(CardUpgradeKind.IncreaseNumber, 0, 2, ValueSlotId: "count")],
                "", [], "")
        });
        fixedCard.UpgradeInternal();
        fixedCard.FinalizeUpgradeInternal();
        await play(fixedCard);
        Check(exact.Reads.SequenceEqual([(3, 4)]) && fallback.Reads.Count == 0,
            "the exact runtime route reads the upgraded secondary value separately from Amount");
        Check(ComponentRuntimeApi.RegistrationsFrozen, "the runtime table freezes on dispatch");
        Reject(() => ComponentRuntimeApi.Register(opcode, "late", fallback));

        var xCard = create(Definition("other", new("count", 0, "energy_x", 1), cost: -1));
        AccessTools.Method(typeof(ChaosCardModel), "SetResolvedXValues").Invoke(xCard, [2, 0]);
        await play(xCard);
        Check(fallback.Reads.Single().Count == 3 && exact.Reads.Count == 1,
            "the opcode-wide route reads a secondary X offset using captured payment");

        // Call the same internal dispatch used by card hover tips without building Godot UI nodes.
        var buildTips = AccessTools.Method(typeof(ComponentPresentationApi), "BuildHoverTips");
        _ = buildTips.Invoke(null, [fixedCard, 0, fixedCard.Generated.Operations[0]]);
        _ = buildTips.Invoke(null, [xCard, 0, xCard.Generated.Operations[0]]);
        Check(specificTips.Calls == 1 && defaultTips.Calls == 1 && ComponentPresentationApi.RegistrationsFrozen,
            "presentation uses exact-then-default dispatch and freezes on first read");
        Reject(() => ComponentPresentationApi.Register(opcode, "late", defaultTips));
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected route registration to be rejected.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class Handler : IComponentRuntimeHandler
    {
        internal List<(int Amount, int Count)> Reads { get; } = [];

        public Task<bool> ExecuteAsync(ComponentRuntimeContext context)
        {
            Check(context.TryGetValue("count", out var count) && !context.TryGetValue("missing", out _),
                "a runtime context distinguishes named slots from missing values");
            Reads.Add((context.Amount, count));
            return Task.FromResult(true);
        }
    }

    private sealed class Tips : IComponentHoverTipProvider
    {
        internal int Calls { get; private set; }

        public IEnumerable<IHoverTip> BuildHoverTips(ComponentPresentationContext context)
        {
            Calls++;
            return [];
        }
    }
}
