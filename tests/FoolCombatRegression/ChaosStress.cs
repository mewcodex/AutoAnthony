using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoAnthony;
using ChaosCardGenerator;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

public static partial class CombatSmoke
{
    private static async Task RunChaosStress(SceneTree tree, string seed, long generationMs)
    {
        var pool = ChaosRunDefinitions.GetAllCards()
            .OrderBy(pair => pair.Key)
            .SelectMany(pair => pair.Value.OrderBy(card => card.Slot).Select(card => (Character: pair.Key, Definition: card)))
            .ToArray();
        Check(pool.Length == 649 && pool.Select(entry => entry.Character).Distinct().Count() == 7,
            $"the full seven-pool Ultimate Chaos run is installed ({pool.Length} cards)");
        var export = System.Environment.GetEnvironmentVariable("AA_CHAOS_STRESS_EXPORT");
        if (!string.IsNullOrWhiteSpace(export))
            File.WriteAllText(export, JsonSerializer.Serialize(pool.ToDictionary(
                entry => $"{entry.Character}/{entry.Definition.Slot}", entry => new
                {
                    entry.Definition,
                    Payload = JsonSerializer.Deserialize<JsonElement>(CardTinkeringApi.SerializeCard(entry.Definition.Card))
                })));
        foreach (var (character, definition) in pool)
        {
            var card = definition.Card;
            var serialized = CardTinkeringApi.SerializeCard(card);
            GD.Print($"AA_CHAOS_POOL {character}/{definition.Slot} {Hash(serialized)} {Hash(JsonSerializer.Serialize(definition))}");
        }
        GD.Print($"AA_CHAOS_METRIC seed={seed} startMs={generationMs}");
        if (System.Environment.GetEnvironmentVariable("AA_CHAOS_STRESS_POOL_ONLY") == "1") return;

        var combat = _owner.Creature.CombatState!;
        var player = _owner.PlayerCombatState!;
        var target = combat.HittableEnemies.First();
        var selector = new TestCardSelector();
        using var choice = RunManager.Instance.CardSelectorStack.UseSelector(_owner, selector);
        var sample = SelectStressCards(pool);
        Check(sample.Length == 24, "24 native-generated pool slots are available for combat");
        GD.Print($"AA_CHAOS_METRIC sampledMultiEffect={sample.Count(entry => entry.Definition.Card.Operations.Count > 1)}");

        var timer = Stopwatch.StartNew();
        var step = 0;
        void Trace(string name)
        {
            var history = CombatManager.Instance.History;
            GD.Print("AA_CHAOS_TRACE " + JsonSerializer.Serialize(new
            {
                step = ++step,
                name,
                turn = player.TurnNumber,
                player.Energy,
                player.Stars,
                hp = _owner.Creature.CurrentHp,
                block = _owner.Creature.Block,
                enemies = combat.Enemies.Select(enemy => new { enemy.CurrentHp, enemy.Block }),
                powers = _owner.Creature.Powers.Select(power => $"{power.Id.Entry}/{power.Amount}"),
                orbs = player.OrbQueue.Orbs.Select(orb => orb.Id.Entry),
                piles = player.AllPiles.Select(pile => new
                {
                    pile.Type,
                    cards = pile.Cards.Select(card => $"{card.Id.Entry}/{card.CurrentUpgradeLevel}")
                }),
                played = history.CardPlaysStarted.Select(entry => entry.CardPlay.Card.Id.Entry),
                damage = history.Entries.OfType<DamageReceivedEntry>().Select(entry => entry.Result.UnblockedDamage)
            }));
        }

        async Task PlayAndTrace(CardModel card, string name)
        {
            await Play(card);
            Check(!player.PlayPile.Cards.Contains(card), "played source left Play: " + name);
            Trace(name);
        }

        await OrbCmd.AddSlots(_owner, 3);
        for (var i = 0; i < 3; i++) await OrbCmd.Channel<LightningOrb>(Context, _owner);
        await PlayAndTrace(await Card([Op("A:whenLightningEvoked"), Op("D:ChannelFrost", 1, 0)],
            type: GeneratedCardType.Power), "power-orb");
        await PlayAndTrace(await Card([Op("A:whenSkillPlayed"), Op("N:AllD", 3, 0)],
            type: GeneratedCardType.Power), "power-damage");

        for (var round = 0; round < 4; round++)
        {
            for (var slot = 0; slot < 6; slot++)
            {
                var (character, definition) = sample[(round * 6) + slot];
                var card = combat.CreateCard(ChaosCardRegistry.Canonical(character, definition.Slot), _owner);
                if (slot % 2 == 1 && card.IsUpgradable) CardCmd.Upgrade(card);
                await CardPileCmd.AddGeneratedCardToCombat(card, PileType.Hand, _owner);
                await PlayAndTrace(card, $"pool-{character}/{definition.Slot}");
                if (player.Hand.Cards.Count > 3)
                    await CardPileCmd.RemoveFromCombat(player.Hand.Cards.Skip(3).ToArray());
            }

            var chosen = combat.CreateCard<DefendRegent>(_owner);
            await CardPileCmd.AddGeneratedCardToCombat(chosen, PileType.Hand, _owner);
            var upgradeCard = await Card([Op("I:Upgrade"), Op("N:B", 3)]);
            await CardPileCmd.Add(upgradeCard, PileType.Draw, CardPilePosition.Top);
            // Native Upgrade auto-selects a sole candidate. Scope the scripted choice to this play so
            // an unused choice cannot leak into the next round.
            using (RunManager.Instance.CardSelectorStack.PushSelector(_owner, new FixedHandSelector(chosen)))
                await PlayAndTrace(await Card([Op("I:PlayTopCardAndExhaust"), Op("N:B", 4)]), $"nested-autoplay-{round}");
            Check(chosen.IsUpgraded && upgradeCard.Pile?.Type == PileType.Exhaust, "nested autoplay/selection completed");

            CardModel[] statuses = [combat.CreateCard<Dazed>(_owner), combat.CreateCard<Burn>(_owner)];
            await CardPileCmd.AddGeneratedCardsToCombat(statuses, PileType.Hand, _owner);
            await PlayAndTrace(await Card([Op("D:TransformStatusesToFuel")]), $"transform-{round}");
            Check(statuses.All(card => card.HasBeenRemovedFromState), "two statuses transformed");
            await PlayAndTrace(await Card([Op("D:ChannelLightning", 2), Op("N:B", 3)]), $"chain-orbs-{round}");

            await CardPileCmd.RemoveFromCombat(player.Hand.Cards.ToArray());
            var previousTurn = player.TurnNumber;
            PlayerCmd.EndTurn(_owner, canBackOut: false);
            for (var frame = 0; frame < 250 && (player.TurnNumber <= previousTurn || player.Phase != PlayerTurnPhase.Play); frame++)
                await tree.ToSignal(tree.CreateTimer(.1), SceneTreeTimer.SignalName.Timeout);
            Check(player.TurnNumber > previousTurn && player.Phase == PlayerTurnPhase.Play, "native next turn reached Play");
            Trace($"turn-{round + 1}");
            await CardPileCmd.RemoveFromCombat(player.Hand.Cards.ToArray());
        }

        GD.Print($"AA_CHAOS_METRIC steps={step} plays={CombatManager.Instance.History.CardPlaysStarted.Count()} " +
                 $"enemyHp={target.CurrentHp} combatMs={timer.ElapsedMilliseconds}");
    }

