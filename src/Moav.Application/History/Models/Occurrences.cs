using System.Collections.Immutable;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Application.History.Models;

/// <summary>The processor supplies every declared signal after final quality and session ordering decisions.</summary>
public sealed class AcceptedOccurrence
{
    public AcceptedOccurrence(ReportObservation report, IEnumerable<SignalObservation> signals, long? syntheticSessionGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.ObservationRef);
        if (report.Validity == Validity.Invalid || report.SchemaVersion < 1)
        {
            throw new ArgumentException("Expected an accepted report with a schema version.", nameof(report));
        }

        Report = report;
        Signals = signals.ToImmutableArray();
        SyntheticSessionGeneration = syntheticSessionGeneration;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in Signals)
        {
            if (s.ProviderId != report.ProviderId || s.EntityId != report.EntityId || s.ReportId != report.ReportId ||
                s.ObservationRef != report.ObservationRef || s.CatalogRevision != report.CatalogRevision ||
                s.GatewaySessionId != report.GatewaySessionId || s.IngestionSequence != report.IngestionSequence ||
                s.ReceivedTimestamp != report.ReceivedTimestamp || s.Validity != report.Validity || !ids.Add(s.SignalId))
            {
                throw new ArgumentException("Signals must be distinct children of this report.", nameof(signals));
            }
        }
    }

    public ReportObservation Report { get; }
    public ImmutableArray<SignalObservation> Signals { get; }
    public long? SyntheticSessionGeneration { get; }
}

/// <summary>Only the issuing adapter interprets Token. Never compare tokens to determine order.</summary>
public sealed record StoragePosition(string Lineage, string Token);
public sealed record CommittedOccurrence(StoragePosition Position, AcceptedOccurrence Occurrence);
public enum PositionStatus { Available, Expired, Foreign, Invalid }

/// <summary>Read (After, Through] in durable order. Null After starts at the oldest retained occurrence.</summary>
public sealed record RecoveryRequest(StoragePosition? After, StoragePosition Through, int Limit = 10_000);
public sealed record RecoveryPage(PositionStatus Status, StoragePosition Through, ImmutableArray<CommittedOccurrence> Items, bool HasMore);
