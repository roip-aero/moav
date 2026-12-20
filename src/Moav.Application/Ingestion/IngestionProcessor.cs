using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Moav.Application.Catalog;
using Moav.Application.Live;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Domain.Extraction;
using Moav.Domain.Identity;
using Moav.Provider.Abstractions;

namespace Moav.Application.Ingestion;

/// <summary>Outcome of processing one incoming report.</summary>
/// <param name="Accepted">True when the report was admitted to current state and live delivery.</param>
/// <param name="Report">The admitted report occurrence (null when rejected).</param>
/// <param name="Signals">Extracted signal observations with final flags (empty when rejected).</param>
/// <param name="RejectionCode">Diagnostic code when rejected.</param>
public sealed record ProcessResult(bool Accepted, ReportObservation? Report, IReadOnlyList<SignalObservation> Signals, string? RejectionCode);

/// <summary>
/// The single ordered processor (contracts.md "Processing order"). Stamps receipt time, occurrence reference and a
/// per-runtime monotonic ingestion sequence; validates atomically; detects duplicates; extracts declared signals by JSON
/// Pointer; and commits to <see cref="LiveState"/>. Invalid reports change no state. Not thread-safe by design:
/// exactly one caller drives <see cref="Process"/> (normally <see cref="RunAsync"/>).
/// </summary>
public sealed class IngestionProcessor
{
    private readonly CompiledCatalog catalog;
    private readonly LiveState live;
    private readonly TimeProvider time;
    private readonly IngestionOptions options;
    private readonly IngestionDiagnostics diagnostics;
    private readonly IngestionMetrics? metrics;
    private readonly DuplicateWindow duplicates;
    private long sequence;
    private long accepted;
    private long rejected;
    private long duplicateCount;
    private long conflicts;
    private long outOfOrder;

    /// <summary>Creates the processor for one gateway runtime session.</summary>
    public IngestionProcessor(
        CompiledCatalog catalog,
        LiveState live,
        TimeProvider time,
        IngestionOptions options,
        IngestionDiagnostics diagnostics,
        string gatewaySessionId,
        IngestionMetrics? metrics = null)
    {
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.live = live ?? throw new ArgumentNullException(nameof(live));
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        ArgumentException.ThrowIfNullOrEmpty(gatewaySessionId);
        GatewaySessionId = gatewaySessionId;
        this.metrics = metrics;
        duplicates = new DuplicateWindow(options.DuplicateWindow);
    }

    /// <summary>Gateway runtime session stamped on every occurrence.</summary>
    public string GatewaySessionId { get; }

    /// <summary>Snapshot of the counters.</summary>
    public IngestionCounters Counters => new(
        Interlocked.Read(ref accepted),
        Interlocked.Read(ref rejected),
        Interlocked.Read(ref duplicateCount),
        Interlocked.Read(ref conflicts),
        Interlocked.Read(ref outOfOrder),
        duplicates.Evicted);

    /// <summary>Processes reports from <paramref name="reader"/> in order until it completes or cancellation.</summary>
    public async Task RunAsync(ChannelReader<IncomingReport> reader, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        await foreach (var report in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Process(report);
        }
    }

    /// <summary>Processes one report. Exposed for deterministic tests; production uses <see cref="RunAsync"/>.</summary>
    public ProcessResult Process(IncomingReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        // Step 1: stamp. Gateway fields are never taken from providers.
        var receivedAt = time.GetUtcNow();
        var ingestionSequence = ++sequence;
        var observationRef = string.Create(CultureInfo.InvariantCulture, $"occ-{GatewaySessionId}-{ingestionSequence}");

        // Step 2: resolve the prepared plan and validate the complete snapshot atomically.
        if (!catalog.TryGetReport(report.ProviderId, report.ReportId, out var plan))
        {
            return Reject(report, receivedAt, IngestionCodes.UnknownReport, $"Report '{report.ReportId}' is not declared by '{report.ProviderId}'.");
        }

        if (plan.Descriptor.EntityScoped)
        {
            if (report.EntityId is null || !catalog.HasEntity(report.ProviderId, report.EntityId))
            {
                return Reject(report, receivedAt, IngestionCodes.InvalidEntity, "Entity-scoped report requires a declared entity of its origin.");
            }
        }
        else if (report.EntityId is not null)
        {
            return Reject(report, receivedAt, IngestionCodes.InvalidEntity, "Source-level report must not name an entity.");
        }

        if (report.SchemaVersion != plan.Descriptor.SchemaVersion)
        {
            return Reject(report, receivedAt, IngestionCodes.SchemaVersionMismatch,
                $"Schema version {report.SchemaVersion} does not match catalog version {plan.Descriptor.SchemaVersion}.");
        }

        var raw = report.Data.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > options.MaxReportBytes || Depth(report.Data, 0) > options.MaxDepth)
        {
            return Reject(report, receivedAt, IngestionCodes.PayloadTooLarge, $"Payload exceeds {options.MaxReportBytes} bytes or depth {options.MaxDepth}.");
        }

        if (plan.Schema.Validate(report.Data) is { } violation)
        {
            return Reject(report, receivedAt, IngestionCodes.SchemaViolation, violation);
        }

