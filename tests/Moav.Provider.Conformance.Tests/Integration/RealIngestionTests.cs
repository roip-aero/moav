using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;

namespace Moav.Provider.Conformance.Tests.Integration;

/// <summary>The real synthetic sources, standalone and combined, through the gateway's pump and processor.</summary>
public sealed class RealIngestionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Combined")]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("Station")]
    public async Task Produced_backlog_keeps_origin_order_and_gateway_admission_order(string mode)
    {
        await using var trio = new RealTrio(capacity: 2, sourceCapacity: 2);
        RealSource[] sources = mode switch
        {
            "A" => [trio.A],
            "B" => [trio.B],
            "Station" => [trio.Station],
            _ => trio.All,
        };
        await using var run = await Run.StartAsync(trio, mode == "Combined" ? null : sources[0]);
        foreach (var source in sources)
        {
            for (var i = 0; i < 8; i++)
            {
                source.Advance();
            }
        }

        var arrivals = new List<ReportObservation>();
        for (var i = 0; i < 8 * sources.Length; i++)
        {
            var result = await run.NextAsync();
            Assert.True(result.Accepted, result.RejectionCode);
            Assert.Equal(ObservationFlags.None, result.Report!.Flags);
            arrivals.Add(result.Report);
        }

        Assert.Equal(arrivals.Select(r => r.IngestionSequence).Order(), arrivals.Select(r => r.IngestionSequence));
        foreach (var source in sources)
        {
            var reports = arrivals.Where(r => r.ProviderId == source.Origin).ToArray();
            Assert.Equal(Enumerable.Range(1, 8).Select(i => Sources.Epoch.AddSeconds(i)), reports.Select(r => r.SourceTimestamp!.Value));
            Assert.Single(reports.Select(r => r.SourceSessionId).Distinct());
            Assert.Equal(reports[^1], run.Current(reports[^1]));
        }
    }

    [Fact]
    public async Task Reset_values_become_current_and_the_old_session_cannot_undo_them()
    {
        await using var trio = new RealTrio();
        await using var run = await Run.StartAsync(trio, null);
        var before = new Dictionary<string, (ReportObservation Report, AdmittedReport Admitted)>();
        for (var tick = 0; tick < 3; tick++)
        {
            trio.Advance();
            for (var i = 0; i < 3; i++)
            {
                var result = await run.NextAsync();
                before[result.Report!.ProviderId] = (result.Report, run.LastAdmitted);
            }
        }

        var old = before[trio.A.Origin];
        await trio.ExecuteAsync(trio.A, "reset");
        trio.A.Advance();
        var reset = (await run.NextAsync()).Report!;

        Assert.Equal(trio.A.Origin, reset.ProviderId);
        Assert.True(reset.SourceTimestamp < old.Report.SourceTimestamp);
        Assert.NotEqual(old.Report.SourceSessionId, reset.SourceSessionId);
        Assert.Equal(1, old.Admitted.SyntheticSessionGeneration);
        Assert.Equal(2, run.LastAdmitted.SyntheticSessionGeneration);
        Assert.Equal(ObservationFlags.None, reset.Flags);
        Assert.Equal(reset, run.Current(reset));

        // The old session's report arrives again, late.
        var late = run.Processor.Process(new AdmittedReport(
            new IncomingReport(old.Report.ProviderId, old.Report.EntityId, old.Report.ReportId, old.Admitted.Report.SchemaVersion,
                old.Admitted.Report.Data, old.Admitted.Report.SourceTimestamp, old.Report.SourceSessionId, "late-1"),
            trio.A.Clock.GetUtcNow())
        {
            SyntheticSessionGeneration = trio.Demo.ConfirmedGeneration(trio.A.Origin, old.Report.SourceSessionId!),
        });
        Assert.True(late.Report!.Flags.HasFlag(ObservationFlags.OutOfOrder));
        Assert.Equal(reset, run.Current(reset));
        foreach (var source in new[] { trio.B, trio.Station })
        {
            Assert.Equal(before[source.Origin].Report, run.Current(before[source.Origin].Report));
        }
    }

    /// <summary>One pump and processor over the combined provider, or over one standalone source.</summary>
    private sealed class Run : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        private readonly IngestionChannel queue;
        private readonly LiveState live;
        private readonly IProviderLifecycle lifecycle;
        private Task pump = Task.CompletedTask;

        private Run(CompiledCatalog catalog, IProviderLifecycle lifecycle)
        {
            var options = new IngestionOptions { ChannelCapacity = 1 };
            queue = new(options);
            live = new(catalog, TimeProvider.System, options);
            Processor = new(catalog, live, TimeProvider.System, options, new IngestionDiagnostics(4), "gateway");
            this.lifecycle = lifecycle;
        }

        public IngestionProcessor Processor { get; }

        public AdmittedReport LastAdmitted { get; private set; } = null!;

        public static async Task<Run> StartAsync(RealTrio trio, RealSource? standalone)
        {
            var metadata = standalone?.Source.Metadata ?? trio.Demo;
            var stream = standalone?.Source.Stream ?? trio.Demo;
            var lifecycle = standalone?.Source.Lifecycle ?? trio.Demo;
            var sessions = standalone?.Source.Sessions ?? trio.Demo;
            var run = new Run(CatalogCompiler.Compile(await metadata.LoadCatalogAsync(Token), "test.adapter"), lifecycle);
            await lifecycle.InitializeAsync(Token);
            await lifecycle.StartAsync(Token);
            run.pump = ReportPump.RunAsync(stream, run.queue.Writer, TimeProvider.System, run.stop.Token, sessions.ConfirmedGeneration);
            return run;
        }

        public async Task<ProcessResult> NextAsync()
        {
            LastAdmitted = await queue.Reader.ReadAsync(stop.Token).AsTask().WaitAsync(Sources.Limit, Token);
            return Processor.Process(LastAdmitted);
        }

        public ReportObservation? Current(ReportObservation report) =>
            live.QueryReport(report.ProviderId, report.EntityId, report.ReportId);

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
        }
    }
}
