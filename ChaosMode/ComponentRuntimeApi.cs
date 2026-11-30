using System.Collections.ObjectModel;
using ChaosCardGenerator;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

namespace AutoAnthony;

/// <summary>
/// Public, localization-independent view of one generated operation execution. Runtime handlers receive the
/// resolved numeric amount and target after ordinary dependency/X scaling, plus controlled access to the small
/// amount of cross-operation state used by later effects.
/// </summary>
public sealed class ComponentRuntimeContext
{
    private readonly ChaosCardModel _card;
    private readonly ChaosExecutionState _state;
    private ReadOnlyDictionary<string, CardModel>? _cardSlots;

    public CardModel Card => _card;
    public int OperationIndex { get; }
    public GeneratorOperation Operation { get; }
    public OperationRuntimeSpec RuntimeSpec { get; }
    public int Amount { get; }
    public PlayerChoiceContext ChoiceContext { get; }
    public CardPlay CardPlay { get; }
    public Creature? Target => _state.Target;
    public CardModel? EventCard => _state.EventCard;
    public decimal EventAmount => _state.EventAmount;
    public bool IsTriggered => _state.IsTriggered;
    public int LastDamageDealt => _state.LastDamageDealt;
    public IReadOnlyDictionary<string, CardModel> CardSlots =>
        _cardSlots ??= new ReadOnlyDictionary<string, CardModel>(_state.CardSlots);

    internal ComponentRuntimeContext(ChaosCardModel card, int operationIndex, GeneratorOperation operation,
        OperationRuntimeSpec runtimeSpec, int amount, PlayerChoiceContext choiceContext, CardPlay cardPlay,
        ChaosExecutionState state)
    {
        _card = card;
        OperationIndex = operationIndex;
        Operation = operation;
        RuntimeSpec = runtimeSpec;
        Amount = amount;
        ChoiceContext = choiceContext;
        CardPlay = cardPlay;
        _state = state;
    }

    /// <summary>
    /// Reads a named numeric slot with its current upgrade, live value or captured X.
    /// Use <see cref="Amount"/> for the primary payoff after dependency scaling.
    /// </summary>
    public bool TryGetValue(string slotId, out int value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotId);
        return ChaosOperationExecutor.TryGetRuntimeSpecValue(_card, OperationIndex, RuntimeSpec, slotId, out value);
    }

    public void RecordDamageDealt(int amount) => _state.LastDamageDealt = Math.Max(0, amount);

    /// <summary>Records the cards actually drawn by this result for later components on the same play.</summary>
    public void ReplaceDrawnCards(IEnumerable<CardModel> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        _state.LastDrawnCards = cards.ToArray();
    }

    public void SetCardSlot(string slot, CardModel card)
    {
        if (string.IsNullOrWhiteSpace(slot) || slot.Any(value => value > 0x7f))
            throw new ArgumentException("Runtime card-slot IDs must be non-empty ASCII strings.", nameof(slot));
        ArgumentNullException.ThrowIfNull(card);
        _state.CardSlots[slot] = card;
    }

    /// <summary>
    /// Requests the same deferred, play-phase-safe end-turn path used by built-in operations. Calls outside the
    /// player's card-play phase resolve as a no-op after sibling effects, avoiding combat-state re-entry.
    /// </summary>
    public void RequestEndTurn() => _state.EndTurnRequested = true;
}

public interface IComponentRuntimeHandler
{
    /// <returns>True when the handler completed the operation; false to continue through compatibility fallback.</returns>
    Task<bool> ExecuteAsync(ComponentRuntimeContext context);
}

public sealed record ComponentRuntimeRoute(
    string Opcode,
    string Variant,
    IComponentRuntimeHandler Handler);

/// <summary>
/// Runtime implementation registry for new structured component routes. Exact opcode+variant handlers win over an
/// opcode-wide handler registered with an empty variant. Registration freezes when an operation first reaches
/// the extension dispatcher.
/// </summary>
public static class ComponentRuntimeApi
{
    public const int ApiVersion = 2;
    private static readonly ComponentRouteRegistry<IComponentRuntimeHandler> Registry = new(
        "runtime handler", "Runtime handler registration must finish before the extension dispatcher is first used.");

    public static bool RegistrationsFrozen => Registry.IsFrozen;
    public static IReadOnlyList<(string Opcode, string Variant)> RegisteredRoutes => Registry.Routes;
    public static IReadOnlyList<string> RegisteredPackages => Registry.Packages;

    public static void Register(string opcode, string variant, IComponentRuntimeHandler handler) =>
        Registry.Register(opcode, variant, handler);

    /// <summary>Atomically validates and registers every runtime route owned by one external package.</summary>
    public static void RegisterPackage(string packageId, IEnumerable<ComponentRuntimeRoute> routes) =>
        Registry.RegisterPackage(packageId, routes, static route => (route.Opcode, route.Variant, route.Handler));

    /// <summary>Checks exact and opcode-wide routes without freezing registrations.</summary>
    public static bool HasRoute(string opcode, string variant = "") => Registry.HasRoute(opcode, variant);

    internal static Task<bool> TryExecute(ChaosCardModel card, int operationIndex,
        GeneratorOperation operation, OperationRuntimeSpec runtimeSpec, int amount,
        PlayerChoiceContext choiceContext, CardPlay cardPlay, ChaosExecutionState state)
    {
        var handler = Registry.Resolve(runtimeSpec.Opcode, runtimeSpec.Variant);
        return handler is null ? Task.FromResult(false) : handler.ExecuteAsync(
            new ComponentRuntimeContext(card, operationIndex, operation, runtimeSpec, amount, choiceContext, cardPlay, state));
    }
}
