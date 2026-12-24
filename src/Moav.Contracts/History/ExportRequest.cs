using System.Text.Json.Serialization;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Contracts.History;

public enum ExportFormat { Csv, Zip }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExportRequest([property: JsonRequired] ExportFormat Format, IReadOnlyList<SignalKey> Streams,
    string From, string To, TimeBasis TimeBasis = TimeBasis.Source,
    QualityPolicy QualityPolicy = QualityPolicy.AllObservations)
{
    public ObservationFlags RequiredFlags { get; init; }
    public ObservationFlags ExcludedFlags { get; init; }
}