    private static (GeneratedCharacter Character, ChaosCardDefinition Definition)[] SelectStressCards(
        (GeneratedCharacter Character, ChaosCardDefinition Definition)[] pool)
    {
        var supported = new HashSet<string>(StringComparer.Ordinal)
        {
            "T:D", "N:B", "N:AllD", "N:RD", "D:ChannelLightning", "D:ChannelFrost",
            "D:ChannelDark", "N:CreateShiv", "NCR:Summon", "NCR:OstyDamage", "F:Aim", "F:Stretch"
        };
        if (System.Environment.GetEnvironmentVariable("AA_CHAOS_STRESS_AGGRESSIVE") == "1")
            supported.UnionWith([
                "D:ChannelRandom", "D:ChannelGlass", "D:ChannelPlasma", "D:EvokeRightmostOrb", "D:EvokeLeftmostOrb",
                "D:TriggerRightmostOrbPassive", "D:GainFocus", "D:LoseFocus", "D:GainTemporaryFocus",
                "D:LoseTemporaryFocus", "D:IfHasFrost", "D:ForEachUniqueOrb", "D:ForEachEnemy",
                "NCR:ApplyDoom", "NCR:ApplyDoomAll", "NCR:IfOstyAlive", "NCR:CreateSoulInDiscard",
                "NCR:CreateSoulInDraw", "NCR:CreateSoulInHand", "NCR:ApplySelfDoom", "NCR:RepeatPerVoidPlayedCombat",
                "F:CreateJoy", "F:CreateSadness", "F:IfWah", "F:IfCho", "F:IfKi", "F:ForEachMelody",
                "F:NextCardFree", "F:CostPerMelody", "N:AllD", "N:B", "N:GiveWeak", "N:Draw", "I:Strength", "I:Dexterity"
            ]);
        return pool.Where(entry => entry.Definition.Card.Operations.All(operation => supported.Contains(operation.Template))
                                   && entry.Definition.Card.Type != GeneratedCardType.Power)
            .GroupBy(entry => entry.Character)
            .SelectMany(group => group.OrderByDescending(entry => entry.Definition.Card.Operations.Count).Take(4))
            .Take(24).ToArray();
    }

    private static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
