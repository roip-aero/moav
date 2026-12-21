namespace Moav.Provider.SyntheticUavA;

/// <summary>Synthetic production and diagnostic counters across all sessions of one provider instance.</summary>
/// <remarks>
/// Diagnostics only. Report content is deterministic, but how far production has progressed at a given moment, and how often
/// it had to wait, depend on how fast the reader consumes.
/// </remarks>
/// <param name="Emitted">Reports generated and buffered for the reader. None of them is ever skipped or discarded while running.</param>
/// <param name="BackpressureWaits">Times production found the buffer full and waited for the reader to make room.</param>
/// <param name="HealthHandlerFailures">
/// Exceptions thrown by <see cref="SyntheticUavAProvider.HealthChanged"/> subscribers. They are contained, never rethrown;
/// the latest is <see cref="SyntheticUavAProvider.LastHealthHandlerFailure"/>.
/// </param>
public sealed record SyntheticUavAStatistics(long Emitted, long BackpressureWaits, long HealthHandlerFailures);
