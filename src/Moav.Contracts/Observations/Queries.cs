using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Observations;

/// <summary>Body of <c>POST /api/v1/current/signals/query</c>: an explicit list of signal streams.</summary>
public sealed record CurrentSignalsQuery(IReadOnlyList<StreamKey> Streams)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<StreamKey> Streams { get; init => field = Snapshot.List(value); } = Snapshot.List(Streams);
}

/// <summary>Result of a current signal query, including unavailable and never-received streams.</summary>
public sealed record CurrentSignalsResult(
    string GatewaySessionId,
    string CatalogRevision,
    IReadOnlyList<CurrentSignalState> Items)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<CurrentSignalState> Items { get; init => field = Snapshot.List(value); } = Snapshot.List(Items);
}

/// <summary>Body of <c>POST /api/v1/current/reports/query</c>: an explicit list of report streams.</summary>
public sealed record CurrentReportsQuery(IReadOnlyList<ReportKey> Streams)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<ReportKey> Streams { get; init => field = Snapshot.List(value); } = Snapshot.List(Streams);
}

/// <summary>Result of a current report query. Streams without state are listed with no latest report.</summary>
public sealed record CurrentReportsResult(
    string GatewaySessionId,
    string CatalogRevision,
    IReadOnlyList<CurrentReportState> Items)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<CurrentReportState> Items { get; init => field = Snapshot.List(value); } = Snapshot.List(Items);
}

/// <summary>A page of a searchable collection.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor, bool HasMore, string? Revision)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<T> Items { get; init => field = Snapshot.List(value); } = Snapshot.List(Items);
}

/// <summary>Latest eligible report, absent for a stream with no current state.</summary>
public sealed record CurrentReportState(string ProviderId, string? EntityId, string ReportId, ReportObservation? Latest);
