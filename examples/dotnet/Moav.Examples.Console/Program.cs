using System.Globalization;
using System.Text.Json;
using Moav.Client;
using Moav.Contracts.Serialization;
using Moav.Examples.Console;

const string Usage = """
    Usage: Moav.Examples.Console <gateway-url> [--operation-capability <name>] [--operation-input <json>]
                                 [--timeout-seconds <n>]
    """;

if (args.Length == 0 || args.Length % 2 == 0 || !Uri.TryCreate(args[0], UriKind.Absolute, out var address))
{
    Console.Error.WriteLine(Usage);
    return 2;
}

var options = new WalkthroughOptions();
var timeout = TimeSpan.FromSeconds(60);
try
{
    for (var i = 1; i < args.Length; i += 2)
    {
        var value = args[i + 1];
        switch (args[i])
        {
            case "--operation-capability":
                options = options with { OperationCapability = value };
                break;
            case "--operation-input":
                using (var document = JsonDocument.Parse(value))
                {
                    options = options with { OperationInput = document.RootElement.Clone() };
                }

                break;
            case "--timeout-seconds":
                timeout = TimeSpan.FromSeconds(int.Parse(value, CultureInfo.InvariantCulture));
                break;
            default:
                Console.Error.WriteLine(Usage);
                return 2;
        }
    }
}
catch (Exception error) when (error is JsonException or FormatException or OverflowException)
{
    Console.Error.WriteLine($"{error.Message}{Environment.NewLine}{Usage}");
    return 2;
}

// One deadline bounds the whole walkthrough; Ctrl+C cancels it and lets disposal run.
using var deadline = new CancellationTokenSource(timeout);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    deadline.Cancel();
};

try
{
    await using var client = new CommunicationClient(new CommunicationClientOptions
    {
        BaseAddress = address,
        ApplicationId = "moav-example-console",
    });
    var result = await Walkthrough.RunAsync(client, options, Console.Error.WriteLine, deadline.Token);

    // stdout carries only the JSON result, in the gateway's wire conventions; progress goes to stderr.
    Console.WriteLine(JsonSerializer.Serialize(result, MoavJson.Options));
    return 0;
}
catch (OperationCanceledException) when (deadline.IsCancellationRequested)
{
    Console.Error.WriteLine("Cancelled or timed out.");
    return 1;
}
catch (Exception error) when (error is MoavException or InvalidOperationException)
{
    Console.Error.WriteLine($"{error.GetType().Name}: {error.Message}");
    return 1;
}
