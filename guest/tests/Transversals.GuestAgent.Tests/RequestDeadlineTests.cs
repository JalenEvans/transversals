using System.Text.Json;
using Transversals.GuestAgent.Host;
using Transversals.GuestAgent.Semantics;
using Xunit.Sdk;

namespace Transversals.GuestAgent.Tests;

// One NDJSON request must be answered before the host gives up on it (and kills the agent, which surfaces as an
// upstream error). The host allows min(30 s + the request's timeouts, 300 s); the guest ends the request 6 s
// earlier, so one more native call overshooting its budget still lands inside the host's limit.
//
// Budget: min(30 s + sum(allowance), 300 s) - 6 s, where a wait's allowance is its timeoutMs (10 s if absent)
// and any other command's is its numeric timeoutMs (0 if absent or not a number).
//
// Each command gets min(its own budget, time left). A command that finishes is never failed after the fact.
// When the request deadline ends the batch - before a command starts, or by cutting a command short because the
// request's budget, not the command's own, was the binding limit - the response is TIMEOUT with details
//   { "reason": "request_deadline", "completed": k, "inProgress": i | null, "notStarted": m }
// where k + (i is null ? 0 : 1) + m is the command count, i is the index of the command that was cut short, and
// commandIndex names it (or the first command that did not start). inProgress is always present, null if none.
// A command that fails for its own reason keeps its own code and details.
//
// The handler reads its clock from Clock (the one the session uses), and opens a SemanticRequestScope per command
// with that command's RequestDeadline; sessions and backends that stop because of it throw
// SemanticRequestDeadlineException, which the handler turns into the details above.
public sealed class RequestDeadlineTests
{
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // Mirrors the host's two formulas in one rule.
    [Theory]
    [InlineData("""[{"type":"snapshot"}]""", 24)]
    [InlineData("""[{"type":"snapshot"},{"type":"find","locator":{"role":"Button"}}]""", 24)]
    [InlineData("""[{"type":"wait","locator":{"role":"Text"},"assertion":{"property":"Name","equals":"x"}}]""", 34)]
    [InlineData("""[{"type":"wait","timeoutMs":5000}]""", 29)]
    [InlineData("""[{"type":"wait","timeoutMs":0}]""", 24)]
    [InlineData("""[{"type":"exec","script":"x","timeoutMs":60000}]""", 84)]
    [InlineData("""[{"type":"exec","script":"x"}]""", 24)]
    [InlineData("""[{"type":"screenshot","timeoutMs":20000}]""", 44)]
    [InlineData("""[{"type":"exec","script":"x","timeoutMs":"5000"}]""", 24)]
    [InlineData("""[{"type":"wait","timeoutMs":60000},{"type":"exec","script":"x","timeoutMs":30000},{"type":"snapshot"}]""", 114)]
    [InlineData("""[{"type":"wait","timeoutMs":400000}]""", 294)]
    [InlineData("""[{"type":"exec","script":"x","timeoutMs":120000},{"type":"exec","script":"y","timeoutMs":120000},{"type":"exec","script":"z","timeoutMs":120000}]""", 294)]
    public void T61_the_request_budget_mirrors_the_hosts_timeout_minus_a_margin(string commands, int expectedSeconds)
    {
        using JsonDocument document = JsonDocument.Parse(commands);

        TimeSpan budget = NdjsonProtocolHandler.RequestBudget(document.RootElement);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), budget);
    }

    // Three commands of 15 s each against a 24 s budget: the third is never started, and the second, which
    // started in time, is not failed after the fact.
    [Fact]
    public async Task T62_commands_that_have_not_started_when_the_deadline_passes_are_not_started()
    {
        Scenario scenario = new() { SnapshotCost = TimeSpan.FromSeconds(15) };

        using JsonDocument response = await scenario.RunAsync(
            """{ "type":"snapshot" }, { "type":"snapshot" }, { "type":"snapshot" }""");

        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        Assert.Equal(2, error.GetProperty("commandIndex").GetInt32());
        AssertDeadlineDetails(error, completed: 2, inProgress: null, notStarted: 1);
        Assert.Equal(2, scenario.SnapshotCount);
    }

    // Guard: a command that finishes after the deadline is still a success when nothing is left to start.
    [Fact]
    public async Task T62_a_last_command_that_finishes_late_is_still_a_success()
    {
        Scenario scenario = new() { SnapshotCost = TimeSpan.FromSeconds(40) };

        using JsonDocument response = await scenario.RunAsync("""{ "type":"snapshot" }""");

        Assert.Equal("ok", response.RootElement.GetProperty("status").GetString());
    }

    // The second wait asks for 200 s but only 194 s of the 294 s budget are left, so the request is what stops it.
    [Fact]
    public async Task T63_a_wait_cut_short_by_the_request_deadline_is_a_request_timeout_not_an_assertion_timeout()
    {
        Scenario scenario = new() { ReadySince = TimeSpan.FromSeconds(100) };

        using JsonDocument response = await scenario.RunAsync(
            """
            { "type":"wait", "locator":{ "role":"Text" }, "assertion":{ "property":"Name", "equals":"Connected" }, "timeoutMs":100000, "pollIntervalMs":1000 },
            { "type":"wait", "locator":{ "role":"Text" }, "assertion":{ "property":"Name", "equals":"Never" }, "timeoutMs":200000, "pollIntervalMs":1000 },
            { "type":"snapshot" }
            """);

        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        Assert.Equal(1, error.GetProperty("commandIndex").GetInt32());
        AssertDeadlineDetails(error, completed: 1, inProgress: 1, notStarted: 1);
        Assert.InRange(scenario.Clock.UtcNow - DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(293), TimeSpan.FromSeconds(296));
    }

    // Guard: a wait that runs out its OWN timeout, well inside the request budget, is an assertion timeout as before.
    [Fact]
    public async Task T64_a_wait_that_uses_up_its_own_timeout_is_still_an_assertion_timeout()
    {
        Scenario scenario = new();

        using JsonDocument response = await scenario.RunAsync(
            """{ "type":"wait", "locator":{ "role":"Text" }, "assertion":{ "property":"Name", "equals":"Never" }, "timeoutMs":5000, "pollIntervalMs":1000 }""");

        JsonElement error = Error(response);
        Assert.Equal("ASSERTION_TIMEOUT", error.GetProperty("code").GetString());
        Assert.False(error.TryGetProperty("details", out JsonElement details) && details.ValueKind != JsonValueKind.Null);
    }

    // Guards: a command failing for its own reason keeps its own code, and a backend TIMEOUT inside the request's
    // time carries no request details.
    [Fact]
    public async Task T64_a_command_that_fails_for_its_own_reason_keeps_its_code()
    {
        Scenario scenario = new();

        using JsonDocument response = await scenario.RunAsync(
            """{ "type":"snapshot" }, { "type":"find", "locator":{ "role":"Nothing" } }""");

        JsonElement error = Error(response);
        Assert.Equal("NOT_FOUND", error.GetProperty("code").GetString());
        Assert.Equal(1, error.GetProperty("commandIndex").GetInt32());
    }

    [Fact]
    public async Task T64_a_backend_timeout_within_the_requests_time_keeps_its_own_timeout_without_request_details()
    {
        Scenario scenario = new()
        {
            SnapshotFailure = new SemanticOperationTimeoutException("The snapshot timed out."),
        };

        using JsonDocument response = await scenario.RunAsync("""{ "type":"snapshot" }""");

        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        Assert.False(error.TryGetProperty("details", out JsonElement details) && details.ValueKind != JsonValueKind.Null);
    }

    // A command that the request deadline ended is reported by the exception the backend or session throws.
    [Fact]
    public async Task T65_a_command_that_reports_the_request_deadline_gets_the_batch_details()
    {
        Scenario scenario = new()
        {
            SnapshotFailure = new SemanticRequestDeadlineException("The request ran out of time."),
        };

        using JsonDocument response = await scenario.RunAsync("""{ "type":"snapshot" }, { "type":"snapshot" }""");

        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        Assert.Equal(0, error.GetProperty("commandIndex").GetInt32());
        AssertDeadlineDetails(error, completed: 0, inProgress: 0, notStarted: 1);
    }

    // A command the request deadline refused to start (a value write that did not have time for its worst case) was
    // never started: it is not "in progress", the way a command cut short half way is.
    // SemanticRequestDeadlineException.NotStarted says which.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task T75_a_command_refused_before_it_started_is_not_reported_as_in_progress(int failOn)
    {
        Scenario scenario = new()
        {
            SnapshotFailure = DeadlineException(notStarted: true),
            SnapshotFailureOn = failOn,
        };

        using JsonDocument response = await scenario.RunAsync(
            """{ "type":"snapshot" }, { "type":"snapshot" }, { "type":"snapshot" }""");

        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        Assert.Equal(failOn - 1, error.GetProperty("commandIndex").GetInt32());
        AssertDeadlineDetails(error, completed: failOn - 1, inProgress: null, notStarted: 3 - (failOn - 1));
    }

    // Guard: the same exception without the flag is a command that was cut short, as before.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task T75_a_command_cut_short_by_the_request_deadline_is_reported_as_in_progress(int failOn)
    {
        Scenario scenario = new()
        {
            SnapshotFailure = DeadlineException(notStarted: false),
            SnapshotFailureOn = failOn,
        };

        using JsonDocument response = await scenario.RunAsync(
            """{ "type":"snapshot" }, { "type":"snapshot" }, { "type":"snapshot" }""");

        JsonElement error = Error(response);
        Assert.Equal(failOn - 1, error.GetProperty("commandIndex").GetInt32());
        AssertDeadlineDetails(error, completed: failOn - 1, inProgress: failOn - 1, notStarted: 3 - failOn);
    }

    private static Exception DeadlineException(bool notStarted) =>
        new SemanticRequestDeadlineException("The request ran out of time.") { NotStarted = notStarted };

    // The deadline is ambient for the call it was opened for, and a wait ended by it says so.
    [Fact]
    public async Task T66_a_wait_under_an_ambient_deadline_shorter_than_its_timeout_ends_as_a_request_timeout()
    {
        StepClock clock = new();
        Scenario scenario = new() { Clock = clock };
        SemanticSession session = scenario.CreateSession();

        Exception error = await CaptureAsync(async () =>
        {
            using IDisposable scope = BeginScope(clock, TimeSpan.FromSeconds(3));
            await session.WaitForAsync(
                new SemanticLocator { Role = "Text" },
                new SemanticAssertion { Property = "Name", Equals = "Never" },
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(1),
                CancellationToken.None);
        });

        SemanticContract.AssertTyped(error, "SemanticRequestDeadlineException", "TIMEOUT");
        Assert.InRange(clock.UtcNow - DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task T66_a_wait_whose_own_timeout_is_shorter_than_the_ambient_deadline_stays_an_assertion_timeout()
    {
        StepClock clock = new();
        Scenario scenario = new() { Clock = clock };
        SemanticSession session = scenario.CreateSession();

        Exception error = await CaptureAsync(async () =>
        {
            using IDisposable scope = BeginScope(clock, TimeSpan.FromSeconds(60));
            await session.WaitForAsync(
                new SemanticLocator { Role = "Text" },
                new SemanticAssertion { Property = "Name", Equals = "Never" },
                TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(1),
                CancellationToken.None);
        });

        SemanticContract.AssertTyped(error, "SemanticTimeoutException", "ASSERTION_TIMEOUT");
    }

    // exec's own timeout is also capped at the time left; the shortened timeout is what the runner is given.
    [Theory]
    [InlineData("""{ "type":"exec", "script":"x", "timeoutMs":60000 }""", 60)]
    [InlineData("""{ "type":"exec", "script":"x" }""", 24)]
    [InlineData("""{ "type":"exec", "script":"x", "timeoutMs":10000 }""", 10)]
    public async Task T67_exec_is_given_the_smaller_of_its_own_timeout_and_the_time_left(
        string exec, int expectedSeconds)
    {
        Scenario scenario = new();

        using JsonDocument response = await scenario.RunAsync(exec);

        Assert.Equal("ok", response.RootElement.GetProperty("status").GetString());
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), Assert.Single(scenario.Runner.Requests).Timeout);
    }

    [Fact]
    public async Task T67_exec_after_a_slow_command_is_given_only_the_time_that_is_left()
    {
        Scenario scenario = new() { SnapshotCost = TimeSpan.FromSeconds(50) };

        using JsonDocument response = await scenario.RunAsync(
            """{ "type":"snapshot" }, { "type":"exec", "script":"x", "timeoutMs":60000 }""");

        Assert.Equal("ok", response.RootElement.GetProperty("status").GetString());
        Assert.Equal(TimeSpan.FromSeconds(34), Assert.Single(scenario.Runner.Requests).Timeout);
    }

    // A timeout that the shortened budget caused is the request's; one the command's own timeout caused is the
    // command's own result, as today.
    [Fact]
    public async Task T68_an_exec_that_times_out_on_the_shortened_budget_is_a_request_timeout()
    {
        Scenario scenario = new() { SnapshotCost = TimeSpan.FromSeconds(50) };
        scenario.Runner.NextResult = new ProcessRunResult(null, "", "", false, false, TimedOut: true);

        using JsonDocument response = await scenario.RunAsync(
            """{ "type":"snapshot" }, { "type":"exec", "script":"x", "timeoutMs":60000 }""");

        JsonElement error = Error(response);
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
        Assert.Equal(1, error.GetProperty("commandIndex").GetInt32());
        AssertDeadlineDetails(error, completed: 1, inProgress: 1, notStarted: 0);
    }

    [Fact]
    public async Task T68_an_exec_that_times_out_on_its_own_timeout_is_still_a_result_with_timed_out_set()
    {
        Scenario scenario = new();
        scenario.Runner.NextResult = new ProcessRunResult(null, "", "", false, false, TimedOut: true);

        using JsonDocument response = await scenario.RunAsync("""{ "type":"exec", "script":"x", "timeoutMs":10000 }""");

        Assert.Equal("ok", response.RootElement.GetProperty("status").GetString());
        Assert.True(response.RootElement.GetProperty("results")[0].GetProperty("timedOut").GetBoolean());
    }

    private static void AssertDeadlineDetails(JsonElement error, int completed, int? inProgress, int notStarted)
    {
        JsonElement details = error.GetProperty("details");
        Assert.Equal("request_deadline", details.GetProperty("reason").GetString());
        Assert.Equal(completed, details.GetProperty("completed").GetInt32());
        Assert.Equal(notStarted, details.GetProperty("notStarted").GetInt32());
        // Always present: null when no command was cut short.
        Assert.True(details.TryGetProperty("inProgress", out JsonElement progress), "inProgress was omitted.");
        if (inProgress is int index) Assert.Equal(index, progress.GetInt32());
        else Assert.Equal(JsonValueKind.Null, progress.ValueKind);
        Assert.Equal(4, details.EnumerateObject().Count());
    }

    private static JsonElement Error(JsonDocument response)
    {
        Assert.Equal("error", response.RootElement.GetProperty("status").GetString());
        return response.RootElement.GetProperty("error");
    }

    private static async Task<Exception> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception error)
        {
            return error;
        }

        throw new XunitException("Expected the operation to fail.");
    }

    private static IDisposable BeginScope(ISemanticClock clock, TimeSpan remaining) =>
        SemanticRequestScope.Begin(new RequestDeadline(clock, clock.UtcNow + remaining));

    private class StepClock : ISemanticClock
    {
        public DateTimeOffset UtcNow { get; protected set; } = DateTimeOffset.UnixEpoch;

        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            UtcNow += duration;
            return Task.CompletedTask;
        }

        public void Advance(TimeSpan duration) => UtcNow += duration;
    }

    // A backend and host ports on a fake clock. Snapshots cost fake time; the tree's text becomes "Connected"
    // once ReadySince has passed.
    private sealed class Scenario
    {
        public StepClock Clock { get; set; } = new();
        public TimeSpan SnapshotCost { get; set; }
        public TimeSpan? ReadySince { get; set; }
        public Exception? SnapshotFailure { get; set; }
        public int SnapshotFailureOn { get; set; } = 1;
        public int SnapshotCount { get; private set; }
        public FakeProcessRunner Runner { get; } = new();

        public SemanticSession CreateSession() => new(new ScenarioBackend(this), Clock);

        public async Task<JsonDocument> RunAsync(string commands)
        {
            SemanticSession session = CreateSession();
            GuestHostPorts ports = new(
                new FakeAgentInfo(), Runner, new FakeScreenCapture(), new FakeInputSender(), new FakeWindowManager(),
                new FakeWindowCapture(), new FakeWindowMessenger());
            NdjsonProtocolHandler handler = new(session, ports) { Clock = Clock };
            string line = $$"""{ "id":"deadline-1", "commands":[ {{commands}} ] }""";
            return JsonDocument.Parse(await handler.HandleLineAsync(line, CancellationToken.None));
        }

        private sealed class ScenarioBackend(Scenario scenario) : ISemanticBackend
        {
            public Task<SemanticNode> SnapshotAsync(CancellationToken cancellationToken)
            {
                scenario.SnapshotCount++;
                scenario.Clock.Advance(scenario.SnapshotCost);
                if (scenario.SnapshotFailure is not null && scenario.SnapshotCount == scenario.SnapshotFailureOn)
                    throw scenario.SnapshotFailure;
                bool ready = scenario.ReadySince is TimeSpan since &&
                    scenario.Clock.UtcNow - DateTimeOffset.UnixEpoch >= since;
                return Task.FromResult(new SemanticNode
                {
                    Id = "root",
                    Role = "Window",
                    Children = [new SemanticNode { Id = "status", Role = "Text", Name = ready ? "Connected" : "Waiting" }],
                });
            }

            public Task InteractAsync(string id, SemanticAction action, CancellationToken cancellationToken) =>
                Task.CompletedTask;
        }
    }
}
