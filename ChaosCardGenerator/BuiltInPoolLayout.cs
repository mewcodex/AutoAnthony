namespace ChaosCardGenerator;

internal static class BuiltInPoolLayout
{
    internal const int BasicCount = 10;
    internal const int SilentBasicCount = 12;
    internal const int CommonCount = 20;
    internal const int UncommonCount = 35;
    internal const int RareCount = 25;
    internal const int FoolRareCount = 24;
    internal const int AncientCount = 2;
    internal const int ColorlessUncommonCount = 31;
    internal const int ColorlessRareCount = 22;

    internal static int BasicCountFor(GeneratedCharacter character) => character switch
    {
        GeneratedCharacter.Silent => SilentBasicCount,
        GeneratedCharacter.Colorless => 0,
        _ => BasicCount
    };

    internal static GeneratedRarity[] Rarities(GeneratedCharacter character) => character == GeneratedCharacter.Colorless
        ? Enumerable.Repeat(GeneratedRarity.Uncommon, ColorlessUncommonCount)
            .Concat(Enumerable.Repeat(GeneratedRarity.Rare, ColorlessRareCount)).ToArray()
        : Enumerable.Repeat(GeneratedRarity.Basic, BasicCountFor(character))
            .Concat(Enumerable.Repeat(GeneratedRarity.Common, CommonCount))
            .Concat(Enumerable.Repeat(GeneratedRarity.Uncommon, UncommonCount))
            .Concat(Enumerable.Repeat(GeneratedRarity.Rare, character == GeneratedCharacter.Fool ? FoolRareCount : RareCount))
            .Concat(Enumerable.Repeat(GeneratedRarity.Ancient, AncientCount)).ToArray();
}
