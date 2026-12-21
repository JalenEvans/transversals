using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Transversals.GuestAgent.Semantics;
using Xunit.Sdk;

namespace Transversals.GuestAgent.Tests;

// RunWithDeadline runs UI Automation work on a dedicated background thread under a deadline, so a provider
// that stalls cannot hold a snapshot past its budget. The seam takes delegates, so it runs on macOS.
public sealed class RunWithDeadlineTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(150);

    [Fact]
    public void Work_that_finishes_in_time_returns_its_result()
    {
        Assert.Equal(42, Run(() => 42, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Work_that_overruns_is_abandoned_with_a_timeout_when_the_budget_elapses()
    {
        using ManualResetEventSlim gate = new(false);
        try
        {
            Stopwatch clock = Stopwatch.StartNew();
            SemanticOperationTimeoutException error = Assert.Throws<SemanticOperationTimeoutException>(() =>
                Run(() =>
                {
                    gate.Wait(TimeSpan.FromSeconds(10));
                    return 1;
                }, Budget));
            clock.Stop();

            Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
            Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(100), $"Gave up after {clock.Elapsed.TotalMilliseconds:0} ms.");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Waited {clock.Elapsed.TotalSeconds:0.0} s for a stalled worker.");
        }
        finally
        {
            gate.Set();
        }
    }

    [Theory]
    [MemberData(nameof(WorkerFailures))]
    public void Worker_exception_propagates_unchanged(Exception failure)
    {
        Exception thrown = Assert.ThrowsAny<Exception>(() => Run<int>(() => throw failure, TimeSpan.FromSeconds(5)));

        Assert.Same(failure, thrown);
    }

    public static TheoryData<Exception> WorkerFailures => new()
    {
        new InvalidOperationException("provider refused"),
        new TimeoutException("UI Automation timed out"),
    };

    [Fact]
    public void Work_runs_on_a_dedicated_background_thread()
    {
        int callerThread = Environment.CurrentManagedThreadId;

        (int ThreadId, bool IsBackground, bool IsPoolThread) worker = Run(
            () => (Environment.CurrentManagedThreadId, Thread.CurrentThread.IsBackground, Thread.CurrentThread.IsThreadPoolThread),
            TimeSpan.FromSeconds(5));

        Assert.NotEqual(callerThread, worker.ThreadId);
        Assert.True(worker.IsBackground);
        Assert.False(worker.IsPoolThread);
    }

    private static T Run<T>(Func<T> work, TimeSpan budget)
    {
        MethodInfo method = typeof(WindowsUiaBackend).GetMethod(
                "RunWithDeadline",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new XunitException(
                "Missing seam: WindowsUiaBackend.RunWithDeadline<T>(Func<T> work, TimeSpan budget).");
        try
        {
            return (T)method.MakeGenericMethod(typeof(T)).Invoke(null, [work, budget])!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}
