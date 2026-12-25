using Microsoft.Extensions.Options;
using Moav.Application.Catalog;

namespace Moav.Gateway.Composition;

/// <summary>Configuration section <c>Gateway</c>: the browser origin allowlist and the catalog ceilings.</summary>
internal sealed class GatewayOptions
{
    public const string SectionName = "Gateway";

    /// <summary>
    /// Browser origins accepted besides loopback origins, each <c>scheme://host[:port]</c>. Get-only, so it is validated from
    /// the raw configuration: an empty list is the same as an omitted one.
    /// </summary>
    public IList<string> AllowedOrigins { get; } = [];

    public int MaxEntities { get; set; } = CatalogLimits.DefaultMaxEntities;

    public int MaxStreamIdentities { get; set; } = CatalogLimits.DefaultMaxStreamIdentities;

    public CatalogLimits ToCatalogLimits() => new() { MaxEntities = MaxEntities, MaxStreamIdentities = MaxStreamIdentities };
}

/// <summary>Validates <see cref="GatewayOptions"/>; failure messages name the option path.</summary>
internal sealed class GatewayOptionsValidator(IConfiguration configuration) : IValidateOptions<GatewayOptions>
{
    public ValidateOptionsResult Validate(string? name, GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        const string Section = GatewayOptions.SectionName;
        var section = configuration.GetSection(Section);
        if (!string.IsNullOrEmpty(section.Value))
        {
            errors.Add($"{Section} must contain named settings.");
        }

        foreach (var supplied in section.GetChildren())
        {
            if (!typeof(GatewayOptions).GetProperties().Any(p => p.Name.Equals(supplied.Key, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"{supplied.Path} is not a recognized gateway setting.");
            }
        }

        var origins = section.GetSection(nameof(GatewayOptions.AllowedOrigins));
        if (!string.IsNullOrEmpty(origins.Value))
        {
            errors.Add($"{origins.Path} must be a list; supply {origins.Path}:0, {origins.Path}:1 and so on.");
        }

        foreach (var origin in origins.GetChildren())
        {
            if (!BrowserOrigin.TryParse(origin.Value, out _))
            {
                errors.Add($"{origin.Path} '{origin.Value}' must be an http or https origin such as https://host:8443, without a path or wildcard.");
            }
        }

        if (options.MaxEntities <= 0)
        {
            errors.Add($"{Section}:{nameof(options.MaxEntities)} must be positive.");
        }

        if (options.MaxStreamIdentities <= 0)
        {
            errors.Add($"{Section}:{nameof(options.MaxStreamIdentities)} must be positive.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
