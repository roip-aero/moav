using System.Runtime.CompilerServices;
using Moav.Application.Ingestion;
using Moav.Contracts.Identity;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

public class PipelineTests
{
    [Fact]
    public async Task Full_channel_applies_backpressure_instead_of_dropping()
    {
        var channel = new IngestionChannel(new IngestionOptions { ChannelCapacity = 2 });
        Assert.True(channel.Writer.TryWrite(Admit(TestFixture.Make("unit-a", 1, TestFixture.Start))));
        Assert.True(channel.Writer.TryWrite(Admit(TestFixture.Make("unit-a", 2, TestFixture.Start))));
        Assert.False(channel.Writer.TryWrite(Admit(TestFixture.Make("unit-a", 3, TestFixture.Start))));

        var blocked = channel.Writer.WriteAsync(Admit(TestFixture.Make("unit-a", 3, TestFixture.Start)), TestContext.Current.CancellationToken).AsTask();
        Assert.False(blocked.IsCompleted);
        Assert.Equal(2, channel.Depth);

        Assert.True(channel.Reader.TryRead(out _));
        await blocked.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(2, channel.Depth);
    }

    [Fact]
    public async Task Pump_and_processor_deliver_provider_reports_in_order()
    {
        var f = new TestFixture();
        var channel = new IngestionChannel(f.Options);
        var source = new ListSource([.. Enumerable.Range(1, 50).Select(i => TestFixture.Make("unit-a", i, TestFixture.Start.AddSeconds(i)))]);

        var processing = f.Processor.RunAsync(channel.Reader, TestContext.Current.CancellationToken);
        await ReportPump.RunAsync(source, channel.Writer, f.Time, TestContext.Current.CancellationToken);
        channel.Writer.Complete();
        await processing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(50, f.Processor.Counters.Accepted);
        Assert.Equal(50, f.Live.Query([new StreamKey(TestFixture.ProviderId, "unit-a", "a.level")]).Single().Latest!.Value!.Value.GetInt32());
    }

    [Fact]
    public async Task Pump_stops_promptly_on_cancellation_while_blocked_on_a_full_channel()
    {
        var channel = new IngestionChannel(new IngestionOptions { ChannelCapacity = 1 });
        using var cts = new CancellationTokenSource();
        var source = new ListSource([TestFixture.Make("unit-a", 1, TestFixture.Start), TestFixture.Make("unit-a", 2, TestFixture.Start)]);

        var pump = ReportPump.RunAsync(source, channel.Writer, TimeProvider.System, cts.Token);

        // Wait (bounded) until the first report fills the channel so the pump is blocked on the second write.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (channel.Depth < 1 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.False(pump.IsCompleted);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(1, channel.Depth);
    }

    private static AdmittedReport Admit(IncomingReport report) => new(report, TestFixture.Start);

    private sealed class ListSource(IReadOnlyList<IncomingReport> reports) : IReportSource
    {
        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var report in reports)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return report;
            }
        }
    }
}
