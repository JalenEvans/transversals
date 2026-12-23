using System.Text.Json;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// A window owned by a process at a higher integrity level than the agent cannot be read or driven (UIPI): the
// agent reports ELEVATED_TARGET, which is not worth retrying, instead of failing obscurely or timing out.
public sealed class ElevatedTargetTests
{
    private const int Low = 0x1000;
    private const int Medium = 0x2000;
    private const int High = 0x3000;
    private const int System = 0x4000;

    [Theory]
    [InlineData(High, Medium, true)]
    [InlineData(System, Medium, true)]
    [InlineData(Medium, Low, true)]
    [InlineData(Medium, Medium, false)]
    [InlineData(Low, Medium, false)]
    [InlineData(null, Medium, false)]
    public void T22_a_target_is_elevated_only_when_its_known_level_is_above_the_agents(int? target, int own, bool expected)
    {
        Assert.Equal(expected, ProcessIntegrity.IsElevatedAbove(target, own));
    }

    [Fact]
    public void T23_the_elevated_target_error_has_its_own_code()
    {
        SemanticElevatedTargetException error = new("The target window runs elevated.");

        Assert.IsAssignableFrom<SemanticException>(error);
        Assert.Equal("ELEVATED_TARGET", error.Code);
        Assert.Equal("ELEVATED_TARGET", SemanticErrorCodes.ElevatedTarget);
    }

    // An elevated target does not become reachable by waiting, so wait must not keep polling it (unlike an
    // unreadable window, which may recover).
    [Fact]
    public async Task T24_wait_fails_at_once_on_an_elevated_target_instead_of_polling()
    {
        BackendProxy backend = SemanticContract.CreateProxy<BackendProxy>("ISemanticBackend");
        backend.SnapshotErrors.Enqueue(new SemanticElevatedTargetException("The target window runs elevated."));
        ClockProxy clock = SemanticContract.CreateProxy<ClockProxy>("ISemanticClock");
        object session = SemanticContract.Create("SemanticSession", backend, clock);

        Exception error = await SemanticContract.CaptureAsync(async () =>
            await SemanticContract.CallAsync(
                session,
                "WaitForAsync",
                SemanticContract.FromJson("SemanticLocator", """{ "role":"Text" }"""),
                SemanticContract.FromJson("SemanticAssertion", """{ "property":"Name", "equals":"Connected" }"""),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(1),
                CancellationToken.None));

        SemanticContract.AssertTyped(error, "SemanticElevatedTargetException", "ELEVATED_TARGET");
        Assert.Equal(1, backend.SnapshotCount);
        Assert.Equal(0, clock.DelayCount);
    }

    [Fact]
    public async Task T25_the_ndjson_response_carries_the_elevated_target_code()
    {
        BackendProxy backend = SemanticContract.CreateProxy<BackendProxy>("ISemanticBackend");
        backend.SnapshotErrors.Enqueue(new SemanticElevatedTargetException("The target window runs elevated."));
        ClockProxy clock = SemanticContract.CreateProxy<ClockProxy>("ISemanticClock");
        object session = SemanticContract.Create("SemanticSession", backend, clock);
        object handler = SemanticContract.Create("NdjsonProtocolHandler", session);

        string response = (string)(await SemanticContract.CallAsync(
            handler,
            "HandleLineAsync",
            """{"id":"elevated-1","commands":[{"type":"snapshot"}]}""",
            CancellationToken.None))!;

        using JsonDocument parsed = JsonDocument.Parse(response);
        JsonElement error = parsed.RootElement.GetProperty("error");
        Assert.Equal("error", parsed.RootElement.GetProperty("status").GetString());
        Assert.Equal("ELEVATED_TARGET", error.GetProperty("code").GetString());
        Assert.Equal(0, error.GetProperty("commandIndex").GetInt32());
        Assert.False(error.TryGetProperty("details", out JsonElement details) && details.ValueKind != JsonValueKind.Null);
    }

    // window_input: refused before anything is sent to the window.
    [Theory]
    [InlineData("settext")]
    [InlineData("type")]
    [InlineData("keys")]
    [InlineData("click")]
    public async Task T26_window_input_to_an_elevated_window_is_refused_before_anything_is_sent(string action)
    {
        HostHarness harness = new();
        harness.WindowMessenger.ElevatedHandles.Add(7);

        using JsonDocument response = await harness.SendCommandsAsync(Command(action, handle: 7));

        HostResponse.AssertError(response, 0, "ELEVATED_TARGET");
        Assert.Equal(0, harness.WindowMessenger.CallCount);
    }

    [Theory]
    [InlineData("settext")]
    [InlineData("type")]
    [InlineData("keys")]
    [InlineData("click")]
    public async Task T27_window_input_to_a_normal_window_still_works_next_to_an_elevated_one(string action)
    {
        HostHarness harness = new();
        harness.WindowMessenger.ElevatedHandles.Add(7);

        using JsonDocument response = await harness.SendCommandsAsync(Command(action, handle: 8));

        HostResponse.AssertCompleted(response);
        Assert.Equal(1, harness.WindowMessenger.CallCount);
    }

    // When a scope matched windows but none could be read: ELEVATED_TARGET only if every skipped match was
    // elevated (nothing to wait for); if any was unreadable for another reason (hung, failed, Ghost) it may
    // recover, so it stays the retryable TIMEOUT.
    [Theory]
    [InlineData(1, 0)]
    [InlineData(3, 0)]
    public void T37_when_every_skipped_match_is_elevated_the_scope_fails_as_elevated_target(int elevated, int other)
    {
        Exception error = WindowsUiaBackend.UnreadableScopeError(elevated, other);

        SemanticContract.AssertTyped(error, "SemanticElevatedTargetException", "ELEVATED_TARGET");
        Assert.Contains("elevated", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 4)]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    public void T38_when_any_skipped_match_is_unreadable_for_another_reason_the_scope_fails_as_timeout(int elevated, int other)
    {
        Exception error = WindowsUiaBackend.UnreadableScopeError(elevated, other);

        SemanticContract.AssertTyped(error, "SemanticWindowUnreadableException", "TIMEOUT");
        Assert.Equal("No readable window matched the requested scope; some windows could not be read.", error.Message);
    }

    private static object Command(string action, long handle) => action switch
    {
        "settext" => new { type = "window_input", handle, action, text = "COM7" },
        "type" => new { type = "window_input", handle, action, text = "COM7" },
        "keys" => new { type = "window_input", handle, action, keys = "enter" },
        _ => new { type = "window_input", handle, action },
    };
}
