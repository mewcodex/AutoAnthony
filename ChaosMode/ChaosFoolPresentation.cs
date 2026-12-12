using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using CardTag = MegaCrit.Sts2.Core.Entities.Cards.CardTag;

namespace AutoAnthony;

public abstract partial class ChaosCardModel
{
    private IEnumerable<IHoverTip> FoolHoverTips()
    {
        var templates = Generated.Operations.Select(operation => operation.Template).ToHashSet(StringComparer.Ordinal);
        if (templates.Contains("F:Aim") || templates.Contains("F:AimMultiplier") || templates.Contains("F:IncreaseAimRun"))
            yield return HoverTipFactory.FromPower<AimPower>();
        if (templates.Contains("F:Stretch") || templates.Contains("F:RefundStretch") || templates.Contains("F:StretchFromDamage"))
            yield return HoverTipFactory.FromPower<StretchPower>();
        if (templates.Contains("F:IfImpaled") || templates.Contains("F:IfOwnImpaled") || templates.Contains("F:Dislodge")
            || templates.Contains("F:DislodgeAll")
            || templates.Contains("F:DoubleAgainstImpaled") || templates.Contains("F:Serrated"))
            yield return HoverTipFactory.FromPower<ImpaledPower>();
        if (templates.Contains("F:ShootArrow") || templates.Contains("F:IfArrow") || templates.Contains("F:ArrowSlots")
            || templates.Contains("F:OnArrowImpaled") || templates.Contains("F:OnFirstArrowDislodged")
            || templates.Contains("F:OnArrowDislodged") || templates.Contains("F:NextShotKills")
            || templates.Contains("F:WhenThisDislodgesArrow") || templates.Contains("F:Quietus")) yield return ArrowHoverTip;
        var melodies = Tags.Aggregate(0, (mask, tag) => mask | ChaosFoolMelodies.Bit(tag));
        if (templates.Overlaps(["F:ForEachMelody", "F:OnMelodyGained", "F:OnAllMelodies", "F:CostPerMelody", "F:ExtraHitsPerMelody"]))
            melodies = 7;
        else
            foreach (var operation in Generated.Operations.Where(operation => operation.Template.StartsWith("F:", StringComparison.Ordinal)))
                melodies |= operation.Template switch
                {
                    "F:OnWahGained" => 1, "F:OnChoGained" => 2, "F:OnKiGained" => 4,
                    _ => FoolMelodySubset.Mask(operation)
                };
        if ((melodies & 1) != 0) yield return HoverTipFactory.Static(StaticHoverTip.WahMelody);
        if ((melodies & 2) != 0) yield return HoverTipFactory.Static(StaticHoverTip.ChoMelody);
        if ((melodies & 4) != 0) yield return HoverTipFactory.Static(StaticHoverTip.KiMelody);
        if (templates.Contains("F:RandomTarot")) yield return HoverTipFactory.Static(StaticHoverTip.Tarot);
        if (templates.Contains("F:TransformThisToSadness")
            || templates.Contains("F:ExhaustSadness") || templates.Contains("F:OnSadnessGenerated")
            || templates.Contains("F:TransformSadnessToCopy"))
            yield return HoverTipFactory.FromCard<Sadness>();
        if (templates.Contains("F:CreateTheShot") || templates.Contains("F:TransformHandToTheShot"))
            yield return HoverTipFactory.FromCard<TheShot>(FoolReferenceIsUpgraded("F:CreateTheShot", "F:TransformHandToTheShot"));
    }

    private bool FoolReferenceIsUpgraded(params string[] templates) => IsUpgraded && Generated.Upgrade?.Effects.Any(effect =>
        effect.Kind is CardUpgradeKind.UpgradeDerivative or CardUpgradeKind.UpgradeReferencedCards
        && effect.OperationIndex is { } index && (uint)index < (uint)Generated.Operations.Count
        && templates.Contains(Generated.Operations[index].Template)) == true;
}
