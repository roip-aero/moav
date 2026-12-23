using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Fakes;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Demo;

namespace Moav.Provider.Conformance.Tests.Integration;

internal sealed class Input(DemoRole role, string kind) : IReportSource, IMetadataProvider
{
    public bool Script { get; set; }
    public bool RewindFourthSlot { get; set; }
    public SourceProfile Profile { get; } = SourceProfile.For(kind) with { Entity = "local" };
    public int Seed => 17 + (int)role * 100;
    public DateTimeOffset Start => Sources.Epoch.AddMilliseconds(-100 * (int)role);
    public ControlledSource Fake { get; private set; } = null!;
    public string Revision { get; private set; } = null!;
    public StreamKey Count => Key("count");
    public StreamKey Key(string suffix) => new(Profile.Origin, Profile.Entity, $"{Profile.Report}.{suffix}");

    public DemoSource Bind()
    {
        Fake = new(Profile, new FakeTimeProvider(Start), Seed);
        return new(role, this, this, Fake, Fake);
    }

    public async ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var original = await Fake.LoadCatalogAsync(cancellationToken);
        Revision = original.Sources.Single().Revision;
        if (!Script)
        {
            return original;
        }

        var descriptor = original.Schemas.Single();
        var schema = JsonNode.Parse(descriptor.Schema.GetRawText())!;
        var required = schema["required"]!.AsArray();
        required.Remove(required.Single(n => n!.GetValue<string>() == "available"));
        return original with
        {
            Schemas = [descriptor with { Schema = JsonSerializer.SerializeToElement(schema) }],
            Signals = [.. original.Signals.Select(s => s.Id == Count.Id ? s with { ExpectedRange = new(0, Seed + 13) } : s)],
        };
    }

    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var r in Fake.ReadAsync(cancellationToken))
        {
            // Extend the four-slot recovery burst with correction, conflict, absence and range.
            var id = Script && r.ObservationId is "slot-11" or "slot-12" ? "slot-5" : r.ObservationId;
            var data = r.Data;
            if (Script && id == "slot-13")
            {
                var payload = JsonNode.Parse(data.GetRawText())!.AsObject();
                payload.Remove("available");
                data = JsonSerializer.SerializeToElement(payload);
            }

            var reset = RewindFourthSlot && id == "slot-4";
            yield return new(r.ProviderId, r.EntityId, r.ReportId, r.SchemaVersion, data,
                reset ? Start.AddHours(-1) : r.SourceTimestamp, reset ? "restart" : "shared", reset ? "slot-1" : id);
        }
    }
}

internal sealed class Pipeline : IReportSource, IAsyncDisposable
{
    // LiveState reads this clock inside the snapshot lock. Only the next capture waits.
    internal sealed class CaptureClock(TimeProvider clock) : TimeProvider
    {
        public Action? OnCapture { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            var hook = OnCapture;
            OnCapture = null;
            hook?.Invoke();
            return clock.GetUtcNow();
        }
    }

    private sealed class ObservedWriter(ChannelWriter<AdmittedReport> inner) : ChannelWriter<AdmittedReport>
    {
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool TryWrite(AdmittedReport item) => inner.TryWrite(item);
        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
            inner.WaitToWriteAsync(cancellationToken);

        public override ValueTask WriteAsync(AdmittedReport item, CancellationToken cancellationToken = default)
        {
            var write = inner.WriteAsync(item, cancellationToken);
            if (!write.IsCompleted)
            {
                Blocked.TrySetResult();
            }

            return write;
        }
    }

    public CaptureClock SnapshotClock { get; }
    public Task BlockedWrite { get; }
    private readonly CancellationTokenSource stop;
    private readonly IProviderLifecycle lifecycle;
    private readonly IReportSource stream;
    private readonly CompiledCatalog catalog;
    private readonly Task pump;
    private readonly HashSet<string> references = [];
    private readonly Channel<(IncomingReport Report, DateTimeOffset Receipt)> taken =
        Channel.CreateBounded<(IncomingReport, DateTimeOffset)>(4);
    private long sequence;

    public Input[] Inputs { get; }
    public FakeTimeProvider Clock { get; }
    public IngestionChannel Queue { get; }
    public LiveState Live { get; }
    public IngestionProcessor Processor { get; }
    public IngestionDiagnostics Diagnostics { get; } = new(6);
    public DemoProvider? Demo => lifecycle as DemoProvider;

    private Pipeline(Input[] inputs, FakeTimeProvider clock, IProviderLifecycle lifecycle, IReportSource stream,
        CompiledCatalog catalog, CancellationToken token)
    {
        Inputs = inputs;
        Clock = clock;
        this.lifecycle = lifecycle;
        this.stream = stream;
        this.catalog = catalog;
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var options = new IngestionOptions { ChannelCapacity = 1, DuplicateWindow = 4, SubscriptionQueueCapacity = 2 };
        Queue = new(options);
        SnapshotClock = new(clock);
        Live = new(catalog, SnapshotClock, options);
        Processor = new(catalog, Live, clock, options, Diagnostics, "gateway");
        var writer = new ObservedWriter(Queue.Writer);
        BlockedWrite = writer.Blocked.Task;
        pump = ReportPump.RunAsync(this, writer, clock, stop.Token, (origin, session) =>
            session == "shared" ? 1 :
            session == "restart" && inputs.Any(i => i.Profile.Origin == origin && i.RewindFourthSlot) ? 2 : null);
    }

