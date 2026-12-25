namespace Moav.Provider.Benchmark;

/// <summary>
/// Cumulative counts of the benchmark source over every start. A run reached its rate only if
/// <see cref="Emitted"/> keeps up with <see cref="Offered"/> and nothing was <see cref="Delayed"/>.
/// </summary>
/// <param name="Offered">Reports the schedule made due, whether or not they could be produced.</param>
/// <param name="Emitted">Reports handed to the reader.</param>
/// <param name="Delayed">Due reports that had to wait because the buffer was full.</param>
/// <param name="PresentValues">Signal values present in the emitted reports.</param>
/// <param name="AbsentValues">Declared signals absent from the emitted reports. Not measurements.</param>
public sealed record BenchmarkStatistics(long Offered, long Emitted, long Delayed, long PresentValues, long AbsentValues);
