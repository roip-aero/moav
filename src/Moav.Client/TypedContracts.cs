using System.Text.Json;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;

namespace Moav.Client;

/// <summary>The schema identity and version a consumer was written against.</summary>
public sealed record SchemaReference(string SchemaId, int Version);

/// <summary>What a typed signal consumer expects: the logical type and the owning report's schema.</summary>
public sealed record SignalContract<T>(SignalType<T> Type, SchemaReference Schema);

/// <summary>
/// What a typed report consumer expects. Data is always validated against the full schema before it is deserialized to
/// <typeparamref name="T"/> with <see cref="SerializerOptions"/> (Moav JSON conventions when null).
/// </summary>
public sealed record ReportContract<T>(SchemaReference Schema, JsonSerializerOptions? SerializerOptions = null);

/// <summary>Outcome of a typed read.</summary>
public enum TypedReadOutcome
{
    /// <summary>A present, validated value.</summary>
    Value,

    /// <summary>The latest observation is an explicit null.</summary>
    Null,

    /// <summary>The latest observation did not carry the value.</summary>
    Absent,

    /// <summary>No observation was ever received.</summary>
    Unavailable,

    /// <summary>The signal is declared with another logical type. Nothing is coerced.</summary>
    TypeMismatch,

    /// <summary>The catalog's schema identity or version differs from the contract.</summary>
    SchemaMismatch,
}

/// <summary>A validated value with the times of its observation.</summary>
public sealed record TypedSample<T>(T Value, DateTimeOffset? SourceTimestamp, DateTimeOffset ReceivedTimestamp);

/// <summary>One typed signal reading.</summary>
/// <param name="Stream">The stream.</param>
/// <param name="Outcome">What was found.</param>
/// <param name="Latest">The dynamic latest observation, or null when unavailable or mismatched.</param>
/// <param name="Current">The value when <paramref name="Outcome"/> is <see cref="TypedReadOutcome.Value"/>.</param>
/// <param name="LastValid">The retained last valid value, when known.</param>
public sealed record TypedSignalReading<T>(
    StreamKey Stream,
    TypedReadOutcome Outcome,
    SignalObservation? Latest,
    TypedSample<T>? Current,
    TypedSample<T>? LastValid)
{
    /// <summary>The present value.</summary>
    /// <exception cref="InvalidOperationException">The outcome is not <see cref="TypedReadOutcome.Value"/>.</exception>
    public T Value => Current is { } sample ? sample.Value : throw new InvalidOperationException($"The reading has no value: {Outcome}.");
}

/// <summary>A schema-validated report.</summary>
public sealed record TypedReport<T>(ReportKey Stream, T Value, ReportObservation Observation);

/// <summary>
/// A typed current report read. <see cref="Report"/> is set only when <see cref="Outcome"/> is
/// <see cref="TypedReadOutcome.Value"/>.
/// </summary>
public sealed record TypedReportReading<T>(ReportKey Stream, TypedReadOutcome Outcome, TypedReport<T>? Report);

/// <summary>
/// A subscription that hands out only validated items. A payload that fails validation ends the enumeration with
/// <see cref="MoavValidationException"/> (or <see cref="MoavCompatibilityException"/> when the catalog changed
/// incompatibly) and releases the subscription; no item of that batch is delivered.
/// </summary>
public interface ITypedSubscription<TItem> : IAsyncDisposable
{
    /// <summary>State of the underlying handle.</summary>
    SubscriptionStatus Status { get; }

    /// <summary>Why the handle was interrupted or faulted.</summary>
    Exception? Failure { get; }

    /// <summary>Completes when the handle reaches a terminal status.</summary>
    Task Completion { get; }

    /// <summary>Outcome of the last historical restoration.</summary>
    RecoveryOutcome? LastRecovery { get; }

    /// <summary>The validated current snapshot; empty when none was requested or delivered.</summary>
    Task<IReadOnlyList<TItem>> ReadSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Validated live batches in arrival order.</summary>
    IAsyncEnumerable<IReadOnlyList<TItem>> ReadAllAsync(CancellationToken cancellationToken = default);
}
