using Microsoft.Extensions.Options;
using Moav.Contracts.Identity;
using Moav.Provider.Benchmark;
using Moav.Provider.SyntheticUavA;

namespace Moav.Gateway.Composition;

/// <summary>Provider adapters the gateway can compose. Exactly one is configured per deployment (ADR-004).</summary>
public enum ProviderType
{
    /// <summary>No provider: host probes only, data services report <c>PROVIDER_UNAVAILABLE</c>.</summary>
    None,

    /// <summary>The combined adapter: synthetic A (simulation dataset), B and the ground station.</summary>
    Demo,

    /// <summary>Deterministic synthetic source A.</summary>
    SyntheticUavA,

    /// <summary>Independent synthetic source B.</summary>
    SyntheticUavB,

    /// <summary>The synthetic ground station.</summary>
    GroundStation,

    /// <summary>The read-only synthetic benchmark source.</summary>
    Benchmark,
}

/// <summary>Configuration section <c>Provider</c>: which adapter to compose and its settings.</summary>
public sealed class ProviderOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Provider";

    /// <summary>Adapter to compose. Defaults to <see cref="ProviderType.None"/>.</summary>
    public ProviderType Type { get; set; } = ProviderType.None;

    /// <summary>
    /// Adapter instance ID published in the catalog, distinct from originating providerIds. Null uses
    /// <see cref="ResolvedInstanceId"/>'s default for the type.
    /// </summary>
    public string? InstanceId { get; set; }

    /// <summary>The supplied <see cref="InstanceId"/>, else the default of <see cref="Type"/>.</summary>
    public string ResolvedInstanceId => InstanceId ?? Type switch
    {
        ProviderType.Demo => "demo.combined",
        ProviderType.SyntheticUavB => "synthetic-uav-b",
        ProviderType.GroundStation => "ground-station",
        ProviderType.Benchmark => "benchmark",
        _ => "synthetic-uav-a",
    };

    /// <summary>
    /// Dataset of synthetic A. Null uses the fixture for <see cref="ProviderType.SyntheticUavA"/>; the combined adapter
    /// always runs the simulation dataset.
    /// </summary>
    public SyntheticUavADataset? Dataset { get; set; }

    /// <summary>
    /// Source seed (synthetic providers). Null uses the provider default. The combined adapter gives A this seed and B the
    /// next one; the station is scripted and takes none.
    /// </summary>
    public int? Seed { get; set; }

    /// <summary>Optional catalog file of a single UAV source. Defaults to the built-in catalog.</summary>
    public string? CatalogPath { get; set; }

    /// <summary>Production period in milliseconds (synthetic providers). Null uses the catalog's expected interval.</summary>
    public int? IntervalMs { get; set; }

    /// <summary>Reports buffered by each source for its reader. Null uses the provider default.</summary>
    public int? BufferCapacity { get; set; }

    /// <summary>Rate profile of the benchmark source; only valid for it. Null uses the sustained profile.</summary>
    public BenchmarkProfile? Profile { get; set; }
}

/// <summary>Validates <see cref="ProviderOptions"/>; failure messages name the option path.</summary>
internal sealed class ProviderOptionsValidator : IValidateOptions<ProviderOptions>
{
    // Mirrors the accepted ranges of the synthetic providers so invalid values fail at startup with their path.
    private const int MaxIntervalMs = 3_600_000;
    private const int MaxBufferCapacity = 10_000;

    public ValidateOptionsResult Validate(string? name, ProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        const string Section = ProviderOptions.SectionName;

        if (!Enum.IsDefined(options.Type))
        {
            failures.Add($"{Section}:{nameof(ProviderOptions.Type)} '{options.Type}' is not a known provider type.");
        }

        if (options.Type != ProviderType.None && !ResourceId.IsValidLocal(options.ResolvedInstanceId))
        {
            failures.Add($"{Section}:{nameof(ProviderOptions.InstanceId)} '{options.InstanceId}' must be a lowercase identifier of letters, digits, dots and hyphens.");
        }

        if (options.Dataset is { } dataset)
        {
            if (!Enum.IsDefined(dataset))
            {
                failures.Add($"{Section}:{nameof(ProviderOptions.Dataset)} '{dataset}' is not a known dataset.");
            }
            else if (options.Type == ProviderType.Demo && dataset != SyntheticUavADataset.Simulation)
            {
                failures.Add($"{Section}:{nameof(ProviderOptions.Dataset)} must be {nameof(SyntheticUavADataset.Simulation)} or omitted for {options.Type}.");
            }
        }

        if (options.Profile is { } profile)
        {
            if (!Enum.IsDefined(profile))
            {
                failures.Add($"{Section}:{nameof(ProviderOptions.Profile)} '{profile}' is not a known benchmark profile.");
            }
            else if (options.Type != ProviderType.Benchmark)
            {
                failures.Add($"{Section}:{nameof(ProviderOptions.Profile)} is not supported for {options.Type}.");
            }
        }

        // Silently ignoring a catalog file would serve a catalog other than the one asked for.
        if (options.CatalogPath is not null &&
            options.Type is ProviderType.Demo or ProviderType.GroundStation or ProviderType.Benchmark)
        {
            failures.Add($"{Section}:{nameof(ProviderOptions.CatalogPath)} is not supported for {options.Type}.");
        }

        if (options.IntervalMs is < 1 or > MaxIntervalMs)
        {
            failures.Add($"{Section}:{nameof(ProviderOptions.IntervalMs)} must be between 1 and {MaxIntervalMs}.");
        }

        if (options.BufferCapacity is < 1 or > MaxBufferCapacity)
        {
            failures.Add($"{Section}:{nameof(ProviderOptions.BufferCapacity)} must be between 1 and {MaxBufferCapacity}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
