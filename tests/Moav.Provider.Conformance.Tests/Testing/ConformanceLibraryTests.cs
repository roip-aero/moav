using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Testing;

namespace Moav.Provider.Conformance.Tests.Testing;

public sealed class ConformanceLibraryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ProviderConformanceOptions Quick => new() { Timeout = TimeSpan.FromMilliseconds(500) };

    public enum Defect
    {
        DanglingSignal,
        DuplicateResource,
        UnknownReport,
        WrongSchemaVersion,
        UnexpectedEntity,
        UnknownEntity,
        WrongValueType,
        SynchronousFlood,
        IgnoresCancellation,
        StopLeavesReaderPending,
        StartFails,
        NoHealthNotifications,
    }

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("Station")]
    [InlineData("SyntheticUavA")]
    public async Task Conformant_provider_passes_every_check(string kind)
    {
        var options = new ProviderConformanceOptions { SchemaValidator = SchemaValidators.For(Sources.Create(kind)) };

        var result = await ProviderConformance.CheckAsync(() => Sources.Create(kind), options, Token);

        Assert.Empty(result.Diagnostics);
        Assert.True(result.Passed);
        result.EnsurePassed();
    }

    [Theory]
    [InlineData(Defect.DanglingSignal, "catalog.signal.report.missing")]
    [InlineData(Defect.DuplicateResource, "catalog.resource.duplicate")]
    [InlineData(Defect.UnknownReport, "report.definition.unknown")]
    [InlineData(Defect.WrongSchemaVersion, "report.schemaVersion.mismatch")]
    [InlineData(Defect.UnexpectedEntity, "report.entity.unexpected")]
    [InlineData(Defect.UnknownEntity, "report.entity.unknown")]
    [InlineData(Defect.WrongValueType, "report.value.type")]
    [InlineData(Defect.IgnoresCancellation, "cancellation.read.ignored")]
    [InlineData(Defect.StopLeavesReaderPending, "lifecycle.stop.readPending")]
    [InlineData(Defect.StartFails, "lifecycle.start.failed")]
    [InlineData(Defect.NoHealthNotifications, "lifecycle.health.notification")]
    public async Task Invalid_provider_produces_deterministic_diagnostics(Defect defect, string code)
    {
        var first = await ProviderConformance.CheckAsync(() => Broken(defect), Quick, Token);
        var second = await ProviderConformance.CheckAsync(() => Broken(defect), Quick, Token);

        Assert.False(first.Passed);
        Assert.Contains(first.Diagnostics, d => d.Code == code);
        Assert.Equal(first.Diagnostics, second.Diagnostics);
        var thrown = Assert.Throws<ConformanceException>(first.EnsurePassed);
        Assert.Contains(code, thrown.Message, StringComparison.Ordinal);
        Assert.Equal(first.Diagnostics, thrown.Diagnostics);
    }

    [Fact]
    public async Task Synchronous_reports_after_stop_cannot_starve_the_drain_deadline()
    {
        var clock = new FakeTimeProvider();
        var options = Quick with { DrainTimeProvider = clock };
        var result = await ProviderConformance.CheckShutdownAsync(Broken(Defect.SynchronousFlood, clock), options, Token);
        Assert.Contains(result.Diagnostics, d => d.Code == "lifecycle.stop.readPending");
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_a_provider_defect()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProviderConformance.CheckAsync(() => Sources.Create("A"), cancellationToken: cancelled.Token));
    }

    [Fact]
    public async Task Schema_validator_findings_are_reported()
    {
        var options = new ProviderConformanceOptions { SchemaValidator = (_, _) => "synthetic schema problem" };

        var result = await ProviderConformance.CheckAsync(() => Sources.Create("A"), options, Token);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("report.schema.invalid", diagnostic.Code);
        Assert.Contains("synthetic schema problem", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(LogicalValueType.Int32, "3", true)]
    [InlineData(LogicalValueType.Int32, "3.0", false)]
    [InlineData(LogicalValueType.UInt32, "-1", false)]
    [InlineData(LogicalValueType.Int64, "\"-9223372036854775808\"", true)]
    [InlineData(LogicalValueType.Int64, "5", false)]
    [InlineData(LogicalValueType.UInt64, "\"18446744073709551616\"", false)]
    [InlineData(LogicalValueType.Decimal, "\"-0.50\"", true)]
    [InlineData(LogicalValueType.Decimal, "\"1e2\"", false)]
    [InlineData(LogicalValueType.Float32, "1e39", false)]
    [InlineData(LogicalValueType.Float64, "1e39", true)]
    [InlineData(LogicalValueType.Boolean, "0", false)]
    [InlineData(LogicalValueType.Timestamp, "\"2026-01-01T10:00:00.1000000Z\"", true)]
    [InlineData(LogicalValueType.Timestamp, "\"yesterday\"", false)]
    [InlineData(LogicalValueType.Enum, "\"other\"", false)]
    [InlineData(LogicalValueType.Array, "{}", false)]
    [InlineData(LogicalValueType.Object, "{}", true)]
    [InlineData(LogicalValueType.String, "null", true)]
    public async Task Report_values_follow_the_logical_wire_types(LogicalValueType type, string json, bool valid)
    {
        await using var run = Sources.Create("A");
        var catalog = await run.Metadata.LoadCatalogAsync(Token);
        var signal = catalog.Signals[0] with { ValueType = type, ValuePath = "/a~1b", EnumValues = ["idle"] };
        var report = catalog.Reports[0];
        using var data = JsonDocument.Parse($"{{\"a/b\":{json}}}");

        var diagnostics = ReportConformance.Check(
            catalog with { Signals = [signal] },
            new IncomingReport(report.ProviderId, catalog.Entities[0].Id, report.Id, report.SchemaVersion, data.RootElement));

        Assert.Equal(valid ? [] : ["report.value.type"], diagnostics.Diagnostics.Select(d => d.Code));
    }

    private static ProviderUnderTest Broken(Defect defect, FakeTimeProvider? clock = null)
    {
        var inner = Sources.Create("A");
        var broken = new BrokenProvider(inner, defect, clock);
        return new(broken, broken, broken, broken) { Advance = inner.Advance, ReportsPerTick = inner.ReportsPerTick };
    }

    private sealed class BrokenProvider(ProviderUnderTest inner, Defect defect, FakeTimeProvider? clock) :
        IMetadataProvider, IReportSource, IProviderLifecycle, IProviderHealth
    {
        public ProviderHealthSnapshot Current => inner.Health.Current;

        public event EventHandler<ProviderHealthSnapshot>? HealthChanged
        {
            add
            {
                if (defect != Defect.NoHealthNotifications)
                {
                    inner.Health.HealthChanged += value;
                }
            }
            remove => inner.Health.HealthChanged -= value;
        }

        public async ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
        {
            var catalog = await inner.Metadata.LoadCatalogAsync(cancellationToken);
            return defect switch
            {
                Defect.UnexpectedEntity => catalog with
                {
                    Reports = [.. catalog.Reports.Select(report => report with { EntityScoped = false })],
                },
                Defect.DanglingSignal => catalog with { Signals = [catalog.Signals[0] with { ReportId = "a.missing" }] },
                Defect.DuplicateResource => catalog with { Signals = [catalog.Signals[0], catalog.Signals[0]] },
                _ => catalog,
            };
        }

        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var token = defect == Defect.IgnoresCancellation ? CancellationToken.None : cancellationToken;
            IncomingReport? last = null;
            await foreach (var report in inner.Reports.ReadAsync(token))
            {
                last = report;
                yield return defect switch
                {
                    Defect.UnknownReport => Copy(report, reportId: "a.unknown"),
                    Defect.WrongSchemaVersion => Copy(report, schemaVersion: report.SchemaVersion + 1),
                    Defect.UnknownEntity => Copy(report, entityId: "unit-unknown"),
                    Defect.WrongValueType => Copy(report, data: JsonSerializer.SerializeToElement(new { available = "yes" })),
                    _ => report,
                };
            }

            if (defect == Defect.SynchronousFlood && last is not null)
            {
                // Bound the faulty provider so a regression fails instead of hanging the suite.
                for (var i = 0; i < 100; i++)
                {
                    clock!.Advance(TimeSpan.FromSeconds(1));
                    yield return last;
                }
            }
        }

        public Task InitializeAsync(CancellationToken cancellationToken) => inner.Lifecycle.InitializeAsync(cancellationToken);

        public Task StartAsync(CancellationToken cancellationToken) => defect == Defect.StartFails
            ? Task.FromException(new IOException("synthetic start failure"))
            : inner.Lifecycle.StartAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => defect == Defect.StopLeavesReaderPending
            ? Task.CompletedTask
            : inner.Lifecycle.StopAsync(cancellationToken);

        public Task ReleaseAsync(CancellationToken cancellationToken) => inner.Lifecycle.ReleaseAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private static IncomingReport Copy(
            IncomingReport report, string? reportId = null, int? schemaVersion = null, string? entityId = null, JsonElement? data = null) =>
            new(report.ProviderId, entityId ?? report.EntityId, reportId ?? report.ReportId, schemaVersion ?? report.SchemaVersion,
                data ?? report.Data, report.SourceTimestamp, report.SourceSessionId, report.ObservationId);
    }
}

/// <summary>Plugs the gateway's JSON Schema validator into the framework-independent report checks.</summary>
internal static class SchemaValidators
{
    public static Func<SchemaDescriptor, JsonElement, string?> For(ProviderUnderTest provider)
    {
        var catalog = provider.Metadata.LoadCatalogAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var compiled = CatalogCompiler.Compile(catalog, "test.adapter");
        return (schema, data) =>
        {
            var report = catalog.Reports.First(r => r.SchemaId == schema.SchemaId && r.SchemaVersion == schema.Version);
            Assert.True(compiled.TryGetReport(report.ProviderId, report.Id, out var plan));
            return plan.Schema.Validate(data)?.ToString();
        };
    }
}
