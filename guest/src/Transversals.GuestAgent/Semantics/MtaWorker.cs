using System.Collections.Concurrent;

namespace Transversals.GuestAgent.Semantics;

/// <summary>
/// One long-lived background thread in the multithreaded apartment (MTA) that owns no windows, running queued
/// work one item at a time. The UI Automation backend is called from async code on arbitrary threads (which may
/// be STA or own windows, where UI Automation client calls are unsupported or can deadlock), so its client and
/// elements are created and used only here. UI Automation's timeouts are also process-wide, and a value write
/// raises one while it runs, so no other thread may make UI Automation calls. Not a thread per call: a stalled
/// call is bounded by the native client's own timeouts and then returns this thread to the queue.
/// </summary>
internal sealed class MtaWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    public MtaWorker(string name)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>
    /// Queues <paramref name="work"/> and returns its outcome. Cancelling the token completes the task as
    /// cancelled at once; work that has not started yet is then skipped, and work already running sees the token
    /// only if it checks it.
    /// </summary>
    public Task<T> InvokeAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<T>(cancellationToken);

        // Continuations run elsewhere, never on this thread.
        TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration =
            cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));

        void Execute()
        {
            try
            {
                if (completion.Task.IsCompleted) return;
                completion.TrySetResult(work());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
            finally
            {
                registration.Dispose();
            }
        }

        if (Thread.CurrentThread == _thread)
        {
            Execute();
        }
        else if (!TryPost(Execute))
        {
            registration.Dispose();
            return Task.FromException<T>(new ObjectDisposedException(nameof(MtaWorker)));
        }

        return completion.Task;
    }

    /// <summary>Queues <paramref name="work"/> without waiting; false once the worker is shutting down.</summary>
    public bool TryPost(Action work)
    {
        try
        {
            _queue.Add(work);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Runs what is already queued, then ends the thread.</summary>
    public void Dispose() => _queue.CompleteAdding();

    private void Run()
    {
        foreach (Action work in _queue.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
            catch (Exception)
            {
                // InvokeAsync work reports its own failures; a posted cleanup that fails must not end the thread.
            }
        }
    }
}
