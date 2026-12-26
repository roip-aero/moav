using Microsoft.Extensions.Time.Testing;
using Moav.Application.History.Contracts;
using Moav.Application.History.Maintenance;
using Moav.Application.History.Models;

namespace Moav.Application.Tests.History.Maintenance;

/// <summary>A retention backlog must not keep the writer from the recorder.</summary>
public sealed class RetentionPacingTests
{
    /// <summary>Three batches of backlog, each taking two seconds.</summary>
    private sealed class Backlog(FakeTimeProvider time) : IHistoryMaintenance
    {
        public int Batches { get; private set; }

        public Task<RetentionResult> ApplyRetentionAsync(RetentionRequest request, CancellationToken cancellationToken)
        {
            time.Advance(TimeSpan.FromSeconds(2));
            return Task.FromResult(new RetentionResult(10, ++Batches < 3, null, new(0, 0, 0)));
        }
    }

    [Fact]
    public async Task Catching_up_leaves_the_writer_free_as_long_as_each_batch_held_it()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddHours(2));
        var store = new Backlog(time);
        var check = new HistoryMaintenance(store, time).CheckAsync(TestContext.Current.CancellationToken);

        for (var batch = 1; batch < 3; batch++)
        {
            Assert.Equal(batch, store.Batches);
            time.Advance(TimeSpan.FromMilliseconds(1999));
            Assert.Equal(batch, store.Batches);
            Assert.False(check.IsCompleted);
            time.Advance(TimeSpan.FromMilliseconds(1));
            // The continuation runs on the thread pool.
            while (store.Batches == batch)
            {
                await Task.Yield();
            }
        }

        Assert.Equal(30, (await check).Removed);
    }
}
