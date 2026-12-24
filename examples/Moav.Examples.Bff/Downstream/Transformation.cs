using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Examples.Bff.Downstream;

/// <summary>Opaque downstream identifiers of upstream streams.</summary>
public static class StreamIds
{
    public static string Encode(StreamKey stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes<string?[]>([stream.ProviderId, stream.EntityId, stream.Id]));
    }

    public static bool TryDecode(string? id, [NotNullWhen(true)] out StreamKey? stream)
    {
        stream = null;
        if (string.IsNullOrEmpty(id) || !Base64Url.IsValid(id))
        {
            return false;
        }

        try
        {
            if (JsonSerializer.Deserialize<string?[]>(Base64Url.DecodeFromChars(id)) is [{ Length: > 0 } provider, var entity, { Length: > 0 } signal])
            {
                stream = new(provider, entity, signal);
            }
        }
        catch (Exception error) when (error is JsonException or FormatException)
        {
            return false;
        }

        return stream is not null;
    }
}

/// <summary>The application's local transformation of an upstream observation.</summary>
public static class Transformation
{
    public static ReadingDto ToReading(SignalObservation observation, SignalDescriptor? descriptor, Freshness freshness = Freshness.Unknown)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var quality = observation switch
        {
            { Availability: Availability.Absent } => ReadingQuality.Missing,
            { Validity: Validity.Invalid } => ReadingQuality.Invalid,
            { Availability: Availability.Null } => ReadingQuality.NoValue,
            _ when (observation.Flags & (ObservationFlags.Duplicate | ObservationFlags.OutOfOrder)) != 0 => ReadingQuality.Suspect,
            _ when freshness == Freshness.Stale => ReadingQuality.Stale,
            _ => ReadingQuality.Good,
        };
        return new(
            StreamIds.Encode(new(observation.ProviderId, observation.EntityId, observation.SignalId)),
            observation.Value,
            descriptor?.Unit,
            observation.SourceTimestamp,
            observation.ReceivedTimestamp,
            quality,
            observation.Flags.HasFlag(ObservationFlags.OutsideExpectedRange));
    }
}
