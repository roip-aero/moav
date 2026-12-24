using Moav.Client;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;
using Moav.Examples.Bff.Subscriptions;
using Moav.Examples.Bff.Tests.Fakes;

namespace Moav.Examples.Bff.Tests.Subscriptions;

internal sealed class Harness : IAsyncDisposable
{
    public static readonly StreamKey Speed = new("example.source", "unit-1", "example.speed");
    public static readonly StreamKey Mode = new("example.source", "unit-1", "example.mode");

    public Harness(int capacity = 16) =>
        Manager = new(Fake.Client, new SharedSubscriptionManagerOptions { QueueCapacity = capacity });

    public FakeClient Fake { get; } = FakeClient.Create();

    public SharedSubscriptionManager Manager { get; }

    public Task<SharedSubscription<SignalSnapshot, SignalBatch>> Acquire(
        SignalSubscriptionOptions? options = null,
        params StreamKey[] streams) =>
        AcquireWith(TestContext.Current.CancellationToken, options, streams);

    public Task<SharedSubscription<SignalSnapshot, SignalBatch>> AcquireWith(
        CancellationToken cancellationToken,
        SignalSubscriptionOptions? options = null,
        params StreamKey[] streams) =>
        Manager.AcquireSignalsAsync(streams.Length == 0 ? [Speed] : streams, options, cancellationToken);

    /// <summary>First acquisition: completes its upstream call.</summary>
    public async Task<(SharedSubscription<SignalSnapshot, SignalBatch> Lease, FakeSignalSubscription Upstream)> Open(
        SignalSubscriptionOptions? options = null)
    {
        var acquiring = Acquire(options);
        var upstream = (await Fake.NextCallAsync()).Signals(options?.IncludeSnapshot ?? true);
        return (await acquiring.WaitAsync(Fakes.Wait.Limit), upstream);
    }

    public ValueTask DisposeAsync() => Manager.DisposeAsync();
}

internal static class Reading
{
    public static async Task<List<SharedEvent<TSnapshot, TBatch>>> Take<TSnapshot, TBatch>(
        this SharedSubscription<TSnapshot, TBatch> lease, int count)
        where TSnapshot : class
        where TBatch : class
    {
        using var deadline = new CancellationTokenSource(Wait.Limit);
        var result = new List<SharedEvent<TSnapshot, TBatch>>();
        await foreach (var item in lease.ReadAllAsync(deadline.Token))
        {
            result.Add(item);
            if (result.Count == count)
            {
                break;
            }
        }

        Assert.Equal(count, result.Count);
        return result;
    }

    /// <summary>"snapshot", "b3", "interrupted" and so on.</summary>
    public static string[] Describe(this IEnumerable<SharedEvent<SignalSnapshot, SignalBatch>> events) =>
        [.. events.Select(e => e.Kind == SharedEventKind.Batch ? $"b{e.Batch!.BatchSequence}" : e.Kind.ToString())];
}