        // Step 4: duplicate identity within the bounded window. Identical values alone never imply duplication.
        var flags = report.SourceTimestamp is null ? ObservationFlags.SourceTimeUnavailable : ObservationFlags.None;
        if (!string.IsNullOrEmpty(report.ObservationId))
        {
            var identity = new ObservationIdentity(report.ProviderId, report.SourceSessionId, report.EntityId, report.ReportId, report.ObservationId);
            switch (duplicates.Check(identity, Fingerprint(raw, report.SourceTimestamp)))
            {
                case DuplicateCheck.Duplicate:
                    flags |= ObservationFlags.Duplicate;
                    break;
                case DuplicateCheck.Conflict:
                    flags |= ObservationFlags.Duplicate;
                    Interlocked.Increment(ref conflicts);
                    diagnostics.Record(new IngestionDiagnostic(receivedAt, IngestionCodes.IdentityConflict, report.ProviderId, report.ReportId,
                        report.EntityId, report.ObservationId, "Repeated observation identity with different content."));
                    break;
            }
        }

        if (flags.HasFlag(ObservationFlags.Duplicate))
        {
            Interlocked.Increment(ref duplicateCount);
            metrics?.Duplicate(report.ProviderId);
        }

        var occurrence = new ReportObservation(
            report.ProviderId, report.EntityId, report.ReportId, catalog.Revision, report.SchemaVersion, report.SourceSessionId,
            report.ObservationId, GatewaySessionId, ingestionSequence, observationRef, report.SourceTimestamp, receivedAt,
            report.Data, Validity.Valid, flags);

        // Step 3: extract declared signals only.
        var extracted = new List<SignalObservation>(plan.Signals.Count);
        foreach (var signal in plan.Signals)
        {
            extracted.Add(Extract(signal, report, occurrence, flags));
        }

        // Step 5: commit to current state and live routing at the ingestion boundary.
        var committed = live.Commit(ingestionSequence, extracted);
        var late = committed.Count(o => o.Flags.HasFlag(ObservationFlags.OutOfOrder));
        if (late > 0)
        {
            Interlocked.Add(ref outOfOrder, late);
            metrics?.OutOfOrder(report.ProviderId, late);
        }

        Interlocked.Increment(ref accepted);
        metrics?.Accepted(report.ProviderId);
        return new ProcessResult(true, occurrence, committed, null);
    }

    private static SignalObservation Extract(SignalPlan signal, IncomingReport report, ReportObservation occurrence, ObservationFlags reportFlags)
    {
        var descriptor = signal.Descriptor;
        var resolution = signal.ValuePointer.Resolve(report.Data, out var element);
        var availability = resolution switch
        {
            PointerResolution.Present => Availability.Present,
            PointerResolution.Null => Availability.Null,
            _ => Availability.Absent,
        };

        // Prefer a declared per-signal timestamp, otherwise report time; preserve source and receipt independently.
        var flags = reportFlags & ObservationFlags.Duplicate;
        var sourceTime = report.SourceTimestamp;
        if (signal.TimestampPointer is { } tsPointer &&
            tsPointer.Resolve(report.Data, out var tsElement) == PointerResolution.Present &&
            tsElement.ValueKind == JsonValueKind.String &&
            UtcTimestamp.TryParse(tsElement.GetString(), out var signalTime))
        {
            sourceTime = signalTime;
        }

        if (sourceTime is null)
        {
            flags |= ObservationFlags.SourceTimeUnavailable;
        }

        if (availability == Availability.Present && IsOutsideExpectedRange(descriptor, element))
        {
            flags |= ObservationFlags.OutsideExpectedRange;
        }

        JsonElement? value = availability switch
        {
            Availability.Present => element,
            Availability.Null => element,
            _ => null,
        };

        return new SignalObservation(
            descriptor.ProviderId, report.EntityId, descriptor.Id, descriptor.ReportId, occurrence.ObservationRef, occurrence.CatalogRevision,
            occurrence.GatewaySessionId, occurrence.IngestionSequence, sourceTime, occurrence.ReceivedTimestamp,
            sourceTime ?? occurrence.ReceivedTimestamp, value, availability, Validity.Valid, flags);
    }

    private static bool IsOutsideExpectedRange(SignalDescriptor descriptor, JsonElement element)
    {
        if (descriptor.ExpectedRange is not { } range || element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var number))
        {
            return false;
        }

        return (range.Minimum is { } min && number < min) || (range.Maximum is { } max && number > max);
    }

    private static string Fingerprint(string raw, DateTimeOffset? sourceTimestamp)
    {
        var text = sourceTimestamp is { } ts ? UtcTimestamp.ToWire(ts) + "|" + raw : "|" + raw;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static int Depth(JsonElement element, int depth) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Select(p => Depth(p.Value, depth + 1)).DefaultIfEmpty(depth + 1).Max(),
        JsonValueKind.Array => element.EnumerateArray().Select(e => Depth(e, depth + 1)).DefaultIfEmpty(depth + 1).Max(),
        _ => depth,
    };

    private ProcessResult Reject(IncomingReport report, DateTimeOffset at, string code, string detail)
    {
        Interlocked.Increment(ref rejected);
        metrics?.Rejected(report.ProviderId, code);
        diagnostics.Record(new IngestionDiagnostic(at, code, report.ProviderId, report.ReportId, report.EntityId, report.ObservationId, detail));
        return new ProcessResult(false, null, [], code);
    }
}
