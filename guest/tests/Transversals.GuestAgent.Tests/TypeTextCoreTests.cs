using System.Text.Json;
using Transversals.GuestAgent.Host.Win32;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// window_input "type" posts one WM_CHAR per character. A "chunk" is one posted character: the target is checked
// for responsiveness before the first character and again before each next one, so a window that stops
// answering mid-text is noticed within one character, not after the whole text has been queued into a dead
// window. An unresponsive target (including a full queue on one) is a TIMEOUT whose details say how many
// characters were posted.
//
// WindowsWindowMessenger.TypeTextCore takes delegates for posting, the responsiveness check, the clock and sleeping,
// so it runs on macOS with a fake clock. The instance TypeText wraps it with PostMessage, a WM_NULL ping, the real
// clock and Thread.Sleep.
public sealed class TypeTextCoreTests
{
    private const int ErrorNotEnoughQuota = 1816;
    private const int ErrorAccessDenied = 5;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(25);

    [Fact]
    public void T45_a_responsive_target_gets_every_character_in_order_with_line_breaks_as_enter()
    {
        Typing typing = new();

        typing.Run("a\r\nb\tc\nd\re");

        Assert.Equal("a\rb\tc\rd\re", new string([.. typing.Posted]));
    }

    [Fact]
    public void T46_a_target_that_is_unresponsive_before_the_first_character_gets_nothing_and_reports_zero_queued()
    {
        Typing typing = new() { IsResponsive = () => false };

        SemanticOperationTimeoutException error = Assert.Throws<SemanticOperationTimeoutException>(() => typing.Run("hello"));

        Assert.Empty(typing.Posted);
        AssertInputTimeout(error, charactersQueued: 0);
    }

    // Responsive for the checks before characters 0, 1 and 2, then not: three characters were posted.
    [Fact]
    public void T47_a_target_that_stops_responding_between_characters_stops_typing_and_reports_how_many_were_queued()
    {
        int checks = 0;
        Typing typing = new() { IsResponsive = () => ++checks <= 3 };

        SemanticOperationTimeoutException error = Assert.Throws<SemanticOperationTimeoutException>(() => typing.Run("hello"));

        Assert.Equal("hel", new string([.. typing.Posted]));
        AssertInputTimeout(error, charactersQueued: 3);
    }

    // The queue filled on the third character and the window is not answering: that is the same timeout, not the
    // generic "stopped accepting typed text" failure.
    [Fact]
    public void T48_a_full_queue_on_an_unresponsive_window_is_the_same_timeout_with_the_characters_posted_so_far()
    {
        Typing typing = new();
        typing.TryPost = character =>
        {
            if (typing.Posted.Count == 2)
            {
                typing.Hung = true;
                return ErrorNotEnoughQuota;
            }

            typing.Posted.Add(character);
            return 0;
        };
        typing.IsResponsive = () => !typing.Hung;

        SemanticOperationTimeoutException error = Assert.Throws<SemanticOperationTimeoutException>(() => typing.Run("hello"));

        AssertInputTimeout(error, charactersQueued: 2);
    }

    // Guard (today's behavior): a window that is still responding but whose queue stays full for 10 s keeps the
    // existing non-timeout failure. The fake clock advances only through sleep, so nothing really waits.
    [Fact]
    public void T49_a_queue_that_stays_full_on_a_responsive_window_still_fails_as_stalled_after_ten_seconds()
    {
        Typing typing = new();
        typing.TryPost = character => typing.Posted.Count == 2 ? ErrorNotEnoughQuota : Accept(typing, character);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => typing.Run("hello"));

