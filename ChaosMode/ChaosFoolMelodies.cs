using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AutoAnthony;

internal static class ChaosFoolMelodies
{
    internal static int Bit(CardTag tag) => tag switch { CardTag.Wah => 1, CardTag.Cho => 2, CardTag.Ki => 4, _ => 0 };

    internal static bool Matches(CardModel card, int mask) => card.Tags.Any(tag => (Bit(tag) & mask) != 0);

    internal static bool HasMelody(Player player, int mask) =>
        (mask & 1) != 0 && MelodyCmd.PlayedWahThisTurn(player)
        || (mask & 2) != 0 && MelodyCmd.PlayedChoThisTurn(player)
        || (mask & 4) != 0 && MelodyCmd.PlayedKiThisTurn(player);
}
