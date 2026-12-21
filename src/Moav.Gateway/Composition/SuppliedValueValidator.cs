using System.Reflection;
using Microsoft.Extensions.Options;

namespace Moav.Gateway.Composition;

/// <summary>
/// Rejects options that are present in configuration but carry no value (for example <c>Provider__IntervalMs=</c>, an
/// empty JSON string, or a key that only has children). The binder would otherwise leave such a nullable setting null,
/// or a non-nullable one at its default, silently selecting the default that is reserved for omitted settings
/// (operations.md "Configuration and startup"). Reads the raw configuration section; failures name the option path.
/// Runs for normal startup (<c>ValidateOnStart</c>) and <c>--validate-config</c> alike.
/// </summary>
/// <typeparam name="TOptions">Options type bound from <paramref name="sectionName"/>.</typeparam>
internal sealed class SuppliedValueValidator<TOptions>(IConfiguration configuration, string sectionName) : IValidateOptions<TOptions>
    where TOptions : class
{
    private static readonly PropertyInfo[] Settable = typeof(TOptions)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanWrite && p.SetMethod!.IsPublic)
        .ToArray();

    public ValidateOptionsResult Validate(string? name, TOptions options)
    {
        // Exists() treats explicit JSON null leaves as absent. Their keys still appear on the parent.
        var children = configuration.GetSection(sectionName).GetChildren()
            .ToDictionary(child => child.Key, StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();
        foreach (var property in Settable)
        {
            if (children.TryGetValue(property.Name, out var supplied) && string.IsNullOrWhiteSpace(supplied.Value))
            {
                failures.Add($"{sectionName}:{property.Name} is present but empty; omit it to use the default, or supply a value.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
