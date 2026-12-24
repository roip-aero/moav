using System.Text.Json.Nodes;
using Moav.Simulation.Generators;
using Moav.Simulation.Scheduling;

namespace Moav.Simulation.Tests;

/// <summary>Invented synthetic definitions.</summary>
internal static class Datasets
{
    public static readonly DateTimeOffset Start = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A dataset using every generator type and a scenario per behavior.</summary>
    public const string Full = """
        {
          "datasetRevision": "test-r1",
          "providerId": "test.source",
          "entities": [
            {
              "id": "thing-1",
              "reports": [
                {
                  "id": "test.overview",
                  "schemaVersion": 1,
                  "periodMs": 1000,
                  "data": {
                    "type": "object",
                    "id": "root",
                    "properties": {
                      "fixed": { "type": "constant", "id": "fixed", "value": "${1+1}" },
                      "noise": { "type": "uniform", "id": "noise", "min": 10, "max": 20 },
                      "level": { "type": "boundedWalk", "id": "level", "min": 0, "max": 100, "maxStep": 5 },
                      "wave": { "type": "periodic", "id": "wave", "amplitude": 10, "periodSamples": 8, "noise": 1 },
                      "climb": { "type": "ramp", "id": "climb", "from": 0, "to": 10, "steps": 3 },
                      "count": { "type": "counter", "id": "count", "start": 1, "step": 2, "max": 5 },
                      "flag": { "type": "toggle", "id": "flag" },
                      "phase": {
                        "type": "weightedEnum",
                        "id": "phase",
                        "choices": [{ "value": "idle", "weight": 1 }, { "value": "busy", "weight": 3 }]
                      },
                      "script": { "type": "sequence", "id": "script", "values": [1, 2], "repeat": false },
                      "at": { "type": "timestamp", "id": "at", "offsetMs": 500 },
                      "samples": {
                        "type": "array",
                        "id": "samples",
                        "minLength": 1,
                        "maxLength": 3,
                        "item": { "type": "uniform", "id": "sample", "min": 0, "max": 1 }
                      },
                      "nothing": { "type": "null", "id": "nothing" }
                    }
                  }
                }
              ]
            }
          ],
          "scenarios": [
            { "name": "normal", "behaviors": [] },
            {
              "name": "mixed",
              "behaviors": [
                { "id": "hide", "type": "suppressField", "target": { "generatorId": "noise" }, "probability": 0.5 },
                { "id": "late", "type": "delayOlder", "delayBy": 2, "limit": 3 },
                { "id": "many", "type": "burst", "copies": 3, "startMs": 5000, "durationMs": 1000, "repeatEveryMs": 4000, "repeatCount": 2 }
              ]
            }
          ]
        }
        """;

    public static DatasetDefinition Load(string json = Full) => DatasetDefinitionLoader.Load(json);

    public static JsonNode Node(string json = Full) => JsonNode.Parse(json)!;

    public static List<GeneratedSample> Samples(DatasetGenerator generator, int count, long generation = 1)
    {
        var samples = new List<GeneratedSample>();
        var next = new long[generator.Periods.Count];
        for (var i = 0; i < count; i++)
        {
            var stream = Enumerable.Range(0, next.Length).MinBy(s => generator.Periods[s] * (next[s] + 1));
            var sequence = ++next[stream];
            samples.Add(generator.Sample(new ScheduledEvent(stream, sequence, generator.Periods[stream] * sequence, generation))!);
        }

        return samples;
    }
}
