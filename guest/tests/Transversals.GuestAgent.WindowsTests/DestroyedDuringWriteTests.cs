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

    // Strict: this is the case that proves the failure is reported as it should be. An attempt that ends in success
    // never reaches that failure, so it is repeated with a fresh fixture; any other wrong outcome fails at once, and so
    // does never seeing the failure.
    [Fact]
    public async Task T83_a_textbox_that_disposes_itself_while_handling_a_value_write_is_element_unavailable()
    {
        const int Attempts = 5;

        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            if (await WriteToSelfDestroyingControlAsync(EditFixture.WinFormsDestroysItself, attempt)) return;
        }

        Assert.Fail(
            $"The fixture never reproduced the condition: all {Attempts} writes succeeded, so the failure of a write " +
            "to a control that goes away was not exercised.");
    }

    // This case alone does not prove the failure is handled: Windows can report success for the native EDIT depending
    // on what ran earlier in the test process (why is not known), and success passes here, since the application did
    // receive the text. What it pins is that a failure, when there is one, is never anything but ELEMENT_UNAVAILABLE.
    [Fact]
    public async Task T92_a_native_edit_that_destroys_itself_during_a_value_write_succeeds_or_is_element_unavailable()
    {
        await WriteToSelfDestroyingControlAsync(EditFixture.NativeDestroysItself, attempt: 1);
    }

    // True if the write failed as it should; false if it succeeded.
    private static async Task<bool> WriteToSelfDestroyingControlAsync(EditFixture fixture, int attempt)
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(edit: fixture);
        using WindowsUiaBackend backend = new();
        SemanticNode edit = await FindEditAsync(backend, provider);

        Exception? error = await Record.ExceptionAsync(() => WriteAsync(backend, edit));

        string outcome = $"Attempt {attempt}. {Describe(error, provider)}";
        Assert.True(provider.ReceivedText == Written, "Premise: the application did not receive the text. " + outcome);
        Assert.True(!IsWindow(new IntPtr(provider.EditHandle)), "Premise: the control still exists. " + outcome);
        Assert.True(IsWindow(new IntPtr(provider.WindowHandle)), "Premise: the parent window is gone. " + outcome);

        if (error is null) return false;

        Assert.True(error is SemanticElementUnavailableException, outcome);
        Assert.True(((SemanticException)error).Code == SemanticErrorCodes.ElementUnavailable, outcome);
        Assert.True(error.Message.Contains("may have applied", StringComparison.OrdinalIgnoreCase), outcome);
        Assert.True(error.InnerException is not null, "The original error was not kept. " + outcome);
        return true;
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
