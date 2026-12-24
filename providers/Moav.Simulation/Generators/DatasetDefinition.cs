using System.Text.Json;
using Moav.Simulation.Anomalies;

namespace Moav.Simulation.Generators;

/// <summary>The registered generator types. No other type loads and nothing is evaluated.</summary>
public static class GeneratorTypes
{
    public const string Constant = "constant";
    public const string Uniform = "uniform";
    public const string BoundedWalk = "boundedWalk";
    public const string Periodic = "periodic";
    public const string Ramp = "ramp";
    public const string Counter = "counter";
    public const string Toggle = "toggle";
    public const string WeightedEnum = "weightedEnum";
    public const string Sequence = "sequence";
    public const string Timestamp = "timestamp";
    public const string ArrayType = "array";
    public const string ObjectType = "object";

    /// <summary>An explicit null, for fields whose report schema permits it.</summary>
    public const string Null = "null";

    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(
    [
        Constant, Uniform, BoundedWalk, Periodic, Ramp, Counter, Toggle, WeightedEnum, Sequence, Timestamp, ArrayType, ObjectType, Null,
    ]);
}

/// <summary>A validated dataset definition. Only <see cref="DatasetDefinitionLoader"/> creates one.</summary>
public sealed class DatasetDefinition
{
    internal DatasetDefinition(
        string datasetRevision,
        string providerId,
        IReadOnlyList<EntityDefinition> entities,
        IReadOnlyDictionary<string, AnomalyPlan> scenarios)
    {
        DatasetRevision = datasetRevision;
        ProviderId = providerId;
        Entities = entities;
        Scenarios = scenarios;
    }

    public string DatasetRevision { get; }

    public string ProviderId { get; }

    public IReadOnlyList<EntityDefinition> Entities { get; }

    /// <summary>Scenario profiles by name.</summary>
    public IReadOnlyDictionary<string, AnomalyPlan> Scenarios { get; }
}

public sealed class EntityDefinition
{
    internal EntityDefinition(string id, IReadOnlyList<ReportDefinition> reports) => (Id, Reports) = (id, reports);

    public string Id { get; }

    public IReadOnlyList<ReportDefinition> Reports { get; }
}

public sealed class ReportDefinition
{
    internal ReportDefinition(
        string id, int schemaVersion, TimeSpan period, GeneratorNode data, IReadOnlyDictionary<string, string> generatorFields)
    {
        Id = id;
        SchemaVersion = schemaVersion;
        Period = period;
        Data = data;
        GeneratorFields = generatorFields;
    }

    public string Id { get; }

    public int SchemaVersion { get; }

    public TimeSpan Period { get; }

    /// <summary>JSON Pointer of each generator outside arrays, by generator ID.</summary>
    public IReadOnlyDictionary<string, string> GeneratorFields { get; }

    internal GeneratorNode Data { get; }
}

/// <summary>Validated generator settings. Members unused by a type keep their defaults.</summary>
internal sealed record GeneratorNode(string Id, string Type)
{
    public double Min { get; init; }

    public double Max { get; init; }

    public double MaxStep { get; init; }

    public double? Start { get; init; }

    public int Decimals { get; init; } = 3;

    public double Amplitude { get; init; }

    public double Offset { get; init; }

    public double Noise { get; init; }

    public long PeriodSamples { get; init; }

    public long PhaseSamples { get; init; }

    public string Waveform { get; init; } = "sine";

    public double From { get; init; }

    public double To { get; init; }

    public long Steps { get; init; }

    public bool Repeat { get; init; } = true;

    public long CounterStart { get; init; }

    public long CounterStep { get; init; } = 1;

    public long? CounterMax { get; init; }

    public bool Initial { get; init; }

    public double Probability { get; init; } = 1;

    public long OffsetMs { get; init; }

    public int MinLength { get; init; }

    public int MaxLength { get; init; }

    /// <summary>Constant value, sequence values or enum values.</summary>
    public IReadOnlyList<JsonElement> Values { get; init; } = [];

    public IReadOnlyList<double> Weights { get; init; } = [];

    public GeneratorNode? Item { get; init; }

    public IReadOnlyList<KeyValuePair<string, GeneratorNode>> Properties { get; init; } = [];
}
