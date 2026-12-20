namespace Moav.Domain.Identity;

/// <summary>Source identity of an observation used for duplicate detection (contracts.md "Processing order" step 4).</summary>
public readonly record struct ObservationIdentity(string ProviderId, string? SourceSessionId, string? EntityId, string ReportId, string ObservationId);

/// <summary>Outcome of checking an observation identity.</summary>
public enum DuplicateCheck
{
    /// <summary>First occurrence within the window.</summary>
    New,

    /// <summary>Same identity and same content as an earlier occurrence.</summary>
    Duplicate,

    /// <summary>Same identity with different content. Treated as a duplicate and raises a diagnostic.</summary>
    Conflict,
}

/// <summary>
/// Bounded FIFO window of recently admitted observation identities. Identical values alone never imply duplication:
/// only a repeated non-empty provider observation ID within the same origin, session, entity and report does.
/// Not thread-safe: owned by the single ordered processor.
/// </summary>
public sealed class DuplicateWindow
{
    private readonly int capacity;
    private readonly Dictionary<ObservationIdentity, string> fingerprints = [];
    private readonly Queue<ObservationIdentity> order = new();

    /// <summary>Creates a window holding at most <paramref name="capacity"/> identities.</summary>
    public DuplicateWindow(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
    }

    /// <summary>Identities evicted so far. Duplicates of evicted identities can no longer be detected.</summary>
    public long Evicted { get; private set; }

    /// <summary>Current number of remembered identities.</summary>
    public int Count => fingerprints.Count;

    /// <summary>Checks and records <paramref name="identity"/> with a content <paramref name="fingerprint"/>.</summary>
    public DuplicateCheck Check(ObservationIdentity identity, string fingerprint)
    {
        if (fingerprints.TryGetValue(identity, out var existing))
        {
            return string.Equals(existing, fingerprint, StringComparison.Ordinal) ? DuplicateCheck.Duplicate : DuplicateCheck.Conflict;
        }

        if (fingerprints.Count >= capacity)
        {
            fingerprints.Remove(order.Dequeue());
            Evicted++;
        }

        fingerprints.Add(identity, fingerprint);
        order.Enqueue(identity);
        return DuplicateCheck.New;
    }
}
