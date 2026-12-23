using Transversals.GuestAgent.Host.Win32;

namespace Transversals.GuestAgent.Tests;

// Before each character, window_input type asks whether the target is responsive. "Unresponsive" has one
// meaning: the window did not answer a WM_NULL within Windows' own hung definition (5 s), or Windows already
// flags it hung. The ping is capped at the time left before typing's overall 25 s deadline; a ping that timed
// out only because the cap shortened it has not shown the window to be unresponsive, so it counts as responsive
// and the overall deadline fails the call as "too slow" (plain TimeoutException, no details).
//
// WindowsWindowMessenger.IsResponsiveForTyping is pure: `pingFailed(timeoutMs)` performs the WM_NULL ping with that
// timeout and returns true if it found the window hung (timed out, or failed at once on a window Windows flags
// hung). It is called at most once, with min(remaining, 5000) ms rounded up and at least 1, and not at all when
// remaining <= 0. `isFlaggedHung()` asks Windows (IsHungAppWindow) and is consulted only after a failed ping.
public sealed class TypingResponsivenessTests
{
    [Fact]
    public void T56_a_full_length_ping_that_times_out_means_unresponsive()
    {
        Probe probe = new() { PingFails = true };

        Assert.False(IsResponsive(TimeSpan.FromSeconds(20), probe));
        Assert.Equal([5000u], probe.PingTimeouts);
    }

    [Fact]
    public void T56_a_ping_that_is_answered_means_responsive()
    {
        Probe probe = new() { PingFails = false };

        Assert.True(IsResponsive(TimeSpan.FromSeconds(20), probe));
        Assert.Equal([5000u], probe.PingTimeouts);
        Assert.Equal(0, probe.FlaggedHungChecks);
    }

    [Fact]
    public void T57_a_ping_shortened_by_the_deadline_that_times_out_on_a_window_not_flagged_hung_means_responsive()
    {
        Probe probe = new() { PingFails = true, FlaggedHung = false };

        Assert.True(IsResponsive(TimeSpan.FromSeconds(2), probe));
        Assert.Equal([2000u], probe.PingTimeouts);
    }

    [Fact]
    public void T58_a_shortened_ping_that_fails_on_a_window_windows_flags_hung_means_unresponsive()
    {
        Probe probe = new() { PingFails = true, FlaggedHung = true };

        Assert.False(IsResponsive(TimeSpan.FromSeconds(2), probe));
        Assert.Equal([2000u], probe.PingTimeouts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-30)]
    public void T59_with_no_time_left_nothing_is_pinged_and_the_target_counts_as_responsive(int seconds)
    {
        Probe probe = new() { PingFails = true, FlaggedHung = true };

        Assert.True(IsResponsive(TimeSpan.FromSeconds(seconds), probe));
        Assert.Empty(probe.PingTimeouts);
        Assert.Equal(0, probe.FlaggedHungChecks);
    }

    // The cap starts to matter below 5 s: exactly 5 s is still a full-length ping.
    [Theory]
    [InlineData(5000, 5000, false)]
    [InlineData(4999, 4999, true)]
    [InlineData(1500, 1500, true)]
    [InlineData(1, 1, true)]
    public void T59_the_ping_is_capped_at_the_time_left_and_only_a_full_length_failure_is_conclusive(
        int remainingMs, int expectedTimeoutMs, bool expectedResponsive)
    {
        Probe probe = new() { PingFails = true, FlaggedHung = false };

        Assert.Equal(expectedResponsive, IsResponsive(TimeSpan.FromMilliseconds(remainingMs), probe));
        Assert.Equal([(uint)expectedTimeoutMs], probe.PingTimeouts);
    }

    // End to end through the typing core: with less than 5 s left, a failed ping on a window that is not flagged
    // hung ends in today's "too slow" timeout, not the unresponsive-target one.
    [Fact]
    public void T60_typing_that_runs_out_of_time_during_a_shortened_ping_fails_as_too_slow_without_details()
    {
        // Full-length pings are answered; each character takes 7 s (clock 0, 7, 14, 21). With 4 s left the
        // shortened ping fails on a window that is not flagged hung, which is not conclusive.
        TimeSpan now = TimeSpan.Zero;
        Probe probe = new() { PingFailsFor = timeoutMs => timeoutMs < 5000, FlaggedHung = false };
        TimeSpan deadline = TimeSpan.FromSeconds(25);
        List<char> posted = [];

        TimeoutException error = Assert.Throws<TimeoutException>(() =>
            WindowsWindowMessenger.TypeTextCore(
                7,
                "0123456789",
                character =>
                {
                    now += TimeSpan.FromSeconds(7);
                    posted.Add(character);
                    return 0;
                },
                () => IsResponsive(deadline - now, probe),
                () => now,
                duration => now += duration,
                deadline));

        Assert.IsType<TimeoutException>(error);
        Assert.Contains("processing input too slowly", error.Message);
        Assert.Equal("0123", new string([.. posted]).Substring(0, 4));
        Assert.Contains(4000u, probe.PingTimeouts);
    }

    // And with a full 5 s ping that fails, the same typing is reported as an unresponsive target.
    [Fact]
    public void T60_typing_whose_full_length_ping_fails_is_reported_as_an_unresponsive_target()
    {
        Probe probe = new() { PingFails = true };
        TimeSpan deadline = TimeSpan.FromSeconds(25);

        Assert.Throws<Transversals.GuestAgent.Semantics.SemanticOperationTimeoutException>(() =>
            WindowsWindowMessenger.TypeTextCore(
                7,
                "0123456789",
                _ => 0,
                () => IsResponsive(deadline, probe),
                () => TimeSpan.Zero,
                _ => { },
                deadline));
    }

    private static bool IsResponsive(TimeSpan remaining, Probe probe) =>
        WindowsWindowMessenger.IsResponsiveForTyping(
            remaining,
            timeoutMs =>
            {
                probe.PingTimeouts.Add(timeoutMs);
                return probe.PingFailsFor?.Invoke(timeoutMs) ?? probe.PingFails;
            },
            () =>
            {
                probe.FlaggedHungChecks++;
                return probe.FlaggedHung;
            });

    private sealed class Probe
    {
        public bool PingFails { get; set; }
        public Func<uint, bool>? PingFailsFor { get; set; }
        public bool FlaggedHung { get; set; }
        public List<uint> PingTimeouts { get; } = [];
        public int FlaggedHungChecks { get; set; }
    }
}
