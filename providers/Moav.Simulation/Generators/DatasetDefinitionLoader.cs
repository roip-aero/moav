using System.Text.Json;
using Moav.Simulation.Anomalies;

namespace Moav.Simulation.Generators;

/// <summary>A dataset definition that failed loading, located by a JSON path such as <c>$.entities[0].id</c>.</summary>
public sealed class DatasetDefinitionException : Exception
{
    public DatasetDefinitionException()
    {
    }

    public DatasetDefinitionException(string message)
        : base(message)
    {
    }

    public DatasetDefinitionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public DatasetDefinitionException(string path, string message)
        : base($"{path}: {message}") => Path = path;

    public string Path { get; } = "$";
}

/// <summary>
/// Strict loader for <c>synthetic/schemas/dataset.schema.json</c> documents. It applies every schema rule and the rules a
/// schema cannot express: ordered bounds, unique IDs, resolvable targets and behavior order. All strings are literals.
/// </summary>
public static class DatasetDefinitionLoader
{
    private const double NumberLimit = 1e12;
    private const long MillisecondLimit = 86_400_000;
    private const int GeneratorLimit = 10_000;

    public static DatasetDefinition Load(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new DatasetDefinitionException("$: not valid JSON", exception);
        }

        using (document)
        {
            return Read(document.RootElement);
        }
    }

    private static DatasetDefinition Read(JsonElement element)
    {
        var root = new Members(element, "$");
        root.Optional("$schema", out _);
        var revision = root.Text("datasetRevision");
        var providerId = root.Name("providerId");
        var entityIds = new HashSet<string>(StringComparer.Ordinal);
        var entities = root.Items("entities", 1, 1000, (item, path) =>
        {
            var entity = new Members(item, path);
            var id = entity.Name("id");
            Require(entityIds.Add(id), path + ".id", "duplicate entity ID");
            var reportIds = new HashSet<string>(StringComparer.Ordinal);
            var reports = entity.Items("reports", 1, 1000, (report, reportPath) => ReadReport(report, reportPath, reportIds));
            entity.Done();
            return new EntityDefinition(id, reports);
        });

        var scenarios = new Dictionary<string, AnomalyPlan>(StringComparer.Ordinal);
        root.Items("scenarios", 0, 100, (item, path) =>
        {
            var scenario = new Members(item, path);
            var name = scenario.Name("name");
            var behaviors = scenario.Items("behaviors", 0, AnomalyPlan.MaximumBehaviors,
                (behavior, behaviorPath) => ReadBehavior(behavior, behaviorPath, providerId, entities));
            scenario.Done();
            try
            {
                Require(scenarios.TryAdd(name, new AnomalyPlan(behaviors)), path + ".name", "duplicate scenario name");
            }
            catch (AnomalyPlanException exception)
            {
                throw new DatasetDefinitionException($"{path}.behaviors[{exception.Index}].{exception.Member}", exception.Reason);
            }

            return name;
        });

        root.Done();
        return new DatasetDefinition(revision, providerId, entities, scenarios);
    }

    private static ReportDefinition ReadReport(JsonElement element, string path, HashSet<string> reportIds)
    {
        var report = new Members(element, path);
        var id = report.Name("id");
        Require(reportIds.Add(id), path + ".id", "duplicate report ID");
        var schemaVersion = (int)report.Integer("schemaVersion", 1, int.MaxValue);
        var period = TimeSpan.FromMilliseconds(report.Integer("periodMs", 1, MillisecondLimit));
        var context = new GeneratorContext();
        var data = ReadGenerator(report.Required("data"), path + ".data", context, pointer: string.Empty, instances: 1);
        Require(data.Type == GeneratorTypes.ObjectType, path + ".data.type", "report data must be an object generator");
        report.Done();
        return new ReportDefinition(id, schemaVersion, period, data, context.Fields);
    }

    // pointer is where the value lands (null inside an array); instances is how many copies array nesting creates.
    private static GeneratorNode ReadGenerator(
        JsonElement element, string path, GeneratorContext context, string? pointer, long instances)
    {
        var members = new Members(element, path);
        var type = members.Text("type");
        Require(GeneratorTypes.All.Contains(type, StringComparer.Ordinal), path + ".type", $"unknown generator type '{type}'");
        var id = members.Name("id");
        Require(context.Ids.Add(id), path + ".id", "duplicate generator ID in this report");
        context.Instances += instances;
        Require(context.Instances <= GeneratorLimit, path, $"a report may create at most {GeneratorLimit} generators");
        if (pointer is not null)
        {
            context.Fields.Add(id, pointer);
        }

        var node = new GeneratorNode(id, type);
        switch (type)
        {
            case GeneratorTypes.Constant:
                node = node with { Values = [members.Required("value").Clone()] };
                break;
            case GeneratorTypes.Uniform:
                node = Bounds(members, path, node) with { Decimals = Decimals(members) };
                break;
            case GeneratorTypes.BoundedWalk:
                node = Bounds(members, path, node) with
                {
                    Decimals = Decimals(members),
                    MaxStep = members.Number("maxStep", 0, NumberLimit),
                    Start = members.OptionalNumber("start"),
                };
                Require(node.MaxStep > 0, path + ".maxStep", "must be positive");
                Require(node.Start is null || (node.Start >= node.Min && node.Start <= node.Max), path + ".start", "must lie between min and max");
                break;
            case GeneratorTypes.Periodic:
                node = node with
                {
                    Amplitude = members.Number("amplitude", 0, NumberLimit),
                    PeriodSamples = members.Integer("periodSamples", 2, 1_000_000_000),
                    Offset = members.OptionalNumber("offset") ?? 0,
                    PhaseSamples = members.OptionalInteger("phaseSamples", 0, 1_000_000_000) ?? 0,
                    Noise = members.OptionalNumber("noise", 0, NumberLimit) ?? 0,
                    Waveform = members.Optional("waveform", out var waveform) ? members.AsText(waveform, "waveform") : "sine",
                    Decimals = Decimals(members),
                };
                Require(node.Waveform is "sine" or "square" or "triangle", path + ".waveform", "must be sine, square or triangle");
                break;
            case GeneratorTypes.Ramp:
                node = node with
                {
                    From = members.Number("from", -NumberLimit, NumberLimit),
                    To = members.Number("to", -NumberLimit, NumberLimit),
                    Steps = members.Integer("steps", 2, 1_000_000_000),
                    Repeat = members.OptionalBoolean("repeat") ?? true,
                    Decimals = Decimals(members),
                };
                break;
            case GeneratorTypes.Counter:
                node = node with
                {
                    CounterStart = members.OptionalInteger("start", -(long)NumberLimit, (long)NumberLimit) ?? 0,
                    CounterStep = members.OptionalInteger("step", -1_000_000, 1_000_000) ?? 1,
                    CounterMax = members.OptionalInteger("max", -(long)NumberLimit, (long)NumberLimit),
                };
                Require(node.CounterStep != 0, path + ".step", "must not be zero");
                Require(node.CounterMax is null || node.CounterStep > 0, path + ".step", "must be positive when max is set");
                Require(node.CounterMax is null || node.CounterMax >= node.CounterStart, path + ".max", "must not be below start");
                break;
            case GeneratorTypes.Toggle:
                node = node with
                {
                    Initial = members.OptionalBoolean("initial") ?? false,
                    Probability = members.OptionalNumber("probability", 0, 1) ?? 1,
                };
                break;
            case GeneratorTypes.WeightedEnum:
                var choices = members.Items("choices", 1, 1000, (choice, choicePath) =>
                {
                    var entry = new Members(choice, choicePath);
                    var value = entry.Required("value").Clone();
                    var weight = entry.Number("weight", 0, NumberLimit);
                    Require(weight > 0, choicePath + ".weight", "must be positive");
                    entry.Done();
                    return (value, weight);
                });
                node = node with { Values = [.. choices.Select(c => c.value)], Weights = [.. choices.Select(c => c.weight)] };
                break;
            case GeneratorTypes.Sequence:
                node = node with
                {
                    Values = members.Items("values", 1, 10_000, (value, _) => value.Clone()),
                    Repeat = members.OptionalBoolean("repeat") ?? true,
                };
                break;
            case GeneratorTypes.Timestamp:
                node = node with { OffsetMs = members.OptionalInteger("offsetMs", -MillisecondLimit, MillisecondLimit) ?? 0 };
                break;
            case GeneratorTypes.ArrayType:
                var minLength = (int)members.Integer("minLength", 0, 1000);
                var maxLength = (int)members.Integer("maxLength", 0, 1000);
                Require(minLength <= maxLength, path + ".minLength", "must not exceed maxLength");
                var item = ReadGenerator(
                    members.Required("item"), path + ".item", context, null, Math.Min(instances * Math.Max(maxLength, 1), GeneratorLimit + 1));
                node = node with { MinLength = minLength, MaxLength = maxLength, Item = item };
                break;
            case GeneratorTypes.ObjectType:
                var properties = new List<KeyValuePair<string, GeneratorNode>>();
                var propertiesPath = path + ".properties";
                var declared = new Members(members.Required("properties"), propertiesPath);
                foreach (var (name, value) in declared.All())
                {
                    var escaped = name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                    var child = ReadGenerator(
                        value, Members.Child(propertiesPath, name), context, pointer is null ? null : $"{pointer}/{escaped}", instances);
                    properties.Add(new(name, child));
                }

                node = node with { Properties = properties };
                break;
            default:
                // "null" has no settings.
                break;
        }

        members.Done();
        return node;
    }

    private static GeneratorNode Bounds(Members members, string path, GeneratorNode node)
    {
        var min = members.Number("min", -NumberLimit, NumberLimit);
        var max = members.Number("max", -NumberLimit, NumberLimit);
        Require(min <= max, path + ".min", "must not exceed max");
        return node with { Min = min, Max = max };
    }

    private static int Decimals(Members members) => (int)(members.OptionalInteger("decimals", 0, 10) ?? 3);

    private static AnomalyBehavior ReadBehavior(
        JsonElement element, string path, string providerId, IReadOnlyList<EntityDefinition> entities)
    {
        var members = new Members(element, path);
        var type = members.Text("type");
        var kind = Enum.GetValues<AnomalyKind>().Cast<AnomalyKind?>()
            .FirstOrDefault(k => JsonNamingPolicy.CamelCase.ConvertName(k!.Value.ToString()) == type);
        Require(kind is not null, path + ".type", $"unknown behavior '{type}'");

        var target = new AnomalyTarget();
        if (members.Optional("target", out var targetElement))
        {
            var targetPath = path + ".target";
            var selection = new Members(targetElement, targetPath);
            target = new AnomalyTarget(
                selection.OptionalName("providerId"),
                selection.OptionalName("entityId"),
                selection.OptionalName("reportId"),
                selection.OptionalName("generatorId"));
            selection.Done();
            Resolve(target, targetPath, providerId, entities);
        }

        var behavior = new AnomalyBehavior
        {
            Id = members.Name("id"),
            Kind = kind!.Value,
            Target = target,
            Probability = members.OptionalNumber("probability", 0, 1) ?? 1,
            Start = TimeSpan.FromMilliseconds(members.OptionalInteger("startMs", 0, MillisecondLimit) ?? 0),
            Duration = Milliseconds(members.OptionalInteger("durationMs", 1, MillisecondLimit)),
            RepeatEvery = Milliseconds(members.OptionalInteger("repeatEveryMs", 1, MillisecondLimit)),
            RepeatCount = (int?)members.OptionalInteger("repeatCount", 1, int.MaxValue),
            Limit = (int?)members.OptionalInteger("limit", 1, int.MaxValue),
            Field = members.Optional("field", out var field) ? members.AsText(field, "field") : null,
            Value = members.OptionalNumber("value"),
            DelayBy = (int?)members.OptionalInteger("delayBy", 1, AnomalyPlan.MaximumDelayBy),
            Copies = (int?)members.OptionalInteger("copies", 2, AnomalyPlan.MaximumCopies),
        };
        members.Done();
        return behavior;
    }

    private static TimeSpan? Milliseconds(long? value) => value is { } ms ? TimeSpan.FromMilliseconds(ms) : null;

    private static void Resolve(AnomalyTarget target, string path, string providerId, IReadOnlyList<EntityDefinition> entities)
    {
        Require(target.ProviderId is null || target.ProviderId == providerId, path + ".providerId", "unknown provider");
        var selected = entities.Where(e => target.EntityId is null || e.Id == target.EntityId).ToArray();
        Require(selected.Length > 0, path + ".entityId", "unknown entity");
        var reports = selected.SelectMany(e => e.Reports).Where(r => target.ReportId is null || r.Id == target.ReportId).ToArray();
        Require(reports.Length > 0, path + ".reportId", "unknown report");
        Require(
            target.GeneratorId is null || reports.Any(r => r.GeneratorFields.TryGetValue(target.GeneratorId, out var p) && p.Length > 0),
            path + ".generatorId",
            "no selected report has this generator as a field outside arrays");
    }

    private static void Require(bool condition, string path, string message)
    {
        if (!condition)
        {
            throw new DatasetDefinitionException(path, message);
        }
    }

    private sealed class GeneratorContext
    {
        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);

        public long Instances { get; set; }
    }

    /// <summary>One JSON object whose members must all be consumed.</summary>
    private sealed class Members
    {
        private readonly string path;
        private readonly Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);
        private readonly List<string> order = [];
        private readonly HashSet<string> used = new(StringComparer.Ordinal);

        public Members(JsonElement element, string path)
        {
            this.path = path;
            Require(element.ValueKind == JsonValueKind.Object, path, "must be an object");
            foreach (var property in element.EnumerateObject())
            {
                Require(values.TryAdd(property.Name, property.Value), Child(path, property.Name), "duplicate member");
                order.Add(property.Name);
            }
        }

        public static string Child(string parent, string name) =>
            name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$')
                ? $"{parent}.{name}"
                : $"{parent}['{name}']";

        public IEnumerable<(string Name, JsonElement Value)> All() => order.Select(name => (name, values[name]));

        public bool Optional(string name, out JsonElement value)
        {
            used.Add(name);
            return values.TryGetValue(name, out value);
        }

        public JsonElement Required(string name)
        {
            Require(Optional(name, out var value), Child(path, name), "is required");
            return value;
        }

        public void Done()
        {
            var unknown = order.Find(name => !used.Contains(name));
            if (unknown is not null)
            {
                throw new DatasetDefinitionException(Child(path, unknown), "unknown member");
            }
        }

        public string AsText(JsonElement value, string name)
        {
            Require(value.ValueKind == JsonValueKind.String, Child(path, name), "must be a string");
            return value.GetString()!;
        }

        public string Text(string name)
        {
            var text = AsText(Required(name), name);
            Require(text.Length > 0, Child(path, name), "must not be empty");
            return text;
        }

        /// <summary>An identifier: 1 to 64 ASCII letters, digits, '.', '_' or '-'.</summary>
        public string Name(string name)
        {
            var text = AsText(Required(name), name);
            Require(
                text.Length is >= 1 and <= 64 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'),
                Child(path, name),
                "must be 1 to 64 letters, digits, '.', '_' or '-'");
            return text;
        }

        public string? OptionalName(string name) => Optional(name, out _) ? Name(name) : null;

        public double Number(string name, double minimum, double maximum) => AsNumber(Required(name), name, minimum, maximum);

        public double? OptionalNumber(string name, double minimum = -NumberLimit, double maximum = NumberLimit) =>
            Optional(name, out var value) ? AsNumber(value, name, minimum, maximum) : null;

        public long Integer(string name, long minimum, long maximum) => AsInteger(Required(name), name, minimum, maximum);

        public long? OptionalInteger(string name, long minimum, long maximum) =>
            Optional(name, out var value) ? AsInteger(value, name, minimum, maximum) : null;

        public bool? OptionalBoolean(string name)
        {
            if (!Optional(name, out var value))
            {
                return null;
            }

            Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False, Child(path, name), "must be a boolean");
            return value.GetBoolean();
        }

        public IReadOnlyList<T> Items<T>(string name, int minimum, int maximum, Func<JsonElement, string, T> read)
        {
            var array = Required(name);
            var arrayPath = Child(path, name);
            Require(array.ValueKind == JsonValueKind.Array, arrayPath, "must be an array");
            var count = array.GetArrayLength();
            Require(count >= minimum && count <= maximum, arrayPath, $"must have {minimum} to {maximum} items");
            return [.. array.EnumerateArray().Select((item, i) => read(item, $"{arrayPath}[{i}]"))];
        }

        private double AsNumber(JsonElement value, string name, double minimum, double maximum)
        {
            double number = 0;
            Require(
                value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out number) && number >= minimum && number <= maximum,
                Child(path, name),
                $"must be a number from {minimum} to {maximum}");
            return number;
        }

        // As in JSON Schema, 2.0 is an integer.
        private long AsInteger(JsonElement value, string name, long minimum, long maximum)
        {
            var number = AsNumber(value, name, minimum, maximum);
            Require(number == Math.Truncate(number), Child(path, name), "must be an integer");
            return (long)number;
        }
    }
}
