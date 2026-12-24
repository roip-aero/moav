using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Application.Requests.Execution;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;
using Moav.Gateway.Tests.Requests.Hosting;
using Moav.Infrastructure.Sqlite.Requests;
using Moav.Provider.Abstractions;
using static Moav.Contracts.Requests.RequestStatus;

namespace Moav.Gateway.Tests.Requests.Crash;

public sealed class CrashTests
{
    private const string ChildPath = "MOAV_CRASH_LEDGER";
    private const string Boundary = "MOAV_CRASH_POINT";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(45);

    [Theory]
    [InlineData("before", 0)]
    [InlineData("accepted", 1, Accepted, Running, Succeeded)]
    [InlineData("overdue", 0, Accepted, TimedOut)]
    [InlineData("incompatible", 0, Accepted, Failed)]
    [InlineData("running", 0, Accepted, Running, Indeterminate)]
    [InlineData("invoked", 1, Accepted, Running, Indeterminate)]
    [InlineData("cancelling", 1, Accepted, Running, CancellationRequested, Indeterminate)]
    [InlineData("terminal", 1, Accepted, Running, Succeeded)]
    public async Task Restart(string point, int calls, params RequestStatus[] expected)
    {
        using var directory = new LedgerDirectory();
        var path = directory.LedgerPath;
        var id = await CrashAsync(path, point);
        var host = new Host(path, null);
        var ledger = host.Ledger;
        var original = await ledger.FindByKeyAsync("crash", Token);
        if (point == "before")
        {
            Assert.Null(original);
            Assert.Empty(await ledger.ReadUnresolvedAsync(0, 10, Token));
        }
        else
        {
            Assert.Equal(id, original!.Detail.RequestId);
            Assert.Equal(point switch
            {
                "running" or "invoked" => Running,
                "cancelling" => CancellationRequested,
                "terminal" => Succeeded,
                _ => Accepted,
            }, original.Detail.Status);
        }

        if (point == "overdue")
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        await using var dispatcher = host.CreateDispatcher(point == "incompatible" ? "changed" : host.AdapterInstanceId);
        await dispatcher.StartAsync(Token);
        if (point == "before")
        {
            Assert.False(File.Exists(path + ".calls"));
            var resubmitted = await host.SubmitAsync(dispatcher);
            Assert.False(resubmitted.Replayed);
            var fresh = resubmitted.Request!.Detail.RequestId;
            await Eventually.TrueAsync(async () => (await ledger.GetAsync(fresh, Token))!.Detail.Status == Succeeded, point);

            // Disposal does not wait for the dispatch loop, which would still hold the ledger when the directory is deleted.
            await dispatcher.StopAsync(Token).WaitAsync(Guard, Token);
            Assert.Equal([fresh], File.ReadAllLines(path + ".calls"));
            return;
        }

        await Eventually.TrueAsync(async () => (await ledger.GetAsync(id, Token))!.Detail.Status == expected[^1], point);
        await dispatcher.StopAsync(Token).WaitAsync(Guard, Token);
        var replay = await host.SubmitAsync(dispatcher);
        Assert.True(replay.Replayed);
        var detail = replay.Request!.Detail;
        Assert.Equal(id, detail.RequestId);
        Assert.Equal(expected.Length, detail.Revision);
        Assert.Equal(expected[^1], detail.Status);
        if (point == "incompatible")
        {
            Assert.Equal(ErrorCodes.IncompatibleOperation, detail.Outcome!.Error!.Code);
        }

        if (detail.Status == Succeeded)
        {
            Assert.Equal(2, detail.Outcome!.Result!.Value.GetProperty("completedSteps").GetInt32());
        }

        var rewrite = await ledger.TransitionAsync(new(id, detail.Revision, Cancelled, host.Clock.GetUtcNow()), Token);
        Assert.Equal(TransitionDisposition.Forbidden, rewrite.Disposition);
        var events = (await ledger.ReadEventsAsync(id, 20, null, Token))!.Items;
        Assert.Equal(expected, events.Select(e => e.Status));
        Assert.Equal(Enumerable.Range(1, expected.Length).Select(i => (long)i), events.Select(e => e.Revision));
        Assert.All(events, e => Assert.Equal(id, e.RequestId));
        Assert.Equal(Enumerable.Repeat(id, calls), File.Exists(path + ".calls") ? File.ReadAllLines(path + ".calls") : []);
    }

