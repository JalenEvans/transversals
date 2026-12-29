using System.Diagnostics;
using Transversals.GuestAgent.Host.Win32;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// WM_SETTEXT to a window that applies the text but stays busy past the 5 s send timeout is not a failure:
// a blocking WM_GETTEXT read-back confirms what the window now holds.
public sealed class SetTextTimeoutTests
{
    private static readonly TimeSpan TimeBound = TimeSpan.FromSeconds(20);

    // T14
    [Fact]
    public void SetText_succeeds_when_the_send_times_out_but_the_window_applied_the_text()
    {
        using StallingEditWindow window = StallingEditWindow.Start(applyText: true);
        WindowsWindowMessenger messenger = new();

        Stopwatch clock = Stopwatch.StartNew();
        messenger.SetText(window.WindowHandle, "abc");
        clock.Stop();

        Assert.Equal("abc", window.Text);
        Assert.True(clock.Elapsed < TimeBound, $"SetText took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    [Fact]
    public void SetText_still_reports_a_timeout_when_the_window_did_not_apply_the_text()
    {
        using StallingEditWindow window = StallingEditWindow.Start(applyText: false);
        WindowsWindowMessenger messenger = new();

        Stopwatch clock = Stopwatch.StartNew();
        Assert.Throws<TimeoutException>(() => messenger.SetText(window.WindowHandle, "abc"));
        clock.Stop();

        Assert.Equal(string.Empty, window.Text);
        Assert.True(clock.Elapsed < TimeBound, $"SetText took {clock.Elapsed.TotalSeconds:0.0} s.");
    }
}
