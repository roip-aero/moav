using System.Collections.Concurrent;
using Moav.Client;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Load;

/// <summary>
/// Maps a source time back to the provider's schedule. In the schedule a signal's present values are exactly one signal
/// interval apart, at every rate, so a larger step means values were not delivered.
/// </summary>
internal sealed record Schedule(long EpochTicks, int Multiplier, TimeSpan Peak)
{
    public double Seconds(DateTimeOffset source)
    {
        var elapsed = (source.UtcTicks - EpochTicks) / (double)TimeSpan.TicksPerSecond;
        return elapsed <= Peak.TotalSeconds ? elapsed * Multiplier : (Peak.TotalSeconds * Multiplier) + (elapsed - Peak.TotalSeconds);
    }
}

internal sealed record ConsumerSummary(string Group, int Clients, int Subscriptions, int SelectedStreams, string[] Modes,
    long Batches, long Observations, long PresentObservations, long AbsentObservations, double ObservationsPerSecond,
    double BatchesPerSecond, long MissingObservations, long UnexplainedMissing, long OutOfOrder, long StalledStreams,
    long DroppedBatches, long DisclosedLost, int ClosedByGap, string[] Failures);

/// <summary>Clients of one group, each with its own connection, consuming through the published C# SDK.</summary>
internal sealed class Consumers : IAsyncDisposable
{
    public const int InteractiveClients = 15;
    public const int InteractiveStreams = 200;
    public const int BackendClients = 5;
    public const int BackendStreams = 2000;

    private static readonly DeliveryMode[] BackendModes =
        [DeliveryMode.EveryObservation, DeliveryMode.OnChange, DeliveryMode.Latest, DeliveryMode.EveryObservation];

    private readonly string group;
    private readonly List<CommunicationClient> clients = [];
    private readonly List<Reading> readings = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly DateTimeOffset connected = DateTimeOffset.UtcNow;
    private Schedule schedule = new(0, 1, TimeSpan.Zero);
    private Latencies? receipt;
    private int streams;

    private Consumers(string group) => this.group = group;

    /// <summary>Delivery latency is recorded here while set; null outside measured windows.</summary>
    public Latencies? Receipt
    {
        set => Volatile.Write(ref receipt, value);
    }

    public static async Task<Consumers> InteractiveAsync(Uri address, IReadOnlyList<SignalDescriptor> signals, string entity,
        Schedule schedule, CancellationToken token)
    {
        var group = new Consumers("interactive") { schedule = schedule };
        var plans = Enumerable.Range(0, InteractiveClients).Select(client =>
            (Selection: Select(signals, client * 331, InteractiveStreams), Mode: DeliveryMode.Latest)).ToList();
        await group.ConnectAsync(address, entity, [.. plans.Select(p => new[] { p })], token);
        return group;
    }

    public static async Task<Consumers> BackendAsync(Uri address, IReadOnlyList<SignalDescriptor> signals, string entity,
        Schedule schedule, CancellationToken token)
    {
        var group = new Consumers("backend") { schedule = schedule };
        var perMode = BackendStreams / BackendModes.Length;
        var plans = Enumerable.Range(0, BackendClients).Select(client => BackendModes.Select((mode, part) =>
            (Selection: Select(signals, (client * 1000) + (part * perMode), perMode), Mode: mode)).ToArray()).ToList();
        await group.ConnectAsync(address, entity, plans, token);
        return group;
    }

    public string Name => group;

    /// <summary>Streams of live subscriptions that delivered nothing, or went quiet, as of now.</summary>
    public int SilentStreams()
    {
        var now = DateTimeOffset.UtcNow;
        var silent = 0;
        foreach (var reading in readings)
        {
            lock (reading)
            {
                // A handle that is no longer live is reported by its status or its delivery gap, not by silence.
                if (reading.Subscription.Status == SubscriptionStatus.Live)
                {
                    silent += reading.Tracking.Silent(now);
                }
            }
        }

        return silent;
    }

