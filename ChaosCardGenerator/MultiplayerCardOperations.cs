using static ChaosCardGenerator.GenerationParameters;

namespace ChaosCardGenerator;

internal static class MultiplayerCardOperations
{
    internal const string AllPlayers = "aa_all_players";
    // Retain the 0.3.183 meaning for existing run snapshots.
    internal const string TeamTrigger = "aa_team_trigger";
    internal const string PartyEvents = "aa_party_events";
    internal const string PartyRewards = "aa_party_rewards";
    internal const string PassToDraw = "aa_pass_to_draw";
    internal const string PassToHand = "aa_pass_to_hand";
    internal const string PassToDiscard = "aa_pass_to_discard";

    internal static GeneratedRarity[] Rarities(GeneratedCharacter character)
    {
        // Native v0.114 multiplayer-only slots, by original pool and rarity.
        var (uncommon, rare) = character switch
        {
            GeneratedCharacter.Colorless => (8, 4),
            GeneratedCharacter.Fool => (3, 3),
            _ => (3, 2)
        };
        return Enumerable.Repeat(GeneratedRarity.Uncommon, uncommon)
            .Concat(Enumerable.Repeat(GeneratedRarity.Rare, rare)).ToArray();
    }

    internal static bool Has(GeneratorOperation operation, string flag) =>
        operation.RuntimeSpec?.Flags.Contains(flag) == true;

    internal static string? PassFlag(GeneratorOperation operation)
    {
        if (Has(operation, PassToDraw)) return PassToDraw;
        if (Has(operation, PassToHand)) return PassToHand;
        return Has(operation, PassToDiscard) ? PassToDiscard : null;
    }

    internal static GeneratorOperation WithFlag(GeneratorOperation operation, string flag)
    {
        var spec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
        return operation with { RuntimeSpec = spec with { Flags = [.. spec.Flags, flag] } };
    }

    internal static bool CanCreateForTeam(GeneratorOperation operation) =>
        operation.Template is "N:CreateShiv" or "N:CreateInkShiv" or "NCR:CreateSoulInHand"
            or "NCR:AddSweepingGazeToHand" or "R:AddDebrisToHand" or "NCR:CreateCopyInDiscard"
            or "NCR:CreateSoulInDraw" or "NCR:CreateSoulInDiscard" or "F:CreateSadness" or "F:CreateJoy"
        || operation.RuntimeSpec is { Opcode: "create_copy", Variant: "this_card" };

    internal static bool CanArmForTeam(GeneratorOperation operation) =>
        operation.Scope == OperationScope.AbilityTrigger
        && operation.RuntimeSpec?.Trigger?.Kind is "card_played" or "attack_played" or "skill_played"
            or "first_card_played_each_turn" or "first_attack_played_each_turn" or "card_drawn"
            or "turn_start" or "turn_end" or "card_exhausted";

    internal static bool CanListenToParty(GeneratorOperation operation) =>
        operation.RuntimeSpec?.Trigger?.Kind is "card_played" or "attack_played" or "skill_played"
            or "card_drawn" or "card_exhausted";

    internal static double ValueFactor(GeneratorOperation operation, int index,
        IReadOnlyList<GeneratorOperation> operations)
    {
        var factor = Has(operation, AllPlayers) || Has(operation, PartyRewards) ? Factor("TeamValues")
            : PassFlag(operation) is not null ? Factor("TeamValues", 1) : 1d;
        for (var owner = operation.Parameters.GetValueOrDefault("triggerIndex", -1);
             owner >= 0 && owner < index;
             owner = operation.Parameters.GetValueOrDefault("triggerIndex", -1))
        {
            index = owner;
            operation = operations[owner];
            if (Has(operation, PartyEvents) || Has(operation, TeamTrigger)) return factor * Factor("TeamValues", 2);
        }
        return factor;
    }

    internal static string Render(GeneratorOperation operation, string text, bool chinese)
    {
        if (Has(operation, AllPlayers))
        {
            var updated = chinese
                ? text.Replace("你的手牌", "每名玩家的手牌").Replace("你的抽牌堆", "每名玩家的抽牌堆")
                    .Replace("你的弃牌堆", "每名玩家的弃牌堆")
                    .Replace("加入手牌", "加入每名玩家的手牌").Replace("加入弃牌堆", "加入每名玩家的弃牌堆")
                : text.Replace("your hand", "each player's hand", StringComparison.OrdinalIgnoreCase)
                    .Replace("your draw pile", "each player's Draw Pile", StringComparison.OrdinalIgnoreCase)
                    .Replace("your discard pile", "each player's Discard Pile", StringComparison.OrdinalIgnoreCase);
            return updated != text ? updated : chinese
                ? "为每名玩家执行一次：" + text : "For each player: " + text;
        }
        if (Has(operation, TeamTrigger))
            return (chinese ? "每名玩家各自获得以下效果：" : "Each player gains the following effect: ") + text;
        if (Has(operation, PartyEvents))
            return operation.RuntimeSpec?.Trigger?.Kind switch
            {
                "card_played" => chinese ? "每当任意玩家打出一张牌时" : "Whenever any player plays a card",
                "attack_played" => chinese ? "每当任意玩家打出一张攻击牌时" : "Whenever any player plays an Attack",
                "skill_played" => chinese ? "每当任意玩家打出一张技能牌时" : "Whenever any player plays a Skill",
                "card_drawn" => chinese ? "每当任意玩家抽到一张牌时" : "Whenever any player draws a card",
                "card_exhausted" => chinese ? "每当任意玩家消耗一张牌时" : "Whenever any player Exhausts a card",
                _ => text
            };
        if (Has(operation, PartyRewards))
            return chinese ? "所有玩家各自" + text
                : text.StartsWith("Gain ", StringComparison.OrdinalIgnoreCase) ? "each player gains " + text[5..]
                : text.StartsWith("Draw ", StringComparison.OrdinalIgnoreCase) ? "each player draws " + text[5..]
                : "each player receives the following effect: " + text;
        return PassFlag(operation) switch
        {
            PassToDraw => Append("抽牌堆的随机位置", "a random position in a random teammate's Draw Pile"),
            PassToHand => Append("手牌", "a random teammate's hand"),
            PassToDiscard => Append("弃牌堆", "a random teammate's Discard Pile"),
            _ => text
        };

        string Append(string zh, string en) => chinese
            ? text.TrimEnd('。') + "，然后将此牌放入一名随机队友的" + zh + "。"
            : text.TrimEnd('.') + ", then put this card into " + en + ".";
    }
}
