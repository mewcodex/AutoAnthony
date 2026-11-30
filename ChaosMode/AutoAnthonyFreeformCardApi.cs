using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AutoAnthony;

/// <summary>
/// Creates display previews and materializes complete generated-card definitions in native card scopes.
/// </summary>
public static class AutoAnthonyFreeformCardApi
{
    public const int ApiVersion = 2;

    public static ChaosCardModel CreateForDeck(Player owner, GeneratedCard definition)
        => CreateForDeck(owner, definition, null);

    public static ChaosCardModel CreateForDeck(Player owner, GeneratedCard definition, string? portraitPath)
        => Create(owner, definition, portraitPath, Destination.Deck);

    public static ChaosCardModel CreateForDeck(Player owner, string profileId, GeneratedCard definition) =>
        CreateForDeck(owner, profileId, definition, null);

    public static ChaosCardModel CreateForDeck(Player owner, string profileId, GeneratedCard definition,
        string? portraitPath) => Create(owner, definition, portraitPath, Destination.Deck, RequireProfileId(profileId));

    public static ChaosCardModel CreateForCombat(Player owner, GeneratedCard definition)
        => Create(owner, definition, null, Destination.Combat);

    public static ChaosCardModel CreateForCombat(Player owner, string profileId, GeneratedCard definition) =>
        CreateForCombat(owner, profileId, definition, null);

    public static ChaosCardModel CreateForCombat(Player owner, string profileId, GeneratedCard definition,
        string? portraitPath) => Create(owner, definition, portraitPath, Destination.Combat, RequireProfileId(profileId));

    /// <summary>Creates a display-only card outside the run and combat registries.</summary>
    public static ChaosCardModel CreatePreview(Player owner, GeneratedCard definition) =>
        CreatePreview(owner, definition, null);

    public static ChaosCardModel CreatePreview(Player owner, GeneratedCard definition, string? portraitPath) =>
        Create(owner, definition, portraitPath, Destination.Preview);

    public static ChaosCardModel CreatePreview(Player owner, string profileId, GeneratedCard definition) =>
        CreatePreview(owner, profileId, definition, null);

    public static ChaosCardModel CreatePreview(Player owner, string profileId, GeneratedCard definition,
        string? portraitPath) => Create(owner, definition, portraitPath, Destination.Preview, RequireProfileId(profileId));

    public static CardTinkeringValidationResult Validate(GeneratedCard definition) =>
        CardTinkeringApi.Validate(definition, definition.Operations);

    private enum Destination { Preview, Deck, Combat }

    private static string RequireProfileId(string profileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        return profileId;
    }

    private static ChaosCardModel Create(Player owner, GeneratedCard definition, string? portraitPath,
        Destination destination, string? profileId = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(definition);
        var canonical = ResolveHost(definition, profileId);
        var run = destination == Destination.Deck ? owner.RunState : null;
        var combat = destination == Destination.Combat
            ? owner.Creature?.CombatState ?? throw new InvalidOperationException("The player is not in an active combat.")
            : null;
        return (ChaosCardModel)ChaosCardMaterializer.Create(canonical, owner, run, combat, definition, portraitPath);
    }

    private static CardModel ResolveHost(GeneratedCard definition, string? profileId)
    {
        if (profileId is not null)
        {
            if (!ComponentApi.TryGetProfileRequest(profileId, false, out var request))
                throw new InvalidOperationException($"No component generation profile is registered for '{profileId}'.");
            if (definition.Character != request.Character)
                throw new ArgumentException(
                    $"Definition uses {definition.Character}, but profile '{profileId}' uses {request.Character}.",
                    nameof(definition));
            if (profileId != ComponentProfileRequest.BuiltInId(request.Character))
            {
                AutoAnthonyEditorApi.RequireSupport(profileId, ExternalEditorCapabilities.FreeformCardCreation);
                return ExternalComponentCharacterApi.GetCanonicalCardHost(profileId);
            }
        }

        if (!ChaosRunDefinitions.SupportedPools.Contains(definition.Character))
            throw new ArgumentOutOfRangeException(nameof(definition), "Unsupported generated-card character.");
        if (ChaosCardRegistry.TypesFor(definition.Character).Count == 0)
            throw new InvalidOperationException("The selected generated-card pool has no runtime host.");
        return ChaosCardRegistry.Canonical(definition.Character, 0) as ChaosCardModel
               ?? throw new InvalidOperationException("The selected Auto Anthony card host is unavailable.");
    }
}
