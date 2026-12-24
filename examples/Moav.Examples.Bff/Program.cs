using Moav.Examples.Bff.Hosting;

namespace Moav.Examples.Bff;

// A named, internal entry point: a test can host this application and a gateway side by side.
internal static class Program
{
    public static async Task Main(string[] args)
    {
        await using var app = BffHost.Build(args);
        await app.RunAsync();
    }
}
