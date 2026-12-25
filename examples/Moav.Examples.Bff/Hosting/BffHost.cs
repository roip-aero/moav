using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Moav.Client;
using Moav.Examples.Bff.Downstream;
using Moav.Examples.Bff.Records;

namespace Moav.Examples.Bff.Hosting;

/// <summary>Composition of the reference BFF.</summary>
public static class BffHost
{
    private const string DefaultUrl = "http://127.0.0.1:5090";

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (string.IsNullOrEmpty(builder.Configuration["urls"]))
        {
            builder.WebHost.UseUrls(DefaultUrl);
        }

        // Anonymous reference application: loopback host names only unless configured.
        builder.Configuration["AllowedHosts"] ??= "localhost;127.0.0.1;[::1]";
        configure?.Invoke(builder);
        builder.AddTelemetry();

        var settings = Read(builder.Configuration);
        builder.Services.AddOptions<BffOptions>().Configure(options => builder.Configuration.GetSection(BffOptions.Section).Bind(options));
        builder.Services.PostConfigure<BffOptions>(Default);
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(services => new RecordStore(Path.Combine(
            builder.Environment.ContentRootPath, services.GetRequiredService<IOptions<BffOptions>>().Value.DatabasePath)));
        builder.Services.AddSingleton<CollectionState>();

        // Exactly one long-lived SDK client per configured gateway instance, keyed by its name.
        foreach (var gateway in settings.Gateways)
        {
            var (name, address) = (gateway.Name, gateway.BaseAddress!);
            builder.Services.AddKeyedSingleton<ICommunicationClient>(name, (services, _) => new CommunicationClient(
                new CommunicationClientOptions
                {
                    BaseAddress = address,
                    ApplicationId = "moav-reference-bff",
                    ConnectTimeout = TimeSpan.FromSeconds(5),
                    RequestTimeout = TimeSpan.FromSeconds(10),
                },
                logger: services.GetRequiredService<ILogger<CommunicationClient>>()));
            builder.Services.AddSingleton(services => new GatewayLink(
                name, services.GetRequiredKeyedService<ICommunicationClient>(name), services.GetRequiredService<TimeProvider>()));
        }

        // Stopped in reverse order: collection ends before the clients are released.
        builder.Services.AddHostedService<GatewayConnector>();
        builder.Services.AddHostedService<CollectorService>();

        var app = builder.Build();
        // A database the application may not use fails start-up, not the first request.
        app.Services.GetRequiredService<RecordStore>();
        app.UseHostFiltering();
        app.MapHealth();
        app.MapDownstream();
        return app;
    }

    private static BffOptions Read(ConfigurationManager configuration)
    {
        var options = new BffOptions();
        configuration.GetSection(BffOptions.Section).Bind(options);
        Default(options);
        options.Validate();
        return options;
    }

    private static void Default(BffOptions options)
    {
        if (options.Gateways.Count == 0)
        {
            options.Gateways.Add(new() { Name = "primary", BaseAddress = new("http://127.0.0.1:5080/") });
        }
    }
}
