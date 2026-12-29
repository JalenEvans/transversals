using System.Runtime.InteropServices;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// Once a value write has started, a control that goes away while handling it is ELEMENT_UNAVAILABLE, saying the
// write may have applied: the application may well have received the text. A write that a control still standing
// rejects stays a BACKEND_FAILURE and claims no such thing.
public sealed class DestroyedDuringWriteTests
{
    private const string Written = "abc";

    [Fact]
    public Task T83_a_textbox_that_disposes_itself_while_handling_a_value_write_is_element_unavailable() =>
        AssertElementUnavailableAsync(EditFixture.WinFormsDestroysItself);

    // This one depends on the process: once the managed UI Automation client has been used in it, which loads
    // UIAutomationClientSideProviders, SetValue reports success here instead of failing (likely because the managed
    // EDIT provider replaces the native one). The agent never uses that client; no test may either.
    [Fact]
    public Task T92_a_native_edit_that_destroys_itself_while_handling_a_value_write_is_element_unavailable() =>
        AssertElementUnavailableAsync(EditFixture.NativeDestroysItself);

    private static async Task AssertElementUnavailableAsync(EditFixture fixture)
    {
        Assert.False(
            AppDomain.CurrentDomain.GetAssemblies()
                .Any(assembly => assembly.GetName().Name == "UIAutomationClientSideProviders"),
            "Premise: UIAutomationClientSideProviders is loaded, so something in this test process used the managed " +
            "UI Automation client (see ManagedUiaClientTests).");

        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(edit: fixture);
        using WindowsUiaBackend backend = new();
        SemanticNode edit = await FindEditAsync(backend, provider);

        Exception? error = await Record.ExceptionAsync(() => WriteAsync(backend, edit));

        string outcome = Describe(error, provider);
        Assert.True(provider.ReceivedText == Written, "Premise: the application did not receive the text. " + outcome);
        Assert.True(!IsWindow(new IntPtr(provider.EditHandle)), "Premise: the control still exists. " + outcome);
        Assert.True(IsWindow(new IntPtr(provider.WindowHandle)), "Premise: the parent window is gone. " + outcome);

        Assert.True(error is SemanticElementUnavailableException, outcome);
        Assert.True(((SemanticException)error!).Code == SemanticErrorCodes.ElementUnavailable, outcome);
        Assert.True(error.Message.Contains("may have applied", StringComparison.OrdinalIgnoreCase), outcome);
        Assert.True(error.InnerException is not null, "The original error was not kept. " + outcome);
    }

    // Guard: the control rejects the write and is still there.
    [Fact]
    public async Task T84_a_write_rejected_by_a_control_that_still_exists_stays_a_backend_failure()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(edit: EditFixture.ReadOnly);
        using WindowsUiaBackend backend = new();
        SemanticNode edit = await FindEditAsync(backend, provider);

        Exception? error = await Record.ExceptionAsync(() => WriteAsync(backend, edit));

        string outcome = Describe(error, provider);
        Assert.True(IsWindow(new IntPtr(provider.EditHandle)), "Premise: the control is gone. " + outcome);
        Assert.True(error is SemanticBackendException, outcome);
        Assert.True(((SemanticException)error!).Code == SemanticErrorCodes.BackendFailure, outcome);
        Assert.False(error.Message.Contains("may have applied", StringComparison.OrdinalIgnoreCase), outcome);
        Assert.Null((await backend.ReadAsync(edit.Id, CancellationToken.None)).Value);
    }

    private static string Describe(Exception? error, OutOfProcessStallWindow provider)
    {
        string what = error is null
            ? "the write succeeded"
            : $"{error.GetType().Name} (HRESULT 0x{error.HResult:X8}): {error.Message}; inner: " +
              (error.InnerException is Exception inner
                  ? $"{inner.GetType().FullName} (HRESULT 0x{inner.HResult:X8}): {inner.Message}"
                  : "none");
        return $"Outcome: {what}. Received by the application: {provider.ReceivedText ?? "<nothing>"}; " +
               $"helper exited: {provider.HasExited}.";
    }

    private static async Task<SemanticNode> FindEditAsync(WindowsUiaBackend backend, OutOfProcessStallWindow provider)
    {
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
            CancellationToken.None);
        return Assert.Single(Descendants(root), node => node.Role == "Edit");
    }

    private static Task WriteAsync(WindowsUiaBackend backend, SemanticNode edit) =>
        backend.InteractAsync(edit.Id, new SemanticAction { Kind = "Value", Value = Written }, CancellationToken.None);

    private static IEnumerable<SemanticNode> Descendants(SemanticNode node)
    {
        foreach (SemanticNode child in node.Children)
        {
            yield return child;
            foreach (SemanticNode descendant in Descendants(child)) yield return descendant;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);
}
