using System.Text.RegularExpressions;

namespace ChaosCardGenerator;

/// <summary>
/// Normalizes generated Chinese operation text to the terminology and sentence shapes used by the
/// v111 Simplified-Chinese card localization. Executor-facing source text stays unchanged.
/// </summary>
public static class CardTextStyle
{
    private const string EnergyIcon = "{energyPrefix:energyIcons(1)}";
    private const string PrintedValuePattern = @"(?:X(?:\+\d+)?|\d+|\{[A-Za-z0-9_]+:(?:diff|inverseDiff)\(\)\})";
    private static readonly Regex LegacyEnergyIcon = new(
        @"\[img\]res://images/packed/sprite_fonts/[a-z0-9_]*energy_icon\.png\[/img\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EnergyAmount = new(
        $@"(?<amount>{PrintedValuePattern})点能量",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NumericCostWord = new(
        $@"(?<amount>{PrintedValuePattern})(?<icon>(?:\{{energyPrefix:energyIcons\(1\)\}})+)?费(?!用)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CostAmount = new(
        $@"(?<prefix>耗能(?:(?![，。！？；;\r\n]).){{0,24}}?(?:为|变为|降为|降低至|不为|大于等于|不少于|减少|增加))(?<amount>{PrintedValuePattern})(?<icon>(?:\{{energyPrefix:energyIcons\(1\)\}})+)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DynamicPrintedValue = new(
        @"^\{(?<name>[A-Za-z0-9_]+):(?:diff|inverseDiff)\(\)\}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Chinese(GeneratorOperation operation) => Chinese(operation, operation.ChineseText);

    public static string Chinese(GeneratorOperation operation, string effectiveText)
    {
        var runtimeSpec = OperationRuntimeSpecCompiler.GetOrCompile(operation);
        var text = operation.Template switch
        {
            "I:DrawAndBlockIfSkill" when OperationLocalizedText.DrawCanBeMultiple(runtimeSpec) =>
                OperationLocalizedText.DrawAndBlockIfAnySkill.RenderChinese(runtimeSpec),
            "F:RefundStretch" => "重新获得被这张牌的格挡效果消耗的拉伸。",
            "F:Quietus" => effectiveText.Replace("，但箭矢会被摧毁", "", StringComparison.Ordinal),
            "C:playableIfDrawPileEmpty" => Regex.Replace(effectiveText,
                @"^只有当(?:你的)?抽牌堆中没有牌时。?$", "只有当你的抽牌堆中没有牌时才能打出。"),
            "A:ruleRetainHand" => effectiveText.Replace("在你的回合结束时，不再丢弃你的手牌",
                "在你的回合结束时，你不再丢弃你的手牌", StringComparison.Ordinal),
            _ when runtimeSpec.Trigger is { Kind: "next_attack_played", Lifetime: "this_turn" }
                || operation.RuntimeSpec is null
                && operation.Template == "C:untilTurnEnd"
                && effectiveText.Contains("当你打出下一张攻击牌时", StringComparison.Ordinal) => effectiveText
                .Replace("当你打出下一张攻击牌时", "在本回合中，当你打出下一张攻击牌时", StringComparison.Ordinal),
            _ when runtimeSpec.Trigger?.Kind == "attack_played"
                || operation.RuntimeSpec is null
                && effectiveText.Contains("打出一张攻击牌", StringComparison.Ordinal) => effectiveText
                .Replace("本回合每当你打出一张攻击牌时", "打出此牌后，你在这个回合内每打出一张攻击牌", StringComparison.Ordinal),
            _ when runtimeSpec.Trigger?.Kind == "attack_received"
                || operation.RuntimeSpec is null
                && effectiveText.Contains("受到一次攻击", StringComparison.Ordinal) => effectiveText
                .Replace("本回合每当你受到一次攻击时", "你在这个回合每受到一次攻击", StringComparison.Ordinal),
            _ when runtimeSpec.Trigger?.Kind == "card_played"
                || operation.RuntimeSpec is null
                && effectiveText.Contains("打出一张牌", StringComparison.Ordinal) => effectiveText
                .Replace("本回合每当你打出一张牌时", "打出此牌后，你在本回合内每打出一张牌", StringComparison.Ordinal),
            "C:untilTurnEndCardDrawn" => effectiveText.Replace("本回合每当你抽到一张牌时",
                "打出此牌后，你在本回合每抽到一张牌", StringComparison.Ordinal),
            "I:Create" => Regex.Replace(effectiveText,
                @"^将一张((?:升级过的)?随机攻击牌)加入(?:你的)?手牌。(?:其本回合费用为0|该牌在本回合费用为0|该牌在本回合内可以免费打出)。?$",
                "将一张$1加入你的手牌。该牌在本回合内可以免费打出。"),
            "I:DrawUntilNonAttack" => Regex.Replace(effectiveText,
                @"^抽牌，直到抽到一张非攻击牌。?$", "抽牌直到你抽到一张非攻击牌。"),
            "I:AutoPlayRandomAttackFromHand" => Regex.Replace(effectiveText,
                @"^从手牌随机自动打出(\d+)张攻击牌，目标随机敌人。?$",
                "随机打出你手牌中的$1张攻击牌攻击随机敌人。"),
            "I:GainMaxHp" => Regex.Replace(effectiveText,
                @"^永久获得(\d+)点最大生命。?$", "永久获得$1点最大生命值。"),
            "I:IncreaseDamageThisCombat" => Regex.Replace(effectiveText,
                @"^在本场战斗中，此卡的基础伤害增加(\d+)点。?$",
                "将这张牌在本场战斗中的伤害增加$1点。"),
            "I:SetCostZero" => Regex.Replace(effectiveText,
                @"^费用变为0。?$", "该牌的耗能变为0。"),
            "I:PreventDrawThisTurn" => Regex.Replace(effectiveText,
                @"^本回合不能再抽牌。?$", "你在本回合内不能再抽牌。"),
            "I:CopySelectedCardNextTurn" => Regex.Replace(effectiveText,
                @"^选择一张(?:手)?牌。在下个回合，?(?:将它的|将这张牌的|将该牌的)(\d+)张复制(?:品)?加入(?:你的)?手牌。?$",
                "选择一张手牌。在下个回合，将该牌的$1张复制品加入你的手牌。"),
            "I:ReplayNextSkills" => effectiveText.Replace("在本回合，你打出的下", "在这个回合，你打出的下", StringComparison.Ordinal),
            "I:Upgrade" => effectiveText.Replace("升级手牌中的一张牌", "升级你手牌中的一张牌", StringComparison.Ordinal),
            "M:value" => effectiveText.Replace("这张牌造成等同于当前格挡的伤害", "造成你当前格挡值的伤害", StringComparison.Ordinal),
            "M:repeat" when effectiveText.Contains("失去过一次生命", StringComparison.Ordinal) => effectiveText
                .Replace("本场战斗中你每失去过一次生命", "在本场战斗中，你每失去过一次生命值", StringComparison.Ordinal)
                .Replace("这张牌额外造成", "这张牌就额外造成", StringComparison.Ordinal),
            "N:BlockEqualAllPoison" => effectiveText.Replace("获得等同于所有敌人中毒层数总和的格挡",
                "获得等量于所有敌人中毒层数总和的格挡", StringComparison.Ordinal),
            "N:CreateShiv" => effectiveText.Replace("加入手牌", "加入你的手牌", StringComparison.Ordinal),
            "N:CreateInkShiv" => effectiveText.Replace("加入手牌", "加入你的手牌", StringComparison.Ordinal),
            "N:NextTurnEnergy" => effectiveText.Replace("在下个回合，获得", "在下个回合获得", StringComparison.Ordinal),
            "N:NextTurnDraw" => effectiveText.Replace("在下个回合，抽", "在下个回合抽", StringComparison.Ordinal),
            "T:RemoveBlockAndArtifact" => effectiveText.Replace("去除该敌人的所有格挡和人工制品",
                "去除敌人身上的所有格挡值和人工制品", StringComparison.Ordinal),
            "D:AutoPlayRandomAttackFromDraw" => effectiveText.Replace("随机打出抽牌堆中的", "随机打出你的抽牌堆中的", StringComparison.Ordinal),
            "D:AddRandomPowerToHand" => effectiveText.Replace("加入手牌", "加入你的手牌", StringComparison.Ordinal),
            "D:CreateBurnInDiscard" or "D:CreateDazedInDiscard" or "D:CreateSlimeInDiscard"
                or "D:CreateTwoWoundsInDiscard" or "D:CreateVoidInDiscard" => effectiveText.Replace("加入弃牌堆",
                    "加入你的弃牌堆", StringComparison.Ordinal),
            "D:CreateZeroCostCopyInDiscard" => effectiveText.Replace("将此牌的一张0费复制品加入弃牌堆",
                "将这张牌的一张0{energyPrefix:energyIcons(1)}复制品添加到你的弃牌堆", StringComparison.Ordinal),
            "D:DrawAndDiscardNonZero" => effectiveText.Replace("丢弃其中耗能不为0的牌",
                "丢弃抽到的牌中耗能不为0的牌", StringComparison.Ordinal),
            "D:EvokeAllTwice" => effectiveText.Replace("激发所有充能球", "激发你的所有充能球", StringComparison.Ordinal),
            "D:EvokeRightmostOrb" => effectiveText.Replace("激发最右侧的充能球", "激发你最右侧的充能球", StringComparison.Ordinal),
            "D:IncreaseThisCardBlockRun" => Regex.Replace(effectiveText,
                @"^本局游戏中，此牌的基础格挡增加(\d+)点。?$",
                "这张牌在本局游戏中的格挡值永久增加$1点。"),
            "D:CostDownWhenStatusGenerated" => effectiveText.Replace("此牌在下一次打出前耗能减少",
                "此牌的耗能将在下一次打出前减少", StringComparison.Ordinal),
            "D:MoveDiscardCardToHand" => effectiveText.Replace("将弃牌堆中的一张牌放入手牌",
                "将弃牌堆中的一张牌放入你的手牌", StringComparison.Ordinal),
            // Synchronize's old detached payoff kept the duration only on its modifier prefix. Preserve the
            // temporary operation's meaning when it is assembled alone or loaded from an older snapshot.
            "D:GainTemporaryFocus" when !effectiveText.Contains("本回合", StringComparison.Ordinal) =>
                "本回合" + effectiveText,
            "D:ReturnZeroCostDiscardToHand" => effectiveText.Replace("将弃牌堆中所有0费牌放入手牌",
                "将你弃牌堆中的所有0费牌放入你的手牌", StringComparison.Ordinal),
            "D:ShuffleAllUnexhaustedIntoDraw" => effectiveText.Replace("将所有未消耗的牌洗回抽牌堆",
                "将你的所有未消耗的卡牌重新洗牌放入抽牌堆", StringComparison.Ordinal),
            "D:TriggerRightmostOrbPassive" => effectiveText.Replace("触发最右侧充能球的被动能力",
                "触发你最右侧的一个充能球的被动能力", StringComparison.Ordinal),
            "NCR:BlockTripleOstyMaxHp" => Regex.Replace(effectiveText,
                @"获得等同于奥斯提最大生命值(\d+)倍的格挡", "获得等量于奥斯提最大生命值$1倍的格挡"),
            "NCR:KillEnemiesAtDoomThreshold" => effectiveText.Replace("杀死灾厄不低于当前生命值的敌人",
                "杀死所有灾厄大于等于当前生命值的敌人", StringComparison.Ordinal),
            "NCR:AddRandomEtherealCardToHand" => Regex.Replace(effectiveText,
                @"^将(\d+)张随机牌加入手牌。它获得虚无。?$",
                "将$1张随机牌添加到你的手牌中。添加的牌会获得虚无。"),
            "NCR:CreateCopyInDiscard" => effectiveText.Replace("将此牌的一张复制加入弃牌堆",
                "在弃牌堆放入一张此牌的复制品", StringComparison.Ordinal),
            "NCR:MoveDiscardCardToHand" => effectiveText.Replace("将弃牌堆中的一张牌放入手牌",
                "将弃牌堆中的一张牌放入你的手牌", StringComparison.Ordinal),
            "NCR:CostDownWhenCreatureDies" => effectiveText.Replace("此牌耗能减少", "这张牌的耗能减少", StringComparison.Ordinal),
            "NCR:IncreaseThisCardDamageRun" => Regex.Replace(effectiveText,
                @"^本局游戏中，此牌的基础伤害增加(\d+)点。?$",
                "这张牌在本局游戏中的伤害永久性增加$1点。"),
            "NCR:ForEachCardDrawnThisTurn" => effectiveText.Replace("本回合每抽一张牌", "本回合每抽到一张牌", StringComparison.Ordinal),
            "NCR:ForEachExhaustedSoul" => effectiveText.Replace("消耗牌堆每有一张灵魂", "你的消耗牌堆中每有一张灵魂", StringComparison.Ordinal),
            "NCR:WheneverCreatureDies" => effectiveText.Replace("每当有生物死亡时", "每当有任何生物死亡时", StringComparison.Ordinal),
            "NCR:CreateSoulInDiscard" => effectiveText.Replace("加入弃牌堆", "加入你的弃牌堆", StringComparison.Ordinal),
            "NCR:CreateSoulInDraw" or "NCR:CreateSoulInDrawX" => effectiveText.Replace("加入抽牌堆", "加入你的抽牌堆", StringComparison.Ordinal),
            "NCR:CreateSoulInHand" or "NCR:AddSweepingGazeToHand" => effectiveText.Replace("加入手牌", "加入你的手牌", StringComparison.Ordinal),
            "NCR:DoomScaledDamage" => effectiveText.Replace("造成等同于目标灾厄层数的伤害",
                "造成等量于该敌人身上的灾厄层数的伤害", StringComparison.Ordinal),
            "NCR:ApplyDoomEqualDamage" => effectiveText.Replace("给予等同于所造成伤害的灾厄",
                "给予等量于所造成伤害的灾厄", StringComparison.Ordinal),
            "NCR:IfDoomAppliedThisTurn" => Regex.Replace(effectiveText,
                @"^(?:若|如果)本回合曾给予灾厄", "如果你在本回合中曾给予过灾厄"),
            "NCR:IfFirstPlayThisTurn" => effectiveText.Replace("如果这是本回合第一次打出此牌",
                "如果这是这张牌第一次在本回合被打出", StringComparison.Ordinal),
            "NCR:WheneverCardPlayedThisTurn" => effectiveText.Replace("本回合每当你打出一张牌时，",
                "打出此牌后，你在本回合内每打出一张牌，就", StringComparison.Ordinal),
            "NCR:WheneverOstyAttacksTargetThisTurn" => effectiveText
                .Replace("本回合每当奥斯提攻击该敌人时", "本回合中，奥斯提每次命中这名敌人时", StringComparison.Ordinal)
                .Replace("在本回合内，每当奥斯提攻击这名敌人时", "本回合中，奥斯提每次命中这名敌人时", StringComparison.Ordinal),
            "NCR:ApplyPower_SicEmPower" when !Regex.IsMatch(effectiveText, @"\d+") =>
                effectiveText.Replace("进行召唤", "召唤3", StringComparison.Ordinal)
                    .Replace("召唤。", "召唤3。", StringComparison.Ordinal),
            "NCR:ReturnFromDiscardOnHighCostPlay" => effectiveText.Replace("将此牌从弃牌堆放回手牌",
                "将此牌从弃牌堆放回你的手牌", StringComparison.Ordinal),
            "NCR:NextVoidCostsZero" => effectiveText.Replace("你打出的你打出的", "你打出的", StringComparison.Ordinal),
            "R:ForEachStarCostCard" => effectiveText.Replace("你的所有牌中每有一张有蓝星耗费的牌",
                "你每有一张拥有蓝星耗能的卡牌", StringComparison.Ordinal),
            "R:ForEachPriorAttackHitOnTarget" => effectiveText.Replace("本回合此前每对该敌人造成过一次攻击伤害",
                "本回合内，你此前每击中过该敌人一次", StringComparison.Ordinal),
            "R:ForEachGeneratedCardCombat" => effectiveText.Replace("本场战斗每生成过一张牌",
                "你在本场战斗中每生成过一张牌", StringComparison.Ordinal),
            "R:ForEachSkillPlayedThisTurn" => effectiveText.Replace("本回合每打出过一张技能牌",
                "本回合中每打出过一张技能牌", StringComparison.Ordinal),
            "R:ForEachStarGainedThisTurn" => effectiveText.Replace("本回合每获得过一颗蓝星",
                "你在本回合每获得1颗蓝星", StringComparison.Ordinal),
            "R:WheneverDrawn" => effectiveText.Replace("每当抽到此牌时", "每当你抽到这张牌时", StringComparison.Ordinal),
            "R:CostDownWhenDrawn" => Regex.Replace(effectiveText, @"^本场战斗此牌耗能减少(\d+)。?$",
                "该牌的耗能减少$1。"),
            "R:DamageUpWhenDrawn" => Regex.Replace(effectiveText, @"^本场战斗此牌基础伤害增加(\d+)。?$",
                "在这场战斗中，该牌的伤害增加$1点。"),
            "R:KingsSwordDoubleDamageThisTurn" => effectiveText.Replace("本回合君王之剑对该敌人造成双倍伤害",
                "君王之剑在本回合对敌人造成双倍伤害", StringComparison.Ordinal),
            "R:MoveDiscardCardToDrawTop" => effectiveText.Replace("将弃牌堆中的一张牌放到抽牌堆顶",
                "将你弃牌堆中的一张牌放到抽牌堆顶部", StringComparison.Ordinal),
            "R:PlayAtTurnEndIfTopOfDraw" or "R:PlayThisCard" => effectiveText.Replace("则将其打出", "打出此牌", StringComparison.Ordinal),
            "R:NextTurn" => effectiveText.Replace("下个回合开始时", "在你的下个回合开始时", StringComparison.Ordinal),
            "R:AtTurnStartIfInExhaust" => effectiveText.Replace("若此牌", "如果这张牌", StringComparison.Ordinal)
                .Replace("如果此牌", "如果这张牌", StringComparison.Ordinal),
            "R:AddDebrisToHand" => effectiveText.Replace("残骸", "碎屑", StringComparison.Ordinal)
                .Replace("加入手牌", "加入你的手牌", StringComparison.Ordinal),
            "R:AddRandomColorlessToHand" => effectiveText.Replace("加入手牌", "加入你的手牌", StringComparison.Ordinal),
            "R:CopySelectedColorlessCard" => Regex.Replace(effectiveText,
                @"^选择手牌中的一张无色牌，(?:将它的|将该牌的)一张复制(?:品)?加入手牌。?$",
                "选择你手牌中的一张无色牌。将该牌的一张复制品放入你的手牌。"),
            "R:FillHandWithDebris" => effectiveText.Replace("残骸", "碎屑", StringComparison.Ordinal)
                .Replace("加入手牌", "加入你的手牌", StringComparison.Ordinal),
            "R:PutKingsSwordInHand" => effectiveText.Replace("放入手牌", "放入你的手牌", StringComparison.Ordinal),
            "R:PutSelectedHandCardOnDraw" => effectiveText.Replace("将手牌中的一张牌放到抽牌堆顶",
                "将手牌中的一张牌放到你的抽牌堆顶部", StringComparison.Ordinal),
            "R:PutSelectedHandCardsOnDraw" => effectiveText.Replace("将手牌中的牌放到抽牌堆顶",
                "将手牌中的一张牌放到你的抽牌堆顶部", StringComparison.Ordinal),
            "R:ReflectBlockedDamageThisTurn" => effectiveText.Replace("本回合将被格挡的攻击伤害反弹给攻击者",
                "在本回合将你格挡掉的攻击伤害反弹给攻击者", StringComparison.Ordinal),
            "R:RetainHandThisTurn" => effectiveText.Replace("本回合保留你的手牌", "在本回合保留你的手牌", StringComparison.Ordinal),
            "R:ReturnThisToHand" => effectiveText.Replace("将此牌放回手牌", "将这张牌放回你的手牌", StringComparison.Ordinal),
            "R:PutThisOnDraw" => effectiveText.Replace("将此牌放到抽牌堆顶", "将这张牌放置于你的抽牌堆顶部", StringComparison.Ordinal),
            "R:AtTurnEndWhenTopOfDraw" => effectiveText.Replace("如果此牌位于抽牌堆顶",
                "如果这张牌位于你的抽牌堆顶部", StringComparison.Ordinal),
            "R:ReturnAfterSkillsPlayed" => Regex.Replace(effectiveText,
                @"^每打出(\d+)张技能牌，将此牌从弃牌堆放入手牌。?$",
                "你每在一回合内打出$1张技能牌，就将这张牌放入你的手牌。"),
            _ => effectiveText
        };

        // A referenced-card payoff acts on the card supplied by its trigger/provider, not on the card which owns
        // the component. Normalize legacy pronouns here so an individually inspected component cannot be mistaken
        // for a self-card operation.
        if (runtimeSpec.Target == "referenced_card"
            || runtimeSpec.Flags.Contains("requires_event_card_payload")
            || runtimeSpec.Flags.Contains("requires_referenced_card_payload"))
        {
            text = text
                .Replace("那张技能牌", "该技能牌", StringComparison.Ordinal)
                .Replace("那张攻击牌", "该攻击牌", StringComparison.Ordinal)
                .Replace("那张非攻击牌", "该非攻击牌", StringComparison.Ordinal)
                .Replace("那张牌", "该牌", StringComparison.Ordinal)
                .Replace("这张牌", "该牌", StringComparison.Ordinal);
        }

        if (operation.Template is "N_SELECT_HAND_CARD" or "N_SELECT_HAND_ATTACK")
            text = text.Replace("选择手牌中的", "选择你手牌中的", StringComparison.Ordinal);

        // Older snapshots used a literal Chinese translation; v111 uses the official localized name for Debris.
        if (operation.DerivativeId == "debris")
            text = text.Replace("残骸", "碎屑", StringComparison.Ordinal);

        if (operation.Template is "N:Create" or "N:CreateCurrentCharacterCardInHand")
        {
            text = text
                .Replace("将此牌的一张复制加入弃牌堆", "将一张此牌的复制品加入你的弃牌堆", StringComparison.Ordinal)
                .Replace("将那张攻击牌的一张复制加入手牌", "将该攻击牌的一张复制品加入你的手牌", StringComparison.Ordinal)
                .Replace("将一张当前角色的升级过的随机牌加入手牌", "将一张当前角色的升级过的随机牌加入你的手牌", StringComparison.Ordinal)
                .Replace("将一张当前角色的随机牌加入手牌", "将一张当前角色的随机牌加入你的手牌", StringComparison.Ordinal)
                // Legacy snapshots can still carry the pre-v0.1.71 wording.
                .Replace("将一张随机战士牌加入手牌", "将一张当前角色的随机牌加入你的手牌", StringComparison.Ordinal);
        }
        if (operation.Template is "M:base" or "M:DamagePerExhaustCard")
        {
            text = Regex.Replace(text,
                @"^本场战斗中每有一张名称含“打击”的牌，这张牌额外造成(\d+)点伤害。?$",
                "你每有一张名字中含有“打击”的牌，伤害+$1。");
            text = Regex.Replace(text,
                @"^消耗牌堆每有一张牌，这张牌额外造成(\d+)点伤害。?$",
                "你的消耗牌堆中每有一张牌，伤害增加$1点。");
            text = Regex.Replace(text,
                @"^该敌人每有一层易伤，这张牌额外造成(\d+)点伤害。?$",
                "该敌人每有一层易伤，伤害增加$1点。");
        }

        if (operation.Template == "N:Move")
        {
            text = text
                .Replace("将弃牌堆中的一张牌放到抽牌堆顶部",
                    "将你弃牌堆中的一张牌放到抽牌堆顶部", StringComparison.Ordinal)
                .Replace("将弃牌堆中的一张随机攻击牌放入手牌",
                    "将你弃牌堆的一张随机攻击牌放入你的手牌", StringComparison.Ordinal);
        }

        return MultiplayerCardOperations.Render(operation, NormalizeCommon(text), chinese: true);
    }

    /// <summary>For legacy callers that do not have an operation template.</summary>
    public static string Chinese(string text) => NormalizeCommon(text);

    public static void ValidateRenderedChinese(string text)
    {
        var violations = new[]
        {
            "若", "你打出的你打出的", "其本回合费用", "随机自动打出", "目标随机敌人",
            "只有当你的抽牌堆中没有牌时。", "在本场战斗中，此卡的基础伤害",
            "抽牌，直到抽到", "永久获得3点最大生命。"
        };
        var violation = violations.FirstOrDefault(text.Contains);
        if (violation is not null)
            throw new InvalidOperationException($"生成卡描述含有不符合v111卡面用语的文本“{violation}”：{text}");
        if (text.Contains("每当你在本回合", StringComparison.Ordinal))
            throw new InvalidOperationException($"每回合触发条件使用了逻辑不通的“每当你在本回合”：{text}");
        if (Regex.IsMatch(text, @"(?<!目标)敌人身上每有一层易伤"))
            throw new InvalidOperationException($"按易伤层数结算的效果没有明确写出目标敌人：{text}");
        if (Regex.IsMatch(text, @"(?m)(?:^|[。！？])费用(?:变为|减少|增加)"))
            throw new InvalidOperationException($"卡牌耗能效果误用了“费用”：{text}");
        if (Regex.IsMatch(text, @"(?m)^每回合(?:开始|结束)时"))
            throw new InvalidOperationException($"回合时点缺少玩家归属：{text}");
    }

    /// <summary>
    /// Applies the v111 card-text convention after numeric localization tokens have been inserted. Resource gains,
    /// losses, and payments use energyIcons(), which keeps the game's existing repeated-icon/large-count folding
    /// behavior. Printed card costs and cost filters keep their numeric value followed by one energy glyph.
    /// </summary>
    public static string NormalizeRenderedChineseEnergyNotation(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var normalized = LegacyEnergyIcon.Replace(text, EnergyIcon)
            .Replace("[E]", EnergyIcon, StringComparison.Ordinal)
            .Replace("费用", "耗能", StringComparison.Ordinal);

        // An amount of Energy is a resource display: 2 Energy is normally two glyphs and the built-in formatter
        // decides when a large amount should collapse. X remains a printed X followed by the resource glyph.
        normalized = EnergyAmount.Replace(normalized, match =>
            EnergyResource(match.Groups["amount"].Value));

        // A card-cost label is always numeric (0[E] card / a copy costing 0[E]), never “0-cost card” or 0[E]-cost.
        normalized = NumericCostWord.Replace(normalized, match =>
            match.Groups["amount"].Value + EnergyIcon);

        // v111 Melancholy uses repeated Energy glyphs for the amount saved. Final cost / cost filters remain
        // numeric (costs 0[E]); only an amount added or subtracted uses the resource formatter.
        normalized = CostAmount.Replace(normalized, match =>
        {
            var prefix = match.Groups["prefix"].Value;
            var amount = match.Groups["amount"].Value;
            return prefix + (prefix.EndsWith("减少", StringComparison.Ordinal)
                || prefix.EndsWith("增加", StringComparison.Ordinal)
                    ? EnergyResource(amount, numericProperty: true) : amount + EnergyIcon);
        });

        // Cost patterns consume any duplicated cost glyphs above. Repeated resource-gain glyphs must stay intact.
        return normalized;
    }

    internal static void ValidateEnergyNotation()
    {
        var source = "获得2点能量。失去6点能量。你每花费4点能量。" +
                     "将一张随机0费牌加入手牌。该牌的耗能变为0。该牌的耗能减少2。" +
                     $"所有0{EnergyIcon}费牌获得保留。";
        var expected = $"获得{{energyPrefix:energyIcons(2)}}。失去{{energyPrefix:energyIcons(6)}}。" +
                       $"你每花费{{energyPrefix:energyIcons(4)}}。将一张随机0{EnergyIcon}牌加入手牌。" +
                       $"该牌的耗能变为0{EnergyIcon}。该牌的耗能减少{{energyPrefix:energyIcons(2)}}。" +
                       $"所有0{EnergyIcon}牌获得保留。";
        var actual = NormalizeRenderedChineseEnergyNotation(source);
        if (actual != expected)
            throw new InvalidOperationException($"费用图标静态文风归一失败：{actual}");

        var dynamicSource = "获得{Energy0:diff()}点能量。该牌的耗能增加{Cost1:diff()}。";
        var dynamicExpected = "获得{Energy0:energyIcons()}。该牌的耗能增加{Cost1.PreviewValue:energyIcons()}。";
        var dynamicActual = NormalizeRenderedChineseEnergyNotation(dynamicSource);
        if (dynamicActual != dynamicExpected)
            throw new InvalidOperationException($"费用图标动态文风归一失败：{dynamicActual}");
        ValidateRenderedChinese(actual);
        ValidateRenderedChinese(dynamicActual);
        if (NormalizeRenderedChineseEnergyNotation("获得[E][E]。") != $"获得{EnergyIcon}{EnergyIcon}。"
            || NormalizeRenderedChineseEnergyNotation($"该牌的耗能减少2{EnergyIcon}[E]。") != "该牌的耗能减少{energyPrefix:energyIcons(2)}。")
            throw new InvalidOperationException("Energy gains and printed cost glyphs must have distinct repetition rules.");
    }

    private static string EnergyResource(string amount, bool numericProperty = false)
    {
        var dynamic = DynamicPrintedValue.Match(amount);
        // Cost-amount slots are ordinary DynamicVars. The native formatter accepts their numeric PreviewValue,
        // but only accepts an entire DynamicVar when it is the specialized EnergyVar subtype.
        if (dynamic.Success) return $"{{{dynamic.Groups["name"].Value}{(numericProperty ? ".PreviewValue" : "")}:energyIcons()}}";
        return amount.StartsWith('X') ? amount + EnergyIcon : $"{{energyPrefix:energyIcons({amount})}}";
    }

    private static string NormalizeCommon(string text)
    {
        var styled = text
            .Replace("你的格挡不会在回合开始时移除", "格挡不再在你的回合开始时消失", StringComparison.Ordinal)
            .Replace("获得等同于目标易伤层数的力量", "目标敌人身上每有一层易伤，就获得1点力量", StringComparison.Ordinal)
            .Replace("每当你在本回合打出第", "每回合中，当你打出第", StringComparison.Ordinal)
            .Replace("当此牌被消耗时", "这张牌被消耗时", StringComparison.Ordinal)
            .Replace("你的技能牌费用变为0", "技能牌的耗能变为0", StringComparison.Ordinal)
            .Replace("给一张手牌添加虚无", "为一张手牌添加虚无", StringComparison.Ordinal)
            .Replace("下一张虚无牌耗能变为0", "你打出的下一张虚无牌耗能变为0", StringComparison.Ordinal)
            .Replace("下一张能力牌耗能变为0", "你打出的下一张能力牌耗能变为0", StringComparison.Ordinal)
            .Replace("若", "如果", StringComparison.Ordinal)
            .Replace("你打出的你打出的", "你打出的", StringComparison.Ordinal);
        styled = Regex.Replace(styled, @"(?<!目标)敌人身上每有一层易伤，就获得",
            "目标敌人身上每有一层易伤，就获得");
        const string turnStart = "每回合开始时";
        const string turnEnd = "每回合结束时";
        if (styled.StartsWith(turnStart, StringComparison.Ordinal))
            styled = "在你的回合开始时，" + styled[turnStart.Length..].TrimStart('，');
        if (styled.StartsWith(turnEnd, StringComparison.Ordinal))
            styled = "在你的回合结束时，" + styled[turnEnd.Length..].TrimStart('，');
        return styled;
    }
}
