using System.Threading.Channels;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// One lifecycle start in simulation mode: a producer that takes events from the shared scheduler and writes the resulting
/// reports to a bounded buffer. A full buffer makes production wait. A control reset changes the source session inside the
/// same stream. Faults are handled as in <see cref="ProductionSession"/>.
/// </summary>
internal sealed class SimulationSession : IProductionSession, IDisposable
{
    private readonly SimulationCore core;
    private readonly ProductionCounters counters;
    private readonly Action<IProductionSession> commitFault;
    private readonly Action<IProductionSession> onFault;
    private readonly Channel<IncomingReport> reports;
    private readonly CancellationTokenSource stopping = new();
    private int stopped;
    private volatile bool abandoned;

    public SimulationSession(
        SimulationCore core,
        int capacity,
        ProductionCounters counters,
        Action<IProductionSession> commitFault,
        Action<IProductionSession> onFault)
    {
        this.core = core;
        this.counters = counters;
        this.commitFault = commitFault;
        this.onFault = onFault;
        reports = Channel.CreateBounded<IncomingReport>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public string Id => core.Controller.State.SessionId;

    public ChannelReader<IncomingReport> Reports => reports.Reader;

    public bool Abandoned => abandoned;

    public Task Start()
    {
        var loop = RunAsync(core.Producing, stopping.Token);
        core.Producing = loop;
        return loop.IsCompletedSuccessfully && loop.Result is { } failure
            ? Task.FromException(failure)
            : Task.CompletedTask;
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0)
        {
            return;
        }

        lock (core.Gate)
        {
            stopping.Cancel();
            reports.Writer.TryComplete();
            core.Pipeline.AbandonPending();
        }
    }

    public void Abandon()
    {
        abandoned = true;
        Stop();
    }

    public void Dispose()
    {
        Abandon();
        stopping.Dispose();
    }

    private async Task<Exception?> RunAsync(Task previous, CancellationToken stop)
    {
        try
        {
            // A stopped loop ends promptly and never faults its task, so this normally completes synchronously.
            await previous.ConfigureAwait(false);
            while (true)
            {
                var scheduled = await core.Scheduler.NextAsync(stop).ConfigureAwait(false);
                var (emissions, sessionId) = Produce();
                foreach (var emission in emissions)
                {
                    var report = core.ToReport(emission.Item, sessionId);
                    var ready = reports.Writer.WaitToWriteAsync(stop);
                    if (!ready.IsCompletedSuccessfully)
                    {
                        counters.Waited();
                    }

                    if (!await ready.ConfigureAwait(false))
                    {
                        return null;
                    }

                    lock (core.Gate)
                    {
                        stop.ThrowIfCancellationRequested();
                        if (!reports.Writer.TryWrite(report))
                        {
                            throw new InvalidOperationException("The single writer lost its reserved capacity.");
                        }

                        core.Pipeline.ConfirmAdmission();
                        counters.Emitted();
                    }
                }

                (IReadOnlyList<Simulation.Anomalies.AnomalyEmission>, string) Produce()
                {
                    lock (core.Gate)
                    {
                        stop.ThrowIfCancellationRequested();
                        return core.Produce(scheduled);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopped while waiting for an event or for room.
        }
        catch (ChannelClosedException) when (stop.IsCancellationRequested)
        {
            // Stop completed the buffer between the cancellation check and the write.
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref stopped, 1);
            core.Pipeline.AbandonPending();
            Contain(commitFault);
            reports.Writer.TryComplete(exception);
            ThreadPool.QueueUserWorkItem(static s => s.Contain(s.onFault), this, preferLocal: false);
            return exception;
        }

        return null;
    }

    // Nothing may escape: the fault must still reach the reader, and a thread-pool exception would end the host process.
    private void Contain(Action<IProductionSession> notify)
    {
        try
        {
            notify(this);
        }
#pragma warning disable CA1031 // Deliberately broad.
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }
}
