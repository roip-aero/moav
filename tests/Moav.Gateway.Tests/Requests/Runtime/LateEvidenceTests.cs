using Microsoft.Extensions.DependencyInjection;
using Moav.Application.Requests.Abstractions;
using Moav.Gateway.Runtime;
using Moav.Gateway.Tests.Requests.Hosting;
using Moav.Infrastructure.Sqlite.Requests;
using static Moav.Gateway.Tests.Requests.Hosting.RequestHostFactory;

namespace Moav.Gateway.Tests.Requests.Runtime;

public sealed class LateEvidenceTests
{
    [Fact]
    public async Task Repeating_an_acknowledgement_after_an_ambiguous_write_keeps_one_record()
    {
        using var directory = new LedgerDirectory();
        await using var host = Create(directory);
        using var client = await host.StartAsync();
        var id = await SubmitAsync(client, Submission("synthetic"));
        await UntilStatusAsync(client, id, "succeeded");

        var token = TestContext.Current.CancellationToken;
        var gateway = host.Services.GetRequiredService<GatewayLedger>();
        var evidence = new LateEvidence(id, DateTimeOffset.UnixEpoch, "LATE_CANCELLATION", "Synthetic acknowledgement");
        await gateway.RecordLateEvidenceAsync(evidence, token);
        await gateway.RecordLateEvidenceAsync(evidence, token);

        var ledger = new SqliteRequestLedger(directory.LedgerPath);
        Assert.Equal(evidence, Assert.Single(await ledger.ReadLateEvidenceAsync(id, token)));
    }
}
