using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Moav.Client;

/// <summary>Optional dependency-injection registration. Direct construction of <see cref="CommunicationClient"/> needs none of it.</summary>
public static class MoavClientServiceCollectionExtensions
{
    /// <summary>
    /// Registers one singleton <see cref="ICommunicationClient"/> configured by <paramref name="configure"/>. The client owns its
    /// HttpClient and is disposed with the service provider. Hosted start-up (connecting at application start) is left to the
    /// application.
    /// </summary>
    public static IServiceCollection AddMoavClient(this IServiceCollection services, Action<CommunicationClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddOptions<CommunicationClientOptions>().Configure(configure);
        services.TryAddSingleton<ICommunicationClient>(provider => new CommunicationClient(
            provider.GetRequiredService<IOptions<CommunicationClientOptions>>().Value,
            httpClient: null,
            provider.GetService<ILogger<CommunicationClient>>()));
        return services;
    }
}
