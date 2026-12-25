using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Client.Internal;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>
/// A settable clock whose short delays elapse at once and whose long deadlines never do, so that pacing and polling need
/// neither real sleeps nor a driver that advances the clock.
/// </summary>
internal sealed class SteppedTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        System.CreateTimer(
            callback,
            state,
            dueTime >= TimeSpan.Zero && dueTime <= TimeSpan.FromSeconds(2) ? TimeSpan.Zero : Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
}

/// <summary>
/// One subscription driven directly by hub events, with a client that is never connected and a scripted history API.
/// </summary>
internal sealed class SubscriptionHarness : IAsyncDisposable
{
    public const string Session = "gw-1";
    public const string Provider = "p";

    public static readonly StreamKey Level = new(Provider, null, "level");
    public static readonly StreamKey Other = new(Provider, null, "other");

    private readonly HttpClient http;
    private readonly FakeHandler handler;

    public SubscriptionHarness()
    {
        handler = new FakeHandler((request, _) => Respond(request));
        http = new HttpClient(handler);
        Client = new CommunicationClient(
            new CommunicationClientOptions { BaseAddress = new Uri("http://localhost:1/"), TimeProvider = Time }, http);
        Connection = new HubConnectionBuilder().WithUrl("http://localhost:1/hub").Build();
    }

    public SteppedTime Time { get; } = new();

    public CommunicationClient Client { get; }

    public HubConnection Connection { get; }

    public List<object> Delivered { get; } = [];

    /// <summary>Answers to <c>history/availability</c>, in order; the last one repeats.</summary>
    public Queue<Func<HttpResponseMessage>> Availability { get; } = new();

    /// <summary>Answers to <c>history/recovery/query</c>, in order; the last one repeats.</summary>
    public Queue<Func<HttpResponseMessage>> Pages { get; } = new();

    public int PageRequests { get; private set; }

    public SignalSubscription Create(
        bool snapshot = true,
        bool reports = false,
        int capacity = 16,
        SubscriptionOverflowPolicy policy = SubscriptionOverflowPolicy.Fault,
        RecoveryOptions? recovery = null,
        QualityPolicy quality = QualityPolicy.AllObservations,
        bool sink = false,
        params StreamKey[] streams) =>
        new(Client, Connection, 0, new("sub", streams.Length == 0 ? [Level] : streams, QualityPolicy: quality, IncludeSnapshot: snapshot), capacity, policy)
        {
            Reports = reports,
            Recovery = recovery ?? new(),
            Sink = sink ? Delivered.Add : null,
        };

    public static SubscriptionAck Ack(long generation = 1, int revision = 1, string session = Session, string id = "sub", bool accepted = true) =>
        new(session, generation, id, revision, accepted, new EffectiveDelivery(DeliveryMode.Latest, null, QualityPolicy.AllObservations, true), []);

    public static SignalObservation Signal(
        long sequence,
        string? reference = null,
        StreamKey? stream = null,
        string session = Session,
        DateTimeOffset? received = null,
        ObservationFlags flags = default,
        Validity validity = Validity.Valid)
    {
        var key = stream ?? Level;
        var at = received ?? DateTimeOffset.UnixEpoch;
        return new(key.ProviderId, key.EntityId, key.Id, "report", reference ?? "o" + sequence, "r1", session, sequence, null, at, at,
            JsonSerializer.SerializeToElement(1), Contracts.Quality.Availability.Present, validity, flags);
    }

    public static ReportObservation Report(
        long sequence,
        string? reference = null,
        string id = "level",
        string session = Session,
        DateTimeOffset? received = null,
        ObservationFlags flags = default) =>
        new(Provider, null, id, "r1", 1, null, null, session, sequence, reference ?? "o" + sequence, null,
            received ?? DateTimeOffset.UnixEpoch, JsonSerializer.SerializeToElement(new { }), Validity.Valid, flags);

    public static CurrentSignalState State(StreamKey? stream = null, SignalObservation? latest = null, SignalObservation? lastValid = null)
    {
        var key = stream ?? Level;
        return new(key.ProviderId, key.EntityId, key.Id, latest, lastValid, Freshness.Fresh, DateTimeOffset.UnixEpoch);
    }

    public static SnapshotChunk Chunk(long boundary, params CurrentSignalState[] states) => new(Session, 1, "sub", 1, boundary, states);

    public static SnapshotComplete Complete(long boundary) => new(Session, 1, "sub", 1, boundary);

    public static SignalBatch Batch(long sequence, params SignalObservation[] observations) => new(Session, 1, "sub", 1, sequence, observations);

    public static ReportBatch Reports(long sequence, params ReportObservation[] observations) => new(Session, 1, "sub", 1, sequence, observations);

    public static DeliveryGap Gap(bool closed = true, long generation = 1, long lost = 3) => new(Session, generation, "sub", 1, 0, lost, "queueOverflow", closed);

    /// <summary>Acknowledges and completes an empty snapshot, leaving the handle live at boundary 0.</summary>
    public static void GoLive(SignalSubscription handle)
    {
        Assert.True(handle.Accept(Ack()));
        handle.OnSnapshot(Chunk(0, handle.Streams.Select(k => State(k)).ToArray()));
        handle.OnSnapshotComplete(Complete(0));
    }

    public static HistoryPosition Position(int token, string lineage = "l") => new(lineage, token.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static HistoryOccurrence Occurrence(int token, DateTimeOffset received, params SignalObservation[] signals) =>
        new(Position(token), Report(100 + token, "h" + token, received: received), signals.Length == 0
            ? [Signal(100 + token, "h" + token, received: received)]
            : signals);

    public static Func<HttpResponseMessage> Coverage(
        Continuity status,
        int committed,
        double lagMs = 0,
        bool gap = false,
        string lineage = "l")
    {
        var range = new ReceiptRange(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var body = new HistoryAvailability(Position(committed, lineage), lagMs, false, range,
            new ReceiptCoverage(range, status, gap ? [new HistoryGap(range, "lost", false, null, null)] : [], []));
        return () => FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(body, MoavJson.Options));
    }

    public static Func<HttpResponseMessage> Page(HistoryPosition through, bool more, params HistoryOccurrence[] items) =>
        () => FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new RecoveryResult(through, items, more), MoavJson.Options));

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await Connection.DisposeAsync();
        http.Dispose();
    }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("history/recovery/query", StringComparison.Ordinal))
        {
            PageRequests++;
            return Next(Pages);
        }

        return path.EndsWith("history/availability", StringComparison.Ordinal)
            ? Next(Availability)
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Next(Queue<Func<HttpResponseMessage>> answers) =>
        (answers.Count > 1 ? answers.Dequeue() : answers.Peek())();
}