    private static async Task<string> CrashAsync(string path, string point)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            ArgumentList = { typeof(CrashTests).Assembly.Location, "-method", typeof(CrashTests).FullName + "." + nameof(Child) },
            Environment = { [ChildPath] = path, [Boundary] = point },
        };
        using var child = Process.Start(start)!;
        try
        {
            await Eventually.TrueAsync(() => child.HasExited || File.Exists(path + ".ready"), point, Guard);
            Assert.False(child.HasExited, point);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        }

        return File.ReadAllText(path + ".id");
    }

    [Fact]
    public async Task Child()
    {
        var path = Environment.GetEnvironmentVariable(ChildPath);
        Assert.SkipWhen(path is null, "Only launched by Restart.");
        var point = Environment.GetEnvironmentVariable(Boundary)!;
        var host = new Host(path!, point);
        if (point == "before")
        {
            // The existing transaction seam is internal to the SQLite assembly.
            typeof(SqliteRequestLedger).GetProperty("BeforeCommit", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(host.Ledger, (Action)(() => host.Park("uncommitted")));
        }

        await using var dispatcher = host.CreateDispatcher(host.AdapterInstanceId);
        var accepted = await host.SubmitAsync(dispatcher);
        await dispatcher.StartAsync(Token);
        if (point == "cancelling")
        {
            await host.Entered.Task.WaitAsync(Guard, Token);
            await dispatcher.CancelAsync(accepted.Request!.Detail.RequestId, Token);
        }

        await Task.Delay(Guard, Token);
        Assert.Fail("Parent did not terminate child.");
    }

    private sealed class Host(string path, string? point) : IAdmissionEnvironment, IRequestNotifications, IOperationExecutor
    {
        public string AdapterInstanceId => "synthetic";
        public SqliteRequestLedger Ledger { get; } = new(path);
        public FakeTimeProvider Clock { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CompiledCatalog Catalog { get; } = CatalogCompiler.Compile(JsonSerializer.Deserialize<ProviderCatalog>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json")),
            MoavJson.Options)!, "synthetic");

        public bool CanExecute(string providerId) => true;

        public RequestDispatcher CreateDispatcher(string adapter) => new(Ledger, Catalog, this, adapter, Clock, this);

        public Task<AdmissionOutcome> SubmitAsync(RequestDispatcher dispatcher) =>
            new RequestAdmissionService(Ledger, this, new DispatcherRequestDispatch(dispatcher), this, Clock, dispatcher.Options)
                .SubmitAsync(JsonSerializer.SerializeToUtf8Bytes(RequestHostFactory.Steps("crash", 2, 0)), Token);

        public void Park(string id)
        {
            File.WriteAllText(path + ".id", id);
            File.WriteAllText(path + ".ready", "ready");
            using var hold = new ManualResetEventSlim();
            hold.Wait(Guard, Token);
            Environment.FailFast("Crash barrier expired.");
        }

        public void Committed(StoredRequest request, RequestEvent committed)
        {
            if ((point, committed.Status) is ("accepted" or "overdue" or "incompatible", Accepted)
                or ("running", Running) or ("cancelling", CancellationRequested) or ("terminal", Succeeded))
            {
                Park(committed.RequestId);
            }
        }

        public async Task<OperationResult> ExecuteAsync(OperationInvocation invocation, IProgress<RequestProgress> progress,
            CancellationToken cancellationToken)
        {
            await File.AppendAllTextAsync(path + ".calls", invocation.RequestId + Environment.NewLine, cancellationToken);
            Entered.SetResult();
            if (point == "invoked")
            {
                Park(invocation.RequestId);
            }

            if (point == "cancelling")
            {
                await Task.Delay(Guard, cancellationToken);
            }

            return OperationResult.Success(JsonSerializer.SerializeToElement(new { completedSteps = 2 }));
        }
    }
}
