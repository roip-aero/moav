namespace Moav.Load;

/// <summary>One observation of the gateway process, written by <see cref="GatewayHost"/> and read by the harness.</summary>
internal sealed record Sample
{
    /// <summary>Prefix of a sample line on the gateway child's standard output.</summary>
    public const string Prefix = "@@LOAD ";

    public DateTimeOffset At { get; init; }

    /// <summary>Seconds since the current provider session started; negative before it did.</summary>
    public double ProviderSeconds { get; init; } = -1;

    public long EpochTicks { get; init; }

    public long Offered { get; init; }

    public long Emitted { get; init; }

    public long Delayed { get; init; }

    public long PresentValues { get; init; }

    public long AbsentValues { get; init; }

    public Dictionary<string, double> Counters { get; init; } = [];

    public Dictionary<string, double> Gauges { get; init; } = [];

    public RecorderSample? Recorder { get; init; }

    public long WorkingSetBytes { get; init; }

    public long HeapBytes { get; init; }

    public long CommittedBytes { get; init; }

    public int Gen0 { get; init; }

    public int Gen1 { get; init; }

    public int Gen2 { get; init; }

    public double GcPauseMs { get; init; }

    public int Threads { get; init; }

    public int ThreadPoolThreads { get; init; }

    public long PendingWorkItems { get; init; }

    public long DatabaseBytes { get; init; }

    public long WalBytes { get; init; }

    /// <summary>Server-side durations in milliseconds recorded since the previous sample, by instrument and label.</summary>
    public Dictionary<string, List<double>> ServerMs { get; init; } = [];

    /// <summary>True for the sample written as the stop is requested, before the host starts stopping.</summary>
    public bool Stopping { get; init; }

    /// <summary>True for the last sample, written after the host stopped.</summary>
    public bool Final { get; init; }

    public double Counter(string name) => Counters.GetValueOrDefault(name);
}

internal sealed record RecorderSample(long Accepted, long Committed, long Lost, long Unresolved, int Depth, double LagMs, long Retries, long Failures);
