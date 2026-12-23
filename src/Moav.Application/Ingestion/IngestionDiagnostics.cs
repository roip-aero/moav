namespace Moav.Application.Ingestion;

/// <summary>Bounded diagnostic of a rejected or conflicting report. Never contains payload data.</summary>
public sealed record IngestionDiagnostic(
    DateTimeOffset At,
    string Code,
    string ProviderId,
    string ReportId,
    string? EntityId,
    string? ObservationId,
    string Detail);

/// <summary>Counters of the ingestion path.</summary>
public sealed record IngestionCounters(
    long Accepted,
    long Rejected,
    long Duplicates,
    long IdentityConflicts,
    long OutOfOrder,
    long DuplicateWindowEvictions);

/// <summary>Diagnostic codes for rejected reports.</summary>
public static class IngestionCodes
{
    /// <summary>Report definition unknown for the origin.</summary>
    public const string UnknownReport = "UNKNOWN_REPORT";

    /// <summary>Entity missing, unexpected or undeclared.</summary>
    public const string InvalidEntity = "INVALID_ENTITY";

    /// <summary>Schema version differs from the catalog.</summary>
    public const string SchemaVersionMismatch = "SCHEMA_VERSION_MISMATCH";

    /// <summary>Payload larger or deeper than allowed.</summary>
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";

    /// <summary>Payload violates the report schema.</summary>
    public const string SchemaViolation = "SCHEMA_VIOLATION";

    /// <summary>A declared signal value contradicts its descriptor's logical type.</summary>
    public const string InvalidValue = "INVALID_VALUE";

    /// <summary>A declared per-signal timestamp is present but not a valid UTC timestamp.</summary>
    public const string InvalidTimestamp = "INVALID_TIMESTAMP";

    /// <summary>A repeated observation identity carried different content.</summary>
    public const string IdentityConflict = "IDENTITY_CONFLICT";
}

/// <summary>Thread-safe bounded ring of recent diagnostics. Retained identifiers and detail are truncated to <see cref="MaxFieldLength"/>.</summary>
public sealed class IngestionDiagnostics
{
    /// <summary>Maximum retained length of each identifier and of the detail text.</summary>
    public const int MaxFieldLength = 256;

    private readonly object sync = new();
    private readonly Queue<IngestionDiagnostic> recent = new();
    private readonly int capacity;

    /// <summary>Creates a ring holding at most <paramref name="capacity"/> entries.</summary>
    public IngestionDiagnostics(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
    }

    /// <summary>Total diagnostics recorded, including those no longer retained.</summary>
    public long Total { get; private set; }

    /// <summary>Number of diagnostics displaced by newer entries.</summary>
    public long Evicted
    {
        get
        {
            lock (sync)
            {
                return Total - recent.Count;
            }
        }
    }

    /// <summary>Records a diagnostic, evicting the oldest when full.</summary>
    public void Record(IngestionDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var bounded = diagnostic with
        {
            ProviderId = Bound(diagnostic.ProviderId),
            ReportId = Bound(diagnostic.ReportId),
            EntityId = BoundOptional(diagnostic.EntityId),
            ObservationId = BoundOptional(diagnostic.ObservationId),
            Detail = Bound(diagnostic.Detail),
        };
        lock (sync)
        {
            if (recent.Count >= capacity)
            {
                recent.Dequeue();
            }

            recent.Enqueue(bounded);
            Total++;
        }
    }

    private static string Bound(string value) => value.Length <= MaxFieldLength ? value : value[..MaxFieldLength];

    private static string? BoundOptional(string? value) => value is null ? null : Bound(value);

    /// <summary>Most recent diagnostics, oldest first.</summary>
    public IReadOnlyList<IngestionDiagnostic> Recent()
    {
        lock (sync)
        {
            return [.. recent];
        }
    }
}
