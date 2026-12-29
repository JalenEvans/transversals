using Transversals.GuestAgent.Host.Win32;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// window_input settext sends WM_SETTEXT (own limit 5 s) and, if that times out, reads the text back (own limit
// 10 s). Both honor the request deadline like every other command: each is capped at the time left, and when the
// request deadline, not the operation's own limit, is why it ran out, the result is a request deadline timeout
// (SemanticRequestDeadlineException, TIMEOUT request_deadline), not the generic send timeout.
//
// WindowsWindowMessenger.SetTextCore(string text, RequestDeadline? deadline,
//                                      Action<TimeSpan> send, Func<TimeSpan, string?> readBack)
// internal static, no Win32 calls. `send(limit)` performs WM_SETTEXT with that timeout and throws TimeoutException
// if it times out; `readBack(limit)` returns the text read back within that timeout, or null on failure. limit is
// RequestDeadline.Cap(deadline, own) evaluated when each is about to run (so the read-back sees the time the send
// used).
public sealed class SetTextDeadlineTests
{
    private static readonly TimeSpan SendLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadBackLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public void T69_without_a_request_deadline_the_own_limits_apply_and_a_confirmed_read_back_is_success()
    {
        Target target = new() { SendTimesOutAfter = SendLimit, ReadBack = "hello" };

        target.Run("hello", deadline: null);

        Assert.Equal([SendLimit], target.SendLimits);
        Assert.Equal([ReadBackLimit], target.ReadBackLimits);
    }

    [Fact]
    public void T69_a_send_that_succeeds_is_not_read_back()
    {
        Target target = new();

        target.Run("hello", deadline: null);

        Assert.Empty(target.ReadBackLimits);
    }

    [Fact]
    public void T70_with_plenty_of_time_left_the_own_limits_still_apply()
    {
        Target target = new() { SendTimesOutAfter = SendLimit, ReadBack = "hello" };

        target.Run("hello", target.DeadlineIn(TimeSpan.FromSeconds(60)));

        Assert.Equal([SendLimit], target.SendLimits);
        Assert.Equal([ReadBackLimit], target.ReadBackLimits);
    }

    // 3 s left: the send is capped at 3 s and cut off by the request; there is nothing left to read back with.
    [Fact]
    public void T71_a_send_cut_off_by_the_request_deadline_is_a_request_timeout_without_a_read_back()
    {
        Target target = new() { SendTimesOutAfterItsLimit = true };

        Exception error = Assert.ThrowsAny<Exception>(() => target.Run("hello", target.DeadlineIn(TimeSpan.FromSeconds(3))));

        SemanticContract.AssertTyped(error, "SemanticRequestDeadlineException", "TIMEOUT");
        Assert.Equal([TimeSpan.FromSeconds(3)], target.SendLimits);
        Assert.Empty(target.ReadBackLimits);
    }

    // 8 s left: the send times out on its own 5 s, leaving 3 s for the read-back, which is capped to them.
    [Fact]
    public void T72_the_read_back_is_capped_at_the_time_the_send_left()
    {
        Target target = new() { SendTimesOutAfter = SendLimit, ReadBack = "hello" };

        target.Run("hello", target.DeadlineIn(TimeSpan.FromSeconds(8)));

        Assert.Equal([SendLimit], target.SendLimits);
        Assert.Equal([TimeSpan.FromSeconds(3)], target.ReadBackLimits);
    }

    // The capped read-back did not confirm the text and the request is why: a request timeout.
    [Theory]
    [InlineData("something else")]
    [InlineData(null)]
    public void T72_an_unconfirmed_read_back_that_the_request_deadline_capped_is_a_request_timeout(string? readBack)
    {
        Target target = new() { SendTimesOutAfter = SendLimit, ReadBack = readBack };

        Exception error = Assert.ThrowsAny<Exception>(() => target.Run("hello", target.DeadlineIn(TimeSpan.FromSeconds(8))));

        SemanticContract.AssertTyped(error, "SemanticRequestDeadlineException", "TIMEOUT");
        Assert.Equal([TimeSpan.FromSeconds(3)], target.ReadBackLimits);
    }

    // Guard (today's behavior): with the read-back running on its own limit, an unconfirmed text is the original
    // send timeout.
    [Fact]
    public void T73_an_unconfirmed_read_back_on_its_own_limit_keeps_the_original_send_timeout()
    {
        Target target = new() { SendTimesOutAfter = SendLimit, ReadBack = "something else" };

        TimeoutException error = Assert.Throws<TimeoutException>(() =>
            target.Run("hello", target.DeadlineIn(TimeSpan.FromSeconds(60))));

        Assert.Equal("send timed out", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void T74_with_no_time_left_nothing_is_sent(int seconds)
    {
        Target target = new();

        Exception error = Assert.ThrowsAny<Exception>(() => target.Run("hello", target.DeadlineIn(TimeSpan.FromSeconds(seconds))));

        SemanticContract.AssertTyped(error, "SemanticRequestDeadlineException", "TIMEOUT");
        Assert.Empty(target.SendLimits);
    }

    // A fake window and clock. The send "takes" SendTimesOutAfter (or its whole limit) of fake time and then times out.
    private sealed class Target
    {
        private readonly Clock _clock = new();

        public TimeSpan? SendTimesOutAfter { get; set; }
        public bool SendTimesOutAfterItsLimit { get; set; }
        public string? ReadBack { get; set; }
        public List<TimeSpan> SendLimits { get; } = [];
        public List<TimeSpan> ReadBackLimits { get; } = [];

        public RequestDeadline DeadlineIn(TimeSpan remaining) => new(_clock, _clock.UtcNow + remaining);

        public void Run(string text, RequestDeadline? deadline)
        {
            Action<TimeSpan> send = limit =>
            {
                SendLimits.Add(limit);
                if (SendTimesOutAfterItsLimit)
                {
                    _clock.Advance(limit);
                    throw new TimeoutException("send timed out");
                }

                if (SendTimesOutAfter is TimeSpan after)
                {
                    _clock.Advance(after);
                    throw new TimeoutException("send timed out");
                }
            };
            Func<TimeSpan, string?> readBack = limit =>
            {
                ReadBackLimits.Add(limit);
                return ReadBack;
            };
            WindowsWindowMessenger.SetTextCore(text, deadline, send, readBack);
        }
    }

    private sealed class Clock : ISemanticClock
    {
        public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UnixEpoch;

        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken) => Task.CompletedTask;

        public void Advance(TimeSpan duration) => UtcNow += duration;
    }
}
