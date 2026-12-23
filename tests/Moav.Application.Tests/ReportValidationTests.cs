using System.Text.Json;
using Moav.Application.Ingestion;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

/// <summary>Logical value types and declared timestamps are enforced before the duplicate window.</summary>
public class ReportValidationTests
{
    private static readonly StreamKey Probe = new(TestFixture.ProviderId, "unit-a", "a.v-f64");

    public static TheoryData<string, string?> Payloads() => new()
    {
        { """{"i32":2147483647,"u32":4294967295,"i64":"-9223372036854775808","u64":"18446744073709551615"}""", null },
        { """{"i32":-2147483648,"u32":0,"i64":"9223372036854775807","u64":"0"}""", null },
        { """{"i32":null,"f64":null,"e":null,"i64":null,"d":null}""", null },
        { """{"e":"b","b":false,"s":"text","f64":-1.5e3}""", null },
        { """{"d":"12345678901234567890.123456789012345"}""", null },
        { """{"d":"-0.5"}""", null },
        { """{"i32":2147483648}""", IngestionCodes.InvalidValue },
        { """{"i32":1.5}""", IngestionCodes.InvalidValue },
        { """{"i32":1.00000000000000000000000000001}""", IngestionCodes.InvalidValue },
        { """{"i32":3.0}""", IngestionCodes.InvalidValue },
        { """{"i32":1e2}""", IngestionCodes.InvalidValue },
        { """{"i32":"1"}""", IngestionCodes.InvalidValue },
        { """{"u32":-1}""", IngestionCodes.InvalidValue },
        { """{"u32":4294967296}""", IngestionCodes.InvalidValue },
        { """{"i64":5}""", IngestionCodes.InvalidValue },
        { """{"i64":"-9223372036854775809"}""", IngestionCodes.InvalidValue },
        { """{"i64":"+5"}""", IngestionCodes.InvalidValue },
        { """{"i64":"05"}""", IngestionCodes.InvalidValue },
        { """{"i64":" 5"}""", IngestionCodes.InvalidValue },
        { """{"i64":"1.0"}""", IngestionCodes.InvalidValue },
        { """{"u64":18446744073709551615}""", IngestionCodes.InvalidValue },
        { """{"u64":"18446744073709551616"}""", IngestionCodes.InvalidValue },
        { """{"u64":"-1"}""", IngestionCodes.InvalidValue },
        { """{"d":1.5}""", IngestionCodes.InvalidValue },
        { """{"d":"1e5"}""", IngestionCodes.InvalidValue },
        { """{"d":"1."}""", IngestionCodes.InvalidValue },
        { """{"d":"1,5"}""", IngestionCodes.InvalidValue },
        { """{"f64":"1"}""", IngestionCodes.InvalidValue },
        { """{"f64":1e400}""", IngestionCodes.InvalidValue },
        { """{"b":1}""", IngestionCodes.InvalidValue },
        { """{"s":1}""", IngestionCodes.InvalidValue },
        { """{"e":"z"}""", IngestionCodes.InvalidValue },
        { """{"e":1}""", IngestionCodes.InvalidValue },
        { """{"f64":1,"t":"2026-01-01T10:00:00Z"}""", null },
        { """{"f64":1,"t":null}""", null },
        { """{"f64":1,"t":"2026-01-01 10:00:00"}""", IngestionCodes.InvalidTimestamp },
        { """{"f64":1,"t":"2026-01-01T10:00:00"}""", IngestionCodes.InvalidTimestamp },
        { """{"f64":1,"t":1767261600}""", IngestionCodes.InvalidTimestamp },
    };

    [Theory]
    [InlineData("a.v-u64", "18446744073709551615")]
    [InlineData("a.v-i64", "-9223372036854775808")]
    [InlineData("a.v-d", "12345678901234567890.123456789012345")]
    public void Precision_sensitive_values_pass_through_as_exact_decimal_strings(string signalId, string text)
    {
        var f = new TestFixture(catalog: PermissiveCatalog());
        var name = signalId["a.v-".Length..];
        var result = f.Processor.Process(Report($$"""{"{{name}}":"{{text}}"}""", "o1"));

        var signal = result.Signals.Single(s => s.SignalId == signalId);
        Assert.Equal(JsonValueKind.String, signal.Value!.Value.ValueKind);
        Assert.Equal(text, signal.Value.Value.GetString());
        var wire = JsonSerializer.SerializeToElement(signal, Contracts.Serialization.MoavJson.Options);
        Assert.Equal(text, wire.GetProperty("value").GetString());
    }

