using System.Diagnostics;
using System.Runtime.InteropServices;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// The wait after a timed-out value write has to wait even for a window Windows already flags as hung (the usual
// case: the write timeout is longer than Windows' 5 s). A ping with SMTO_ABORTIFHUNG gives up on it at once.
// The window belongs to another process (the StallHost native EDIT, stalled in its change handler): a hung
// window of the test's own process is not given up on that way.
public sealed class WaitForWindowToAnswerTests
{
    [Fact]
    public void T80_a_window_that_stays_hung_is_waited_for_up_to_the_cap()
    {
        using OutOfProcessStallWindow provider = StartFlaggedHungWindow();

        TimeSpan waited = Wait(provider.EditHandle, TimeSpan.FromSeconds(2));

        Assert.InRange(waited.TotalSeconds, 1.9, 3.0);
    }

    [Fact]
    public async Task T81_a_window_that_recovers_ends_the_wait_well_before_the_cap()
    {
        using OutOfProcessStallWindow provider = StartFlaggedHungWindow();
        Task recovery = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            provider.ReleaseEditStall();
        });

        TimeSpan waited = Wait(provider.EditHandle, TimeSpan.FromSeconds(6));
        await recovery;

        Assert.InRange(waited.TotalSeconds, 0.8, 3.0);
    }

    // Writes to the helper's EDIT so its change handler stalls, then waits until Windows flags the window hung.
    private static OutOfProcessStallWindow StartFlaggedHungWindow()
    {
        OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(editStall: TimeSpan.FromSeconds(60));
        try
        {
            // Times out (returns zero) while the handler goes on running in the helper.
            IntPtr answered = SendMessageTimeoutW(
                new IntPtr(provider.EditHandle), WmSetText, IntPtr.Zero, "abc", 0, 200, out _);
            Assert.True(answered == IntPtr.Zero, "Premise: the change handler did not stall the window.");

            IntPtr window = new(provider.WindowHandle);
            Stopwatch clock = Stopwatch.StartNew();
            while (!IsHungAppWindow(window) && clock.Elapsed < TimeSpan.FromSeconds(15))
                Thread.Sleep(100);
            Assert.True(IsHungAppWindow(window), "Premise: Windows never flagged the window as hung.");
            return provider;
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    private static TimeSpan Wait(long handle, TimeSpan cap)
    {
        Stopwatch clock = Stopwatch.StartNew();
        WindowsUiaBackend.WaitForWindowToAnswer(new IntPtr(handle), cap);
        return clock.Elapsed;
    }

    private const uint WmSetText = 0x000C;

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr window, uint message, IntPtr wParam, string lParam, uint flags, uint timeoutMs, out IntPtr result);
}
