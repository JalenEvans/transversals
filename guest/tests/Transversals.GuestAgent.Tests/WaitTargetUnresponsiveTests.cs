using System.Text.Json;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// A wait whose deadline passes while its last poll found the target unreadable did not see the condition fail:
// it could not look. That is a TIMEOUT whose details say so (and what was last seen), not an ASSERTION_TIMEOUT,
// which would wrongly tell the caller the condition was checked and unmet.
//
// Contract: SemanticException.Details (object?, null by default) is what the NDJSON handler serializes as
// error.details; here it is { reason: "wait_target_unresponsive", lastObserved?: string }.
public sealed class WaitTargetUnresponsiveTests
{
    private const int LastObservedCap = 1024;

    private static readonly string Unreadable = "No readable window matched the requested scope; some windows could not be read.";

    // Polls at 0 s (readable, condition unmet), then 1 s, 2 s and 3 s (unreadable); the deadline passes on an
    // unreadable poll.
    [Fact]
    public async Task T18_a_wait_that_ends_on_an_unreadable_target_is_a_timeout_naming_what_it_last_saw()
    {
        using JsonDocument response = await WaitAsync(
            Node("status", "Text", name: "Connecting"),
            unreadableAfterFirstPoll: true);

        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        JsonElement details = error.GetProperty("details");
        Assert.Equal("wait_target_unresponsive", details.GetProperty("reason").GetString());
        Assert.Equal("Connecting", details.GetProperty("lastObserved").GetString());
        Assert.Equal(2, details.EnumerateObject().Count());
    }

    [Fact]
    public async Task T18_a_wait_that_never_managed_to_read_the_target_reports_no_last_observed_value()
    {
        using JsonDocument response = await WaitAsync(
            Node("status", "Text", name: "Connecting"),
            unreadableAfterFirstPoll: true,
            neverReadable: true);

        JsonElement details = TimeoutDetails(response);
        Assert.Equal("wait_target_unresponsive", details.GetProperty("reason").GetString());
        Assert.False(details.TryGetProperty("lastObserved", out _));
    }

    // The value of the asserted property is what is reported, not always the name.
    [Fact]
    public async Task T18_last_observed_is_the_value_of_the_asserted_property()
    {
        using JsonDocument response = await WaitAsync(
            Node("status", "Text", name: "Status", value: "Connecting"),
            unreadableAfterFirstPoll: true,
            property: "Value");

        Assert.Equal(
            "Connecting",
            TimeoutDetails(response).GetProperty("lastObserved").GetString());
    }

    // Guard: unreadable earlier but readable on the last poll with the condition unmet is still a plain
    // unmet assertion; the target was looked at.
    [Fact]
    public async Task T19_a_target_that_was_unreadable_earlier_but_readable_on_the_last_poll_is_an_assertion_timeout()
    {
        BackendProxy backend = BackendWith(Node("status", "Text", name: "Connecting"));
        backend.SnapshotErrors.Enqueue(new SemanticWindowUnreadableException(Unreadable));

        using JsonDocument response = await HandleAsync(backend, timeoutMs: 2000);

        JsonElement error = Error(response);
        Assert.Equal("ASSERTION_TIMEOUT", error.GetProperty("code").GetString());
        Assert.False(error.TryGetProperty("details", out JsonElement details) && details.ValueKind != JsonValueKind.Null);
    }

    // Guard: the last poll found no matching element (the window is readable but the element is gone), so
    // the condition was checked and unmet.
    [Fact]
    public async Task T19_a_last_poll_that_finds_no_element_after_an_unreadable_one_is_an_assertion_timeout()
    {
        BackendProxy backend = BackendWith(Node("status", "Text", name: "Connecting"));
        backend.Root = new SemanticNode { Id = "root", Role = "Window" };
        backend.SnapshotErrors.Enqueue(new SemanticWindowUnreadableException(Unreadable));

        using JsonDocument response = await HandleAsync(backend, timeoutMs: 2000);

        JsonElement error = Error(response);
        Assert.Equal("ASSERTION_TIMEOUT", error.GetProperty("code").GetString());
        Assert.False(error.TryGetProperty("details", out JsonElement details) && details.ValueKind != JsonValueKind.Null);
    }

    // Guard: a condition that is met on a later poll still succeeds.
    [Fact]
    public async Task T19_a_target_that_becomes_readable_and_satisfies_the_condition_still_succeeds()
    {
        BackendProxy backend = BackendWith(Node("status", "Text", name: "Connected"));
        backend.SnapshotErrors.Enqueue(new SemanticWindowUnreadableException(Unreadable));

        using JsonDocument response = await HandleAsync(backend, timeoutMs: 2000);

        Assert.Equal("ok", response.RootElement.GetProperty("status").GetString());
    }

    // What a password field holds must never leave the guest, not even as the reason a wait failed.
    [Theory]
    [InlineData("Value", "hunter2")]
    [InlineData("Name", "hunter2")]
    [InlineData("Text", "hunter2")]
    public async Task T20_a_password_fields_value_is_never_reported_as_last_observed(string property, string secret)
    {
        using JsonDocument response = await WaitAsync(
            Node("password", "Edit", name: property == "Name" ? secret : "Password", value: secret, text: secret, isPassword: true),
            unreadableAfterFirstPoll: true,
            role: "Edit",
            property: property);

        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        JsonElement details = error.GetProperty("details");
        Assert.Equal("wait_target_unresponsive", details.GetProperty("reason").GetString());
        Assert.False(details.TryGetProperty("lastObserved", out _));
        Assert.DoesNotContain(secret, response.RootElement.GetRawText());
    }

