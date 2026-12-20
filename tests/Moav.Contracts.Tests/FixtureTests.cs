using System.Text.Json;
using Corvus.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;
using CorvusSchema = Corvus.Json.Validator.JsonSchema;

namespace Moav.Contracts.Tests;

/// <summary>Proves the shared fixture is self-consistent so that every language suite can rely on it.</summary>
public class FixtureTests
{
    private static ProviderCatalog Catalog() =>
        JsonSerializer.Deserialize<ProviderCatalog>(Fixture.Read("catalog.json"), MoavJson.Options)
        ?? throw new InvalidOperationException("catalog.json is empty");

    private static CorvusSchema Schema()
    {
        var schema = Assert.Single(Catalog().Schemas);
        return CorvusSchema.FromText(schema.Schema.GetRawText(), "urn:moav:schema:demo.uav-a:a.overview:1");
    }

    [Fact]
    public void Catalog_declares_two_entities_and_two_numeric_one_boolean_one_enum_signal()
    {
        var catalog = Catalog();
        Assert.Equal(["unit-a", "unit-a2"], catalog.Entities.Select(e => e.Id));
        var types = catalog.Signals.Select(s => s.ValueType).ToList();
        Assert.Equal(2, types.Count(t => t is LogicalValueType.Int32 or LogicalValueType.Float64));
        Assert.Equal(1, types.Count(t => t == LogicalValueType.Boolean));
        Assert.Equal(1, types.Count(t => t == LogicalValueType.Enum));
    }

    [Fact]
    public void Catalog_identities_are_valid_and_unique()
    {
        var catalog = Catalog();
        Assert.All(catalog.Sources, s => Assert.True(ResourceId.IsValidNamespaced(s.ProviderId)));
        Assert.All(catalog.Entities, e => Assert.True(ResourceId.IsValidLocal(e.Id)));
        var ids = catalog.Reports.Select(r => r.Id).Concat(catalog.Signals.Select(s => s.Id)).ToList();
        Assert.All(ids, id => Assert.True(ResourceId.IsValidNamespaced(id), id));
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Every_signal_has_exactly_one_existing_owning_report_and_a_json_pointer()
    {
        var catalog = Catalog();
        var reports = catalog.Reports.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        Assert.All(catalog.Signals, s =>
        {
            Assert.Contains(s.ReportId, reports);
            Assert.StartsWith("/", s.ValuePath, StringComparison.Ordinal);
        });
        Assert.All(catalog.Reports, r => Assert.Contains(catalog.Schemas, x => x.SchemaId == r.SchemaId && x.Version == r.SchemaVersion));
    }

    [Fact]
    public void Undeclared_fields_are_not_signals()
    {
        Assert.DoesNotContain(Catalog().Signals, s => s.ValuePath == "/readings/y");
    }

    public static TheoryData<string> ValidReports() => new(Fixture.ReportNames("valid-"));

    public static TheoryData<string> InvalidReports() => new(Fixture.ReportNames("invalid-"));

    [Theory]
    [MemberData(nameof(ValidReports))]
    public void Valid_reports_conform_to_the_schema(string name)
    {
        var report = ReadReport(name);
        Assert.True(Schema().Validate(report.Data, ValidationLevel.Detailed).IsValid, name);
    }

    [Theory]
    [MemberData(nameof(InvalidReports))]
    public void Invalid_reports_violate_the_schema(string name)
    {
        var report = ReadReport(name);
        Assert.False(Schema().Validate(report.Data, ValidationLevel.Flag).IsValid, name);
    }

    [Fact]
    public void Expected_extractions_cover_every_report_and_resolve_through_declared_paths()
    {
        var catalog = Catalog();
        using var expected = Fixture.Parse("expected/extractions.json");
        var valid = expected.RootElement.GetProperty("valid");
        Assert.Equal(Fixture.ReportNames("valid-"), valid.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Fixture.ReportNames("invalid-"), expected.RootElement.GetProperty("invalid").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal));

        foreach (var file in valid.EnumerateObject())
        {
            var report = ReadReport(file.Name);
            Assert.Equal(catalog.Signals.Count, file.Value.GetArrayLength());
            foreach (var item in file.Value.EnumerateArray())
            {
                var signal = catalog.Signals.Single(s => s.Id == item.GetProperty("signalId").GetString());
                var resolved = Resolve(report.Data, signal.ValuePath);
                switch (item.GetProperty("availability").GetString())
                {
                    case "present":
                        Assert.True(resolved.HasValue);
                        Assert.True(JsonElement.DeepEquals(item.GetProperty("value"), resolved.Value), $"{file.Name} {signal.Id}");
                        break;
                    case "null":
                        Assert.Equal(JsonValueKind.Null, item.GetProperty("value").ValueKind);
                        Assert.Equal(JsonValueKind.Null, resolved?.ValueKind);
                        break;
                    default:
                        Assert.Null(resolved);
                        break;
                }
            }
        }
    }

    [Fact]
    public void Expected_streams_are_two_entities_times_four_signals()
    {
        using var expected = Fixture.Parse("expected/extractions.json");
        var streams = expected.RootElement.GetProperty("streams").Deserialize<List<StreamKey>>(MoavJson.Options)!;
        Assert.Equal(8, streams.Distinct().Count());
        Assert.All(streams, s => Assert.True(s.IsValid));
    }

    [Fact]
    public void Incoming_reports_carry_no_gateway_stamped_fields()
    {
        foreach (var name in Fixture.ReportNames(string.Empty))
        {
            using var doc = Fixture.Parse($"reports/{name}.json");
            foreach (var forbidden in new[] { "receivedTimestamp", "observationRef", "ingestionSequence", "gatewaySessionId" })
            {
                Assert.False(doc.RootElement.TryGetProperty(forbidden, out _), $"{name} contains {forbidden}");
            }
        }
    }

    [Fact]
    public void Report_without_source_time_deserializes_with_null_source_time()
    {
        Assert.Null(ReadReport("valid-unit-a-no-source-time").SourceTimestamp);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 10, 0, 0, 100, TimeSpan.Zero), ReadReport("valid-unit-a-1").SourceTimestamp);
    }

    private static IncomingReport ReadReport(string name) =>
        JsonSerializer.Deserialize<IncomingReport>(Fixture.Read($"reports/{name}.json"), MoavJson.Options)
        ?? throw new InvalidOperationException(name);

    /// <summary>Minimal RFC 6901 resolver for test assertions (no escapes are used in the fixture).</summary>
    private static JsonElement? Resolve(JsonElement root, string pointer)
    {
        var current = root;
        foreach (var token in pointer.Split('/').Skip(1))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(token, out current))
            {
                return null;
            }
        }

        return current;
    }
}
