using System.Text.Json;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Tests.Live;

public class RoutingTests
{
    private static readonly ReportKey A = new(TestFixture.ProviderId, "unit-a", "a.overview");
    private static readonly ReportKey B = A with { EntityId = "unit-a2" };
    private static readonly StreamKey Level = new(A.ProviderId, A.EntityId, "a.level");

    [Fact]
    public void Reports_route_once_by_full_identity_independently_of_children()
    {
        var f = new TestFixture();
        var sub = f.Live.SubscribeReports("c", new("r", [A])).Subscription!;
        var signals = f.Live.Subscribe("c", new("s", [Level])).Subscription!;
        Assert.Equal(DeliveryMode.EveryObservation, sub.Delivery.Delivery);
        Assert.Equal(100, signals.Delivery.IntervalMs);
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        var report = f.Live.QueryReport(A.ProviderId, A.EntityId, A.ReportId)!;
        var signal = f.Live.Query([Level])[0].Latest!;
        f.Live.Commit(report with { ProviderId = "lab.other", IngestionSequence = 2 },
            [signal with { ProviderId = "lab.other", IngestionSequence = 2 }]);
        f.Live.Commit(report with { EntityId = B.EntityId, IngestionSequence = 3 },
            [signal with { EntityId = B.EntityId, IngestionSequence = 3 }]);
        f.Live.Commit(report with { IngestionSequence = 4 }, []);
        Assert.Equal([1L, 4], sub.Drain(10).Observations.Select(o => o.IngestionSequence));
        Assert.Equal(1, Assert.Single(signals.Drain(10).Observations).IngestionSequence);
        Assert.Equal(2, f.Live.RemoveConnection("c"));
        Assert.Equal(0, f.Live.InterestedStreamCount);
    }

