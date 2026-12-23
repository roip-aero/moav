using Moav.Provider.Abstractions;

namespace Moav.Provider.Conformance.Tests.Harness;

internal static class CatalogAssertions
{
    public static void Immutable(ProviderCatalog catalog)
    {
        Frozen(catalog.Sources);
        Frozen(catalog.Entities);
        Frozen(catalog.Reports);
        Frozen(catalog.Signals);
        Frozen(catalog.Schemas);
        foreach (var source in catalog.Sources)
        {
            Frozen(source.Capabilities);
        }

        foreach (var signal in catalog.Signals)
        {
            Frozen(signal.CategoryPath);
            Frozen(signal.Tags);
            if (signal.EnumValues is { } values)
            {
                Frozen(values);
            }
        }
    }

    private static void Frozen<T>(IReadOnlyList<T> items)
    {
        if (items is IList<T> list)
        {
            if (list.Count > 0)
            {
                Assert.Throws<NotSupportedException>(() => list[0] = list[0]);
            }

            Assert.Throws<NotSupportedException>(list.Clear);
        }
    }
}