    public static async Task<Pipeline> StartAsync(string mode, CancellationToken token, bool script = false)
    {
        Input[] inputs = [new(DemoRole.UavA, "A"), new(DemoRole.UavB, "B"), new(DemoRole.Station, "Station")];
        if (mode != "Combined")
        {
            inputs = [inputs.Single(s => s.Profile.Origin == SourceProfile.For(mode).Origin)];
        }

        foreach (var input in inputs)
        {
            input.Script = script;
        }

        var clock = new FakeTimeProvider(Sources.Epoch);
        var bindings = inputs.Select(s => s.Bind()).ToArray();
        var demo = inputs.Length == 3 ? new DemoProvider(bindings, 2, clock) : null;
        var lifecycle = demo ?? bindings[0].Lifecycle;
        var metadata = demo ?? bindings[0].Metadata;
        var catalog = CatalogCompiler.Compile(await metadata.LoadCatalogAsync(token), "test.adapter");
        await lifecycle.InitializeAsync(token);
        await lifecycle.StartAsync(token);
        return new(inputs, clock, lifecycle, demo ?? bindings[0].Stream, catalog, token);
    }

    // Record the actual merge order independently of the gateway's channel and sequence.
    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in stream.ReadAsync(cancellationToken))
        {
            Clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.True(taken.Writer.TryWrite((item, Clock.GetUtcNow())));
            yield return item;
        }
    }

    public CurrentSignalState State(Input source) => Assert.Single(Live.Query([source.Count]));
    public ReportObservation? Current(Input source) =>
        Live.QueryReport(source.Profile.Origin, source.Profile.Entity, source.Profile.Report);

    public async Task<ProcessResult> NextAsync()
    {
        var admitted = await Queue.Reader.ReadAsync(stop.Token);
        var expected = await taken.Reader.ReadAsync(stop.Token);
        Assert.Equal(expected.Report, admitted.Report);
        Assert.Equal(expected.Receipt, admitted.ReceivedAt);
        var result = Processor.Process(admitted);
        sequence++;
        if (result.Accepted)
        {
            var r = result.Report!;
            Assert.Equal(sequence, r.IngestionSequence);
            Assert.Equal("gateway", r.GatewaySessionId);
            Assert.False(string.IsNullOrEmpty(r.ObservationRef));
            Assert.True(references.Add(r.ObservationRef));
            Assert.Equal(expected.Receipt, r.ReceivedTimestamp);
            Assert.Equal(expected.Report.SourceTimestamp, r.SourceTimestamp);
            Assert.Equal(expected.Report.ProviderId, r.ProviderId);
            Assert.Equal(expected.Report.ReportId, r.ReportId);
            Assert.Equal(expected.Report.SourceSessionId, r.SourceSessionId);
            Assert.Equal(expected.Report.ObservationId, r.ObservationId);
            Assert.Equal("local", r.EntityId);
            Assert.Equal(catalog.Revision, r.CatalogRevision);
            var origin = Inputs.Single(s => s.Profile.Origin == r.ProviderId);
            var revision = Assert.Single(catalog.Manifest.Sources, s => s.ProviderId == r.ProviderId).Revision;
            Assert.Equal(origin.Revision, revision);
            Assert.True(catalog.TryGetReport(r.ProviderId, r.ReportId, out var plan));
            Assert.Equal(revision, plan.SourceRevision);
            Assert.Equal(4, result.Signals.Count);
            Assert.Distinct(result.Signals.Select(s => s.SignalId));
            Assert.All(result.Signals, s =>
            {
                Assert.Equal(r.ObservationRef, s.ObservationRef);
                Assert.Equal(r.ProviderId, s.ProviderId);
                Assert.Equal(r.EntityId, s.EntityId);
                Assert.Equal(r.ReportId, s.ReportId);
                Assert.Equal(r.IngestionSequence, s.IngestionSequence);
                Assert.Equal(r.GatewaySessionId, s.GatewaySessionId);
                Assert.Equal(r.CatalogRevision, s.CatalogRevision);
                Assert.Equal(r.ReceivedTimestamp, s.ReceivedTimestamp);
                Assert.Equal(r.SourceTimestamp, s.SourceTimestamp);
                Assert.Equal(r.SourceTimestamp ?? r.ReceivedTimestamp, s.EffectiveTimestamp);
                Assert.True(catalog.TryGetSignal(s.ProviderId, s.SignalId, out _));
            });
        }

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try
        {
            await pump;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            stop.Dispose();
            await lifecycle.DisposeAsync();
        }

        Assert.Equal(0, Demo?.ActiveWorkers ?? 0);
        Assert.Equal(0, Live.SubscriptionCount);
        Assert.Equal(0, Live.InterestedStreamCount);
    }
}
