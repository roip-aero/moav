using Microsoft.Extensions.Options;
using Moav.Application.Requests.Execution;

namespace Moav.Gateway.Composition;

/// <summary>Configuration section <c>Requests</c>: the durable ledger, execution ceilings and notification limits.</summary>
internal sealed class RequestOptions
{
    public const string SectionName = "Requests";

    public string Path { get; set; } = "requests.db";
    public int Workers { get; set; } = 4;
    public int MaximumPending { get; set; } = 100;
    public int MaximumOutputBytes { get; set; } = 1024 * 1024;
    public int RetentionHours { get; set; } = 24;
    public int MaintenanceBatchSize { get; set; } = 1000;
    public int MaxSubscriptionsPerConnection { get; set; } = 32;
    public int MaxFilterIdsPerConnection { get; set; } = 500;
    public int NotificationQueueCapacity { get; set; } = 256;

    public RequestExecutionOptions Execution() =>
        new() { Workers = Workers, MaximumPending = MaximumPending, MaximumOutputBytes = MaximumOutputBytes };
}

/// <summary>Validates <see cref="RequestOptions"/> without touching storage; failure messages name the option path.</summary>
internal sealed class RequestOptionsValidator(IConfiguration configuration) : IValidateOptions<RequestOptions>
{
    public ValidateOptionsResult Validate(string? name, RequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        const string Section = RequestOptions.SectionName;
        var section = configuration.GetSection(Section);
        if (section.Value is not null)
        {
            errors.Add($"{Section} must contain named settings.");
        }

        foreach (var supplied in section.GetChildren())
        {
            if (!typeof(RequestOptions).GetProperties().Any(p => p.Name.Equals(supplied.Key, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"{supplied.Path} is not a recognized request setting.");
            }
        }

        Range(nameof(options.Workers), options.Workers, 1, 64);
        Range(nameof(options.MaximumPending), options.MaximumPending, 1, 10_000);
        Range(nameof(options.MaximumOutputBytes), options.MaximumOutputBytes, 1, 1024 * 1024);
        Range(nameof(options.RetentionHours), options.RetentionHours, 24, 24 * 365);
        Range(nameof(options.MaintenanceBatchSize), options.MaintenanceBatchSize, 1, 10_000);
        Range(nameof(options.MaxSubscriptionsPerConnection), options.MaxSubscriptionsPerConnection, 1, 100);
        Range(nameof(options.MaxFilterIdsPerConnection), options.MaxFilterIdsPerConnection, 1, 1000);
        Range(nameof(options.NotificationQueueCapacity), options.NotificationQueueCapacity, 1, 10_000);
        ValidatePath(options.Path, errors);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);

        void Range(string property, int value, int minimum, int maximum)
        {
            if (value < minimum || value > maximum)
            {
                errors.Add($"{Section}:{property} must be between {minimum} and {maximum}.");
            }
        }
    }

    private void ValidatePath(string path, List<string> errors)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(path);
            if (string.IsNullOrWhiteSpace(System.IO.Path.GetFileName(full)) ||
                System.IO.Path.GetFileName(path).IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
                Directory.Exists(full))
            {
                errors.Add("Requests:Path must name a file.");
            }
            else if (configuration.GetValue<bool>("History:Enabled") &&
                configuration["History:Path"] is var history &&
                string.Equals(full, System.IO.Path.GetFullPath(string.IsNullOrWhiteSpace(history) ? new HistoryOptions().Path : history),
                    StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("Requests:Path must differ from History:Path; the request ledger is a separate database.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or InvalidOperationException)
        {
            errors.Add("Requests:Path is invalid.");
        }
    }
}
