using Moav.Contracts.Catalog;

namespace Moav.Application.Requests.Execution;

/// <summary>Ceilings of request execution (requests.md "Transitions").</summary>
public sealed record RequestExecutionOptions
{
    /// <summary>Executions allowed at once, across all concurrency groups.</summary>
    public int Workers { get; init; } = 4;

    /// <summary>Queued requests allowed. Admission passes it to the ledger.</summary>
    public int MaximumPending { get; init; } = 100;

    /// <summary>Largest accepted result, as UTF-8 JSON.</summary>
    public int MaximumOutputBytes { get; init; } = 1024 * 1024;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Workers, 1, nameof(Workers));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumPending, 1, nameof(MaximumPending));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumOutputBytes, 1, nameof(MaximumOutputBytes));
    }
}

/// <summary>Total deadlines, measured from acceptance.</summary>
public static class RequestDeadlines
{
    /// <summary>Timeout of an operation that states no other.</summary>
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(30);

    /// <summary>Longest total deadline of any request.</summary>
    public static readonly TimeSpan Maximum = TimeSpan.FromMilliseconds(OperationTimeout.CeilingMs);

    /// <summary>The deadline admission commits for a submission.</summary>
    /// <param name="acceptedAt">Acceptance time.</param>
    /// <param name="timeout">Bounds of the operation; null applies <see cref="Default"/> and <see cref="Maximum"/>.</param>
    /// <param name="timeoutMs">Requested timeout, or null for the operation default.</param>
    /// <exception cref="ArgumentOutOfRangeException">The requested timeout is outside the bounds.</exception>
    public static DateTimeOffset Resolve(DateTimeOffset acceptedAt, OperationTimeout? timeout, int? timeoutMs)
    {
        var minimum = timeout?.MinimumMs ?? 1;
        var maximum = Math.Min(timeout?.MaximumMs ?? OperationTimeout.CeilingMs, OperationTimeout.CeilingMs);
        if (timeoutMs is { } requested && (requested < minimum || requested > maximum))
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), requested, $"The timeout must be between {minimum} and {maximum} ms.");
        }

        return acceptedAt.AddMilliseconds(timeoutMs ?? timeout?.DefaultMs ?? (int)Default.TotalMilliseconds);
    }
}

/// <summary>What a cancellation call did.</summary>
public enum CancellationDisposition
{
    /// <summary>This call committed the cancellation (or found the deadline passed and committed that).</summary>
    Accepted,

    /// <summary>The request is terminal or already cancelling; its current state is returned.</summary>
    Unchanged,

    /// <summary>The running operation does not support cancellation (<c>REQUEST_NOT_CANCELLABLE</c>).</summary>
    NotCancellable,

    /// <summary>No such request.</summary>
    NotFound,
}

/// <summary>Result of a cancellation call.</summary>
/// <param name="Disposition">What happened.</param>
/// <param name="Request">The request after the call; null when not found.</param>
public sealed record CancellationOutcome(CancellationDisposition Disposition, Abstractions.StoredRequest? Request = null);
