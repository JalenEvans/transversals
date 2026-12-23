using System.Diagnostics;
using System.Runtime.InteropServices;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// The native client bounds every stalled call itself and the calling thread returns, so repeated stalls must not
// leave a thread behind per attempt (the old design abandoned one worker thread per stalled window).
public sealed class AbandonedThreadTests
{
    private const int Attempts = 10;
    private const string WorkerThreadName = "UI Automation client";

    // Out of process: the stalling provider cannot share the test process.
    //
    // Each attempt needs its own window. A stall starts when UI Automation first calls into the window's
    // provider, and from then on that window's UI thread spins and no longer answers the WM_NULL ping, so the
    // ping prefilter would skip it without any UIA call (and so without a worker thread). One window per
    // attempt means every snapshot passes the ping, reaches the stalling provider, and starts its own worker
    // under the old design. The stalls last (30 s cap, until the helper is disposed) far longer than the
    // measurement, so abandoned workers are still alive when threads are counted.
    [Fact]
    public async Task Repeated_stalled_snapshots_do_not_accumulate_threads()
    {
        using OutOfProcessStallWindow stalling = OutOfProcessStallWindow.Start(windowCount: Attempts + 1, armed: true);
        WindowsUiaBackend backend = BudgetedBackend.Create(
            windowBudget: TimeSpan.FromSeconds(1),
            snapshotBudget: TimeSpan.FromSeconds(3),
            connectionTimeout: TimeSpan.FromSeconds(0.5),
            transactionTimeout: TimeSpan.FromSeconds(0.5));

        // Warm up on the first window, so one-time client and runtime threads are in the baseline.
        await StalledSnapshotAsync(backend, stalling, stalling.WindowHandles[0]);
        await Task.Delay(500);
        int before = ThreadCount();
        int workersBefore = NamedThreadCount(WorkerThreadName);

        for (int attempt = 1; attempt <= Attempts; attempt++)
            await StalledSnapshotAsync(backend, stalling, stalling.WindowHandles[attempt]);
        await Task.Delay(500);
        int growth = ThreadCount() - before;

        // One leaked thread per stalled snapshot would be at least Attempts; allow runtime noise.
        Assert.True(growth < Attempts / 2, $"The process gained {growth} threads over {Attempts} stalled snapshots.");
        // The backend's long-lived worker is reused, not replaced or added to. (Skipped where the OS cannot name
        // threads; other tests' backends in this process stay in both counts.)
        if (workersBefore >= 0)
        {
            Assert.True(workersBefore >= 1, "The backend's UI Automation worker thread was not found by name.");
            Assert.Equal(workersBefore, NamedThreadCount(WorkerThreadName));
        }
    }

    private static Task StalledSnapshotAsync(WindowsUiaBackend backend, OutOfProcessStallWindow stalling, long handle) =>
        Assert.ThrowsAsync<SemanticWindowUnreadableException>(() => backend.SnapshotAsync(
            new SemanticScope { ProcessId = stalling.ProcessId, WindowHandle = handle },
            CancellationToken.None));

    private static int ThreadCount()
    {
        using Process self = Process.GetCurrentProcess();
        return self.Threads.Count;
    }

    // Managed thread names reach the OS as thread descriptions (Windows 10 1607+). Returns -1 if unavailable.
    private static int NamedThreadCount(string name)
    {
        int count = 0;
        using Process self = Process.GetCurrentProcess();
        foreach (ProcessThread thread in self.Threads)
        {
            IntPtr handle = OpenThread(ThreadQueryLimitedInformation, false, (uint)thread.Id);
            if (handle == IntPtr.Zero) continue;
            try
            {
                if (GetThreadDescription(handle, out IntPtr description) < 0) return -1;
                try
                {
                    if (Marshal.PtrToStringUni(description) == name) count++;
                }
                finally
                {
                    LocalFree(description);
                }
            }
            catch (EntryPointNotFoundException)
            {
                return -1;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        return count;
    }

    private const uint ThreadQueryLimitedInformation = 0x0800;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint access, bool inheritHandle, uint threadId);

    [DllImport("kernel32.dll")]
    private static extern int GetThreadDescription(IntPtr thread, out IntPtr description);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
