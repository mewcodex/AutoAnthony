using ChaosCardGenerator;
using MegaCrit.Sts2.Core.HoverTips;

namespace AutoAnthony;

public sealed record ComponentPresentationContext(
    ChaosCardModel Card,
    int OperationIndex,
    GeneratorOperation Operation,
    OperationRuntimeSpec RuntimeSpec,
    bool IsUpgraded);

public interface IComponentHoverTipProvider
{
    IEnumerable<IHoverTip> BuildHoverTips(ComponentPresentationContext context);
}

public sealed record ComponentPresentationRoute(
    string Opcode,
    string Variant,
    IComponentHoverTipProvider Provider);

/// <summary>
/// Optional presentation routes for custom component references and named mechanics. Exact opcode/variant routes
/// override opcode-wide routes. Localized operation prose remains part of ComponentPackageRegistration.
/// </summary>
public static class ComponentPresentationApi
{
    public const int ApiVersion = 2;
    private static readonly ComponentRouteRegistry<IComponentHoverTipProvider> Registry = new(
        "presentation provider", "Component presentation registration must finish before generated hover tips are rendered.");

    internal static bool HasProviders => Registry.HasRoutes();
    public static bool RegistrationsFrozen => Registry.IsFrozen;
    public static IReadOnlyList<(string Opcode, string Variant)> RegisteredRoutes => Registry.Routes;
    public static IReadOnlyList<string> RegisteredPackages => Registry.Packages;

    public static void Register(string opcode, string variant, IComponentHoverTipProvider provider) =>
        Registry.Register(opcode, variant, provider);

    /// <summary>Atomically registers all presentation routes owned by one package.</summary>
    public static void RegisterPackage(string packageId, IEnumerable<ComponentPresentationRoute> routes) =>
        Registry.RegisterPackage(packageId, routes, static route => (route.Opcode, route.Variant, route.Provider));

    internal static IEnumerable<IHoverTip> BuildHoverTips(ChaosCardModel card, int operationIndex,
        GeneratorOperation operation)
    {
        var spec = OperationRuntimeSpecCompiler.RequireStructured(operation);
        var provider = Registry.Resolve(spec.Opcode, spec.Variant);
        return provider?.BuildHoverTips(new ComponentPresentationContext(
            card, operationIndex, operation, spec, card.IsUpgraded)) ?? [];
    }
}
