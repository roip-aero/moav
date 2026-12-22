#:project ../src/Moav.Gateway/Moav.Gateway.csproj
#:project ../src/Moav.Client/Moav.Client.csproj
#:package Microsoft.AspNetCore.Mvc.Testing
#:property PreserveCompilationContext=true
#:property PublishAot=false

using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Moav.Client;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Composition;

try
{
    await RunSmokeAsync();
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

static async Task RunSmokeAsync()
{
    Environment.SetEnvironmentVariable("Logging__EventLog__LogLevel__Default", "None");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var token = deadline.Token;
    Environment.SetEnvironmentVariable("Provider__Type", "SyntheticUavA");
    Environment.SetEnvironmentVariable("Provider__IntervalMs", "250");
    Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_MOAV_GATEWAY", Path.GetFullPath("src/Moav.Gateway"));

    // Run the gateway entry point on real loopback sockets, with an owned lifetime even on Windows.
    await using var gateway = new WebApplicationFactory<ProviderOptions>();
    gateway.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
    using var http = gateway.CreateClient();
    while (true)
    {
        using var ready = await http.GetAsync(new Uri("health/ready", UriKind.Relative), token);
        if (ready.StatusCode != HttpStatusCode.ServiceUnavailable)
        {
            ready.EnsureSuccessStatusCode();
            break;
        }
        await Task.Delay(100, token);
    }

    var trace = new TaskCompletionSource<ActivityTraceId>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var listener = new ActivityListener
    {
        ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        ActivityStopped = activity => trace.TrySetResult(activity.TraceId),
    };
    ActivitySource.AddActivityListener(listener);
    using var info = await http.GetAsync(new Uri("api/v1/system/info", UriKind.Relative), token);
    info.EnsureSuccessStatusCode();
    Console.WriteLine($"GET /api/v1/system/info {(int)info.StatusCode} trace {await trace.Task.WaitAsync(token)}");

    await using var client = new CommunicationClient(new() { BaseAddress = http.BaseAddress! });
    await client.ConnectAsync(token);
    var stream = new StreamKey("demo.uav-a", "unit-a", "a.level");
    await using var subscription = await client.SubscribeSignalsAsync(
        [stream], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, token);

    // Subscribe first so the C# buffer covers the Node client's first live delivery.
    using var node = Process.Start(new ProcessStartInfo("node")
    {
        ArgumentList = { "scripts/smoke.mjs", http.BaseAddress!.AbsoluteUri },
        RedirectStandardOutput = true,
    })!;
    string output;
    try
    {
        output = await node.StandardOutput.ReadToEndAsync(token);
        await node.WaitForExitAsync(token);
    }
    finally
    {
        if (!node.HasExited)
        {
            node.Kill(entireProcessTree: true);
            await node.WaitForExitAsync();
        }
    }
    if (node.ExitCode != 0)
    {
        throw new InvalidOperationException($"Node exited with {node.ExitCode}: {output}");
    }

    using var result = JsonDocument.Parse(output);
    var ts = result.RootElement;
    await foreach (var batch in subscription.ReadAllAsync(token))
    {
        foreach (var item in batch.Observations)
        {
            if (item.ObservationRef != ts.GetProperty("observationRef").GetString())
            {
                continue;
            }

            if (new StreamKey(item.ProviderId, item.EntityId, item.SignalId) != stream ||
                item.ProviderId != ts.GetProperty("providerId").GetString() ||
                item.EntityId != ts.GetProperty("entityId").GetString() ||
                item.SignalId != ts.GetProperty("signalId").GetString() ||
                item.SourceTimestamp is null || item.SourceTimestamp != ts.GetProperty("sourceTimestamp").GetDateTimeOffset() ||
                item.Value?.GetInt32() != ts.GetProperty("value").GetInt32())
            {
                throw new InvalidOperationException($"Observation mismatch: {item} vs {ts}");
            }

            Console.WriteLine($"C# and TypeScript matched {ts}");
            return;
        }
    }
    throw new InvalidOperationException("Stream closed before a matching observation arrived.");
}