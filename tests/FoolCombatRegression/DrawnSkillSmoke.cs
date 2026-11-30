using AutoAnthony;
using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

public static partial class CombatSmoke
{
    private static async Task CheckDrawnSkill()
    {
        // Two Skills, mixed draws in both orders, no Skill, a short draw, one card, and no cards.
        (int Requested, bool[] Skills, bool Triggers)[] cases =
        [
            (2, [true, true], true),
            (2, [true, false], true),
            (2, [false, true], true),
            (2, [false, false], false),
            (2, [true], true),
            (1, [true], true),
            (2, [], false)
        ];
        var combat = _owner.Creature.CombatState!;
        foreach (var fused in new[] { false, true })
        foreach (var (requested, skills, triggers) in cases)
        {
            var player = _owner.PlayerCombatState!;
            await CardPileCmd.RemoveFromCombat(player.AllCards.ToArray());
            foreach (var skill in skills)
            {
                CardModel drawn = skill ? combat.CreateCard<DefendFool>(_owner) : combat.CreateCard<StrikeFool>(_owner);
                await CardPileCmd.Add(drawn, PileType.Draw, CardPilePosition.Bottom);
            }
            GeneratorOperation[] operations;
            if (fused)
            {
                var legacy = new GeneratorOperation("I:DrawAndBlockIfSkill", OperationScope.Independent,
                    $"抽{requested}张牌。如果抽到的是技能牌，则获得7点格挡。", new Dictionary<string, int>());
                operations = [legacy with { RuntimeSpec = OperationRuntimeSpecCompiler.GetOrCompile(legacy) }];
            }
            else
                operations = [Op("N:Draw", requested), Op("C:ifLastDrawnSkill"), Op("N:B", 7, 1)];

            var card = await Card(operations);
            var before = _owner.Creature.Block;
            await Play(card);
            var block = _owner.Creature.Block - before;
            Check(player.Hand.Cards.Count == skills.Length && block == (triggers ? 7 : 0),
                $"Escape Plan {(fused ? "legacy" : "split")} requested={requested} " +
                $"drawn=[{string.Join(",", skills)}] blocks {block} (expected {(triggers ? 7 : 0)})");
            if (requested > 1)
            {
                Check(card.Generated.ChineseDescription.Contains("如果抽到的牌中有技能牌")
                      && card.Generated.EnglishDescription.Contains("If you drew a Skill"),
                    "Multi-draw localized descriptions require one Skill");
                var description = card.GetDescriptionForPile(PileType.Discard);
                Check(description.Contains("如果抽到的牌中有技能牌") || description.Contains("If you drew a Skill"),
                    "The live card description preserves the multi-draw condition");
            }
        }
    }
}
