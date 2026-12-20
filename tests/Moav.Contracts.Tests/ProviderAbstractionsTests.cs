using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Moav.Provider.Abstractions;

namespace Moav.Contracts.Tests;

public class ProviderAbstractionsTests
{
    [Fact]
    public void Incoming_report_owns_its_payload_after_the_source_document_is_disposed()
    {
        IncomingReport report;
        using (var doc = JsonDocument.Parse("""{"sampleLevel":42}"""))
        {
            report = new IncomingReport("demo.uav-a", "unit-a", "a.overview", 1, doc.RootElement);
        }

        Assert.Equal(42, report.Data.GetProperty("sampleLevel").GetInt32());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("null")]
    public void Incoming_report_data_must_be_an_object(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<ArgumentException>(() => new IncomingReport("demo.uav-a", "unit-a", "a.overview", 1, doc.RootElement));
    }

    [Fact]
    public async Task Report_source_reader_stops_promptly_on_cancellation()
    {
        var timeout = TimeSpan.FromSeconds(5);
        await using var source = new ChannelReportSource();
        using var cts = new CancellationTokenSource();
        var firstReceived = new TaskCompletionSource<IncomingReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;

        var reader = Task.Run(async () =>
        {
            await foreach (var report in source.ReadAsync(cts.Token))
            {
                Interlocked.Increment(ref count);
                firstReceived.TrySetResult(report);
            }
        }, TestContext.Current.CancellationToken);

        using (var doc = JsonDocument.Parse("""{"sampleLevel":1}"""))
        {
            await source.WriteAsync(new IncomingReport("example.source", "unit-1", "example.report", 1, doc.RootElement));
        }

        await firstReceived.Task.WaitAsync(timeout, TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.WaitAsync(timeout, TestContext.Current.CancellationToken));
        Assert.Equal(1, Volatile.Read(ref count));
    }

    /// <summary>Minimal port implementation demonstrating the cancellation contract of <see cref="IReportSource"/>.</summary>
    private sealed class ChannelReportSource : IReportSource, IAsyncDisposable
    {
        private readonly Channel<IncomingReport> channel = Channel.CreateBounded<IncomingReport>(1);

        public ValueTask WriteAsync(IncomingReport report) => channel.Writer.WriteAsync(report);

        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            while (await channel.Reader.WaitToReadAsync(cancellationToken))
            {
                while (channel.Reader.TryRead(out var report))
                {
                    yield return report;
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}

public class ProviderLifecycleContractTests
{
    [Fact]
    public async Task Release_with_cancelled_budget_completes_promptly_and_still_frees_resources()
    {
        var time = new FakeTimeProvider();
        await using var provider = new SlowReleaseProvider(time);
        await provider.InitializeAsync(TestContext.Current.CancellationToken);
        await provider.StartAsync(TestContext.Current.CancellationToken);
        await provider.StopAsync(TestContext.Current.CancellationToken);

        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(50), time);
        var release = provider.ReleaseAsync(budget.Token);
        Assert.False(release.IsCompleted, "graceful release is still flushing");

        time.Advance(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => release.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(provider.Released, "resources are released even when graceful release is cut short");

        await provider.ReleaseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, provider.ReleaseCount);
    }

    /// <summary>Lifecycle whose graceful flush would take far longer than the shutdown budget.</summary>
    private sealed class SlowReleaseProvider(TimeProvider time) : IProviderLifecycle
    {
        private int releaseCount;

        public bool Released { get; private set; }

        public int ReleaseCount => Volatile.Read(ref releaseCount);

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task ReleaseAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref releaseCount) > 1)
            {
                Interlocked.Decrement(ref releaseCount);
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), time, cancellationToken);
            }
            finally
            {
                Released = true;
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref releaseCount, 1, 0) == 0)
            {
                Released = true;
            }

            return ValueTask.CompletedTask;
        }
    }
}
