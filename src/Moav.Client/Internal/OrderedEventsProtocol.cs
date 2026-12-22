using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;

namespace Moav.Client.Internal;

/// <summary>
/// Hub protocol wrapper that orders invocation results after the events received before them. The SignalR client dispatches
/// server events on a separate loop but completes invocations on the receive loop, so an invocation result can be observed
/// before events that the gateway sent earlier. This wrapper counts, on the receive loop, the events it parses for the SDK's
/// handlers; the handlers count what they dispatched; <see cref="WhenDrainedAsync"/> waits until every event received so far has
/// been dispatched. One instance per hub connection.
/// </summary>
internal sealed class OrderedEventsProtocol(IHubProtocol inner, IReadOnlySet<string> targets) : IHubProtocol
{
    private readonly Lock sync = new();
    private readonly List<(long Target, TaskCompletionSource Done)> waiters = [];
    private long received;
    private long dispatched;

    public string Name => inner.Name;

    public int Version => inner.Version;

    public TransferFormat TransferFormat => inner.TransferFormat;

    public bool IsVersionSupported(int version) => inner.IsVersionSupported(version);

    public bool TryParseMessage(ref ReadOnlySequence<byte> input, IInvocationBinder binder, [NotNullWhen(true)] out HubMessage? message)
    {
        var parsed = inner.TryParseMessage(ref input, binder, out message);
        if (parsed && message is InvocationMessage invocation && targets.Contains(invocation.Target))
        {
            Interlocked.Increment(ref received);
        }

        return parsed;
    }

    public void WriteMessage(HubMessage message, IBufferWriter<byte> output) => inner.WriteMessage(message, output);

    public ReadOnlyMemory<byte> GetMessageBytes(HubMessage message) => inner.GetMessageBytes(message);

    /// <summary>Called by every SDK event handler once it has processed its event.</summary>
    public void MarkDispatched()
    {
        var count = Interlocked.Increment(ref dispatched);
        List<TaskCompletionSource>? done = null;
        lock (sync)
        {
            for (var i = waiters.Count - 1; i >= 0; i--)
            {
                if (waiters[i].Target <= count)
                {
                    (done ??= []).Add(waiters[i].Done);
                    waiters.RemoveAt(i);
                }
            }
        }

        done?.ForEach(static source => source.TrySetResult());
    }

    /// <summary>Completes once every event received until now has been dispatched to the SDK's handlers.</summary>
    public Task WhenDrainedAsync()
    {
        var target = Interlocked.Read(ref received);
        lock (sync)
        {
            if (Interlocked.Read(ref dispatched) >= target)
            {
                return Task.CompletedTask;
            }

            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((target, source));
            return source.Task;
        }
    }

    /// <summary>
    /// The transport was lost or closed: events of the old transport that SignalR will not dispatch no longer count, and every
    /// waiter is released.
    /// </summary>
    public void Reset()
    {
        List<TaskCompletionSource> released;
        lock (sync)
        {
            Interlocked.Exchange(ref received, Interlocked.Read(ref dispatched));
            released = [.. waiters.Select(waiter => waiter.Done)];
            waiters.Clear();
        }

        released.ForEach(static source => source.TrySetResult());
    }
}
