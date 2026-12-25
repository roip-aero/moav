using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Catalog;

namespace Moav.Gateway.Composition;

/// <summary>
/// <c>--validate-config</c> (operations.md "Configuration and startup"): loads configuration with the host's precedence,
/// validates the typed options, composes the configured provider, loads and compiles its catalog, prints a short result
/// and returns an exit code. Never starts Kestrel, ingestion or provider production, and always releases the provider.
/// </summary>
internal static class ConfigValidation
{
    /// <summary>The command-line switch.</summary>
    public const string Switch = "--validate-config";

    /// <summary>True when <paramref name="args"/> request validation mode.</summary>
    public static bool IsRequested(IReadOnlyList<string> args) => args.Contains(Switch, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds configuration exactly as the web host does (<see cref="WebApplication.CreateBuilder(string[])"/>: content
    /// root, <c>ASPNETCORE_</c>/<c>DOTNET_</c> environment, <c>appsettings.json</c>, <c>appsettings.{Environment}.json</c>,
    /// user secrets in Development, environment variables and command-line overrides) from <paramref name="args"/>
    /// without the switch, and validates it. A configuration source that cannot be loaded (for example malformed JSON)
    /// is reported and returns 1.
    /// </summary>
    public static Task<int> RunAsync(string[] args, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);

        // The switch takes no value; removing it keeps the command-line provider from pairing it with the next argument.
        var hostArgs = args.Where(a => !string.Equals(a, Switch, StringComparison.OrdinalIgnoreCase)).ToArray();
        WebApplicationBuilder builder;
        try
        {
            builder = WebApplication.CreateBuilder(hostArgs);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException or UnauthorizedAccessException)
        {
            return FailAsync(output, [$"Configuration could not be loaded: {Describe(ex)}"]);
        }

        output.WriteLine($"Environment: {builder.Environment.EnvironmentName}");
        return ValidateAsync(builder.Configuration, output);
    }

    private static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
        {
            parts.Add(e.Message);
        }

        return string.Join(" ", parts.Distinct(StringComparer.Ordinal));
    }

    /// <summary>Validates <paramref name="configuration"/>. Returns 0 when valid, otherwise 1.</summary>
    /// <param name="configuration">Gateway configuration.</param>
    /// <param name="output">Receives the result lines.</param>
    /// <param name="configureServices">Optional service overrides (tests replace the provider factory).</param>
    /// <param name="cancellationToken">Cancels catalog loading.</param>
    public static async Task<int> ValidateAsync(
        IConfiguration configuration,
        TextWriter output,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(output);

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddGatewayConfiguration();
        configureServices?.Invoke(services);
        await using var provider = services.BuildServiceProvider();

        ProviderOptions providerOptions;
        IngestionOptions ingestionOptions;
        GatewayOptions gatewayOptions;
        try
        {
            // Same semantics as ValidateOnStart: every registered options validator runs and all failures are reported.
            provider.GetService<IStartupValidator>()?.Validate();
            providerOptions = provider.GetRequiredService<IOptions<ProviderOptions>>().Value;
            ingestionOptions = provider.GetRequiredService<IOptions<IngestionOptions>>().Value;
            gatewayOptions = provider.GetRequiredService<IOptions<GatewayOptions>>().Value;
        }
        catch (OptionsValidationException ex)
        {
            return await FailAsync(output, ex.Failures).ConfigureAwait(false);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OptionsValidationException))
        {
            return await FailAsync(output, ex.InnerExceptions.OfType<OptionsValidationException>().SelectMany(e => e.Failures)).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // Binding failures (e.g. an unknown enum value) carry the option path in their message.
            return await FailAsync(output, [ex.Message]).ConfigureAwait(false);
        }

        // Not a startup failure: a running gateway degrades only history when its storage is unusable. Validation still says so.
        var history = provider.GetRequiredService<IOptions<HistoryOptions>>().Value;
        if (history.Enabled && Directory.Exists(history.Path))
        {
            return await FailAsync(output, ["History:Path must name a file, not a directory."]).ConfigureAwait(false);
        }

        ComposedProvider? composed;
        try
        {
            composed = provider.GetRequiredService<IProviderFactory>().Create(providerOptions, provider.GetRequiredService<TimeProvider>());
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return await FailAsync(output, [ex.Message]).ConfigureAwait(false);
        }

        if (composed is null)
        {
            await output.WriteLineAsync("Configuration valid: no provider configured (host probes only).").ConfigureAwait(false);
            return 0;
        }

        // The setting that selected the catalog, so a catalog failure points at what to change.
        var source = $"{ProviderOptions.SectionName}:{(providerOptions.CatalogPath is null ? nameof(ProviderOptions.Type) : nameof(ProviderOptions.CatalogPath))}";
        try
        {
            await composed.Lifecycle.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var catalog = await composed.Metadata.LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
            var compiled = CatalogCompiler.Compile(catalog, providerOptions.ResolvedInstanceId, ingestionOptions.MaxDepth,
                limits: gatewayOptions.ToCatalogLimits());
            await output.WriteLineAsync(
                $"Configuration valid: provider {providerOptions.Type} ({providerOptions.ResolvedInstanceId}), catalog {compiled.Revision} " +
                $"with {compiled.Manifest.Reports.Count} report(s) and {compiled.Manifest.Signals.Count} signal(s).").ConfigureAwait(false);
            return 0;
        }
        catch (CatalogValidationException ex)
        {
            return await FailAsync(output, ex.Errors.Select(e => $"{source} Catalog: {e}")).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return await FailAsync(output, [$"{source} Provider preparation failed: {ex.Message}"]).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseAsync(composed).ConfigureAwait(false);
        }
    }

    private static async Task ReleaseAsync(ComposedProvider composed)
    {
        try
        {
            await composed.Lifecycle.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await composed.Lifecycle.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<int> FailAsync(TextWriter output, IEnumerable<string> failures)
    {
        await output.WriteLineAsync("Configuration invalid:").ConfigureAwait(false);
        foreach (var failure in failures)
        {
            await output.WriteLineAsync("  " + failure).ConfigureAwait(false);
        }

        return 1;
    }
}
