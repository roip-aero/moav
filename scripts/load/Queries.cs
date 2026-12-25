using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Moav.Client;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Identity;

namespace Moav.Load;

internal sealed class QueryLatencies
{
    public Latencies Current { get; } = new();

    public Latencies RawPage { get; } = new();

    public Latencies Aggregate { get; } = new();

    public Latencies Parent { get; } = new();

    public Latencies Commit { get; } = new(100);

    private readonly ConcurrentQueue<int> shortPages = new();

    public int TimedOut;
    public int RetentionRejected;
    public int Errors;
    public string? FirstError;

    /// <summary>A full page is a latency sample; a short one is counted and sized, never silently dropped.</summary>
    public void AddRawPage(int observations, double elapsedMs)
    {
        if (observations == Queries.RawItems)
        {
            RawPage.Add(elapsedMs);
        }
        else
        {
            shortPages.Enqueue(observations);
        }
    }

    public ShortPages ShortPages() => new(shortPages.Count, [.. shortPages]);
}

/// <summary>The concurrent queries whose client latencies verification.md sets targets for, plus the commit observer.</summary>
internal static class Queries
{
    public const int CurrentStreams = 200;
    public const int RawItems = 10_000;
    public static readonly TimeSpan RawWindow = TimeSpan.FromMinutes(1);
    public const int Series = 20;
    public const int BucketsPerSeries = 500;

    public static async Task RunAsync(CommunicationClient client, IReadOnlyList<SignalDescriptor> signals, string entity,
        bool includeSeries, QueryLatencies into, CancellationToken stop)
    {
        var fast = signals.Take(CurrentStreams).ToList();
        var current = fast.Select(s => new StreamKey(s.ProviderId, entity, s.Id)).ToList();
        var raw = fast.Select(s => new SignalKey(s.ProviderId, entity, s.Id)).ToList();
        var series = raw.Take(Series).ToList();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Timed(into, into.Current, async () =>
                {
                    var result = await client.QueryCurrentSignalsAsync(current, stop);
                    Expect(result.Items.Count == CurrentStreams, "current item count");
                });

                var now = DateTimeOffset.UtcNow;
                var watch = Stopwatch.StartNew();
                string? reference = null;
                try
                {
                    var page = await client.QuerySignalHistoryAsync(
                        new HistoryQuery<SignalKey>(raw, Text(now - RawWindow), Text(now), TimeBasis.Received, Limit: RawItems), stop);
                    var elapsed = watch.Elapsed.TotalMilliseconds;
                    var items = page.Items.SelectMany(s => s.Items).ToList();
                    into.AddRawPage(items.Count, elapsed);
                    reference = items.Count > 0 ? items[^1].Observation.ObservationRef : null;
                }
                catch (MoavConnectionException error) when (error.InnerException is OperationCanceledException)
                {
                    into.RawPage.Add(watch.Elapsed.TotalMilliseconds);
                    Interlocked.Increment(ref into.TimedOut);
                }

                if (reference is not null)
                {
                    await Timed(into, into.Parent, async () =>
                    {
                        var parent = await client.GetHistoryParentAsync(reference, stop);
                        Expect(parent is not null, "parent lookup");
                    });
                }

                now = DateTimeOffset.UtcNow;
                var aggregate = !includeSeries ? Task.CompletedTask : Timed(into, into.Aggregate, async () =>
                {
                    var result = await client.QuerySignalHistoryAsync(
                        new HistoryQuery<SignalKey>(series, Text(now.AddHours(-1)), Text(now), TimeBasis.Received, QueryMode.NumericBuckets,
                            Limit: RawItems)
                        { BucketWidthMs = 3_600_000 / BucketsPerSeries }, stop);
                    Expect(result.Items.Count == Series && result.Items.All(s => s.Buckets?.Count == BucketsPerSeries), "bucket count");
                    Expect(result.Items.All(s => s.Buckets!.Any(b => b.ValidCount > 0)), "empty series");
                });
                await aggregate;
                await Task.Delay(TimeSpan.FromMilliseconds(500), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            // The documented answer when retention deletes rows under a running query: the client starts a new one.
            catch (MoavApiException error) when (error.Code == HistoryErrors.CursorRetention)
            {
                Interlocked.Increment(ref into.RetentionRejected);
            }
            catch (Exception error) when (error is MoavException or InvalidDataException)
            {
                Interlocked.Increment(ref into.Errors);
                into.FirstError ??= error.Message;
                await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Admission to historical commit as an independent reader sees it: now minus the receipt time of each newly visible
    /// report. It over-states the latency by at most one 100 ms poll.
    /// </summary>
    public static async Task ObserveCommitsAsync(string historyPath, QueryLatencies into, CancellationToken stop)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = historyPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT coalesce(max(position),0) FROM reports";
        var last = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT position,received FROM reports WHERE position>$last ORDER BY position LIMIT 20000";
        var parameter = command.Parameters.Add("$last", SqliteType.Integer);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                parameter.Value = last;
                using var row = command.ExecuteReader();
                while (row.Read())
                {
                    last = row.GetInt64(0);
                    into.Commit.Add((DateTime.UtcNow.Ticks - row.GetInt64(1)) / (double)TimeSpan.TicksPerMillisecond);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string Text(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>A request the SDK gives up on is a latency sample of at least its timeout, not a lost result.</summary>
    private static async Task Timed(QueryLatencies all, Latencies into, Func<Task> query)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            await query();
        }
        catch (MoavConnectionException error) when (error.InnerException is OperationCanceledException)
        {
            Interlocked.Increment(ref all.TimedOut);
        }

        into.Add(watch.Elapsed.TotalMilliseconds);
    }

    private static void Expect(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidDataException($"Unexpected query result: {what}.");
        }
    }
}
