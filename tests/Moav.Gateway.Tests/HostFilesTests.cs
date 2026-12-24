using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Moav.Gateway.Tests;

/// <summary>No two test hosts may share a database file: parallel hosts would contend for its locks.</summary>
public sealed class HostFilesTests
{
    [Fact]
    public async Task EveryHostHasItsOwnDatabaseFilesAndRemovesThem()
    {
        var first = new ProviderGatewayFactory();
        var second = new ProviderGatewayFactory();
        var probes = new GatewayFactory();
        string[] ledgers;
        string[] histories;
        try
        {
            IServiceProvider[] hosts = [first.Services, second.Services, probes.Services];
            ledgers = Paths(hosts, "Requests:Path");
            histories = Paths(hosts, "History:Path");
        }
        finally
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
            await probes.DisposeAsync();
        }

        string[] all = [.. ledgers, .. histories];
        Assert.Equal(all.Length, all.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(all, path =>
        {
            Assert.StartsWith(Path.GetTempPath(), path, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        });
    }

    private static string[] Paths(IServiceProvider[] hosts, string key) =>
        [.. hosts.Select(host => host.GetRequiredService<IConfiguration>()[key] ?? string.Empty)];
}
