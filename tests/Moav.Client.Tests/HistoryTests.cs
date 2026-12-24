using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;

namespace Moav.Client.Tests;

public sealed class HistoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly SignalKey Level = new("demo.uav-a", "unit-a", "a.level");
    private static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    [Fact]
    public async Task RecordedHistoryIsAccessibleWithoutAHub()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var gateway = new KestrelGateway { HistoryPath = Path.Combine(directory.FullName, "history.sqlite") };
            await gateway.InitializeAsync();
            await using ICommunicationClient client = gateway.CreateSdkClient();
            var start = Utc(DateTimeOffset.UtcNow.AddMinutes(-1));
            IReadOnlyList<RawItem<SignalObservation>> samples = [];
            await Eventually.TrueAsync(async () =>
            {
                var page = await client.QuerySignalHistoryAsync(new([Level], start, Utc(DateTimeOffset.UtcNow), TimeBasis.Received, Limit: 3), Ct);
                samples = Assert.Single(page.Items).Items;
                return samples.Count == 3;
            }, "three committed samples");

            // The third receipt is the exclusive end. Later writes cannot expand aggregates or exports.
            var from = Utc(samples[0].Timestamp);
            var to = Utc(samples[2].Timestamp);
            var query = new HistoryQuery<SignalKey>([Level], from, to, TimeBasis.Received, Limit: 1);
            var first = await client.QuerySignalHistoryAsync(query, Ct);
            Assert.True(first.HasMore);
            Assert.NotNull(first.NextCursor);
            var next = await client.QuerySignalHistoryAsync(query with { Cursor = first.NextCursor }, Ct);
            Assert.False(next.HasMore);
            Assert.Equal(samples[1].Position, Assert.Single(Assert.Single(next.Items).Items).Position);
            var reference = samples[0].Observation.ObservationRef;
            var parent = await client.GetHistoryParentAsync(reference, Ct);
            Assert.Equal(reference, parent.Item.Report.ObservationRef);
            Assert.Equal(samples[0].Observation.Value?.GetRawText(), parent.Item.Signals.Single(s => s.SignalId == Level.SignalId).Value?.GetRawText());
            var reports = await client.QueryReportHistoryAsync(new([new(Level.ProviderId, Level.EntityId, "a.overview")], from, to, TimeBasis.Received, Limit: 1), Ct);
            Assert.Equal(reference, Assert.Single(Assert.Single(reports.Items).Items).Observation.ObservationRef);
            Assert.True(reports.HasMore);
            var availability = await client.GetHistoryAvailabilityAsync(from, to, Ct);
            var recovery = await client.QueryRecoveryAsync(new(samples[0].Position, samples[1].Position), Ct);
            Assert.Equal(availability.CommittedPosition.Lineage, recovery.Through.Lineage);
            Assert.Equal(samples[1].Position, recovery.Items[^1].Position);

            var aggregate = query with { Mode = QueryMode.NumericBuckets, BucketWidthMs = 60000 };
            var buckets = await client.QuerySignalHistoryAsync(aggregate, Ct);
            var bucket = Assert.Single(Assert.Single(buckets.Items).Buckets!);
            Assert.Equal(2, bucket.TotalCount);
            Assert.NotNull(bucket.Average);
            var transitions = await client.QuerySignalHistoryAsync(query with
            {
                Streams = [Level with { SignalId = "a.phase" }],
                Mode = QueryMode.StateTransitions,
                Limit = 2
            }, Ct);
            Assert.Equal(reference, Assert.Single(transitions.Items).Items[0].Observation.ObservationRef);
            var error = await Assert.ThrowsAsync<MoavApiException>(() => client.QuerySignalHistoryAsync(aggregate with { BucketWidthMs = 1, To = Utc(samples[0].Timestamp.AddMilliseconds(2)) }, Ct));
            Assert.Equal(ErrorCodes.ValidationFailed, error.Code);
            var invalid = await Assert.ThrowsAsync<MoavApiException>(() => client.QuerySignalHistoryAsync(query with { Cursor = "broken" }, Ct));
            Assert.Equal(HistoryErrors.InvalidCursor, invalid.Code);

            var request = new ExportRequest(ExportFormat.Csv, [Level], from, to, TimeBasis.Received);
            using var csv = new MemoryStream();
            await client.ExportHistoryAsync(request, csv, Ct);
            var rows = Encoding.UTF8.GetString(csv.ToArray());
            Assert.Contains(reference, rows, StringComparison.Ordinal);
            Assert.DoesNotContain(samples[2].Observation.ObservationRef, rows, StringComparison.Ordinal);
            using var zip = new MemoryStream();
            await client.ExportHistoryAsync(request with { Format = ExportFormat.Zip }, zip, Ct);
            using var bundle = new ZipArchive(zip, ZipArchiveMode.Read);
            Assert.Contains(bundle.Entries, entry => entry.FullName.StartsWith("schemas/", StringComparison.Ordinal));
            foreach (var name in new[] { "manifest.json", "catalog.json", "reports.ndjson", "signals.ndjson" })
            {
                using var reader = new StreamReader(bundle.GetEntry(name)!.Open());
                var content = await reader.ReadToEndAsync(Ct);
                Assert.NotEmpty(content);
                if (name.EndsWith(".ndjson", StringComparison.Ordinal))
                {
                    Assert.Contains(reference, content, StringComparison.Ordinal);
                    Assert.DoesNotContain(samples[2].Observation.ObservationRef, content, StringComparison.Ordinal);
                }
            }
            Assert.Equal(0, gateway.HubConnectionsAccepted);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task SharedHistoryFixturesPreservePrecisionAndCoverage()
    {
        static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
        using var raw = JsonDocument.Parse(Fixture("raw.json"));
        var query = raw.RootElement.GetProperty("query").Deserialize<HistoryQuery<SignalKey>>(MoavJson.Options)!;
        using var handler = new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK, Fixture("response.json")));
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost/") }, http);
        var result = await client.QuerySignalHistoryAsync(query, Ct);
        Assert.Equal(raw.RootElement.GetProperty("source").EnumerateArray().Select(x => x.GetString()),
            result.Items[0].Items.Select(x => x.Observation.ObservationRef));
        Assert.Equal("18446744073709551615", result.Items[0].Items[0].Observation.Value?.GetString());
        Assert.Equal("9007199254740993.000000000001", result.Items[2].Items[0].Observation.Value?.GetString());
        Assert.Equal(Continuity.Partial, result.Metadata.ReceiptCoverage.Status);
        Assert.Equal("2", Assert.Single(result.Metadata.ReceiptCoverage.Gaps).LostCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, HistoryErrors.Pending)]
    [InlineData(HttpStatusCode.Gone, HistoryErrors.Expired)]
    [InlineData(HttpStatusCode.NotFound, HistoryErrors.Unknown)]
    public async Task ParentErrorsPreserveTheGatewayOutcome(HttpStatusCode status, string code)
    {
        using var handler = new FakeHandler((_, _) => FakeHandler.Problem(status, code));
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost/") }, http);
        var error = await Assert.ThrowsAsync<MoavApiException>(() => client.GetHistoryParentAsync("synthetic-parent", Ct));
        Assert.Equal(status, error.Status);
        Assert.Equal(code, error.Code);
    }

    [Theory]
    [InlineData(ExportFormat.Csv, "text/html")]
    [InlineData(ExportFormat.Zip, "text/html")]
    [InlineData(ExportFormat.Csv, "text/csv")]
    [InlineData(ExportFormat.Zip, "application/zip")]
    public async Task InvalidSuccessfulExportsFailWithoutRetry(ExportFormat format, string mediaType)
    {
        using var handler = new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK,
            mediaType == "text/html" ? "<html>Error</html>" : format == ExportFormat.Zip ? "PK\u0003\u0004partial" : "partial,row", mediaType));
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost/") }, http);
        using var destination = new MemoryStream();
        var request = new ExportRequest(format, [Level], "1970-01-01T00:00:00Z", "1970-01-01T00:00:01Z");
        await Assert.ThrowsAsync<MoavConnectionException>(() => client.ExportHistoryAsync(request, destination, Ct));
        Assert.Equal(1, handler.Count);
        if (mediaType == "text/html") { Assert.Equal(0, destination.Length); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task LargeBundleRequiresFinalDirectoryAndCompleteManifest(bool complete, bool truncate)
    {
        using var body = new MemoryStream();
        using (var archive = new ZipArchive(body, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var signals = archive.CreateEntry("signals.ndjson", CompressionLevel.NoCompression).Open())
            {
                await signals.WriteAsync(new byte[5 * 1024 * 1024], Ct);
            }
            archive.CreateEntry("reports.ndjson");
            archive.CreateEntry("catalog.json");
            using var manifest = archive.CreateEntry("manifest.json").Open();
            await JsonSerializer.SerializeAsync(manifest, new { complete }, cancellationToken: Ct);
        }
        if (truncate) { body.SetLength(body.Length - 1); }
        body.Position = 0;
        using var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(body) { Headers = { ContentType = new("application/zip") } }
        });
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost/") }, http);
        var request = new ExportRequest(ExportFormat.Zip, [Level], "1970-01-01T00:00:00Z", "1970-01-01T00:00:01Z");
        var export = client.ExportHistoryAsync(request, Stream.Null, Ct);
        if (complete && !truncate) { await export; }
        else { await Assert.ThrowsAsync<MoavConnectionException>(() => export); }
    }

    [Fact]
    public async Task InterruptedExportsNeverAppendARetryToPartialOutput()
    {
        using var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new InterruptedBody() });
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost/") }, http);
        using var destination = new MemoryStream();
        var request = new ExportRequest(ExportFormat.Zip, [Level], "1970-01-01T00:00:00Z", "1970-01-01T00:00:01Z");
        await Assert.ThrowsAsync<MoavConnectionException>(() => client.ExportHistoryAsync(request, destination, Ct));
        Assert.Equal(1, handler.Count);
        Assert.Equal(1, destination.Length);
        Assert.True(destination.CanWrite);
    }

    private sealed class InterruptedBody : HttpContent
    {
        public InterruptedBody() => Headers.ContentType = new("application/zip");

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            stream.WriteByte(42);
            throw new IOException("Synthetic connection failure");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task FourStreamingExportsBlockTheFifthUntilCancellationAndReleaseResponsesOnDisposal()
    {
        var bodies = new List<BlockedBody>();
        using var handler = new FakeHandler((_, _) =>
        {
            var body = new BlockedBody();
            bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
        });
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new() { BaseAddress = new Uri("http://localhost/") }, http);
        var request = new ExportRequest(ExportFormat.Csv, [Level], "1970-01-01T00:00:00Z", "1970-01-01T00:00:01Z");
        Task Export(CancellationToken token) => client.ExportHistoryAsync(request, Stream.Null, token);
        using var active = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var first = Export(active.Token);
        var pending = new[] { Export(Ct), Export(Ct), Export(Ct), Export(Ct) };
        Assert.Equal(4, handler.Count);
        Assert.False(pending[^1].IsCompleted);
        using var queued = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = client.GetHistoryAvailabilityAsync(cancellationToken: queued.Token);
        await queued.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(4, handler.Count);
        await active.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Eventually.TrueAsync(() => handler.Count == 5, "fifth export admitted");
        var sixth = Export(Ct);
        await client.DisposeAsync();
        foreach (var call in pending.Append(sixth))
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => call.WaitAsync(KestrelGateway.HangGuard, Ct));
        }
        Assert.Equal(5, handler.Count);
        Assert.All(bodies, body => Assert.True(body.Disposed));
    }

    private sealed class BlockedBody : HttpContent
    {
        public BlockedBody() => Headers.ContentType = new("text/csv");

        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("A streaming request must supply cancellation.");

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
