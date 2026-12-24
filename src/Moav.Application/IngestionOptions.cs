namespace Moav.Application;

/// <summary>Bounded resources of the ingestion path and live delivery (operations.md "Resource ceilings").</summary>
public sealed class IngestionOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Ingestion";

    /// <summary>Capacity of the provider-to-processor channel. Cooperative producers wait when it is full.</summary>
    public int ChannelCapacity { get; set; } = 1024;

    /// <summary>Number of recent observation identities remembered for duplicate detection.</summary>
    public int DuplicateWindow { get; set; } = 10_000;

    /// <summary>Number of rejected-report diagnostics retained.</summary>
    public int DiagnosticCapacity { get; set; } = 100;

    /// <summary>Maximum serialized size of one incoming report payload in bytes (256 KiB).</summary>
    public int MaxReportBytes { get; set; } = 256 * 1024;

    /// <summary>Maximum nesting depth of a report payload or schema.</summary>
    public int MaxDepth { get; set; } = 32;

    /// <summary>Maximum signal streams in one subscription (interactive profile).</summary>
    public int MaxSignalStreamsPerSubscription { get; set; } = 500;

    public int MaxReportStreamsPerSubscription { get; set; } = 50;

    /// <summary>Capacity of one subscription's outbound queue. Overflow drops the oldest item and records a gap.</summary>
    public int SubscriptionQueueCapacity { get; set; } = 10_000;

    /// <summary>Throws when a value is outside its valid range.</summary>
    public void Validate()
    {
        static void Positive(int value, string name)
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(name, value, $"{SectionName}:{name} must be positive.");
            }
        }

        Positive(ChannelCapacity, nameof(ChannelCapacity));
        Positive(DuplicateWindow, nameof(DuplicateWindow));
        Positive(DiagnosticCapacity, nameof(DiagnosticCapacity));
        Positive(MaxReportBytes, nameof(MaxReportBytes));
        Positive(MaxDepth, nameof(MaxDepth));
        Positive(MaxSignalStreamsPerSubscription, nameof(MaxSignalStreamsPerSubscription));
        Positive(MaxReportStreamsPerSubscription, nameof(MaxReportStreamsPerSubscription));
        Positive(SubscriptionQueueCapacity, nameof(SubscriptionQueueCapacity));
    }
}
