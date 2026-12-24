using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Moav.Simulation.Anomalies;
using Moav.Simulation.Scheduling;

namespace Moav.Simulation.Generators;

/// <summary>One generated report occurrence.</summary>
public sealed record GeneratedSample(
    string ProviderId,
    string EntityId,
    string ReportId,
    int SchemaVersion,
    string ObservationId,
    TimeSpan Elapsed,
    DateTimeOffset SourceTimestamp,
    long Generation,
    JsonElement Data,
    IReadOnlyDictionary<string, string> GeneratorFields)
{
    /// <summary>The sample as input of an <see cref="AnomalyPipeline"/>.</summary>
    public AnomalyItem ToAnomalyItem() => new(
        ProviderId, EntityId, ReportId, ObservationId, SourceTimestamp, Data, Elapsed, Generation, GeneratorFields);
}

/// <summary>
/// Generates the reports of a dataset. Stream <c>i</c> is the i-th report, counted over entities then reports, matching
/// <see cref="Periods"/>. Each generator draws from a stream derived from the source seed and
/// <c>providerId/entityId/reportId/generatorId</c>, so other generators never change its sequence. Not thread safe.
/// </summary>
public sealed class DatasetGenerator
{
    private readonly DatasetDefinition definition;
    private readonly long seed;
    private readonly DateTimeOffset start;
    private readonly (string EntityId, ReportDefinition Report)[] streams;
    private readonly Generator?[] generators;
    private readonly long[] counts;
    private long generation = 1;

    public DatasetGenerator(DatasetDefinition definition, long seed, DateTimeOffset start)
    {
        ArgumentNullException.ThrowIfNull(definition);
        this.definition = definition;
        this.seed = seed;
        this.start = start.ToUniversalTime();
        streams = [.. definition.Entities.SelectMany(e => e.Reports.Select(r => (e.Id, r)))];
        generators = new Generator?[streams.Length];
        counts = new long[streams.Length];
        Periods = Array.AsReadOnly(streams.Select(s => s.Report.Period).ToArray());
    }

    public IReadOnlyList<TimeSpan> Periods { get; }

    /// <summary>
    /// Samples the report of a scheduled event. A later generation restarts from the seed; an event of an earlier one
    /// returns null.
    /// </summary>
    public GeneratedSample? Sample(ScheduledEvent scheduled)
    {
        ArgumentNullException.ThrowIfNull(scheduled);
        if (scheduled.Generation < generation)
        {
            return null;
        }

        if (scheduled.Generation > generation)
        {
            generation = scheduled.Generation;
            Array.Clear(generators);
            Array.Clear(counts);
        }

        var (entityId, report) = streams[scheduled.Stream];
        var generator = generators[scheduled.Stream] ??=
            new Generator(report.Data, seed, $"{definition.ProviderId}/{entityId}/{report.Id}/", string.Empty);
        var sequence = ++counts[scheduled.Stream];
        var sourceTimestamp = start + scheduled.Elapsed;

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            generator.Write(writer, sourceTimestamp);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var observationId = string.Create(CultureInfo.InvariantCulture, $"{entityId}/{report.Id}/{sequence}");
        return new GeneratedSample(
            definition.ProviderId, entityId, report.Id, report.SchemaVersion, observationId, scheduled.Elapsed,
            sourceTimestamp, generation, document.RootElement.Clone(), report.GeneratorFields);
    }

    /// <summary>One stateful generator instance.</summary>
    private sealed class Generator
    {
        private readonly GeneratorNode node;
        private readonly StableRandom random;
        private readonly Generator[] children;
        private long n;
        private double walk;
        private bool toggle;

        public Generator(GeneratorNode node, long seed, string report, string scope)
        {
            this.node = node;
            random = new StableRandom(seed, report + scope + node.Id);
            walk = node.Start ?? (node.Min + ((node.Max - node.Min) / 2));
            toggle = node.Initial;
            children = node.Type switch
            {
                GeneratorTypes.ObjectType => [.. node.Properties.Select(p => new Generator(p.Value, seed, report, scope))],
                // Elements are told apart by index, so each has its own streams.
                GeneratorTypes.ArrayType => [.. Enumerable.Range(0, node.MaxLength).Select(i => new Generator(
                    node.Item!, seed, report, string.Create(CultureInfo.InvariantCulture, $"{scope}{node.Id}/{i}/")))],
                _ => [],
            };
        }