    public ConsumerSummary Summarize()
    {
        var seconds = Math.Max(0.001, (DateTimeOffset.UtcNow - connected).TotalSeconds);
        long batches = 0, observations = 0, present = 0, absent = 0, missing = 0, unexplained = 0, outOfOrder = 0;
        long dropped = 0, lost = 0;
        var closed = 0;
        var failures = new ConcurrentBag<string>();
        var stalled = SilentStreams();
        foreach (var reading in readings)
        {
            var subscription = reading.Subscription;
            lock (reading)
            {
                var tracking = reading.Tracking;
                batches += tracking.Batches;
                observations += tracking.Observations;
                present += tracking.Present;
                absent += tracking.Absent;
                missing += tracking.Missing;
                outOfOrder += tracking.OutOfOrder;
                dropped += subscription.DroppedBatches;
                lost += subscription.LostObservations;
                unexplained += tracking.Unexplained(
                    new(subscription.LostObservations, subscription.DroppedBatches, subscription.Discontinuities));
                if (subscription.LastDeliveryGap is { Closed: true })
                {
                    closed++;
                }
                else if (subscription.Status != SubscriptionStatus.Live)
                {
                    failures.Add($"{subscription.SubscriptionId}: {subscription.Status} {subscription.Failure?.Message}");
                }
            }
        }

        return new(group, clients.Count, readings.Count, streams, [.. readings.Select(r => r.Tracking.Mode.ToString()).Distinct().Order()],
            batches, observations, present, absent, Math.Round(observations / seconds, 1), Math.Round(batches / seconds, 1),
            missing, unexplained, outOfOrder, stalled, dropped, lost, closed, [.. failures.Take(10)]);
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        await Task.WhenAll(readings.Select(r => r.Task));
        foreach (var client in clients)
        {
            await client.DisposeAsync();
        }

        stopping.Dispose();
    }

    private static List<SignalDescriptor> Select(IReadOnlyList<SignalDescriptor> signals, int offset, int count) =>
        [.. Enumerable.Range(offset, count).Select(i => signals[i % signals.Count])];

    private async Task ConnectAsync(Uri address, string entity,
        IReadOnlyList<(List<SignalDescriptor> Selection, DeliveryMode Mode)[]> plans, CancellationToken token)
    {
        var subscribed = await Task.WhenAll(plans.Select(async (plan, index) =>
        {
            var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = address, ApplicationId = $"load-{group}-{index}" });
            lock (clients)
            {
                clients.Add(client);
            }

            await client.ConnectAsync(token);
            var results = new List<Reading>();
            foreach (var (selection, mode) in plan)
            {
                var keys = selection.Select(s => new StreamKey(s.ProviderId, entity, s.Id)).ToList();
                var subscription = await client.SubscribeSignalsAsync(keys, new SignalSubscriptionOptions { Delivery = mode }, token);
                var reading = new Reading(subscription, new StreamTracking(mode,
                    selection.ToDictionary(s => s.Id, s => s.ExpectedIntervalMs!.Value / 1000d, StringComparer.Ordinal), schedule));
                reading.Task = Task.Run(() => ReadAsync(reading), CancellationToken.None);
                results.Add(reading);
            }

            return results;
        }));
        readings.AddRange(subscribed.SelectMany(r => r));
        streams = plans.Sum(plan => plan.Sum(p => p.Selection.Count));
    }

    private async Task ReadAsync(Reading reading)
    {
        try
        {
            await foreach (var batch in reading.Subscription.ReadAllAsync(stopping.Token))
            {
                Consume(reading, batch);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or MoavException)
        {
            // A closed or faulted handle is reported from its status and failure.
        }
    }

    private void Consume(Reading reading, SignalBatch batch)
    {
        var now = DateTimeOffset.UtcNow;
        var latency = Volatile.Read(ref receipt);
        lock (reading)
        {
            reading.Tracking.Consume(batch, now, latency);
        }
    }

    private sealed class Reading(ISignalSubscription subscription, StreamTracking tracking)
    {
        public ISignalSubscription Subscription { get; } = subscription;

        public StreamTracking Tracking { get; } = tracking;

        public Task Task { get; set; } = Task.CompletedTask;
    }
}