        Assert.Contains("stopped accepting typed text", error.Message);
        Assert.Contains("message queue stayed full for 10 s", error.Message);
        Assert.Contains("input index 2 of 5", error.Message);
        Assert.InRange(typing.Now, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10.2));
    }

    // Guard (today's behavior, no details): a window that keeps accepting characters but too slowly hits the
    // overall deadline with a plain TimeoutException. It carries no details: the contract is unchanged.
    [Fact]
    public void T50_typing_that_is_too_slow_overall_stops_at_the_deadline_with_a_plain_timeout()
    {
        Typing typing = new();
        typing.TryPost = character =>
        {
            typing.Now += TimeSpan.FromSeconds(5);
            return Accept(typing, character);
        };

        TimeoutException error = Assert.Throws<TimeoutException>(() => typing.Run("0123456789"));

        Assert.IsType<TimeoutException>(error);
        Assert.Contains("processing input too slowly", error.Message);
        Assert.Contains("input index 5 of 10", error.Message);
        Assert.Equal("01234", new string([.. typing.Posted]));
    }

    // The deadline also applies while waiting out a full queue that keeps draining (8 s per character, so the
    // 10 s stall limit never fires).
    [Fact]
    public void T50_a_queue_that_drains_slowly_runs_into_the_overall_deadline()
    {
        Typing typing = new();
        TimeSpan characterStart = TimeSpan.Zero;
        typing.TryPost = character =>
        {
            if (typing.Now - characterStart < TimeSpan.FromSeconds(8)) return ErrorNotEnoughQuota;
            characterStart = typing.Now;
            return Accept(typing, character);
        };

        TimeoutException error = Assert.Throws<TimeoutException>(() => typing.Run("abcd"));

        Assert.Contains("processing input too slowly", error.Message);
        Assert.Contains("input index 3 of 4", error.Message);
    }

    // Guard: any other post failure is still its own error, not a timeout.
    [Fact]
    public void T51_a_post_that_fails_for_another_reason_is_not_reported_as_unresponsive()
    {
        Typing typing = new() { TryPost = _ => ErrorAccessDenied };

        System.ComponentModel.Win32Exception error =
            Assert.Throws<System.ComponentModel.Win32Exception>(() => typing.Run("hi"));

        Assert.Equal(ErrorAccessDenied, error.NativeErrorCode);
    }

    // The same details reach the caller through window_input (HostCommands must not wrap or drop them).
    [Fact]
    public async Task T52_the_ndjson_response_carries_the_input_timeout_details()
    {
        HostHarness harness = new();
        harness.WindowMessenger.Failure = new SemanticOperationTimeoutException(
            "The target stopped responding while typing.",
            new { reason = "input_target_unresponsive", charactersQueued = 7 },
            innerException: null);

        using JsonDocument response = await harness.SendCommandsAsync(
            new { type = "window_input", handle = 7, action = "type", text = "hello" });

        HostResponse.AssertError(response, 0, "TIMEOUT");
        JsonElement details = response.RootElement.GetProperty("error").GetProperty("details");
        Assert.Equal("input_target_unresponsive", details.GetProperty("reason").GetString());
        Assert.Equal(7, details.GetProperty("charactersQueued").GetInt32());
        Assert.Equal(2, details.EnumerateObject().Count());
    }

    private static int Accept(Typing typing, char character)
    {
        typing.Posted.Add(character);
        return 0;
    }

    private static void AssertInputTimeout(SemanticOperationTimeoutException error, int charactersQueued)
    {
        Assert.Equal("TIMEOUT", error.Code);
        JsonElement details = JsonSerializer.SerializeToElement(
            error.Details,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Equal("input_target_unresponsive", details.GetProperty("reason").GetString());
        Assert.Equal(charactersQueued, details.GetProperty("charactersQueued").GetInt32());
        Assert.Equal(2, details.EnumerateObject().Count());
    }

    // A fake target and clock for TypeTextCore. Sleeping advances the clock; nothing really waits.
    private sealed class Typing
    {
        public List<char> Posted { get; } = [];
        public TimeSpan Now { get; set; }
        public bool Hung { get; set; }
        public Func<bool> IsResponsive { get; set; } = () => true;
        public Func<char, int>? TryPost { get; set; }

        public void Run(string text)
        {
            Func<char, int> post = TryPost ?? (character => Accept(this, character));
            Func<TimeSpan> elapsed = () => Now;
            Action<TimeSpan> sleep = duration => Now += duration;
            WindowsWindowMessenger.TypeTextCore(7L, text, post, IsResponsive, elapsed, sleep, Deadline);
        }
    }
}