        public void Write(Utf8JsonWriter writer, DateTimeOffset sourceTimestamp)
        {
            var sample = n++;
            switch (node.Type)
            {
                case GeneratorTypes.Constant:
                    node.Values[0].WriteTo(writer);
                    break;
                case GeneratorTypes.Uniform:
                    Number(writer, node.Min + (random.NextDouble() * (node.Max - node.Min)), node.Min, node.Max);
                    break;
                case GeneratorTypes.BoundedWalk:
                    walk += ((random.NextDouble() * 2) - 1) * node.MaxStep;
                    walk = walk > node.Max ? node.Max - (walk - node.Max) : walk < node.Min ? node.Min + (node.Min - walk) : walk;
                    walk = Math.Clamp(walk, node.Min, node.Max);
                    Number(writer, walk, node.Min, node.Max);
                    break;
                case GeneratorTypes.Periodic:
                    var x = (double)((sample + node.PhaseSamples) % node.PeriodSamples) / node.PeriodSamples;
                    var wave = node.Waveform switch
                    {
                        "square" => x < 0.5 ? 1 : -1,
                        "triangle" => x < 0.25 ? 4 * x : x < 0.75 ? 2 - (4 * x) : (4 * x) - 4,
                        _ => Math.Sin(2 * Math.PI * x),
                    };
                    var noise = node.Noise * ((random.NextDouble() * 2) - 1);
                    Number(writer, node.Offset + (node.Amplitude * wave) + noise);
                    break;
                case GeneratorTypes.Ramp:
                    var step = node.Repeat ? sample % node.Steps : Math.Min(sample, node.Steps - 1);
                    Number(writer, node.From + ((node.To - node.From) * step / (node.Steps - 1)));
                    break;
                case GeneratorTypes.Counter:
                    var index = node.CounterMax is { } max
                        ? sample % (((max - node.CounterStart) / node.CounterStep) + 1)
                        : sample;
                    writer.WriteNumberValue(node.CounterStart + (node.CounterStep * index));
                    break;
                case GeneratorTypes.Toggle:
                    if (sample > 0 && random.NextDouble() < node.Probability)
                    {
                        toggle = !toggle;
                    }

                    writer.WriteBooleanValue(toggle);
                    break;
                case GeneratorTypes.WeightedEnum:
                    var remaining = random.NextDouble() * node.Weights.Sum();
                    var choice = 0;
                    while (choice < node.Weights.Count - 1 && remaining >= node.Weights[choice])
                    {
                        remaining -= node.Weights[choice++];
                    }

                    node.Values[choice].WriteTo(writer);
                    break;
                case GeneratorTypes.Sequence:
                    var position = node.Repeat ? sample % node.Values.Count : Math.Min(sample, node.Values.Count - 1);
                    node.Values[(int)position].WriteTo(writer);
                    break;
                case GeneratorTypes.Timestamp:
                    writer.WriteStringValue((sourceTimestamp + TimeSpan.FromMilliseconds(node.OffsetMs))
                        .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                    break;
                case GeneratorTypes.ArrayType:
                    var length = node.MinLength + (int)(random.NextDouble() * (node.MaxLength - node.MinLength + 1));
                    writer.WriteStartArray();
                    for (var i = 0; i < children.Length; i++)
                    {
                        if (i < length)
                        {
                            children[i].Write(writer, sourceTimestamp);
                        }
                        else
                        {
                            // Hidden elements still advance, so their sequence does not depend on the length.
                            using var discard = new Utf8JsonWriter(Stream.Null);
                            children[i].Write(discard, sourceTimestamp);
                        }
                    }

                    writer.WriteEndArray();
                    break;
                case GeneratorTypes.ObjectType:
                    writer.WriteStartObject();
                    for (var i = 0; i < children.Length; i++)
                    {
                        writer.WritePropertyName(node.Properties[i].Key);
                        children[i].Write(writer, sourceTimestamp);
                    }

                    writer.WriteEndObject();
                    break;
                default:
                    writer.WriteNullValue();
                    break;
            }
        }

        // Adding +0.0 normalizes -0.0 so the payload never contains "-0".
        private void Number(Utf8JsonWriter writer, double value, double min = double.MinValue, double max = double.MaxValue) =>
            writer.WriteNumberValue(Math.Clamp(Math.Round(value, node.Decimals), min, max) + 0.0);
    }
}
