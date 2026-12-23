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

    public void Start(DemoSource[] sources, ProviderCatalog catalog, Action<int, string?> fault)
    {
        if (workers.Length != 0)
        {
            throw new InvalidOperationException("Merge already started.");
        }

        workers = sources.Select((source, i) => PumpAsync(source, i, catalog.Sources[i].ProviderId, fault, stop.Token)).ToArray();
    }

    private async Task PumpAsync(DemoSource source, int index, string origin, Action<int, string?> fault, CancellationToken token)
    {
        var writer = queues[index].Writer;
        var reconnect = Channel.CreateBounded<byte>(1);
        void OnHealthChanged(object? sender, ProviderHealthSnapshot snapshot)
        {
            if (snapshot?.Sources is [{ Connectivity: SourceConnectivity.Connected } health] && health.ProviderId == origin)
            {
                reconnect.Writer.TryWrite(0);
            }
        }

        source.Health.HealthChanged += OnHealthChanged;
        try
        {
            var recovering = false;
            while (!token.IsCancellationRequested)
            {
                var reason = "streamEnded";
                try
                {
                    await using var reader = source.Stream.ReadAsync(token).GetAsyncEnumerator(token);
                    // Reserve space before pulling. Only this worker writes to its queue.
                    while (await writer.WaitToWriteAsync(token).ConfigureAwait(false) &&
                        await reader.MoveNextAsync().ConfigureAwait(false))
                    {
                        if (reader.Current.ProviderId != origin)
                        {
                            reason = "unexpectedOrigin";
                            break;
                        }

                        // Health transitions preceding a good report are no longer retry signals.
                        reconnect.Reader.TryRead(out _);
                        if (recovering)
                        {
                            recovering = false;
                            fault(index, null);
                        }

                        await writer.WriteAsync(reader.Current, token).ConfigureAwait(false);
                        ready.Writer.TryWrite(0);
                    }
                }
                catch (Exception)
                {
                    reason = "streamFailed";
                }

                if (!token.IsCancellationRequested)
                {
                    recovering = true;
                    fault(index, reason);
                    await reconnect.Reader.ReadAsync(token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            source.Health.HealthChanged -= OnHealthChanged;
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

    private Task? shutdown;

    public ValueTask DisposeAsync() => new(shutdown ??= JoinAsync());

    private async Task JoinAsync()
    {
        stop.Cancel();
        ready.Writer.TryComplete();
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            stop.Dispose();
        }
    }
}
