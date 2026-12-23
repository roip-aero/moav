using Moav.Application.Ingestion;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Fakes;

namespace Moav.Provider.Conformance.Tests.Integration;

public sealed class IngestionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Combined")]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("Station")]
    public async Task Concurrent_bursts_preserve_origin_fifo_and_gateway_admission_order(string mode)
    {
        await using var run = await Pipeline.StartAsync(mode, Token);
        var producers = run.Inputs.Select(s => s.Fake.BurstAsync(8, Token)).ToArray();
        var arrivals = new List<ReportObservation>();
        for (var i = 0; i < 8 * producers.Length; i++)
        {
            var result = await run.NextAsync();
            Assert.True(result.Accepted);
            Assert.Equal(ObservationFlags.None, result.Report!.Flags);
            arrivals.Add(result.Report);
        }

        await Task.WhenAll(producers);
        foreach (var source in run.Inputs)
        {
            var reports = arrivals.Where(r => r.ProviderId == source.Profile.Origin).ToArray();
            Assert.Equal(Enumerable.Range(1, 8).Select(i => $"slot-{i}"), reports.Select(r => r.ObservationId));
            Assert.All(reports, r => Assert.Equal("shared", r.SourceSessionId));
            Assert.Equal(source.Start.AddSeconds(8), reports[^1].SourceTimestamp);
            Assert.Equal(reports[^1], run.Current(source));
            var state = run.State(source);
            Assert.Equal(Freshness.Fresh, state.Freshness);
            Assert.Equal(source.Seed + 8, state.Latest!.Value!.Value.GetInt32());
            Assert.Equal(reports[^1].ObservationRef, state.Latest.ObservationRef);
            Assert.Equal((state.Latest, reports[^1].ReceivedTimestamp), run.Live.QueryDiagnostics(source.Count));
        }

        Assert.Equal(new IngestionCounters(arrivals.Count, 0, 0, 0, 0, arrivals.Count - 4), run.Processor.Counters);
    }

    [Theory]
    [InlineData("Combined")]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("Station")]
    public async Task Script_is_classified_independently_before_storage(string mode)
    {
        await using var run = await Pipeline.StartAsync(mode, Token, script: true);
        run.Clock.Advance(TimeSpan.FromSeconds(7));
        foreach (var input in run.Inputs)
        {
            var fake = input.Fake;
            var outcomes = new List<ProcessResult>();
            async Task<ProcessResult> ClassifyAsync()
            {
                var result = await run.NextAsync();
                if (result.Accepted)
                {
                    Assert.Equal(input.Profile.Origin, result.Report!.ProviderId);
                }

                outcomes.Add(result);
                return result;
            }

            var available = input.Key("available");
            var keys = new[] { input.Count, available, input.Key("items"), input.Key("state") };
            await fake.StepAsync(Token, Injection.Suppress);
            await fake.StepAsync(Token, Injection.Duplicate);
            var original = await ClassifyAsync();
            var duplicate = await ClassifyAsync();
            Assert.Equal(ObservationFlags.None, original.Report!.Flags);
            Assert.Equal(ObservationFlags.Duplicate, duplicate.Report!.Flags);
            Assert.All(duplicate.Signals, s => Assert.Equal(ObservationFlags.Duplicate, s.Flags));
            Assert.Equal(original.Report, run.Current(input));
            Assert.Equal(original.Report.ReceivedTimestamp, run.Live.QueryDiagnostics(input.Count).LastMeasurementReceived);

            await fake.StepAsync(Token, Injection.Delay);
            await fake.StepAsync(Token);
            var newer = await ClassifyAsync();
            var late = await ClassifyAsync();
            Assert.Equal("slot-4", newer.Report!.ObservationId);
            Assert.Equal("slot-3", late.Report!.ObservationId);
            Assert.Equal(ObservationFlags.OutOfOrder, late.Report.Flags);
            Assert.All(late.Signals, s => Assert.Equal(ObservationFlags.OutOfOrder, s.Flags));
            Assert.Equal(newer.Report, run.Current(input));
            Assert.Equal(newer.Report.ObservationRef, run.State(input).Latest!.ObservationRef);

            var before = run.Live.Query(keys);
            var diagnostics = keys.Select(run.Live.QueryDiagnostics).ToArray();
            var boundary = run.Live.CommittedSequence;
            await fake.StepAsync(Token, Injection.Malformed);
            var invalid = await ClassifyAsync();
            Assert.False(invalid.Accepted);
            Assert.Null(invalid.Report);
            Assert.Empty(invalid.Signals);
            Assert.Equal(IngestionCodes.SchemaViolation, invalid.RejectionCode);
            Assert.Equal(boundary, run.Live.CommittedSequence);
            Assert.Equal(newer.Report, run.Current(input));
            Assert.Equal(late.Report, run.Live.QueryReportArrival(input.Profile.Origin, "local", input.Profile.Report));
            Assert.Equal(before, run.Live.Query(keys).Select(s => s with { EvaluatedAt = before[0].EvaluatedAt }));
            Assert.Equal(diagnostics, keys.Select(run.Live.QueryDiagnostics));

            await fake.StepAsync(Token, Injection.Null);
            var permitted = await ClassifyAsync();
            var state = run.State(input);
            Assert.Equal(Availability.Null, Assert.Single(permitted.Signals, s => s.SignalId == input.Count.Id).Availability);
            Assert.Equal(Availability.Null, state.Latest!.Availability);
            Assert.Equal(newer.Report.ObservationRef, state.LastValid!.ObservationRef);
            Assert.Equal(permitted.Report!.ReceivedTimestamp, run.Live.QueryDiagnostics(input.Count).LastMeasurementReceived);

            await fake.StepAsync(Token, Injection.OmitTime);
            var fallback = await ClassifyAsync();
            Assert.Null(fallback.Report!.SourceTimestamp);
            Assert.Equal(ObservationFlags.SourceTimeUnavailable, fallback.Report.Flags);
            Assert.All(fallback.Signals, s => Assert.Equal(ObservationFlags.SourceTimeUnavailable, s.Flags));
            Assert.Equal(fallback.Report, run.Current(input));
            fake.Pause();
            await fake.StepAsync(Token);
            fake.Silence();
            await fake.StepAsync(Token);
            fake.Interrupt();
            await fake.StepAsync(Token);
            fake.Resume();

            var burst = fake.BurstAsync(4, Token);
            var corrected = await ClassifyAsync();
            Assert.Equal("slot-5", corrected.Report!.ObservationId);
            Assert.Equal(ObservationFlags.None, corrected.Report.Flags);
            Assert.Equal(corrected.Report, run.Current(input));
            var conflict = await ClassifyAsync();
            Assert.Equal(ObservationFlags.Duplicate, conflict.Report!.Flags);
            Assert.Equal(corrected.Report, run.Current(input));
            var absent = await ClassifyAsync();
            Assert.Equal(Availability.Absent, Assert.Single(absent.Signals, s => s.SignalId == available.Id).Availability);
            Assert.Equal(Availability.Absent, Assert.Single(run.Live.Query([available])).Latest!.Availability);
            Assert.Equal(corrected.Report.ReceivedTimestamp, run.Live.QueryDiagnostics(available).LastMeasurementReceived);
            var outside = await ClassifyAsync();
            var measurement = Assert.Single(outside.Signals, s => s.SignalId == input.Count.Id);
            Assert.Equal(ObservationFlags.OutsideExpectedRange, measurement.Flags);
            Assert.Equal(Validity.Valid, measurement.Validity);
            Assert.Equal(measurement, run.State(input).Latest);
            await burst;
            Assert.Equal(new ScriptCounts(14, 4, 11, 1, 1, 1), fake.Counts);
            Assert.Equal(fake.Counts.Emitted, outcomes.Count);
            Assert.Equal(10, outcomes.Count(o => o.Accepted));
            Assert.Equal(2, outcomes.Count(o => o.Report?.Flags.HasFlag(ObservationFlags.Duplicate) == true));
            Assert.Single(outcomes, o => o.Report?.Flags.HasFlag(ObservationFlags.OutOfOrder) == true);
            var signals = outcomes.SelectMany(o => o.Signals).ToArray();
            Assert.Single(signals, s => s.Availability == Availability.Null);
            Assert.Single(signals, s => s.Availability == Availability.Absent);
            Assert.Single(signals, s => s.Flags.HasFlag(ObservationFlags.OutsideExpectedRange));
            Assert.Equal(4, signals.Count(s => s.Flags.HasFlag(ObservationFlags.SourceTimeUnavailable)));
            var errors = run.Diagnostics.Recent().Where(d => d.ProviderId == input.Profile.Origin).ToArray();
            Assert.Equal([IngestionCodes.SchemaViolation, IngestionCodes.IdentityConflict], errors.Select(d => d.Code));
            Assert.All(errors, d => Assert.Equal("slot-5", d.ObservationId));
        }

        var n = run.Inputs.Length;
        Assert.Equal(new IngestionCounters(10 * n, n, 2 * n, n, 4 * n, 8 * n - 4), run.Processor.Counters);
    }

    [Fact]
    public async Task Only_interrupted_B_ages_and_a_delayed_old_session_cannot_undo_its_reset()
    {
        await using var run = await Pipeline.StartAsync("Combined", Token);
        var b = run.Inputs[1];
        var others = new[] { run.Inputs[0], run.Inputs[2] };
        foreach (var input in run.Inputs)
        {
            await input.Fake.StepAsync(Token);
            await run.NextAsync();
        }

        var initial = run.Current(b)!;
        b.Fake.Interrupt();
        await b.Fake.StepAsync(Token);
        Assert.True(run.Demo!.IsDegraded);
        Assert.Equal(b.Profile.Origin, Assert.Single(run.Demo.Current.Sources,
            s => s.Connectivity == SourceConnectivity.Reconnecting).ProviderId);
        run.Clock.Advance(TimeSpan.FromSeconds(6));
        foreach (var input in others)
        {
            await input.Fake.StepAsync(Token);
            await run.NextAsync();
            Assert.Equal(Freshness.Fresh, run.State(input).Freshness);
            Assert.Equal("slot-2", run.Current(input)!.ObservationId);
        }

        Assert.Equal(initial, run.Current(b));
        Assert.Equal(Freshness.Stale, run.State(b).Freshness);
        var unaffected = others.Select(run.Current).ToArray();
        var measurements = others.Select(s => run.State(s).Latest).ToArray();
        b.Fake.Resume();
        Assert.False(run.Demo.IsDegraded);
        b.RewindFourthSlot = true;
        await b.Fake.StepAsync(Token, Injection.Delay);
        await b.Fake.StepAsync(Token);
        var reset = (await run.NextAsync()).Report!;
        Assert.True(reset.SourceTimestamp < initial.SourceTimestamp);
        Assert.Equal("restart", reset.SourceSessionId);
        Assert.Equal(initial.ObservationId, reset.ObservationId);
        Assert.Equal(ObservationFlags.None, reset.Flags);
        Assert.Equal(reset, run.Current(b));
        Assert.Equal(Freshness.Fresh, run.State(b).Freshness);

        var delayed = await run.NextAsync();
        Assert.Equal("shared", delayed.Report!.SourceSessionId);
        Assert.True(delayed.Report.SourceTimestamp > reset.SourceTimestamp);
        Assert.Equal(ObservationFlags.OutOfOrder, delayed.Report.Flags);
        Assert.All(delayed.Signals, s => Assert.Equal(ObservationFlags.OutOfOrder, s.Flags));
        Assert.Equal(reset, run.Current(b));
        Assert.Equal(reset.ObservationRef, run.State(b).Latest!.ObservationRef);
        var diagnostics = run.Live.QueryDiagnostics(b.Count);
        Assert.Equal(reset.ReceivedTimestamp, diagnostics.LastMeasurementReceived);
        Assert.Equal(delayed.Report.ObservationRef, diagnostics.LastArrival!.ObservationRef);
        Assert.Equal(unaffected, others.Select(run.Current));
        Assert.Equal(measurements, others.Select(s => run.State(s).Latest));
        Assert.Equal(new IngestionCounters(7, 0, 0, 0, 4, 3), run.Processor.Counters);
    }

    [Theory]
    [InlineData("Combined")]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("Station")]
    public async Task Saturation_during_snapshot_preserves_admission_time_and_exposes_only_slow_reader_loss(string mode)
    {
        await using var run = await Pipeline.StartAsync(mode, Token);
        var input = run.Inputs[0];
        await input.Fake.StepAsync(Token);
        var first = (await run.NextAsync()).Report!;
        var fast = run.Live.Subscribe("client", new("fast", [input.Count], DeliveryMode.EveryObservation));
        Assert.True(fast.Accepted);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var cleanup = connection.Token.Register(() => run.Live.RemoveConnection("client"));
        using var release = new ManualResetEventSlim();
        var capturing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Live.CommitHookForTests = () => committing.TrySetResult();
        run.SnapshotClock.OnCapture = () =>
        {
            capturing.SetResult();
            release.Wait(Token);
        };
        var subscribing = Task.Run(() => run.Live.Subscribe("client",
            new("slow", [input.Count], DeliveryMode.EveryObservation)), Token);
        Task burst;
        Task<ProcessResult> atBoundary;
        try
        {
            await capturing.Task.WaitAsync(Token);
            burst = input.Fake.BurstAsync(12, Token);
            await run.BlockedWrite.WaitAsync(Token);
            Assert.Equal(1, run.Queue.Depth);
            Assert.False(burst.IsCompleted);
            run.Clock.Advance(TimeSpan.FromMinutes(1));
            atBoundary = Task.Run(() => run.NextAsync(), Token);
            await committing.Task.WaitAsync(Token);
            Assert.False(atBoundary.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        var slow = await subscribing;
        Assert.True(slow.Accepted);
        Assert.Equal(first.IngestionSequence, slow.BoundarySequence);
        Assert.Equal(first.ObservationRef, Assert.Single(slow.Snapshot).Latest!.ObservationRef);
        var reader = fast.Subscription!;
        var stalled = slow.Subscription!;
        for (int slot = 2; slot <= 13; slot++)
        {
            var next = (await (slot == 2 ? atBoundary : run.NextAsync())).Report!;
            Assert.Equal($"slot-{slot}", next.ObservationId);
            if (slot == 2)
            {
                var boundaryBatch = stalled.Drain(2);
                Assert.Equal(0, boundaryBatch.Lost);
                Assert.Equal(next.ObservationRef, Assert.Single(boundaryBatch.Observations).ObservationRef);
                Assert.Equal(0, stalled.PendingCount);
            }
            if (slot <= 3)
            {
                Assert.True(next.ReceivedTimestamp < run.Clock.GetUtcNow().AddSeconds(-59));
            }

            var batch = reader.Drain(2);
            Assert.Equal(0, batch.Lost);
            var delivered = Assert.Single(batch.Observations);
            Assert.Equal(next.ObservationRef, delivered.ObservationRef);
            Assert.Equal(slow.BoundarySequence + slot - 1, delivered.IngestionSequence);
            Assert.Equal(Math.Min(slot - 2, 2), stalled.PendingCount);
        }

        await burst;
        Assert.Equal(0, run.Queue.Depth);
        Assert.Equal(13, run.Processor.Counters.Accepted);
        // The transport uses Lost to issue DeliveryGap and closes this subscription.
        var gap = stalled.Drain(1);
        Assert.Equal(9, gap.Lost);
        Assert.Equal(12, Assert.Single(gap.Observations).IngestionSequence);
        var seal = stalled.Seal();
        Assert.Equal(1, seal.Pending);
        Assert.Equal(11, gap.Lost + gap.Observations.Count + seal.Total);
        Assert.True(run.Live.Unsubscribe(stalled));
        Assert.True(stalled.IsClosed);
        await connection.CancelAsync();
        Assert.True(reader.IsClosed);
        Assert.Equal(0, run.Live.SubscriptionCount);
        Assert.Equal(0, run.Live.InterestedStreamCount);
    }
}
