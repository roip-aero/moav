using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Demo;

// One session per start. The single consumer rotates only after a successful dequeue.
internal sealed class FairMerge(int capacity) : IAsyncDisposable
{
    private readonly Channel<IncomingReport>[] queues = [Queue(capacity), Queue(capacity), Queue(capacity)];
    // Notifications can coalesce because every wake scans all three queues.
    private readonly Channel<byte> ready = Channel.CreateBounded<byte>(1);
    private readonly CancellationTokenSource stop = new();
    private Task[] workers = [];
    private int cursor;

    public int ActiveWorkers => workers.Count(task => !task.IsCompleted);

    private static Channel<IncomingReport> Queue(int capacity) =>
        Channel.CreateBounded<IncomingReport>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true,
        });

    public void Start(DemoSource[] sources, Action<int, string> fault) =>
        workers = sources.Select((source, i) => PumpAsync(source, i, fault, stop.Token)).ToArray();

    private async Task PumpAsync(DemoSource source, int index, Action<int, string> fault, CancellationToken token)
    {
        var writer = queues[index].Writer;
        var origin = source.Health.Current.Sources.Single().ProviderId;
        var reason = "streamEnded";
        try
        {
            await using var reader = source.Stream.ReadAsync(token).GetAsyncEnumerator(token);
            // Reserve space before pulling. Only this worker writes to its queue.
            while (!token.IsCancellationRequested && await writer.WaitToWriteAsync(token).ConfigureAwait(false) &&
                await reader.MoveNextAsync().ConfigureAwait(false))
            {
                if (reader.Current.ProviderId != origin)
                {
                    reason = "unexpectedOrigin";
                    break;
                }

                writer.TryWrite(reader.Current);
                ready.Writer.TryWrite(0);
            }
        }
        catch (Exception)
        {
            // A terminal source failure must not end the other streams or escape at shutdown.
            reason = "streamFailed";
        }

        if (!token.IsCancellationRequested)
        {
            fault(index, reason);
        }
    }

    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (!stop.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IncomingReport? report = null;
            for (var i = 0; i < queues.Length; i++)
            {
                var index = (cursor + i) % queues.Length;
                if (queues[index].Reader.TryRead(out report))
                {
                    cursor = (index + 1) % queues.Length;
                    break;
                }
            }

            if (report is not null)
            {
                yield return report;
            }
            else if (await ready.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ready.Reader.TryRead(out _);
            }
            else
            {
                yield break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        ready.Writer.TryComplete();
        await Task.WhenAll(workers).ConfigureAwait(false);
        stop.Dispose();
    }
}
