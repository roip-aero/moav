using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Domain.State;

/// <summary>Result of offering an observation to a stream's current state.</summary>
public enum StateUpdate
{
    /// <summary>The observation became the latest eligible state.</summary>
    Applied,

    /// <summary>Duplicates never refresh current state.</summary>
    IgnoredDuplicate,

    /// <summary>Older than current state; preserved elsewhere, never rolls current state back.</summary>
    IgnoredLate,
}

/// <summary>
/// Current state of one signal stream. Not thread-safe: owned by the single ordered processor and read under its lock.
/// </summary>
/// <remarks>
/// Ordering uses effective time, with ingestion sequence breaking ties within a runtime. Clocks of different origins are
/// never compared because each cell belongs to one stream of one origin.
/// </remarks>
public sealed class SignalStateCell
{
    /// <summary>Most recent accepted arrival, including duplicates and late measurements.</summary>
    public SignalObservation? LastArrival { get; private set; }

    /// <summary>Latest eligible observation (present, explicit null or absent), or null if never received.</summary>
    public SignalObservation? Latest { get; private set; }

    /// <summary>Latest observation with a present, valid value. Retained when newer nulls or absences arrive.</summary>
    public SignalObservation? LastValid { get; private set; }

    /// <summary>
    /// Receipt time of the last applied measurement (availability present or explicit null), used for freshness.
    /// Absences never refresh it: a report omitting the measurement says nothing about its age.
    /// </summary>
    public DateTimeOffset? LastMeasurementReceived { get; private set; }

    /// <summary>
    /// Returns true when <paramref name="candidate"/> would be ordered before the current latest observation,
    /// i.e. it must be flagged <see cref="ObservationFlags.OutOfOrder"/>.
    /// </summary>
    public bool IsOutOfOrder(SignalObservation candidate, long firstSessionSequence = 0) =>
        Latest is { } latest && latest.IngestionSequence >= firstSessionSequence && Compare(candidate, latest) < 0;

    /// <summary>Applies <paramref name="observation"/> if it is eligible to become current state.</summary>
    public StateUpdate Offer(SignalObservation observation, long firstSessionSequence = 0)
    {
        ArgumentNullException.ThrowIfNull(observation);
        LastArrival = observation;
        if (observation.Flags.HasFlag(ObservationFlags.Duplicate))
        {
            return StateUpdate.IgnoredDuplicate;
        }

        if (observation.Validity != Validity.Valid || observation.Flags.HasFlag(ObservationFlags.OutOfOrder) ||
            IsOutOfOrder(observation, firstSessionSequence))
        {
            return StateUpdate.IgnoredLate;
        }

        Latest = observation;
        if (observation.Availability == Availability.Present)
        {
            LastValid = observation;
        }

        if (observation.Availability != Availability.Absent)
        {
            LastMeasurementReceived = observation.ReceivedTimestamp;
        }

        return StateUpdate.Applied;
    }

    /// <summary>Seal an unpublished replay at the new runtime's initial snapshot boundary.</summary>
    public void CompleteRestoration()
    {
        LastArrival = AtBoundary(LastArrival);
        Latest = AtBoundary(Latest);
        LastValid = AtBoundary(LastValid);

        static SignalObservation? AtBoundary(SignalObservation? item) =>
            item?.RestoredFrom is null ? item : item with { IngestionSequence = 0 };
    }

    private static int Compare(SignalObservation a, SignalObservation b)
    {
        var byTime = a.EffectiveTimestamp.CompareTo(b.EffectiveTimestamp);
        return byTime != 0 ? byTime : a.IngestionSequence.CompareTo(b.IngestionSequence);
    }
}