    // Guard for the redaction: an ordinary field is still reported.
    [Fact]
    public async Task T20_a_field_that_is_explicitly_not_a_password_is_reported()
    {
        using JsonDocument response = await WaitAsync(
            Node("field", "Edit", value: "visible", isPassword: false),
            unreadableAfterFirstPoll: true,
            role: "Edit",
            property: "Value");

        Assert.Equal(
            "visible",
            TimeoutDetails(response).GetProperty("lastObserved").GetString());
    }

    [Fact]
    public async Task T21_a_long_last_observed_value_is_capped_to_a_prefix_of_it()
    {
        string longValue = new('x', LastObservedCap * 5);

        using JsonDocument response = await WaitAsync(
            Node("field", "Edit", value: longValue),
            unreadableAfterFirstPoll: true,
            role: "Edit",
            property: "Value");

        string observed = TimeoutDetails(response).GetProperty("lastObserved").GetString()!;
        Assert.InRange(observed.Length, 1, LastObservedCap);
        Assert.StartsWith(observed, longValue, StringComparison.Ordinal);
    }

    // A cap that would split a surrogate pair drops the pair instead of reporting half of it.
    [Fact]
    public async Task T21_the_cap_does_not_split_a_surrogate_pair()
    {
        string value = new string('a', LastObservedCap - 1) + "\U0001F600" + "tail";

        using JsonDocument response = await WaitAsync(
            Node("field", "Edit", value: value),
            unreadableAfterFirstPoll: true,
            role: "Edit",
            property: "Value");

        string observed = TimeoutDetails(response).GetProperty("lastObserved").GetString()!;
        Assert.Equal(LastObservedCap - 1, observed.Length);
        Assert.False(char.IsHighSurrogate(observed[^1]));
    }

    // The session-level contract: a TIMEOUT operation error carrying details.
    [Fact]
    public async Task T21_the_session_throws_an_operation_timeout_that_carries_the_details()
    {
        BackendProxy backend = BackendWith(Node("status", "Text", name: "Connecting"));
        ClockProxy clock = SemanticContract.CreateProxy<ClockProxy>("ISemanticClock");
        clock.AfterDelay = _ => backend.SnapshotErrors.Enqueue(new SemanticWindowUnreadableException(Unreadable));
        backend.SnapshotErrors.Enqueue(new SemanticWindowUnreadableException(Unreadable));
        SemanticSession session = new((ISemanticBackend)(object)backend, (ISemanticClock)(object)clock);

        SemanticOperationTimeoutException error = await Assert.ThrowsAsync<SemanticOperationTimeoutException>(() =>
            session.WaitForAsync(
                new SemanticLocator { Role = "Text" },
                new SemanticAssertion { Property = "Name", Equals = "Connected" },
                TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(1),
                CancellationToken.None));

        Assert.Equal("TIMEOUT", error.Code);
        Assert.NotNull(error.Details);
    }

    private static async Task<JsonDocument> WaitAsync(
        SemanticNode node,
        bool unreadableAfterFirstPoll,
        bool neverReadable = false,
        string role = "Text",
        string property = "Name")
    {
        BackendProxy backend = BackendWith(node);
        return await HandleAsync(backend, timeoutMs: 3000, unreadableAfterFirstPoll, neverReadable, role, property);
    }

    private static async Task<JsonDocument> HandleAsync(
        BackendProxy backend,
        int timeoutMs,
        bool unreadableAfterFirstPoll = false,
        bool neverReadable = false,
        string role = "Text",
        string property = "Name")
    {
        ClockProxy clock = SemanticContract.CreateProxy<ClockProxy>("ISemanticClock");
        if (neverReadable)
        {
            for (int poll = 0; poll < 6; poll++)
                backend.SnapshotErrors.Enqueue(new SemanticWindowUnreadableException(Unreadable));
        }
        if (unreadableAfterFirstPoll)
            clock.AfterDelay = _ => backend.SnapshotErrors.Enqueue(new SemanticWindowUnreadableException(Unreadable));
        object session = SemanticContract.Create("SemanticSession", backend, clock);
        object handler = SemanticContract.Create("NdjsonProtocolHandler", session);

        string request = JsonSerializer.Serialize(new
        {
            id = "wait-1",
            commands = new object[]
            {
                new
                {
                    type = "wait",
                    locator = new { role },
                    assertion = new Dictionary<string, string> { ["property"] = property, ["equals"] = "Connected" },
                    timeoutMs,
                    pollIntervalMs = 1000,
                },
            },
        });
        string response = (string)(await SemanticContract.CallAsync(handler, "HandleLineAsync", request, CancellationToken.None))!;
        return JsonDocument.Parse(response);
    }

    private static JsonElement TimeoutDetails(JsonDocument response)
    {
        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        Assert.True(error.TryGetProperty("details", out JsonElement details), "The TIMEOUT carried no details.");
        return details;
    }

    private static JsonElement Error(JsonDocument response)
    {
        Assert.Equal("error", response.RootElement.GetProperty("status").GetString());
        return response.RootElement.GetProperty("error");
    }

    private static BackendProxy BackendWith(SemanticNode child)
    {
        BackendProxy backend = SemanticContract.CreateProxy<BackendProxy>("ISemanticBackend");
        backend.Root = new SemanticNode { Id = "root", Role = "Window", Children = [child] };
        return backend;
    }

    private static SemanticNode Node(
        string id,
        string role,
        string? name = null,
        string? value = null,
        string? text = null,
        bool isPassword = false) =>
        new() { Id = id, Role = role, Name = name, Value = value, Text = text, IsPassword = isPassword };
}
