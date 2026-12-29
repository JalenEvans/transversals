using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Transversals.GuestAgent.Tests;

// Assert by reference checks the element as it is now, not the snapshot clone from when it was found,
// when the backend can re-read one element (IRefreshableBackend : ISemanticBackend, like
// IScopedSemanticBackend; ReadAsync(string backendId, CancellationToken)).
public sealed class SemanticLiveAssertTests
{
    // T15
    [Fact]
    public async Task Assert_by_reference_evaluates_the_live_element_not_the_snapshot_clone()
    {
        (object session, RefreshableBackendProxy backend, string reference) = await FoundButtonAsync(
            snapshotName: "Old",
            liveName: "New");

        object live = await AssertByReferenceAsync(session, reference, Assertion("Name", "New"));

        Assert.Equal("New", SemanticContract.StringProperty(live, "Name"));
        Assert.Equal(["button"], backend.ReadIds);

        Exception error = await SemanticContract.CaptureAsync(async () =>
            await AssertByReferenceAsync(session, reference, Assertion("Name", "Old")));
        SemanticContract.AssertTyped(error, "SemanticAssertionException", "ASSERTION_FAILED");
    }

    // T16: the live read does not mint a new reference; the old one stays valid.
    [Fact]
    public async Task Live_assert_keeps_the_original_reference_valid_for_later_use()
    {
        (object session, RefreshableBackendProxy backend, string reference) = await FoundButtonAsync(
            snapshotName: "Old",
            liveName: "New");

        object live = await AssertByReferenceAsync(session, reference, Assertion("Name", "New"));
        await AssertByReferenceAsync(session, reference, Assertion("Name", "New"));
        await SemanticContract.CallAsync(
            session,
            "InteractAsync",
            reference,
            SemanticContract.FromJson("SemanticAction", """{ "kind":"Invoke" }"""),
            CancellationToken.None);

        Assert.Equal(reference, SemanticContract.StringProperty(live, "Reference"));
        Assert.Equal(["button", "button"], backend.ReadIds);
        Assert.Equal([("button", "Invoke", (string?)null)], backend.Actions);
    }

    // T17 (guard): a backend that cannot re-read an element keeps the snapshot-clone behavior.
    [Fact]
    public async Task Assert_by_reference_uses_the_snapshot_clone_when_the_backend_cannot_refresh()
    {
        BackendProxy backend = SemanticContract.CreateProxy<BackendProxy>("ISemanticBackend");
        backend.Root = Root(ButtonJson("Old"));
        object session = NewSession(backend);
        string reference = await FindButtonReferenceAsync(session);

        object node = await AssertByReferenceAsync(session, reference, Assertion("Name", "Old"));

        Assert.Equal("Old", SemanticContract.StringProperty(node, "Name"));
        Exception error = await SemanticContract.CaptureAsync(async () =>
            await AssertByReferenceAsync(session, reference, Assertion("Name", "New")));
        SemanticContract.AssertTyped(error, "SemanticAssertionException", "ASSERTION_FAILED");
    }

    // T18
    [Fact]
    public async Task Assert_by_reference_reports_a_vanished_element_as_element_unavailable()
    {
        (object session, RefreshableBackendProxy backend, string reference) = await FoundButtonAsync(
            snapshotName: "Old",
            liveName: "New");
        backend.ReadError = SemanticContract.CreateException(
            "SemanticElementUnavailableException",
            "The UI Automation element is no longer available.");

        Exception error = await SemanticContract.CaptureAsync(async () =>
            await AssertByReferenceAsync(session, reference, Assertion("Name", "New")));

        SemanticContract.AssertTyped(error, "SemanticElementUnavailableException", "ELEMENT_UNAVAILABLE");
    }

    private static async Task<(object Session, RefreshableBackendProxy Backend, string Reference)> FoundButtonAsync(
        string snapshotName,
        string liveName)
    {
        RefreshableBackendProxy backend = SemanticContract.CreateProxy<RefreshableBackendProxy>("IRefreshableBackend");
        backend.Root = Root(ButtonJson(snapshotName));
        backend.Live = SemanticContract.FromJson("SemanticNode", ButtonJson(liveName));
        object session = NewSession(backend);
        return (session, backend, await FindButtonReferenceAsync(session));
    }

    private static object NewSession(BackendProxy backend) =>
        SemanticContract.Create(
            "SemanticSession",
            backend,
            SemanticContract.CreateProxy<ClockProxy>("ISemanticClock"));

    private static async Task<string> FindButtonReferenceAsync(object session)
    {
        object found = (await SemanticContract.CallAsync(
            session,
            "FindAsync",
            SemanticContract.FromJson("SemanticLocator", """{ "role":"Button" }"""),
            CancellationToken.None))!;
        return SemanticContract.StringProperty(found, "Reference");
    }

    // AssertAsync has several three-parameter overloads; pick the (string reference, ...) one.
    private static async Task<object> AssertByReferenceAsync(object session, string reference, object assertion)
    {
        MethodInfo method = session.GetType().GetMethods().Single(candidate =>
            candidate.Name == "AssertAsync" &&
            candidate.GetParameters() is { Length: 3 } parameters &&
            parameters[0].ParameterType == typeof(string));
        Task task;
        try
        {
            task = (Task)method.Invoke(session, [reference, assertion, CancellationToken.None])!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }

        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static string ButtonJson(string name) => JsonSerializer.Serialize(
        new { id = "button", role = "Button", name, capabilities = new[] { "Invoke" } });

    private static object Root(string childJson) => SemanticContract.FromJson(
        "SemanticNode",
        $$"""{ "id":"root", "role":"Window", "children":[{{childJson}}] }""");

    private static object Assertion(string property, string equals) => SemanticContract.FromJson(
        "SemanticAssertion",
        JsonSerializer.Serialize(new { property, equals }));
}

// A BackendProxy that also answers ReadAsync(backendId, cancellationToken) with the live node, or fails.
public class RefreshableBackendProxy : BackendProxy
{
    public object? Live { get; set; }
    public Exception? ReadError { get; set; }
    public List<string> ReadIds { get; } = [];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name != "ReadAsync") return base.Invoke(targetMethod, args);

        ReadIds.Add((string)args![0]!);
        Type resultType = targetMethod.ReturnType.GetGenericArguments().Single();
        if (ReadError is Exception failure)
        {
            return typeof(Task).GetMethods()
                .Single(method => method.Name == nameof(Task.FromException) && method.IsGenericMethodDefinition)
                .MakeGenericMethod(resultType)
                .Invoke(null, [failure])!;
        }

        return typeof(Task).GetMethod(nameof(Task.FromResult))!
            .MakeGenericMethod(resultType)
            .Invoke(null, [Live])!;
    }
}
