using System.Reflection;
using System.Threading.Channels;
using Moav.Client;
using Moav.Contracts.Observations;

namespace Moav.Examples.Bff.Tests.Fakes;

/// <summary>
/// Public SDK client double: every subscribe call stays pending until the test completes it. Any other member throws.
/// </summary>
public class FakeClient : DispatchProxy
{
    private readonly Channel<PendingSubscribe> calls = Channel.CreateUnbounded<PendingSubscribe>();
    private int count;

    public ICommunicationClient Client { get; private set; } = null!;

    public CurrentSignalsResult? Current { get; set; }

    public Func<ConnectionStatus>? Status { get; set; }

    public Action? Connect { get; set; }

    public int SubscribeCount => Volatile.Read(ref count);

    /// <summary>When set, answers every call on the thread pool instead of queueing it for the test.</summary>
    public Action<PendingSubscribe>? Responder { get; set; }

    public static FakeClient Create()
    {
        var client = Create<ICommunicationClient, FakeClient>();
        var fake = (FakeClient)(object)client;
        fake.Client = client;
        return fake;
    }

    public async Task<PendingSubscribe> NextCallAsync() => await calls.Reader.ReadAsync().AsTask().WaitAsync(Wait.Limit);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        ArgumentNullException.ThrowIfNull(args);
        if (targetMethod.Name == "get_Status")
        {
            return Status!();
        }

        if (targetMethod.Name == nameof(IAsyncDisposable.DisposeAsync))
        {
            return ValueTask.CompletedTask;
        }

        if (targetMethod.Name == nameof(ICommunicationClient.ConnectAsync))
        {
            Connect!();
            return Task.CompletedTask;
        }

        var token = (CancellationToken)args[^1]!;
        return targetMethod.Name switch
        {
            nameof(ICommunicationClient.GetCatalogAsync) => Task.FromResult(FakeHistory.Catalog()),
            nameof(ICommunicationClient.QueryCurrentSignalsAsync) => Task.FromResult(Current!),
            nameof(ICommunicationClient.SubscribeSignalsAsync) when args.Length == 3 =>
                Register<ISignalSubscription>(args[0]!, args[1], token),
            nameof(ICommunicationClient.SubscribeReportsAsync) when args.Length == 3 =>
                Register<IReportSubscription>(args[0]!, args[1], token),
            _ => throw new NotSupportedException(targetMethod.Name),
        };
    }

    private Task<T> Register<T>(object request, object? options, CancellationToken token)
        where T : class
    {
        var number = Interlocked.Increment(ref count);
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = token.Register(() => result.TrySetCanceled(token));
        _ = result.Task.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
        var call = new PendingSubscribe(number, request, options, result, token);
        if (Responder is { } respond)
        {
            _ = Task.Run(() => respond(call), CancellationToken.None);
        }
        else
        {
            calls.Writer.TryWrite(call);
        }

        return result.Task;
    }
}

public sealed record PendingSubscribe(int Number, object Request, object? Options, object Completion, CancellationToken Token)
{
    public FakeSignalSubscription Signals(bool snapshot = true, bool acknowledged = true)
    {
        var handle = new FakeSignalSubscription($"upstream-{Number}", snapshot) { Acknowledged = acknowledged };
        ((TaskCompletionSource<ISignalSubscription>)Completion).SetResult(handle);
        return handle;
    }

    /// <summary>Like <see cref="Signals"/>, but null when the caller already cancelled.</summary>
    public FakeSignalSubscription? TrySignals()
    {
        var handle = new FakeSignalSubscription($"upstream-{Number}", snapshot: true);
        return ((TaskCompletionSource<ISignalSubscription>)Completion).TrySetResult(handle) ? handle : null;
    }

    public FakeReportSubscription Reports(SubscriptionOverflowPolicy policy = SubscriptionOverflowPolicy.Fault)
    {
        var handle = new FakeReportSubscription($"upstream-{Number}", policy);
        ((TaskCompletionSource<IReportSubscription>)Completion).SetResult(handle);
        return handle;
    }

    public void Fail(Exception error)
    {
        if (Completion is TaskCompletionSource<ISignalSubscription> signals)
        {
            signals.SetException(error);
        }
        else
        {
            ((TaskCompletionSource<IReportSubscription>)Completion).SetException(error);
        }
    }
}

public static class Wait
{
    public static TimeSpan Limit { get; } = TimeSpan.FromSeconds(10);

    public static async Task UntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Limit);
        while (!condition())
        {
            await Task.Delay(5, deadline.Token);
        }
    }
}
