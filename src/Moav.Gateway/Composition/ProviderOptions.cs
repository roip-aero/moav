using Microsoft.Extensions.Options;
using Moav.Contracts.Identity;

namespace Moav.Gateway.Composition;

/// <summary>Provider adapters the gateway can compose. Exactly one is configured per deployment (ADR-004).</summary>
public enum ProviderType
{
    /// <summary>No provider: host probes only, data services report <c>PROVIDER_UNAVAILABLE</c>.</summary>
    None,

    /// <summary>Deterministic synthetic source A.</summary>
    SyntheticUavA,
}

/// <summary>Configuration section <c>Provider</c>: which adapter to compose and its settings.</summary>
public sealed class ProviderOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Provider";

    /// <summary>Default <see cref="InstanceId"/>.</summary>
    public const string DefaultInstanceId = "synthetic-uav-a";

    /// <summary>Adapter to compose. Defaults to <see cref="ProviderType.None"/>.</summary>
    public ProviderType Type { get; set; } = ProviderType.None;

    /// <summary>Adapter instance ID published in the catalog, distinct from originating providerIds.</summary>
    public string InstanceId { get; set; } = DefaultInstanceId;

    /// <summary>Source seed (synthetic providers). Null uses the provider default.</summary>
    public int? Seed { get; set; }

    /// <summary>Optional synthetic catalog file. Defaults to the embedded catalog.</summary>
    public string? CatalogPath { get; set; }

    /// <summary>Production period in milliseconds (synthetic providers). Null uses the catalog's expected interval.</summary>
    public int? IntervalMs { get; set; }

    /// <summary>Reports buffered by the provider for the gateway reader. Null uses the provider default.</summary>
    public int? BufferCapacity { get; set; }
}

/// <summary>Validates <see cref="ProviderOptions"/>; failure messages name the option path.</summary>
internal sealed class ProviderOptionsValidator : IValidateOptions<ProviderOptions>
{
    // Mirrors the accepted ranges of the synthetic provider so invalid values fail at startup with their path.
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

        if (options.Type != ProviderType.None && !ResourceId.IsValidLocal(options.InstanceId))
        {
            failures.Add($"{Section}:{nameof(ProviderOptions.InstanceId)} '{options.InstanceId}' must be a lowercase identifier of letters, digits, dots and hyphens.");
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
