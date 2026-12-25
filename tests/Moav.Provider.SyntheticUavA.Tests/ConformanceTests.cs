using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Catalog;
using Moav.Provider.Testing;
using CorvusSchema = Corvus.Json.Validator.JsonSchema;

namespace Moav.Provider.SyntheticUavA.Tests;

public sealed class ConformanceTests
{
    [Theory]
    [InlineData(SyntheticUavADataset.Fixture, 2)]
    [InlineData(SyntheticUavADataset.Simulation, 1)]
    public async Task Both_datasets_conform(SyntheticUavADataset dataset, int reportsPerTick)
    {
        var options = new ProviderConformanceOptions { SchemaValidator = Validate };

        var result = await ProviderConformance.CheckAsync(() => Create(dataset, reportsPerTick), options, Harness.Token);

        result.EnsurePassed();
    }

    private static string? Validate(SchemaDescriptor schema, JsonElement data) =>
        CorvusSchema.FromText(schema.Schema.GetRawText(), $"urn:test:{schema.SchemaId}:{schema.Version}")
            .Validate(data).IsValid ? null : "The payload does not satisfy its schema.";

    private static ProviderUnderTest Create(SyntheticUavADataset dataset, int reportsPerTick)
    {
        var clock = new FakeTimeProvider(Harness.Epoch);
        var provider = new SyntheticUavAProvider(new SyntheticUavAOptions { Dataset = dataset, Seed = 7 }, clock);
        return new(provider, provider, provider, provider)
        {
            Advance = _ =>
            {
                clock.Advance(provider.Period);
                return Task.CompletedTask;
            },
            ReportsPerTick = reportsPerTick,
        };
    }
}
