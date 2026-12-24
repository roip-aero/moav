using Microsoft.Data.Sqlite;
using Moav.Application.Requests.Abstractions;

namespace Moav.Application.Tests.Requests.Admission;

public sealed class AcceptanceTimeTests
{
    [Fact]
    public async Task Waiting_for_a_writer_does_not_spend_the_execution_budget()
    {
        var token = TestContext.Current.CancellationToken;
        var entering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new AdmissionHarness(wrap: store => new SignallingStore(store, entering));
        using var writer = new SqliteConnection($"Data Source={harness.LedgerPath};Pooling=False");
        writer.Open();
        using var transaction = writer.BeginTransaction();
        var pending = Task.Run(() => harness.SubmitAsync(body => body["timeoutMs"] = 100), token);
        await entering.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        transaction.Commit();

        var detail = (await pending).Request!.Detail;
        var accepted = harness.Time.GetUtcNow();
        Assert.Equal(accepted, detail.AcceptedAt);
        Assert.Equal(accepted, detail.UpdatedAt);
        Assert.Equal(accepted.AddMilliseconds(100), detail.Deadline);
        Assert.Equal(accepted, Assert.Single(harness.Notified).Timestamp);
    }

    private sealed class SignallingStore(IRequestAdmissionStore inner, TaskCompletionSource entering) : IRequestAdmissionStore
    {
        public Task<StoredRequest?> FindByKeyAsync(string idempotencyKey, CancellationToken cancellationToken) =>
            inner.FindByKeyAsync(idempotencyKey, cancellationToken);

        public Task<AdmissionResult> AdmitAsync(NewRequest request, int maximumPending, CancellationToken cancellationToken)
        {
            entering.SetResult();
            return inner.AdmitAsync(request, maximumPending, cancellationToken);
        }
    }
}
