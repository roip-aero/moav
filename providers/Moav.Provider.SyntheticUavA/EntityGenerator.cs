using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// Generates <c>a.overview</c> payloads for one entity. All state is per entity and per session, and every random draw comes
/// from a stream derived from the stable generator ID <c>providerId/entityId/reportId</c>, so entities are independent and a
/// sequence depends only on the seed and the slots it is sampled at.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>sampleLevel</c>: bounded random walk reflected into 0..100 (the expected range); about 1 % of samples are
/// isolated excursions up to 1000 (still schema-valid) that do not move the walk.</item>
/// <item><c>available</c>: sticky toggle, lost with probability 0.03 and regained with probability 0.4 per sample.</item>
/// <item><c>phase</c>: deterministic cycle of 30 slots (6 idle, 18 survey, 6 return) with a per-entity offset.</item>
/// <item><c>readings.x</c>/<c>readings.y</c>: sine/cosine of the slot with per-entity period and amplitude. <c>x</c> is an
/// explicit null while the entity is unavailable (schema-permitted null).</item>
/// </list>
/// </remarks>
internal sealed class EntityGenerator
{
    private const int CycleLength = 30;
    private const int IdleSlots = 6;
    private const int SurveySlots = 18;
    private const int LevelMinimum = 0;
    private const int LevelMaximum = 100;
    private const int SchemaMaximum = 1000;

    private readonly string providerId;
    private readonly string reportId;
    private readonly int schemaVersion;
    private readonly StableRandom random;
    private readonly int phaseOffset;
    private readonly int wavePeriod;
    private readonly double amplitude;
    private int level;
    private bool available = true;
    private long sequence;

    public EntityGenerator(int seed, string providerId, string entityId, string reportId, int schemaVersion)
    {
        this.providerId = providerId;
        this.reportId = reportId;
        this.schemaVersion = schemaVersion;
        EntityId = entityId;
        random = StableRandom.ForGenerator(seed, $"{providerId}/{entityId}/{reportId}");
        level = 30 + random.NextInt(41);
        phaseOffset = random.NextInt(CycleLength);
        wavePeriod = 16 + random.NextInt(17);
        amplitude = Math.Round(5 + (random.NextDouble() * 20), 2);
    }

    public string EntityId { get; }

    /// <summary>Slot of the latest emitted report, or -1 before the first one. Used to serve deferred entities first.</summary>
    public long LastSlot { get; private set; } = -1;

    /// <summary>Produces the next report, sampled at <paramref name="slot"/> (time <paramref name="sourceTimestamp"/>).</summary>
    public IncomingReport Next(string sourceSessionId, long slot, DateTimeOffset sourceTimestamp)
    {
        sequence++;
        LastSlot = slot;

        level = Reflect(level + random.NextInt(9) - 4);
        var sampleLevel = random.NextDouble() < 0.01 ? Math.Min(SchemaMaximum, level + 101 + random.NextInt(300)) : level;
        available = available ? random.NextDouble() >= 0.03 : random.NextDouble() < 0.4;

        var position = (slot + phaseOffset) % CycleLength;
        var phase = position < IdleSlots ? "idle" : position < IdleSlots + SurveySlots ? "survey" : "return";
        var angle = 2 * Math.PI * ((slot + phaseOffset) % wavePeriod) / wavePeriod;

        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("sampleLevel", sampleLevel);
            writer.WriteBoolean("available", available);
            writer.WriteString("phase", phase);
            writer.WriteStartObject("readings");
            if (available)
            {
                writer.WriteNumber("x", Round(amplitude * Math.Sin(angle)));
            }
            else
            {
                writer.WriteNull("x");
            }

            writer.WriteNumber("y", Round(amplitude * Math.Cos(angle)));
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var observationId = string.Create(CultureInfo.InvariantCulture, $"{EntityId}-{sequence}");
        return new IncomingReport(
            providerId, EntityId, reportId, schemaVersion, document.RootElement, sourceTimestamp, sourceSessionId, observationId);
    }

    private static int Reflect(int value) => value < LevelMinimum
        ? LevelMinimum + (LevelMinimum - value)
        : value > LevelMaximum ? LevelMaximum - (value - LevelMaximum) : value;

    // Adding +0.0 normalizes -0.0 so the payload never contains "-0".
    private static double Round(double value) => Math.Round(value, 3) + 0.0;
}
