using System.Text.Json;
using Transversals.GuestAgent.Host.Win32;

namespace Transversals.GuestAgent.Tests;

public sealed class WindowInputTimeoutTests
{
    // ---------- T12: a timed-out window_input is TIMEOUT, not BACKEND_FAILURE ----------

    public static TheoryData<string> TimedOutActions => new() { "settext", "type", "keys", "click" };

    [Theory]
    [MemberData(nameof(TimedOutActions))]
    public async Task T12_window_input_that_times_out_reports_TIMEOUT(string action)
    {
        HostHarness harness = new();
        harness.WindowMessenger.Failure = new TimeoutException("WM_SETTEXT to window 7 timed out after 5000 ms (target hung?).");

        using JsonDocument response = await harness.SendCommandsAsync(Command(action));

        HostResponse.AssertError(response, 0, "TIMEOUT");
    }

    // Guard: only a timeout is reclassified; any other backend failure keeps its code.
    [Fact]
    public async Task T12_window_input_failing_for_another_reason_stays_BACKEND_FAILURE()
    {
        HostHarness harness = new();
        harness.WindowMessenger.Failure = new InvalidOperationException("window closed");

        using JsonDocument response = await harness.SendCommandsAsync(Command("settext"));

        HostResponse.AssertError(response, 0, "BACKEND_FAILURE");
    }

    private static object Command(string action) => action switch
    {
        "settext" => new { type = "window_input", handle = 7, action, text = "COM7" },
        "type" => new { type = "window_input", handle = 7, action, text = "COM7" },
        "keys" => new { type = "window_input", handle = 7, action, keys = "enter" },
        _ => new { type = "window_input", handle = 7, action },
    };

    // ---------- T13: the read-back decision after a timed-out WM_SETTEXT ----------
    // SetTextCore takes delegates instead of Win32 calls, so it runs on macOS, like SetValueTolerant. These cases
    // have no request deadline, so only the read-back decision is in play.

    [Fact]
    public void T13_acknowledged_settext_does_not_read_back()
    {
        int reads = 0;

        WindowsWindowMessenger.SetTextCore("COM7", deadline: null, _ => { }, _ => { reads++; return "COM7"; });

        Assert.Equal(0, reads);
    }

    [Fact]
    public void T13_timed_out_settext_whose_text_reads_back_exactly_succeeds()
    {
        WindowsWindowMessenger.SetTextCore("COM7", deadline: null, _ => throw new TimeoutException("not acknowledged"), _ => "COM7");
    }

    [Fact]
    public void T13_timed_out_settext_with_empty_expected_text_matches_an_empty_read_back()
    {
        WindowsWindowMessenger.SetTextCore("", deadline: null, _ => throw new TimeoutException("not acknowledged"), _ => "");
    }

    [Theory]
    [InlineData("com7")]
    [InlineData("COM7 ")]
    [InlineData("")]
    [InlineData(null)]
    public void T13_timed_out_settext_whose_read_back_differs_rethrows_the_original_timeout(string? readBack)
    {
        TimeoutException timeout = new("not acknowledged");

        TimeoutException thrown = Assert.Throws<TimeoutException>(() =>
            WindowsWindowMessenger.SetTextCore("COM7", deadline: null, _ => throw timeout, _ => readBack));

        Assert.Same(timeout, thrown);
    }

    [Fact]
    public void T13_timed_out_settext_whose_read_back_fails_rethrows_the_original_timeout()
    {
        TimeoutException timeout = new("not acknowledged");

        TimeoutException thrown = Assert.Throws<TimeoutException>(() =>
            WindowsWindowMessenger.SetTextCore("COM7", deadline: null, _ => throw timeout, _ => throw new InvalidOperationException("read failed")));

        Assert.Same(timeout, thrown);
    }
}
