using System.Collections;
using ChaosCardGenerator;

internal static class ExternalRegistrationRegression
{
    internal static void Run()
    {
        var catalog = CharacterComponentCatalogs.Get(GeneratedCharacter.Ironclad);
        var profile = new ComponentGenerationProfile("regression:profile", GeneratedCharacter.Ironclad, false,
            catalog, catalog, catalog, () => ComponentApi.CreateNativeOccurrencePolicy(catalog),
            ComponentApi.DefaultValuePolicy);
        Reject<InvalidOperationException>(() => ComponentApi.Resolve(
            new ComponentProfileRequest("regression:missing", GeneratedCharacter.Ironclad, false)));
        Check(!ComponentApi.RegistrationsFrozen, "a failed optional lookup does not freeze registrations");
        var badValuation = new ComponentValuationRegistration("regression:value", "", new FixedValue(), -1);
        var package = Package("regression:repairable", profile) with { Valuations = [badValuation] };
        Reject<ArgumentException>(() => ComponentPackageApi.Register(package));
        Check(IsUnregistered(package), "invalid downside pricing leaves no registration");
        Reject<ArgumentException>(() => ComponentPackageApi.Register(package with
        {
            Valuations = [badValuation with { NegativeLinearValuePerUnit = double.NaN }]
        }));
        Check(IsUnregistered(package), "non-finite pricing leaves no registration");

        var corrected = package with
        {
            Valuations = [badValuation with { NegativeLinearValuePerUnit = 200 }]
        };
        ComponentPackageApi.Register(corrected);
        Check(ComponentPackageApi.RegisteredPackages.Contains(corrected.PackageId)
            && ComponentApi.RegisteredProfiles.Contains(corrected.Request)
            && ComponentKeywordApi.IsRegistered(corrected.Keywords!.Single().KeywordId)
            && ComponentValuationApi.RegisteredRoutes.Contains(("regression:value", "")),
            "the corrected package can reuse all the rejected IDs");

        var malformed = Package("regression:empty-request", profile) with
        {
            Request = default,
            KeywordUpgrades = [new("regression:empty-request", [CardTag.Innate], [])]
        };
        Reject<ArgumentException>(() => ComponentPackageApi.Register(malformed));
        Check(IsUnregistered(malformed), "a default profile request leaves no registration");

        const string existingText = "regression:existing_literal";
        ExternalOperationTextRegistry.Register(existingText, "测试", "Existing");
        var conflicts = Package("regression:literal-conflict", profile) with
        {
            LocalizedTexts = [
                new("regression:literal-conflict", "测试", "Test"),
                new(existingText, "测试", "Conflicting translation")
            ]
        };
        Reject<InvalidOperationException>(() => ComponentPackageApi.Register(conflicts));
        Check(IsUnregistered(conflicts)
            && ExternalOperationTextRegistry.TryGet(existingText, "测试", out var translation)
            && translation.StartsWith("Existing", StringComparison.Ordinal),
            "a conflicting literal leaves all package translations and metadata untouched");

        const string upgradeRoute = "regression:owned_upgrade";
        var addedTags = new List<CardTag> { CardTag.Innate };
        var addedKeywords = new List<string> { corrected.Keywords!.Single().KeywordId };
        ExternalOperationUpgradeRegistry.Register(corrected.Request.ProfileId, upgradeRoute, addedTags, []);
        ExternalCustomKeywordUpgradeRegistry.Register(corrected.Request.ProfileId, upgradeRoute, addedKeywords, []);
        addedTags.Clear();
        addedKeywords.Clear();
        Check(ExternalOperationUpgradeRegistry.TryGet(corrected.Request.ProfileId, upgradeRoute, out var tagsSnapshot)
            && tagsSnapshot.Added.SequenceEqual([CardTag.Innate])
            && ExternalCustomKeywordUpgradeRegistry.TryGet(corrected.Request.ProfileId, upgradeRoute, out var customSnapshot)
            && customSnapshot.Added.SequenceEqual([corrected.Keywords!.Single().KeywordId]),
            "registered upgrade routes do not retain caller-owned lists");

        using var tags = new BlockingTags();
        var racing = Package("regression:freeze-race", profile) with
        {
            KeywordUpgrades = [new("regression:freeze-race", tags, [])]
        };
        ExternalOperationUpgradeRegistry.Register(racing.Request.ProfileId, "regression:freeze-race", [], []);
        var registration = Task.Run(() => Reject<InvalidOperationException>(() => ComponentPackageApi.Register(racing)));
        try
        {
            Check(tags.Reading.Wait(TimeSpan.FromSeconds(10)), "registration reached the caller-owned upgrade collection");
            Check(ReferenceEquals(ComponentApi.Resolve(corrected.Request), profile), "profile resolution freezes registration");
        }
        finally
        {
            tags.Release.Set();
            registration.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
        Check(IsUnregistered(racing), "a registration that loses the freeze race leaves no package metadata");
    }

    private static ComponentPackageRegistration Package(string id, ComponentGenerationProfile profile) => new(
        id, new ComponentProfileRequest(id, GeneratedCharacter.Ironclad, false), profile,
        Keywords: [new ComponentKeywordDefinition(id + "_keyword")],
        LocalizedTexts: [new ComponentLocalizedText(id, "测试", "Test")],
        IncludeInUltimateChaos: false);

    private static bool IsUnregistered(ComponentPackageRegistration package) =>
        !ComponentPackageApi.RegisteredPackages.Contains(package.PackageId)
        && !ComponentApi.RegisteredProfiles.Contains(package.Request)
        && !ComponentKeywordApi.IsRegistered(package.Keywords!.Single().KeywordId)
        && !ExternalOperationTextRegistry.TryGet(package.PackageId, "测试", out _);

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private static void Reject<T>(Action register) where T : Exception
    {
        try { register(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class FixedValue : IComponentValuation
    {
        public int Estimate(ComponentValuationContext context) => 200;
    }

    private sealed class BlockingTags : IReadOnlyList<CardTag>, IDisposable
    {
        public readonly ManualResetEventSlim Reading = new();
        public readonly ManualResetEventSlim Release = new();
        public int Count => 1;
        public CardTag this[int index] => index == 0 ? CardTag.Innate : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<CardTag> GetEnumerator()
        {
            Reading.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Upgrade fixture remained blocked.");
            yield return CardTag.Innate;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Dispose()
        {
            Reading.Dispose();
            Release.Dispose();
        }
    }
}
