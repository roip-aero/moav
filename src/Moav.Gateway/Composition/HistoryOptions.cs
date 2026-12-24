using Microsoft.Extensions.Options;
using Moav.Application.History.Maintenance;

namespace Moav.Gateway.Composition;

internal sealed class HistoryOptions
{
    public bool Enabled { get; set; }
    public string Path { get; set; } = "moav-history.sqlite";
    public int Capacity { get; set; } = 2048;
    public int BatchSize { get; set; } = 100;
    public int FlushIntervalMs { get; set; } = 100;
    public int MaxAttempts { get; set; } = 3;
    public int RetryDelayMs { get; set; } = 50;
    public int MaxRetryDelayMs { get; set; } = 1000;
    public int ShutdownTimeoutMs { get; set; } = 5000;
    public int RetentionMinutes { get; set; } = 60;
    public int MaintenanceBatchSize { get; set; } = 10000;
    public long BudgetBytes { get; set; } = HistoryMaintenance.BudgetBytes;
}

internal sealed class HistoryOptionsValidator(IConfiguration configuration) : IValidateOptions<HistoryOptions>
{
    public ValidateOptionsResult Validate(string? name, HistoryOptions options)
    {
        var errors = new List<string>();
        var section = configuration.GetSection("History");
        var properties = typeof(HistoryOptions).GetProperties();
        if (section.Value is not null)
        {
            errors.Add("History must contain named settings.");
        }
        foreach (var supplied in section.GetChildren())
        {
            if (!properties.Any(p => p.Name.Equals(supplied.Key, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"{supplied.Path} is not a recognized history setting.");
            }
        }
        foreach (var property in properties)
        {
            if (property.GetValue(options) is int and <= 0 or long and <= 0)
            {
                errors.Add($"History:{property.Name} must be positive.");
            }
        }
        if (options.BudgetBytes < 256L * 1024 * 1024)
        {
            errors.Add("History:BudgetBytes must be at least 268435456 (256 MiB) to allow for WAL space.");
        }
        const int tenYearsInMinutes = 10 * 365 * 24 * 60;
        if (options.RetentionMinutes > tenYearsInMinutes)
        {
            errors.Add($"History:RetentionMinutes cannot exceed {tenYearsInMinutes}.");
        }
        if (options.MaxRetryDelayMs < options.RetryDelayMs)
        {
            errors.Add("History:MaxRetryDelayMs must be at least History:RetryDelayMs.");
        }
        if (options.MaintenanceBatchSize > 10000)
        {
            errors.Add("History:MaintenanceBatchSize cannot exceed 10000.");
        }
        try
        {
            if (string.IsNullOrWhiteSpace(Path.GetFileName(Path.GetFullPath(options.Path))) ||
                Path.GetFileName(options.Path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                errors.Add("History:Path must name a file.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            errors.Add("History:Path is invalid.");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