    [Fact]
    public void Invalid_replacements_preserve_both_registrations_and_queued_data()
    {
        var f = new TestFixture();
        var r = f.Live.SubscribeReports("c", new("r", [A])).Subscription!;
        var s = f.Live.Subscribe("c", new("s", [Level])).Subscription!;
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        var reports = f.Live.UpdateReportSubscription("c", new("r", [B, A with { EntityId = null }, A with { ReportId = "lab.missing" }]));
        var signals = f.Live.UpdateSignalSubscription("c", new("s", [Level with { EntityId = null }, Level with { Id = "lab.missing" }]));
        Assert.False(reports.Accepted);
        Assert.False(signals.Accepted);
        Assert.Equal(2, reports.Rejections.Count);
        Assert.Equal(2, signals.Rejections.Count);
        Assert.Equal(1, r.Revision);
        Assert.Equal(1, s.Revision);
        Assert.Equal(2, f.Live.SubscriptionCount);
        Assert.Equal(2, f.Live.InterestedStreamCount);
        Assert.Single(s.Drain(2).Observations);
        f.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start));
        Assert.Equal([1L, 2], r.Drain(3).Observations.Select(o => o.IngestionSequence));
    }

    [Fact]
    public void Replacement_seals_previous_revision_and_snapshots_only_additions()
    {
        var f = new TestFixture();
        var old = f.Live.SubscribeReports("c", new("r", [A], DeliveryMode.OnChange)).Subscription!;
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        f.Processor.Process(TestFixture.Make("unit-a2", 2, TestFixture.Start));
        var next = f.Live.UpdateReportSubscription("c", new("r", [A, B], DeliveryMode.OnChange));
        Assert.Equal(1, next.Discarded);
        Assert.True(old.IsClosed);
        Assert.False(f.Live.Unsubscribe(old));
        Assert.Equal(2, next.Subscription!.Revision);
        Assert.Equal(2, Assert.Single(next.Snapshot).Latest!.IngestionSequence);
        Assert.Equal(2, next.BoundarySequence);
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        f.Processor.Process(TestFixture.Make("unit-a2", 2, TestFixture.Start));
        f.Processor.Process(TestFixture.Make("unit-a2", 3, TestFixture.Start));
        Assert.Equal(5, Assert.Single(next.Subscription.Drain(5).Observations).IngestionSequence);
        var last = f.Live.UpdateReportSubscription("c", new("r", [B]));
        Assert.Empty(last.Snapshot);
        Assert.Equal(3, last.Subscription!.Revision);
        Assert.Equal(1, f.Live.InterestedStreamCount);
        Assert.True(f.Live.Unsubscribe(last.Subscription));
        Assert.Equal(0, f.Live.SubscriptionCount);
        Assert.Equal(0, f.Live.InterestedStreamCount);
    }

    [Theory]
    [InlineData(DeliveryMode.EveryObservation, QualityPolicy.AllObservations, "123456789A", "123456789A")]
    [InlineData(DeliveryMode.EveryObservation, QualityPolicy.ExcludeDuplicates, "12456789A", "12456789A")]
    [InlineData(DeliveryMode.EveryObservation, QualityPolicy.ValidMeasurements, "12689", "1245689A")]
    [InlineData(DeliveryMode.OnChange, QualityPolicy.AllObservations, "1456789A", "1456789A")]
    [InlineData(DeliveryMode.OnChange, QualityPolicy.ExcludeDuplicates, "1456789A", "1456789A")]
    [InlineData(DeliveryMode.OnChange, QualityPolicy.ValidMeasurements, "19", "14569A")]
    [InlineData(DeliveryMode.Latest, QualityPolicy.AllObservations, "A", "A")]
    [InlineData(DeliveryMode.Latest, QualityPolicy.ExcludeDuplicates, "A", "A")]
    [InlineData(DeliveryMode.Latest, QualityPolicy.ValidMeasurements, "9", "A")]
    public void Timeline_delivers_exact_occurrences(DeliveryMode mode, QualityPolicy quality, string signals, string reports)
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        var parent = f.Live.QueryReport(A.ProviderId, A.EntityId, A.ReportId)!;
        var child = f.Live.Query([Level])[0].Latest!;
        var r = f.Live.SubscribeReports("c", new("r", [A], mode, QualityPolicy: quality, IncludeSnapshot: false)).Subscription!;
        var s = f.Live.Subscribe("c", new("s", [Level], mode, QualityPolicy: quality, IncludeSnapshot: false)).Subscription!;
        foreach (var id in "123456789A")
        {
            f.Time.Advance(TimeSpan.FromSeconds(1));
            var now = f.Time.GetUtcNow();
            var stamp = id == '7' ? TestFixture.Start : now;
            var sequence = f.Live.CommittedSequence + 1;
            var flags = id switch
            {
                '3' => ObservationFlags.Duplicate,
                '9' => ObservationFlags.OutsideExpectedRange,
                _ => ObservationFlags.None,
            };
            var availability = id switch
            {
                '4' or 'A' => Availability.Null,
                '5' => Availability.Absent,
                _ => Availability.Present,
            };
            var data = availability switch
            {
                Availability.Null => JsonSerializer.SerializeToElement(new { level = (int?)null }),
                Availability.Absent => JsonSerializer.SerializeToElement(new { }),
                _ => JsonSerializer.SerializeToElement(new { level = 1 }),
            };
            f.Live.Commit(parent with
            {
                IngestionSequence = sequence,
                ObservationRef = id.ToString(),
                SourceTimestamp = stamp,
                ReceivedTimestamp = now,
                Flags = flags,
                Data = data,
            }, [child with
            {
                IngestionSequence = sequence,
                ObservationRef = id.ToString(),
                SourceTimestamp = stamp,
                EffectiveTimestamp = stamp,
                ReceivedTimestamp = now,
                Flags = flags,
                Availability = availability,
                Value = data.TryGetProperty("level", out var value) ? value : null,
            }]);
        }

        var signalBatch = s.Drain(20);
        var reportBatch = r.Drain(20);
        Assert.Equal(signals, string.Concat(signalBatch.Observations.Select(o => o.ObservationRef)));
        Assert.Equal(reports, string.Concat(reportBatch.Observations.Select(o => o.ObservationRef)));
        Assert.Equal(0, signalBatch.Lost);
        Assert.Equal(0, reportBatch.Lost);
    }

    [Theory]
    [InlineData(DeliveryMode.OnChange, 3)]
    [InlineData(DeliveryMode.EveryObservation, 3)]
    [InlineData(DeliveryMode.Latest, 0)]
    public void Slow_report_reader_is_bounded_and_isolated(DeliveryMode mode, int lost)
    {
        var f = new TestFixture(new IngestionOptions { SubscriptionQueueCapacity = 2 });
        var slow = f.Live.SubscribeReports("slow", new("r", [A, B], mode)).Subscription!;
        var fast = f.Live.SubscribeReports("fast", new("r", [A, B], mode)).Subscription!;
        for (var i = 1; i <= 5; i++)
        {
            f.Processor.Process(TestFixture.Make(i % 2 == 0 ? "unit-a2" : "unit-a", i, TestFixture.Start));
            var batch = fast.Drain(2);
            Assert.Equal(0, batch.Lost);
            Assert.Equal(i, Assert.Single(batch.Observations).IngestionSequence);
        }
        Assert.Equal(2, slow.PendingCount);
        var pending = slow.Drain(10);
        Assert.Equal(lost, pending.Lost);
        Assert.Equal([4L, 5], pending.Observations.Select(o => o.IngestionSequence));
        Assert.True(f.Live.Unsubscribe(slow));
        Assert.True(f.Live.Unsubscribe(fast));
        Assert.Equal(0, f.Live.InterestedStreamCount);
        Assert.Equal(0, f.Live.SubscriptionCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Report_commit_waits_for_capture_and_routes_only_after_boundary(bool replace)
    {
        var f = new TestFixture();
        if (replace)
        {
            f.Live.SubscribeReports("c", new("r", [B]));
        }
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        using var waiting = new ManualResetEventSlim();
        var token = TestContext.Current.CancellationToken;
        Task? producer = null;
        f.Live.CommitHookForTests = waiting.Set;
        f.Live.CaptureHookForTests = () =>
        {
            producer = Task.Run(() => f.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start)), token);
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(10), token));
        };
        var result = replace ? f.Live.UpdateReportSubscription("c", new("r", [A])) : f.Live.SubscribeReports("c", new("r", [A]));
        await producer!;
        Assert.Equal(1, result.BoundarySequence);
        Assert.Equal(1, Assert.Single(result.Snapshot).Latest!.IngestionSequence);
        Assert.Equal(2, Assert.Single(result.Subscription!.Drain(10).Observations).IngestionSequence);
    }

    [Fact]
    public void Signal_replacement_changes_policy_and_removes_obsolete_interest()
    {
        var f = new TestFixture();
        var old = f.Live.Subscribe("c", new("s", [Level])).Subscription!;
        f.Processor.Process(TestFixture.Make("unit-a2", 1, TestFixture.Start));
        var other = Level with { EntityId = B.EntityId };
        var result = f.Live.UpdateSignalSubscription("c", new("s", [other], DeliveryMode.EveryObservation));
        Assert.True(old.IsClosed);
        Assert.Equal(2, result.Subscription!.Revision);
        Assert.Equal(1, Assert.Single(result.Snapshot).Latest!.IngestionSequence);
        f.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start));
        f.Processor.Process(TestFixture.Make("unit-a2", 1, TestFixture.Start));
        Assert.Equal(3, Assert.Single(result.Subscription.Drain(10).Observations).IngestionSequence);
        Assert.Equal(1, f.Live.InterestedStreamCount);
    }

    [Fact]
    public void Ids_are_connection_scoped_and_updates_cannot_bypass_limits_or_change_kind()
    {
        var f = new TestFixture(new IngestionOptions { MaxReportStreamsPerSubscription = 1 });
        var old = f.Live.SubscribeReports("c", new("same", [A])).Subscription!;
        Assert.False(f.Live.Subscribe("c", new("same", [Level])).Accepted);
        Assert.False(f.Live.UpdateSignalSubscription("c", new("same", [Level])).Accepted);
        Assert.False(f.Live.UpdateReportSubscription("other", new("same", [A])).Accepted);
        Assert.False(f.Live.UpdateReportSubscription("c", new("same", [A, B])).Accepted);
        Assert.False(f.Live.UpdateReportSubscription("c", new("same", [A], (DeliveryMode)99)).Accepted);
        Assert.True(f.Live.Subscribe("other", new("same", [Level])).Accepted);
        Assert.False(old.IsClosed);
        f.Processor.Process(TestFixture.Make("unit-a2", 1, TestFixture.Start));
        var result = f.Live.UpdateReportSubscription("c", new("same", [B], IncludeSnapshot: false));
        Assert.Equal(2, result.Subscription!.Revision);
        Assert.Empty(result.Snapshot);
        Assert.Equal(0, result.Subscription.PendingCount);
        Assert.Equal(1, f.Live.RemoveConnection("c"));
        Assert.Equal(1, f.Live.RemoveConnection("other"));
        Assert.Equal(0, f.Live.InterestedStreamCount);
    }
}
