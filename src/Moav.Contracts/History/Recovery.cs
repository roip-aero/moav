using System.Text.Json.Serialization;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;

namespace Moav.Contracts.History;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecoveryQuery(HistoryPosition After, HistoryPosition? Through = null, int Limit = 10_000);

public sealed record HistoryOccurrence(HistoryPosition Position, ReportObservation Report, IReadOnlyList<SignalObservation> Signals);
public sealed record RecoveryResult(HistoryPosition Through, IReadOnlyList<HistoryOccurrence> Items, bool HasMore);
public sealed record HistoryParent(HistoryOccurrence Item, ReportDescriptor Definition, SchemaDescriptor Schema);
