using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AutoAnthony;

internal static class ChaosCardMaterializer
{
    internal static CardModel Create(CardModel canonical, Player owner, IRunState? run = null,
        ICombatState? combat = null, GeneratedCard? definition = null, string? portraitPath = null)
    {
        var card = canonical.ToMutable();
        try
        {
            // Match native creation order and retain the clone so a failed AfterCreated can be rolled back.
            if (combat is not null) combat.AddCard(card, owner);
            else if (run is not null) run.AddCard(card, owner);
            else card.Owner = owner;
            card.AfterCreated();
            if (definition is not null)
            {
                var generated = (ChaosCardModel)card;
                generated.ApplyFreeformDefinition(definition);
                generated.FreeformPortraitPath = portraitPath ?? string.Empty;
            }
            return card;
        }
        catch
        {
            if (combat is not null) ReleaseUnplacedCombatCard(combat, owner, card);
            else if (ReferenceEquals(card.Owner, owner) && card.Pile is null && run?.ContainsCard(card) == true)
                run.RemoveCard(card);
            throw;
        }
    }

    internal static void ReleaseUnplacedCombatCard(ICombatState combat, Player owner, CardModel card)
    {
        if (ReferenceEquals(card.Owner, owner) && card.Pile is null && combat.ContainsCard(card))
            combat.RemoveCard(card);
    }
}
