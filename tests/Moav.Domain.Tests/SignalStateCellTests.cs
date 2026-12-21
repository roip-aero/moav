using System.Text.Json;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Domain.State;

namespace Moav.Domain.Tests;

public class SignalStateCellTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    internal static SignalObservation Obs(long seq, DateTimeOffset effective, object? value, Availability availability = Availability.Present, ObservationFlags flags = ObservationFlags.None) => new(
        "example.source", "unit-1", "example.level", "example.report", $"occ-{seq}", "r1", "gw-1", seq,
        effective, effective, effective,
        availability == Availability.Absent ? null : JsonSerializer.SerializeToElement(value),
        availability, Validity.Valid, flags);

    [Fact]
    public void Newer_observation_becomes_latest_and_last_valid()
    {
        var cell = new SignalStateCell();
        Assert.Equal(StateUpdate.Applied, cell.Offer(Obs(1, T0, 1)));
        Assert.Equal(StateUpdate.Applied, cell.Offer(Obs(2, T0.AddSeconds(1), 2)));
        Assert.Equal(2, cell.Latest!.Value!.Value.GetInt32());
        Assert.Same(cell.Latest, cell.LastValid);
    }

    [Fact]
    public void Late_observation_never_rolls_back_current_state()
    {
        var cell = new SignalStateCell();
        cell.Offer(Obs(1, T0.AddSeconds(5), 5));
        var late = Obs(2, T0, 1);
        Assert.True(cell.IsOutOfOrder(late));
        Assert.Equal(StateUpdate.IgnoredLate, cell.Offer(late));
        Assert.Equal(5, cell.Latest!.Value!.Value.GetInt32());
    }

    [Fact]
    public void Equal_effective_time_is_ordered_by_ingestion_sequence()
    {
        var cell = new SignalStateCell();
        cell.Offer(Obs(2, T0, 2));
        Assert.True(cell.IsOutOfOrder(Obs(1, T0, 1)));
        Assert.False(cell.IsOutOfOrder(Obs(3, T0, 3)));
    }

    [Fact]
    public void Explicit_null_marks_unavailable_but_retains_last_valid_value()
    {
        var cell = new SignalStateCell();
        cell.Offer(Obs(1, T0, 7));
        cell.Offer(Obs(2, T0.AddSeconds(1), null, Availability.Null));
        Assert.Equal(Availability.Null, cell.Latest!.Availability);
        Assert.Equal(7, cell.LastValid!.Value!.Value.GetInt32());
    }

    [Fact]
    public void Absence_is_recorded_in_latest_and_keeps_last_valid()
    {
        var cell = new SignalStateCell();
        cell.Offer(Obs(1, T0, 7));
        cell.Offer(Obs(2, T0.AddSeconds(1), null, Availability.Absent));
        Assert.Equal(Availability.Absent, cell.Latest!.Availability);
        Assert.Null(cell.Latest.Value);
        Assert.Equal(1, cell.LastValid!.IngestionSequence);
    }

    [Fact]
    public void Duplicates_never_refresh_current_state()
    {
        var cell = new SignalStateCell();
        cell.Offer(Obs(1, T0, 1));
        Assert.Equal(StateUpdate.IgnoredDuplicate, cell.Offer(Obs(2, T0.AddSeconds(1), 1, flags: ObservationFlags.Duplicate)));
        Assert.Equal(1, cell.Latest!.IngestionSequence);
    }

    [Fact]
    public void Only_present_or_null_measurements_refresh_the_measurement_receipt()
    {
        var cell = new SignalStateCell();
        Assert.Null(cell.LastMeasurementReceived);
        cell.Offer(Obs(1, T0, null, Availability.Absent));
        Assert.Null(cell.LastMeasurementReceived);
        cell.Offer(Obs(2, T0.AddSeconds(1), 7));
        Assert.Equal(T0.AddSeconds(1), cell.LastMeasurementReceived);
        cell.Offer(Obs(3, T0.AddSeconds(2), null, Availability.Absent));
        Assert.Equal(T0.AddSeconds(1), cell.LastMeasurementReceived);
        cell.Offer(Obs(4, T0.AddSeconds(3), null, Availability.Null));
        Assert.Equal(T0.AddSeconds(3), cell.LastMeasurementReceived);
    }
}
