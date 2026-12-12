using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;

namespace AutoAnthony;

public sealed class ChaosMelodyReplayPower : PowerModel
{
    internal int Mask { get; set; }
    internal bool ThisTurn { get; set; }
    public override PowerType Type => PowerType.Buff;
    public override PowerStackType StackType => PowerStackType.Counter;
    public override PowerInstanceType InstanceType => PowerInstanceType.Instanced;

    public override LocString Description
    {
        get
        {
            var description = ThisTurn ? base.Description
                : new LocString("powers", "CHAOS_MELODY_REPLAY_POWER.persistentDescription");
            description.Add("Amount", Amount);
            var (chinese, english) = FoolMelodySubset.Labels(Mask == 0 ? 7 : Mask);
            description.Add("Melodies", LocManager.Instance?.Language is "zhs" or "zht" ? chinese : english);
            return description;
        }
    }

    public override int ModifyCardPlayCount(CardModel card, Creature? target, int playCount)
        => card.Owner.Creature == Owner && ChaosFoolMelodies.Matches(card, Mask)
            ? playCount + 1 : playCount;

    public override async Task AfterModifyingCardPlayCount(CardModel card)
    {
        Flash();
        await PowerCmd.Decrement(this);
    }

    public override async Task AfterSideTurnEnd(PlayerChoiceContext choiceContext, CombatSide side,
        IEnumerable<Creature> participants)
    {
        if (ThisTurn && participants.Contains(Owner)) await PowerCmd.Remove(this);
    }
}
