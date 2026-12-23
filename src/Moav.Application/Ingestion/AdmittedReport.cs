using Moav.Provider.Abstractions;

namespace Moav.Application.Ingestion;

/// <summary>
/// A provider report stamped with its gateway receipt time at admission (contracts.md "Processing order" 1), before it
/// waits in the bounded channel. Queueing delay therefore never distorts receipt time, freshness or fallback ordering.
/// </summary>
/// <param name="Report">The immutable incoming report.</param>
/// <param name="ReceivedAt">Gateway receipt time, stamped when the pump took the report from its source.</param>
public sealed record AdmittedReport(IncomingReport Report, DateTimeOffset ReceivedAt)
{
    /// <summary>
    /// Explicit start marker from the trusted simulation controller. Increase per origin on each new
    /// source session, retaining the original generation on delayed starts. Ordinary arrivals omit it.
    /// </summary>
    public long? SyntheticSessionGeneration { get; init; }
}
