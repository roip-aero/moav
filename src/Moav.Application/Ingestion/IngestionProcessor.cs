using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Moav.Application.Catalog;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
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
/// The single ordered processor (contracts.md "Processing order"). Uses the receipt time stamped at admission and assigns
/// the occurrence reference and a per-runtime monotonic ingestion sequence in channel order; validates atomically
/// (schema, logical value types, declared timestamps); detects duplicates; extracts declared signals by JSON Pointer; and
/// commits report and signal state to <see cref="LiveState"/>. Invalid reports change no state. Not thread-safe by design:
/// exactly one caller drives <see cref="Process(AdmittedReport)"/> (normally <see cref="RunAsync"/>).
/// </summary>
public sealed class IngestionProcessor
{
    private readonly CompiledCatalog catalog;
    private readonly LiveState live;
    private readonly TimeProvider time;
    private readonly IngestionOptions options;
    private readonly IngestionDiagnostics diagnostics;
    private readonly IngestionMetrics? metrics;
    private readonly HistoryRecorder? recorder;
    private readonly DuplicateWindow duplicates;
    private readonly Action<string>? rejectionWarning;
    private long? lastWarning;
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
        IngestionMetrics? metrics = null,
        HistoryRecorder? recorder = null,
        Action<string>? rejectionWarning = null)
    {
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.live = live ?? throw new ArgumentNullException(nameof(live));
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        ArgumentException.ThrowIfNullOrEmpty(gatewaySessionId);
        GatewaySessionId = gatewaySessionId;
        this.metrics = metrics;
        this.recorder = recorder;
        this.rejectionWarning = rejectionWarning;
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

    /// <summary>Processes admitted reports from <paramref name="reader"/> in order until it completes or cancellation.</summary>
    public async Task RunAsync(ChannelReader<AdmittedReport> reader, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        await foreach (var admitted in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Process(admitted);
        }
    }

    /// <summary>Stamps <paramref name="report"/> with the current time and processes it. Convenience for tests.</summary>
    public ProcessResult Process(IncomingReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return Process(new AdmittedReport(report, time.GetUtcNow()));
    }

    /// <summary>Processes one admitted report. Exposed for deterministic tests; production uses <see cref="RunAsync"/>.</summary>
    public ProcessResult Process(AdmittedReport admitted)
    {
        ArgumentNullException.ThrowIfNull(admitted);
        var report = admitted.Report;

        // Step 1: receipt time was stamped at admission; sequence and reference follow channel (= admission) order.
        // Gateway fields are never taken from providers.
        var receivedAt = admitted.ReceivedAt;
        var ingestionSequence = ++sequence;
        var observationRef = string.Create(CultureInfo.InvariantCulture, $"occ-{GatewaySessionId}-{ingestionSequence}");
        metrics?.Received(MetricLabel(report.ProviderId), time.GetUtcNow() - receivedAt);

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
        try
        {
            if (Encoding.UTF8.GetByteCount(raw) > options.MaxReportBytes || ExceedsDepthOrThrowOnInvalidText(report.Data, options.MaxDepth))
            {
                return Reject(report, receivedAt, IngestionCodes.PayloadTooLarge, $"Payload exceeds {options.MaxReportBytes} bytes or depth {options.MaxDepth}.");
            }
        }
        catch (InvalidOperationException)
        {
            // JsonElement defers decoding escaped surrogates until a property name or string is read.
            return Reject(report, receivedAt, IngestionCodes.InvalidValue, "Invalid Unicode in JSON property name or string.");
        }

        if (plan.Schema.Validate(report.Data) is { } violation)
        {
            return Reject(report, receivedAt, IngestionCodes.SchemaViolation, violation);
        }

        // Declared values must match their logical types and declared timestamps must be valid, before the duplicate
        // window is touched: a rejected report never poisons duplicate detection.
        var resolved = new ResolvedSignal[plan.Signals.Count];
        for (var i = 0; i < plan.Signals.Count; i++)
        {
            var signal = plan.Signals[i];
            var resolution = signal.ValuePointer.Resolve(report.Data, out var element);
            if (resolution == PointerResolution.Present && !SignalValueValidator.IsValid(signal.Descriptor, element))
            {
                return Reject(report, receivedAt, IngestionCodes.InvalidValue,
                    $"Signal '{signal.Descriptor.Id}' value does not match logical type {signal.Descriptor.ValueType}.");
            }

            DateTimeOffset? signalTime = null;
            if (signal.TimestampPointer is { } tsPointer && tsPointer.Resolve(report.Data, out var tsElement) == PointerResolution.Present)
            {
                if (tsElement.ValueKind != JsonValueKind.String || !UtcTimestamp.TryParse(tsElement.GetString(), out var parsed))
                {
                    return Reject(report, receivedAt, IngestionCodes.InvalidTimestamp,
                        $"Signal '{signal.Descriptor.Id}' timestamp is not a valid UTC timestamp.");
                }

                signalTime = parsed;
            }

            resolved[i] = new ResolvedSignal(signal, resolution, element, signalTime);
        }

        // Step 4: duplicate identity within the bounded window. Identical values alone never imply duplication.
        var flags = report.SourceTimestamp is null ? ObservationFlags.SourceTimeUnavailable : ObservationFlags.None;
        if (!string.IsNullOrEmpty(report.ObservationId))
        {
            var identity = new ObservationIdentity(report.ProviderId, report.SourceSessionId, report.EntityId, report.ReportId, report.ObservationId);
            switch (duplicates.Check(identity, Fingerprint(report)))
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

        var label = MetricLabel(report.ProviderId);
        if (flags.HasFlag(ObservationFlags.Duplicate))
        {
            Interlocked.Increment(ref duplicateCount);
            metrics?.Duplicate(label);
        }

        var occurrence = new ReportObservation(
            report.ProviderId, report.EntityId, report.ReportId, catalog.Revision, report.SchemaVersion, report.SourceSessionId,
            report.ObservationId, GatewaySessionId, ingestionSequence, observationRef, report.SourceTimestamp, receivedAt,
            report.Data, Validity.Valid, flags);

        // Step 3: extract declared signals only.
        var extracted = new List<SignalObservation>(resolved.Length);
        foreach (var signal in resolved)
        {
            extracted.Add(Extract(signal, report, occurrence, flags));
        }

        metrics?.Extracted(label, extracted.Count);

        // Step 5: commit report and signal state together at the ingestion boundary, and route live.
        var committed = live.Commit(occurrence, extracted, admitted.SyntheticSessionGeneration);
        recorder?.Offer(new AcceptedOccurrence(committed.Report, committed.Signals, admitted.SyntheticSessionGeneration));
        var late = committed.Signals.Count(o => o.Flags.HasFlag(ObservationFlags.OutOfOrder));
        if (late > 0)
        {
            Interlocked.Add(ref outOfOrder, late);
            metrics?.OutOfOrder(label, late);
        }

        Interlocked.Increment(ref accepted);
        metrics?.Accepted(label);
        return new ProcessResult(true, committed.Report, committed.Signals, null);
    }

    private static SignalObservation Extract(ResolvedSignal resolved, IncomingReport report, ReportObservation occurrence, ObservationFlags reportFlags)
    {
        var descriptor = resolved.Plan.Descriptor;
        var element = resolved.Element;
        var availability = resolved.Resolution switch
        {
            PointerResolution.Present => Availability.Present,
            PointerResolution.Null => Availability.Null,
            _ => Availability.Absent,
        };

        // Prefer a declared (already validated) per-signal timestamp, otherwise report time; preserve source and
        // receipt independently.
        var flags = reportFlags & ObservationFlags.Duplicate;
        var sourceTime = resolved.SignalTime ?? report.SourceTimestamp;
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
        if (descriptor.ExpectedRange is not { } range || !SignalValueValidator.TryGetExactNumber(descriptor, element, out var number))
        {
            return false;
        }

        // Exact comparison: no conversion of the value to double (the bounds are exact binary values).
        return (range.Minimum is { } min && number.CompareTo(ExactDecimal.FromDouble(min)) < 0) ||
               (range.Maximum is { } max && number.CompareTo(ExactDecimal.FromDouble(max)) > 0);
    }

    private static string Fingerprint(IncomingReport report)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(report.SourceTimestamp is { } ts ? UtcTimestamp.ToWire(ts) : null);
            WriteCanonical(writer, report.Data);
            writer.WriteEndArray();
        }

        return Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// True when <paramref name="root"/> nests containers deeper than <paramref name="maxDepth"/>. Iterative, and stops at
    /// the first container beyond the limit, so an arbitrarily deep provider element can never exhaust the stack.
    /// </summary>
    private static bool ExceedsDepthOrThrowOnInvalidText(JsonElement root, int maxDepth)
    {
        var pending = new Stack<(JsonElement Element, int Depth)>();
        pending.Push((root, 0));
        while (pending.TryPop(out var item))
        {
            var (element, depth) = item;
            if (element.ValueKind == JsonValueKind.String)
            {
                _ = element.GetString();
            }

            if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                continue;
            }

            // A container at this level makes the payload depth + 1 deep.
            if (depth + 1 > maxDepth)
            {
                return true;
            }

            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    pending.Push((property.Value, depth + 1));
                }
            }
            else
            {
                foreach (var child in element.EnumerateArray())
                {
                    pending.Push((child, depth + 1));
                }
            }
        }

        return false;
    }

    /// <summary>Metric label for an origin: undeclared provider IDs collapse to one value to bound cardinality.</summary>
    private string MetricLabel(string providerId) => catalog.HasSource(providerId) ? providerId : IngestionMetrics.UnknownProvider;

    private ProcessResult Reject(IncomingReport report, DateTimeOffset at, string code, string detail)
    {
        Interlocked.Increment(ref rejected);
        metrics?.Rejected(MetricLabel(report.ProviderId), code);
        diagnostics.Record(new IngestionDiagnostic(at, code, report.ProviderId, report.ReportId, report.EntityId, report.ObservationId, detail));
        if (rejectionWarning is not null)
        {
            var now = time.GetTimestamp();
            if (lastWarning is null || time.GetElapsedTime(lastWarning.Value, now) >= TimeSpan.FromMinutes(1))
            {
                lastWarning = now;
                rejectionWarning(code);
            }
        }

        return new ProcessResult(false, null, [], code);
    }

    private readonly record struct ResolvedSignal(SignalPlan Plan, PointerResolution Resolution, JsonElement Element, DateTimeOffset? SignalTime);
}
