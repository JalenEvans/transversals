using System.Text.Json;

namespace Transversals.GuestAgent.Tests;

// When the snapshot behind a find skipped elements it could not read ("elementError"), a match is only as
// trustworthy as that snapshot: it carries the snapshot's truncation as a warning.
public sealed class SemanticFindTruncationTests
{
    private const string ElementErrorTruncation =
        """{ "reasons":["elementError"], "includedNodes":3, "omittedNodesAtLeast":2 }""";

    private const string MaxNodesTruncation =
        """{ "reasons":["maxNodes"], "includedNodes":3, "omittedNodesAtLeast":2 }""";

    // T7
    [Fact]
    public async Task Unique_match_carries_the_snapshot_truncation_when_elements_could_not_be_read()
    {
        (object session, _) = SessionOver(ElementErrorTruncation, Button("stop", "Stop"), Button("go", "Go"));

        object found = await FindAsync(session, """{ "role":"Button", "name":"Stop" }""");

        AssertElementErrorTruncation(found);
        Assert.Equal("stop", SemanticContract.StringProperty(found, "Id"));
    }

    // T8
    [Fact]
    public async Task Indexed_match_carries_the_snapshot_truncation_when_elements_could_not_be_read()
    {
        (object session, _) = SessionOver(ElementErrorTruncation, Button("first", "Stop"), Button("second", "Stop"));

        object found = await FindAsync(session, """{ "role":"Button", "name":"Stop", "index":1 }""");

        Assert.Equal("second", SemanticContract.StringProperty(found, "Id"));
        AssertElementErrorTruncation(found);
    }

    // T9: the warning rides on a shallow copy; the node behind the reference is not mutated.
    [Fact]
    public async Task Truncation_is_added_to_a_shallow_copy_and_the_returned_reference_still_works()
    {
        (object session, BackendProxy backend) = SessionOver(ElementErrorTruncation, Button("stop", "Stop"));

        object found = await FindAsync(session, """{ "role":"Button", "name":"Stop" }""");

        AssertElementErrorTruncation(found);
        string reference = SemanticContract.StringProperty(found, "Reference");
        object stored = SemanticContract.Call(session, "ResolveReferenceNode", reference);
        Assert.Null(stored.GetType().GetProperty("Truncation")!.GetValue(stored));
        Assert.Equal(reference, SemanticContract.StringProperty(stored, "Reference"));
        Assert.Equal("stop", SemanticContract.StringProperty(stored, "Id"));

        await SemanticContract.CallAsync(
            session,
            "InteractAsync",
            reference,
            SemanticContract.FromJson("SemanticAction", """{ "kind":"Invoke" }"""),
            CancellationToken.None);
        Assert.Equal([("stop", "Invoke", (string?)null)], backend.Actions);
    }

    // T10: only elementError is a warning about unreadable elements.
    [Fact]
    public async Task Match_has_no_truncation_when_the_snapshot_was_only_cut_off_by_the_node_budget()
    {
        (object session, _) = SessionOver(MaxNodesTruncation, Button("stop", "Stop"));

        object found = await FindAsync(session, """{ "role":"Button", "name":"Stop" }""");

        Assert.Null(found.GetType().GetProperty("Truncation")!.GetValue(found));
    }

    [Fact]
    public async Task Not_found_says_some_elements_could_not_be_read_when_the_snapshot_skipped_elements()
    {
        (object session, _) = SessionOver(ElementErrorTruncation, Button("stop", "Stop"));

        Exception error = await SemanticContract.CaptureAsync(() =>
            FindAsync(session, """{ "role":"Button", "name":"Missing" }"""));

        SemanticContract.AssertTyped(error, "SemanticNotFoundException", "NOT_FOUND");
        Assert.Contains("some elements could not be read", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(MaxNodesTruncation)]
    public async Task Not_found_keeps_its_message_when_no_elements_were_skipped(string? truncation)
    {
        (object session, _) = SessionOver(truncation, Button("stop", "Stop"));

        Exception error = await SemanticContract.CaptureAsync(() =>
            FindAsync(session, """{ "role":"Button", "name":"Missing" }"""));

        SemanticContract.AssertTyped(error, "SemanticNotFoundException", "NOT_FOUND");
        Assert.Equal("No element matched the semantic locator.", error.Message);
    }

    // The find result goes through the snapshot byte budget on its way out; the warning must survive it.
    [Fact]
    public async Task Find_response_json_carries_the_element_error_truncation()
    {
        (object session, _) = SessionOver(ElementErrorTruncation, Button("stop", "Stop"));
        object handler = SemanticContract.Create("NdjsonProtocolHandler", session);

        string response = (string)(await SemanticContract.CallAsync(
            handler,
            "HandleLineAsync",
            """{"id":"find-1","commands":[{"type":"find","locator":{"role":"Button","name":"Stop"}}]}""",
            CancellationToken.None))!;

        using JsonDocument parsed = JsonDocument.Parse(response);
        Assert.Equal("ok", parsed.RootElement.GetProperty("status").GetString());
        JsonElement match = parsed.RootElement.GetProperty("results")[0];
        Assert.Equal("stop", match.GetProperty("id").GetString());
        Assert.True(
            match.TryGetProperty("truncation", out JsonElement truncation),
            "A find match must carry the snapshot's elementError truncation.");
        Assert.Equal(
            ["elementError"],
            truncation.GetProperty("reasons").EnumerateArray().Select(reason => reason.GetString()).ToArray());
        Assert.True(truncation.GetProperty("omittedNodesAtLeast").GetInt32() >= 2);
    }

    private static void AssertElementErrorTruncation(object match)
    {
        object? truncation = match.GetType().GetProperty("Truncation")!.GetValue(match);
        Assert.NotNull(truncation);
        Assert.Equal(
            ["elementError"],
            (IEnumerable<string>)truncation.GetType().GetProperty("Reasons")!.GetValue(truncation)!);
        Assert.Equal(
            2,
            (int)truncation.GetType().GetProperty("OmittedNodesAtLeast")!.GetValue(truncation)!);
        Assert.Equal(
            3,
            (int)truncation.GetType().GetProperty("IncludedNodes")!.GetValue(truncation)!);
    }

    private static async Task<object> FindAsync(object session, string locatorJson) =>
        (await SemanticContract.CallAsync(
            session,
            "FindAsync",
            SemanticContract.FromJson("SemanticLocator", locatorJson),
            CancellationToken.None))!;

    private static (object Session, BackendProxy Backend) SessionOver(string? truncationJson, params string[] childJson)
    {
        string truncation = truncationJson is null ? string.Empty : $""", "truncation":{truncationJson}""";
        BackendProxy backend = SemanticContract.CreateProxy<BackendProxy>("ISemanticBackend");
        backend.Root = SemanticContract.FromJson(
            "SemanticNode",
            $$"""{ "id":"root", "role":"Desktop"{{truncation}}, "children":[{{string.Join(",", childJson)}}] }""");
        ClockProxy clock = SemanticContract.CreateProxy<ClockProxy>("ISemanticClock");
        return (SemanticContract.Create("SemanticSession", backend, clock), backend);
    }

    private static string Button(string id, string name) =>
        JsonSerializer.Serialize(new { id, role = "Button", name, capabilities = new[] { "Invoke" } });
}
