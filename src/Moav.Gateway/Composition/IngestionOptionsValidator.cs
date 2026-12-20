using Microsoft.Extensions.Options;
using Moav.Application;

namespace Moav.Gateway.Composition;

/// <summary>Validates the <c>Ingestion</c> section with <see cref="IngestionOptions.Validate"/>; messages name the option path.</summary>
internal sealed class IngestionOptionsValidator : IValidateOptions<IngestionOptions>
{
    public ValidateOptionsResult Validate(string? name, IngestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            options.Validate();
            return ValidateOptionsResult.Success;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            // IngestionOptions.Validate reports "Ingestion:<Name> must be positive." as the exception message.
            return ValidateOptionsResult.Fail(ex.Message);
        }
    }
}