    [Fact]
    public void Rejected_integer_forms_are_rejected_atomically()
    {
        var f = new TestFixture(catalog: PermissiveCatalog());
        f.Processor.Process(Report("""{"i32":7,"f64":1}""", "o1"));
        var result = f.Processor.Process(Report("""{"i32":1.00000000000000000000000000001,"f64":2}""", "o2"));

        Assert.False(result.Accepted);
        Assert.Equal(1, f.Live.CommittedSequence);
        Assert.Equal(1, f.Live.Query([Probe]).Single().Latest!.Value!.Value.GetDouble());
    }

    [Theory]
    [MemberData(nameof(Payloads))]
    public void Values_must_match_their_logical_types(string payload, string? expectedCode)
    {
        var f = new TestFixture(catalog: PermissiveCatalog());
        var result = f.Processor.Process(Report(payload, "o1"));
        Assert.Equal(expectedCode, result.RejectionCode);
        Assert.Equal(expectedCode is null, result.Accepted);
        if (expectedCode is not null)
        {
            Assert.Equal(0, f.Live.CommittedSequence);
            Assert.Equal(expectedCode, Assert.Single(f.Diagnostics.Recent()).Code);
        }
    }

    [Fact]
    public void Declared_signal_timestamp_becomes_the_source_time()
    {
        var f = new TestFixture(catalog: PermissiveCatalog());
        var result = f.Processor.Process(Report("""{"f64":2.5,"t":"2026-01-01T09:00:00Z"}""", "o1"));
        var signal = result.Signals.Single(s => s.SignalId == "a.v-f64");
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero), signal.SourceTimestamp);
        Assert.Equal(signal.SourceTimestamp, signal.EffectiveTimestamp);
    }

    [Theory]
    [InlineData("""{"i32":1.5}""")]
    [InlineData("""{"f64":1,"t":"yesterday"}""")]
    public void Rejected_report_does_not_poison_duplicate_detection(string invalid)
    {
        var f = new TestFixture(catalog: PermissiveCatalog());
        Assert.False(f.Processor.Process(Report(invalid, "o1")).Accepted);

        var valid = f.Processor.Process(Report("""{"f64":4}""", "o1"));

        Assert.True(valid.Accepted);
        Assert.False(valid.Report!.Flags.HasFlag(ObservationFlags.Duplicate));
        Assert.Equal(0, f.Processor.Counters.Duplicates);
        Assert.Equal(0, f.Processor.Counters.IdentityConflicts);
        Assert.Equal(4, f.Live.Query([Probe]).Single().Latest!.Value!.Value.GetDouble());

        // The accepted occurrence is now remembered: a true repeat is a duplicate.
        Assert.True(f.Processor.Process(Report("""{"f64":4}""", "o1")).Report!.Flags.HasFlag(ObservationFlags.Duplicate));
    }

    /// <summary>One signal per logical kind on an untyped schema, so only value validation can reject.</summary>
    public static TheoryData<string, string, double?, double?, bool> RangeCases() => new()
    {
        // Beyond IEEE 754's exact integer range: 2^53 + 1 must not round onto the bound 2^53.
        { "u64", "\"9007199254740993\"", null, 9007199254740992d, true },
        { "u64", "\"9007199254740992\"", null, 9007199254740992d, false },
        { "i64", "\"9007199254740993\"", null, 9007199254740992d, true },
        { "f64", "9007199254740993", null, 9007199254740992d, true },
        { "f64", "9007199254740992", null, 9007199254740992d, false },
        { "f64", "9007199254740992.0000001", null, 9007199254740992d, true },
        { "i32", "-2147483648", -2147483648d, null, false },
        { "i32", "-2147483648", -2147483647d, null, true },
        { "u64", "\"18446744073709551615\"", null, 18446744073709551615d, false },  // the bound is exactly 2^64
        { "u64", "\"18446744073709551615\"", null, 18446744073709549568d, true },  // largest double below 2^64
        { "i64", "\"-9223372036854775808\"", -9223372036854775808d, null, false },
        { "i64", "\"-9223372036854775807\"", -9223372036854775808d, null, false },
        { "i64", "\"-9223372036854775808\"", -9223372036854774784d, null, true },
        { "d", "\"0.1\"", null, 0.1, false },  // 0.1 is below the double nearest to it
        { "d", "\"0.1000000000000000055511151231257828\"", null, 0.1, true },
        { "d", "\"0.1000000000000000055511151231257827\"", null, 0.1, false },
        { "d", "\"123456789012345678901234567890.5\"", 123456789012345678901234567890.5, null, false },
        { "f64", "1e-400", 0d, null, false },
        { "f64", "-1e-400", 0d, null, true },
    };

    [Theory]
    [MemberData(nameof(RangeCases))]
    public void Expected_range_is_compared_exactly(string name, string json, double? min, double? max, bool outside)
    {
        var catalog = PermissiveCatalog();
        catalog = catalog with
        {
            Signals = [.. catalog.Signals.Select(s => s.Id == "a.v-" + name ? s with { ExpectedRange = new ExpectedRange(min, max) } : s)],
        };
        var f = new TestFixture(catalog: catalog);

        var result = f.Processor.Process(Report("{\"" + name + "\":" + json + "}", "o1"));

        Assert.True(result.Accepted, result.RejectionCode);
        var signal = result.Signals.Single(s => s.SignalId == "a.v-" + name);
        Assert.Equal(outside, signal.Flags.HasFlag(ObservationFlags.OutsideExpectedRange));
    }

    [Fact]
    public void Arbitrarily_deep_payload_is_rejected_atomically_without_exhausting_the_stack()
    {
        var f = new TestFixture(catalog: PermissiveCatalog());
        Assert.True(f.Processor.Process(Report("""{"f64":1}""", "o1")).Accepted);
        const int levels = 100_000;
        var text = "{\"f64\":2,\"deep\":" + new string('[', levels) + new string(']', levels) + "}";
        using var deep = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = levels + 10 });
        var report = new IncomingReport(TestFixture.ProviderId, "unit-a", "a.overview", 1, deep.RootElement, TestFixture.Start, "run-1", "o2");

        var rejected = f.Processor.Process(report);

        Assert.False(rejected.Accepted);
        Assert.Equal(IngestionCodes.PayloadTooLarge, rejected.RejectionCode);
        Assert.Equal(IngestionCodes.PayloadTooLarge, Assert.Single(f.Diagnostics.Recent()).Code);
        Assert.Equal(1, f.Live.CommittedSequence);
        Assert.Equal(1, f.Live.Query([new StreamKey(TestFixture.ProviderId, "unit-a", "a.v-f64")]).Single().Latest!.Value!.Value.GetDouble());

        var next = f.Processor.Process(Report("""{"f64":3}""", "o3"));
        Assert.True(next.Accepted);
        Assert.Equal(3, f.Live.Query([new StreamKey(TestFixture.ProviderId, "unit-a", "a.v-f64")]).Single().Latest!.Value!.Value.GetDouble());
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(33, false)]
    public void Depth_limit_counts_container_levels(int levels, bool accepted)
    {
        // The root object is level 1: 31 nested arrays below it reach the default limit of 32 exactly; one more exceeds it.
        var f = new TestFixture(catalog: PermissiveCatalog());
        var text = "{\"f64\":1,\"deep\":" + new string('[', levels - 1) + new string(']', levels - 1) + "}";
        Assert.Equal(accepted, f.Processor.Process(Report(text, "o1")).Accepted);
    }

    internal static ProviderCatalog PermissiveCatalog()
    {
        var c = TestFixture.LoadCatalog();
        var template = c.Signals[0] with { ExpectedRange = null, EnumValues = null, TimestampPath = null };
        SignalDescriptor Signal(string name, LogicalValueType type) => template with { Id = "a.v-" + name, ValuePath = "/" + name, ValueType = type };
        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        return c with
        {
            Signals =
            [
                Signal("i32", LogicalValueType.Int32),
                Signal("u32", LogicalValueType.UInt32),
                Signal("i64", LogicalValueType.Int64),
                Signal("u64", LogicalValueType.UInt64),
                Signal("d", LogicalValueType.Decimal),
                Signal("f64", LogicalValueType.Float64) with { TimestampPath = "/t" },
                Signal("b", LogicalValueType.Boolean),
                Signal("s", LogicalValueType.String),
                Signal("e", LogicalValueType.Enum) with { EnumValues = ["a", "b"] },
            ],
            Schemas = [c.Schemas[0] with { Schema = schema.RootElement }],
        };
    }

    private static IncomingReport Report(string payload, string observationId)
    {
        using var doc = JsonDocument.Parse(payload);
        return new IncomingReport(TestFixture.ProviderId, "unit-a", "a.overview", 1, doc.RootElement, TestFixture.Start, "run-1", observationId);
    }
}
