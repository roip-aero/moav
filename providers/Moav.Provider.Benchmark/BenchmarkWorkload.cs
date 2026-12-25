using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Benchmark;

/// <summary>One report of the schedule: which one, how often it already ran this second and when it is due in it.</summary>
internal sealed record Slot(TimeSpan Offset, BenchmarkReport Report, int Occurrence);

/// <summary>A report definition with its prebuilt payload variants, shared by the reports of a group.</summary>
internal sealed record BenchmarkReport(string Id, int RatePerSecond, int Present, int Absent, JsonElement[] Payloads);

/// <summary>
/// The catalog, payloads and one-second schedule built from a definition. Reports of a group are spread evenly over each
/// second; the last of them is due exactly at its end.
/// </summary>
internal sealed class BenchmarkWorkload
{
    public const string ProviderId = "demo.benchmark";

    private const string ResourceName = "Moav.Provider.Benchmark.definition.json";
    private const int StaleIntervals = 5;
    private const int ValueRounds = 4;

    private static readonly JsonSerializerOptions Strict =
        new(MoavJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private BenchmarkWorkload(ProviderCatalog catalog, Slot[] slots, string entityId, Peak peak)
    {
        Catalog = catalog;
        Slots = slots;
        EntityId = entityId;
        PeakMultiplier = peak.RateMultiplier;
        PeakDuration = TimeSpan.FromSeconds(peak.DurationSeconds);
    }

    public ProviderCatalog Catalog { get; }

    /// <summary>One second of the sustained schedule, in due order.</summary>
    public Slot[] Slots { get; }

    public string EntityId { get; }

    public int PeakMultiplier { get; }

    public TimeSpan PeakDuration { get; }

    /// <summary>Reads the definition strictly, from <paramref name="path"/> or the embedded file.</summary>
    public static BenchmarkWorkload Load(string? path)
    {
        using var stream = path is null
            ? typeof(BenchmarkWorkload).Assembly.GetManifestResourceStream(ResourceName)
                ?? throw Invalid("the embedded definition is missing")
            : File.OpenRead(path);
        var definition = JsonSerializer.Deserialize<Definition>(stream, Strict) ?? throw Invalid("the file is empty");
        Validate(definition);
        return Build(definition);
    }

    private static void Validate(Definition definition)
    {
        static void Require(bool condition, string reason)
        {
            if (!condition)
            {
                throw Invalid(reason);
            }
        }

        static bool Within(int value, int maximum) => value >= 1 && value <= maximum;

        Require(!string.IsNullOrWhiteSpace(definition.Revision), "a revision is required");
        Require(definition.ProviderId == ProviderId, $"the providerId must be '{ProviderId}'");
        Require(ResourceId.IsValidLocal(definition.EntityId), "a valid entityId is required");
        Require(definition.Groups is { Count: >= 1 and <= 8 }, "1 to 8 groups are required");
        Require(definition.Peak is { } peak && Within(peak.RateMultiplier, 100) && Within(peak.DurationSeconds, 3600),
            "peak needs rateMultiplier 1..100 and durationSeconds 1..3600");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in definition.Groups!)
        {
            Require(group is not null && ResourceId.IsValidLocal(group.Name) && names.Add(group.Name),
                "groups need distinct, valid names");
            Require(Within(group!.Reports, 100) && Within(group.SignalsPerReport, 100) && Within(group.RatePerSecond, 100),
                "reports, signalsPerReport and ratePerSecond must be 1..100");
            Require(Within(group.PresentPerReport, group.SignalsPerReport) && group.SignalsPerReport % group.PresentPerReport == 0,
                "presentPerReport must divide signalsPerReport");
        }
    }

