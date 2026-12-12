using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.FoolArrows;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace AutoAnthony;

public sealed partial class ChaosCompositePower
{
    private int[] _consumedFoolDeathTriggers = [];
    [SavedProperty] public int[] ConsumedFoolDeathTriggers
    {
        get => _consumedFoolDeathTriggers;
        set { AssertMutable(); _consumedFoolDeathTriggers = value ?? []; }
    }
    [SavedProperty] public bool FoolFirstArrowDislodged { get; set; }
    private CardModel? _nextFoolShotSource;
    private AttackCommand? _nextFoolShotAttack;
    private int[] _paidFoolMelodyCompletions = [];
    [SavedProperty] public int[] PaidFoolMelodyCompletions
    {
        get => _paidFoolMelodyCompletions;
        set { AssertMutable(); _paidFoolMelodyCompletions = value ?? []; }
    }

    private async Task FireFoolMelodyEvents(PlayerChoiceContext context, CardPlay play)
    {
        if (!OwnedOperations().Any(operation => operation.Template is "F:OnMelodyGained" or "F:OnWahGained"
                or "F:OnChoGained" or "F:OnKiGained" or "F:OnAllMelodies")) return;
        foreach (var tag in new[] { CardTag.Wah, CardTag.Cho, CardTag.Ki })
        {
            if (!play.Card.Tags.Contains(tag) || !MelodyCmd.IsFirstPlayOfMelody(play, tag)) continue;
            await FireTriggers("melody_gained", context, play, play.Card);
            await FireTriggers(tag switch { CardTag.Wah => "wah_melody_gained", CardTag.Cho => "cho_melody_gained",
                _ => "ki_melody_gained" }, context, play, play.Card);
        }
        // The native completion ID describes the melodies at this play, even if nested autoplay has since
        // reset or recompleted them. A later completion's callback can run before an earlier one's.
        if (HasTrigger("all_melodies_gained") && MelodyCmd.AllMelodiesCompletion(play) is { } completion
            && !PaidFoolMelodyCompletions.Contains(completion))
        {
            PaidFoolMelodyCompletions = [.. PaidFoolMelodyCompletions, completion];
            await FireTriggers("all_melodies_gained", context, play, play.Card);
        }
    }

    public override async Task AfterArrowImpaled(ImpaledPower power, ArrowSlot arrow,
        PlayerChoiceContext context, CardModel? source)
    {
        if (power.Applier == Owner)
            await FireTriggers("arrow_impaled", context, eventCard: source, eventCreature: power.Owner);
    }

    public override async Task AfterArrowDislodged(ImpaledPower power, ArrowSlot arrow,
        PlayerChoiceContext context, CardModel? source)
    {
        if (arrow.owner.Creature != Owner) return;
        await FireTriggers("arrow_dislodged", context, eventCard: source, eventCreature: power.Owner);
        if (FoolFirstArrowDislodged || !HasTrigger("first_arrow_dislodged_each_turn")) return;
        FoolFirstArrowDislodged = true;
        await FireTriggers("first_arrow_dislodged_each_turn", context, eventCard: source, eventCreature: power.Owner);
    }

    public override Task AfterArrowShot(Player owner, ArrowSlot? arrow,
        PlayerChoiceContext context, CardModel? source)
    {
        if (owner.Creature == Owner && arrow is not null && source is not null && HasTrigger("next_shot_kills"))
            _nextFoolShotSource ??= source;
        return Task.CompletedTask;
    }

    public override Task BeforeAttack(AttackCommand command)
    {
        if (_nextFoolShotSource is not null && command.Attacker == Owner && command.ModelSource == _nextFoolShotSource)
            _nextFoolShotAttack ??= command;
        return Task.CompletedTask;
    }

    public override Task AfterAttack(PlayerChoiceContext context, AttackCommand command)
    {
        if (command != _nextFoolShotAttack) return Task.CompletedTask;
        // A generated Rain Shot applies its splash after the initial AttackCommand.
        if (_nextFoolShotSource is ChaosCardModel generated &&
            generated.Generated.Operations.Any(operation => operation.Template == "F:SplashDamage"))
            return Task.CompletedTask;
        return ConsumeFoolNextShot(context);
    }

    private async Task ConsumeFoolNextShot(PlayerChoiceContext context, Creature? killed = null)
    {
        var source = _nextFoolShotSource;
        _nextFoolShotSource = null;
        _nextFoolShotAttack = null;
        if (source is null) return;
        var operations = Definition.Card.Operations;
        for (var index = 0; index < operations.Count; index++)
        {
            if (!OwnsOperation(index) || TriggerKind(operations[index]) != "next_shot_kills"
                || ConsumedFoolDeathTriggers.Contains(index)) continue;
            ConsumedFoolDeathTriggers = [.. ConsumedFoolDeathTriggers, index];
            if (killed is not null)
                await FireTriggerAt(index, context, eventCard: source, eventCreature: killed);
        }
        await RemoveIfNoLiveEffects();
    }

    public override async Task AfterDeath(PlayerChoiceContext context, Creature target, CardModel? source,
        bool wasRemovalPrevented, float deathAnimLength)
    {
        if (wasRemovalPrevented || target.Side == Owner.Side) return;
        if (_nextFoolShotAttack is not null && source == _nextFoolShotSource && !target.HasPower<IllusionPower>()
            && target.Powers.All(power => power is MinionPower || power.ShouldOwnerDeathTriggerFatal()))
            await ConsumeFoolNextShot(context, target);
        if (!HasTrigger("next_non_minion_enemy_death_this_turn")
            || !target.Powers.All(power => power.ShouldOwnerDeathTriggerFatal())) return;
        var operations = Definition.Card.Operations;
        for (var index = 0; index < operations.Count; index++)
        {
            if (!OwnsOperation(index) || TriggerKind(operations[index]) != "next_non_minion_enemy_death_this_turn"
                || ConsumedFoolDeathTriggers.Contains(index) || OwnerTurnEffectsExpired) continue;
            ConsumedFoolDeathTriggers = [.. ConsumedFoolDeathTriggers, index];
            await FireTriggerAt(index, context, eventCard: source, eventCreature: target);
        }
        await RemoveIfNoLiveEffects();
    }
}
