using Moav.Simulation.Generators;

namespace Moav.Provider.SyntheticUavA;

/// <summary>The embedded definition <c>synthetic/demo.uav-a/dataset.json</c>.</summary>
internal static class SimulationDataset
{
    internal const string ResourceName = "Moav.Provider.SyntheticUavA.dataset.json";

    private static readonly Lazy<DatasetDefinition> Loaded = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public static DatasetDefinition Definition => Loaded.Value;

    private static DatasetDefinition Load()
    {
        using var stream = typeof(SimulationDataset).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded dataset resource '{ResourceName}' is missing.");
        using var reader = new StreamReader(stream);
        return DatasetDefinitionLoader.Load(reader.ReadToEnd());
    }
}
