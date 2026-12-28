using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// After a value write times out the backend waits for the window before reading back. The wait is at most one
// read timeout T, and leaves room in what is left of the request for the read-back's worst case (1.3 x T) plus
// 0.3 s of slack: max(0, min(T, remaining - (1.3 x T + 0.3 s))); T when there is no request deadline. Without
// the slack the wait's own few milliseconds of overshoot fail the read-back's start check (>= 1.3 x T).
public sealed class ConfirmationWaitCapTests
{
    // T = 4 s, so the wait leaves 5.5 s. Times are in milliseconds.
    [Theory]
    [InlineData(null, 4000)]    // no request deadline
    [InlineData(60000, 4000)]   // plenty of time
    [InlineData(9500, 4000)]    // exactly enough for the full wait, the read-back and the slack
    [InlineData(9000, 3500)]    // partly capped
    [InlineData(6500, 1000)]
    [InlineData(5500, 0)]       // exactly the read-back's worst case and the slack
    [InlineData(5200, 0)]       // the read-back fits only without the slack
    [InlineData(3000, 0)]       // not even that
    [InlineData(0, 0)]
    [InlineData(-2000, 0)]      // the deadline has passed
    public void T82_the_confirmation_wait_is_one_read_timeout_at_most_and_leaves_room_for_the_read_back_and_slack(
        int? remainingMs, int expectedMs)
    {
        TimeSpan? remaining = remainingMs is int value ? TimeSpan.FromMilliseconds(value) : null;

        TimeSpan cap = WindowsUiaBackend.ConfirmationWaitCap(TimeSpan.FromSeconds(4), remaining);

        Assert.True(cap >= TimeSpan.Zero, $"The cap was negative: {cap}.");
        Assert.InRange(cap.TotalMilliseconds, expectedMs - 1, expectedMs + 1);
    }
}
