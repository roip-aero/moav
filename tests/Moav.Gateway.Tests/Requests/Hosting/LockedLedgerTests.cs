using System.Net;
using Microsoft.Data.Sqlite;
using Moav.Application.Requests.Abstractions;
using Moav.Infrastructure.Sqlite.Requests;
using static Moav.Gateway.Tests.Requests.Hosting.RequestHostFactory;

namespace Moav.Gateway.Tests.Requests.Hosting;

/// <summary>A ledger that another connection holds for a moment is busy, not unavailable.</summary>
public sealed class LockedLedgerTests
{
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(1);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpeningWaitsForABriefExclusiveLockOnANewFile()
    {
        using var directory = new LedgerDirectory();
        // A file still in rollback-journal mode, locked as by another instance that is creating it.
        await using var other = await LockAsync(directory.LedgerPath);

        var opening = OnOwnThread(() => new SqliteRequestLedger(directory.LedgerPath));
        await ReleaseAfterHoldAsync(other, opening);

        Assert.Empty((await (await opening).QueryAsync(new RequestQuery(), Token)).Items);
    }

    [Fact]
    public async Task SubmissionWaitsForABriefWriteLock()
    {
        using var directory = new LedgerDirectory();
        await using var host = RequestHostFactory.Create(directory);
        using var client = await host.StartAsync();
        await using var other = await LockAsync(directory.LedgerPath);

        var submitting = PostAsync(client, Submission("locked"));
        await ReleaseAfterHoldAsync(other, submitting);

        using var response = await submitting;
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    // One gateway per ledger is the supported deployment (ADR-001): two dispatchers on one file have no defined execution
    // order, so only availability is asserted. Sharing must not look like a broken ledger.
    [Fact]
    public async Task TwoHostsOnOneLedgerKeepItAvailable()
    {
        using var directory = new LedgerDirectory();
        await using var first = RequestHostFactory.Create(directory);
        await using var second = RequestHostFactory.Create(directory);
        using var one = await first.StartAsync();
        using var two = await second.StartAsync();

        var ids = await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            SubmitAsync(i % 2 == 0 ? one : two, Submission("shared-" + i))));

        Assert.Equal(ids.Length, ids.Distinct().Count());
        foreach (var id in ids)
        {
            // Either host reads what the other accepted.
            await GetAsync(one, "requests/" + id);
            await GetAsync(two, "requests/" + id);
        }
    }

    private static async Task<SqliteConnection> LockAsync(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "BEGIN EXCLUSIVE";
        await command.ExecuteNonQueryAsync(Token);
        return connection;
    }

    // Holding the lock is the scenario itself, not a wait for something to happen. The hold must end within the ledger's
    // busy timeout, so it has its own thread: while other hosts start, a thread-pool timer can resume seconds late.
    private static Task<int> ReleaseAfterHoldAsync(SqliteConnection holder, Task blocked) =>
        OnOwnThread(() =>
        {
            Thread.Sleep(Hold);
            Assert.False(blocked.IsCompleted, "the call did not wait for the lock");
            using var command = holder.CreateCommand();
            command.CommandText = "ROLLBACK";
            return command.ExecuteNonQuery();
        });

    // Starts at once even when the thread pool is starved.
    private static Task<T> OnOwnThread<T>(Func<T> work) =>
        Task.Factory.StartNew(work, Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
