using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Saves;

namespace AutoAnthony.Patches;

internal static class UltimateChaosStarters
{
    private static RelicModel[] Originals =>
    [
        ModelDb.Relic<BurningBlood>(), ModelDb.Relic<RingOfTheSnake>(), ModelDb.Relic<DivineRight>(),
        ModelDb.Relic<BoundPhylactery>(), ModelDb.Relic<CrackedCore>(), ModelDb.Relic<SongBow>()
    ];

    // External run hosts need not be active yet when the starting inventory is prepared.
    private static bool IsSupportedExternal(Player player) =>
        ExternalComponentCharacterApi.TryGetExternalProfile(player, activeOnly: false, out _)
        || player.Deck.Cards.Any(card => card is ExternalChaosCardModel)
        || ExternalComponentCharacterApi.TryGetAncientRelicAdapter(player, out _);

    internal static void Grant(Player player)
    {
        if (!ChaosCharacterMapping.From(player.Character).HasValue && !IsSupportedExternal(player)) return;
        foreach (var original in Originals)
        {
            if (player.GetRelicById(original.Id) is not null) continue;
            var relic = original.ToMutable();
            relic.FloorAddedToDeck = 1;
            SaveManager.Instance.MarkRelicAsSeen(relic);
            player.AddRelicInternal(relic, -1, silent: true);
        }
    }

    internal static bool HasSharedStarters(Player owner) =>
        ChaosCharacterMapping.From(owner.Character).HasValue
            ? ChaosRunDefinitions.IsRunActive && ChaosRunDefinitions.ActiveUltimateChaos
            : Originals.Where(r => owner.GetRelicById(r.Id) is not null).Skip(1).Any() && IsSupportedExternal(owner);

    internal static RelicModel? OwnStarter(Player owner) =>
        owner.Character.StartingRelics.Select(r => owner.GetRelicById(r.Id))
            .FirstOrDefault(r => r is not null && r.Rarity == RelicRarity.Starter && !r.IsMelted);
}