    private static BenchmarkWorkload Build(Definition definition)
    {
        var reports = new List<ReportDescriptor>();
        var signals = new List<SignalDescriptor>();
        var schemas = new List<SchemaDescriptor>();
        var slots = new List<Slot>();
        foreach (var group in definition.Groups!)
        {
            var schemaId = $"bench.{group.Name}";
            var fields = Enumerable.Range(0, group.SignalsPerReport)
                .Select(i => string.Create(CultureInfo.InvariantCulture, $"s{i:D2}"))
                .ToArray();
            schemas.Add(new SchemaDescriptor(schemaId, 1, Schema(fields, group.PresentPerReport == fields.Length)));
            var payloads = Payloads(fields, group.PresentPerReport);
            var interval = 1000 / group.RatePerSecond;
            // A cycling signal is measured once per round through the fields.
            var signalInterval = interval * (group.SignalsPerReport / group.PresentPerReport);
            string[] category = ["Benchmark", group.Name];
            string[] tags = ["benchmark"];
            for (var r = 0; r < group.Reports; r++)
            {
                var id = string.Create(CultureInfo.InvariantCulture, $"{schemaId}-{r:D2}");
                reports.Add(new ReportDescriptor(ProviderId, id, id, schemaId, 1, true, interval, category, tags));
                signals.AddRange(fields.Select(field => new SignalDescriptor(
                    ProviderId, $"{id}.{field}", id, $"/{field}", LogicalValueType.Int32, $"{id} {field}", "count", null, null,
                    null, signalInterval, signalInterval * StaleIntervals, category, tags)));

                var report = new BenchmarkReport(
                    id, group.RatePerSecond, group.PresentPerReport, fields.Length - group.PresentPerReport, payloads);
                var perSecond = (long)group.RatePerSecond * group.Reports;
                for (var occurrence = 0; occurrence < group.RatePerSecond; occurrence++)
                {
                    var position = ((long)occurrence * group.Reports) + r + 1;
                    slots.Add(new Slot(TimeSpan.FromTicks(position * TimeSpan.TicksPerSecond / perSecond), report, occurrence));
                }
            }
        }

        var catalog = new ProviderCatalog(
            definition.Revision,
            [new SourceDescriptor(ProviderId, "Synthetic benchmark", definition.Revision,
                ["entities", "sourceTime", "sourceSession", "observationIdentity"])],
            [new EntityDescriptor(ProviderId, definition.EntityId, "Benchmark", "fictional-load")],
            reports,
            signals,
            schemas);
        // A stable sort keeps definition order among reports due at the same instant.
        return new BenchmarkWorkload(catalog, [.. slots.OrderBy(s => s.Offset)], definition.EntityId, definition.Peak!);
    }

    /// <summary>One payload per window of present fields and value round, so successive values differ.</summary>
    private static JsonElement[] Payloads(string[] fields, int present)
    {
        var windows = fields.Length / present;
        return
        [
            .. Enumerable.Range(0, windows * ValueRounds).Select(variant => JsonSerializer.SerializeToElement(
                Enumerable.Range(variant % windows * present, present)
                    .ToDictionary(i => fields[i], i => (variant * 100) + i))),
        ];
    }

    private static JsonElement Schema(string[] fields, bool required)
    {
        var schema = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject(fields.Select(field => KeyValuePair.Create(field, (JsonNode?)new JsonObject
            {
                ["type"] = "integer",
                ["minimum"] = 0,
                ["maximum"] = int.MaxValue,
            }))),
        };
        if (required)
        {
            schema["required"] = new JsonArray([.. fields.Select(field => (JsonNode)field)]);
        }

        return JsonSerializer.SerializeToElement(schema);
    }

    private static InvalidOperationException Invalid(string reason) => new($"Benchmark definition is not usable: {reason}.");

    private sealed record Definition(string Revision, string ProviderId, string EntityId, IReadOnlyList<Group>? Groups, Peak? Peak);

    private sealed record Group(string Name, int Reports, int SignalsPerReport, int PresentPerReport, int RatePerSecond);

    private sealed record Peak(int RateMultiplier, int DurationSeconds);
}
