using System.Text.Json;
using Moav.Client;
using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Requests;
using Moav.Contracts.Subscriptions;

namespace Moav.Examples.Console;

/// <summary>What to run. Everything else is discovered.</summary>
public sealed record WalkthroughOptions
{
    /// <summary>Capability of the operation to submit. Null lists operations without running one.</summary>
    public string? OperationCapability { get; init; }

    /// <summary>Input of that operation.</summary>
    public JsonElement OperationInput { get; init; } = JsonSerializer.SerializeToElement(new { });

    /// <summary>Live batches to read from each subscription.</summary>
    public int Batches { get; init; } = 3;

    public int MaxEntities { get; init; } = 2;

    public TimeSpan HistoryWindow { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>Discovery, live streaming, current state, history and one operation, using only the public SDK.</summary>
public static class Walkthrough
{
    private const int PageSize = 500;
    private const int MaxPages = 40;

    /// <summary>
    /// Every wait honours <paramref name="cancellationToken"/>; give it a deadline. Subscriptions and request handles are
    /// disposed before this returns, also on failure. The result is a JSON-serializable record of what was observed.
    /// </summary>
    public static async Task<object> RunAsync(
        CommunicationClient client, WalkthroughOptions options, Action<string> log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(log);

        var catalog = await client.GetCatalogAsync(includeSchemas: true, cancellationToken);
        var operations = await OperationsAsync(client, cancellationToken);
        var selection = Selection.SelectStreams(catalog, options.MaxEntities);
        log($"Discovered {catalog.Signals.Count} signals and {operations.Count} operations; reading report '{selection.Report.Id}'.");

        await client.ConnectAsync(cancellationToken);
        var (signalSnapshot, signalStream) = await StreamSignalsAsync(client, selection, options.Batches, cancellationToken);
        var (reportSnapshot, reportStream) = await StreamReportsAsync(client, selection, options.Batches, cancellationToken);
        log($"Streamed {signalStream.Count} signal and {reportStream.Count} report observations.");

        var currentSignals = await client.QueryCurrentSignalsAsync(selection.SignalStreams, cancellationToken);
        var currentReports = await client.QueryCurrentReportsAsync(selection.ReportStreams, cancellationToken);

        // Recording is asynchronous: wait until everything seen above can be read back before querying the history.
        var seen = reportStream.Concat(currentReports.Items.Select(item => item.Latest).OfType<ReportObservation>())
            .Select(report => report.ObservationRef)
            .Concat(signalStream.Select(signal => signal.ObservationRef))
            .Concat(currentSignals.Items.Select(item => item.Latest?.ObservationRef).OfType<string>())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        HistoryParent? parent = null;
        foreach (var reference in seen)
        {
            parent = await ParentAsync(client, reference, cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        var from = Timestamp(now - options.HistoryWindow);
        var to = Timestamp(now.AddSeconds(1));
        // Signals first: the later report query then holds the parent of every signal, also when data arrives between.
        var signalHistory = await HistoryAsync(
            cursor => client.QuerySignalHistoryAsync(
                new HistoryQuery<SignalKey>(
                    [.. selection.SignalStreams.Select(s => new SignalKey(s.ProviderId, s.EntityId, s.Id))],
                    from, to, TimeBasis.Effective, Limit: PageSize, Cursor: cursor),
                cancellationToken));
        var reportHistory = await HistoryAsync(
            cursor => client.QueryReportHistoryAsync(
                new HistoryQuery<ReportKey>(selection.ReportStreams, from, to, TimeBasis.Effective, Limit: PageSize, Cursor: cursor),
                cancellationToken));
        log($"Read {reportHistory.Count} report and {signalHistory.Count} signal history items.");

        var operation = options.OperationCapability is { } capability
            ? await OperateAsync(client, catalog, operations, selection, capability, options.OperationInput, log, cancellationToken)
            : null;
        if (operation is null)
        {
            log("No operation capability given; not running an operation.");
        }

        return new
        {
            discovery = new { catalog, operations },
            selection = new
            {
                providerId = selection.Report.ProviderId,
                reportId = selection.Report.Id,
                entityIds = selection.EntityIds,
                signalIds = selection.Signals.Select(signal => signal.Id),
            },
            streams = new
            {
                signalSnapshot,
                signals = signalStream,
                reportSnapshot,
                reports = reportStream,
            },
            current = new { signals = currentSignals.Items, reports = currentReports.Items },
            history = new
            {
                reports = reportHistory,
                signals = signalHistory,
                parent = parent is null ? null : new
                {
                    observationRef = parent.Item.Report.ObservationRef,
                    reportId = parent.Definition.Id,
                    schemaId = parent.Schema.SchemaId,
                    schemaVersion = parent.Schema.Version,
                },
            },
            operation,
        };
    }

    private static async Task<IReadOnlyList<OperationDescriptor>> OperationsAsync(
        CommunicationClient client, CancellationToken cancellationToken)
    {
        var operations = new List<OperationDescriptor>();
        string? cursor = null;
        do
        {
            var page = await client.GetOperationsAsync(cursor: cursor, cancellationToken: cancellationToken);
            operations.AddRange(page.Items);
            cursor = page.HasMore ? page.NextCursor : null;
        }
        while (cursor is not null);
        return operations;
    }

    private static async Task<(IReadOnlyList<CurrentSignalState> Snapshot, IReadOnlyList<SignalObservation> Live)> StreamSignalsAsync(
        CommunicationClient client, StreamSelection selection, int batches, CancellationToken cancellationToken)
    {
        await using var subscription = await client.SubscribeSignalsAsync(
            selection.SignalStreams,
            new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation },
            cancellationToken);
        var live = new List<SignalObservation>();
        var remaining = batches;
        await foreach (var batch in subscription.ReadAllAsync(cancellationToken))
        {
            live.AddRange(batch.Observations);
            if (--remaining == 0)
            {
                break;
            }
        }

        return remaining == 0
            ? (subscription.Snapshot?.States ?? [], live)
            : throw new InvalidOperationException("The signal subscription ended before enough batches arrived.");
    }

    private static async Task<(IReadOnlyList<CurrentReportState> Snapshot, IReadOnlyList<ReportObservation> Live)> StreamReportsAsync(
        CommunicationClient client, StreamSelection selection, int batches, CancellationToken cancellationToken)
    {
        await using var subscription = await client.SubscribeReportsAsync(
            new SubscribeReportsRequest($"walkthrough-{Guid.NewGuid():N}", selection.ReportStreams),
            cancellationToken);
        var live = new List<ReportObservation>();
        var remaining = batches;
        await foreach (var batch in subscription.ReadAllAsync(cancellationToken))
        {
            live.AddRange(batch.Observations);
            if (--remaining == 0)
            {
                break;
            }
        }

        return remaining == 0
            ? (subscription.Snapshot?.States ?? [], live)
            : throw new InvalidOperationException("The report subscription ended before enough batches arrived.");
    }

    private static async Task<HistoryParent> ParentAsync(
        CommunicationClient client, string observationRef, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return await client.GetHistoryParentAsync(observationRef, cancellationToken);
            }
            catch (MoavApiException error) when (error.Code is "PARENT_PENDING" or "PARENT_UNKNOWN")
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
        }
    }

    // Follows cursors to the end. A result too large for the page bound is an error, never a silent truncation.
    private static async Task<IReadOnlyList<TObservation>> HistoryAsync<TKey, TObservation>(
        Func<string?, Task<HistoryResult<TKey, TObservation>>> query)
    {
        var observations = new List<TObservation>();
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var result = await query(cursor);
            observations.AddRange(result.Items.SelectMany(series => series.Items).Select(item => item.Observation));
            if (!result.HasMore)
            {
                return observations;
            }

            cursor = result.NextCursor ?? throw new InvalidOperationException("History has more pages but no cursor.");
        }

        throw new InvalidOperationException("History is larger than this example reads; narrow the window.");
    }

    private static async Task<RequestDetail> OperateAsync(
        CommunicationClient client,
        CatalogManifest catalog,
        IReadOnlyList<OperationDescriptor> operations,
        StreamSelection selection,
        string capability,
        JsonElement input,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var (operation, entityId) = Selection.SelectOperation(catalog, operations, selection.Report.ProviderId, capability);
        // One key per logical submission: the SDK reuses it for every retry of this request.
        var request = new SubmitRequest(
            operation.ProviderId, operation.Id, operation.Version, Guid.NewGuid().ToString("N"), input, entityId);
        await using var handle = await client.SubmitAsync(request, cancellationToken);
        var detail = await handle.WaitAsync(cancellationToken);
        log($"Operation '{operation.Id}' finished: {detail.Status}.");
        return detail;
    }

    private static string Timestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
