using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Moav.Contracts.Catalog;
using Moav.Provider.Abstractions;

namespace Moav.Probes.Provider;

/// <summary>A provider that produces one invented report per <see cref="Produce"/> call.</summary>
/// <param name="ignoresStop">A deliberate defect, used to show that the conformance check can fail.</param>
internal sealed class ControlledProvider(bool ignoresStop = false)
    : IMetadataProvider, IReportSource, IProviderLifecycle, IProviderHealth
{
    private const string Source = "probe.source";
    private readonly Lock gate = new();
    private Channel<IncomingReport> reports = Channel.CreateUnbounded<IncomingReport>();
    private int produced;
    private bool running;

    public ProviderHealthSnapshot Current { get; private set; } = Health(SourceConnectivity.Initializing);

    public event EventHandler<ProviderHealthSnapshot>? HealthChanged;

    public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var schema = JsonDocument.Parse(
            """{"type":"object","required":["count"],"properties":{"count":{"type":"integer"}}}""");
        return ValueTask.FromResult(new ProviderCatalog(
            "probe-r1",
            [new SourceDescriptor(Source, "Probe source", "probe-r1", [])],
            [],
            [new ReportDescriptor(Source, "probe.reading", "Reading", "probe.reading", 1, false, null, [], [])],
            [
                new SignalDescriptor(
                    Source, "probe.count", "probe.reading", "/count", LogicalValueType.Int32, "Count",
                    "count", null, null, null, null, null, [], []),
            ],
            [new SchemaDescriptor("probe.reading", 1, schema.RootElement)]));
    }

    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ChannelReader<IncomingReport> reader;
        lock (gate)
        {
            reader = reports.Reader;
        }

        await foreach (var report in reader.ReadAllAsync(cancellationToken))
        {
            yield return report;
        }
    }

    public void Produce()
    {
        lock (gate)
        {
            if (running)
            {
                reports.Writer.TryWrite(new IncomingReport(
                    Source, null, "probe.reading", 1, JsonSerializer.SerializeToElement(new { count = ++produced })));
            }
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (running)
            {
                return Task.CompletedTask;
            }

            running = true;
        }

        Transition(SourceConnectivity.Connected);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ignoresStop)
        {
            Stop();
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        Stop();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }

    private void Stop()
    {
        lock (gate)
        {
            running = false;
            reports.Writer.TryComplete();
            reports = Channel.CreateUnbounded<IncomingReport>();
        }

        if (Current.Sources[0].Connectivity != SourceConnectivity.Stopped)
        {
            Transition(SourceConnectivity.Stopped);
        }
    }

    private void Transition(SourceConnectivity connectivity)
    {
        Current = Health(connectivity);
        HealthChanged?.Invoke(this, Current);
    }

    private static ProviderHealthSnapshot Health(SourceConnectivity connectivity) => new(
    [
        new SourceHealth(
            Source,
            connectivity,
            connectivity == SourceConnectivity.Connected ? SourceActivity.Active : SourceActivity.Unavailable,
            null,
            DateTimeOffset.UnixEpoch),
    ]);
}
