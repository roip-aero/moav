using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Moav.Provider.SyntheticUavB;

/// <summary>One invented inspection review.</summary>
internal sealed record InspectionEvent(InspectionSummary Summary, IReadOnlyList<string> Labels, IReadOnlyList<int> Samples);

/// <summary>Nested summary of a review. A null note is written as an explicit JSON null.</summary>
internal sealed record InspectionSummary(
    int Score, string Verdict, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Note);

/// <summary>
/// Source B's event generator: each call returns the next review of one entity. The score drifts, the verdict and labels
/// follow from it, and the samples keep the most recent scores. The sequence is a pure function of seed and entity.
/// </summary>
internal sealed class InspectionEventGenerator
{
    public const int SampleWindow = 3;

    private readonly Queue<int> recent = new(SampleWindow);
    private ulong state;
    private long sequence;
    private int score = 50;

    public InspectionEventGenerator(int seed, string entityId)
    {
        // FNV-1a over the entity, mixed with the seed: stable across processes, unlike string.GetHashCode.
        var hash = 14695981039346656037UL;
        foreach (var value in Encoding.UTF8.GetBytes(entityId))
        {
            hash = unchecked((hash ^ value) * 1099511628211UL);
        }

        state = unchecked(hash + ((ulong)(uint)seed * 0x9E3779B97F4A7C15UL));
    }

    public InspectionEvent Next()
    {
        sequence++;
        score = Math.Clamp(score + Draw(17) - 8, 0, 100);
        if (recent.Count == SampleWindow)
        {
            recent.Dequeue();
        }

        recent.Enqueue(score);
        var verdict = score >= 60 ? "pass" : score >= 40 ? "recheck" : "hold";
        var note = sequence % 2 == 0 ? string.Create(CultureInfo.InvariantCulture, $"synthetic review {sequence}") : null;
        string[] labels = verdict == "pass" ? ["routine"] : ["routine", "follow-up"];
        return new InspectionEvent(new InspectionSummary(score, verdict, note), labels, [.. recent]);
    }

    // SplitMix64: a small seeded stream with a fixed algorithm.
    private int Draw(int bound)
    {
        var z = unchecked(state += 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return (int)((z ^ (z >> 31)) % (ulong)bound);
    }
}
