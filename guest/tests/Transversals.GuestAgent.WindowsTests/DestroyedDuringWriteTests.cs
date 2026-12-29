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
    private const int ElementNotAvailable = unchecked((int)0x80040201); // UIA_E_ELEMENTNOTAVAILABLE

    // The proof that such a failure is reported as it should be: here the provider itself makes SetValue fail, after
    // destroying its own window, so the failure does not depend on how Windows treats a destroyed control. The control
    // has a window of its own, so this covers the check of that window (the top-level one stays open); a control
    // without one is covered only by ControlWentAway's unit tests.
    [Fact]
    public async Task T94_a_write_that_fails_after_the_control_destroyed_itself_is_element_unavailable()
    {
        using OutOfProcessStallWindow provider =
            OutOfProcessStallWindow.Start(edit: EditFixture.ProviderDestroysItselfAndThrows);
        using WindowsUiaBackend backend = new();
        SemanticNode edit = await FindEditAsync(backend, provider);
        Assert.Equal(provider.EditHandle, edit.WindowHandle);

        Exception? error = await Record.ExceptionAsync(() => WriteAsync(backend, edit));

        string outcome = Describe(error, provider);
        AssertReceivedAndGone(provider, outcome);
        AssertElementUnavailable(error, outcome);
        // "Element not available" would be reported this way whether or not the window were checked.
        Assert.True(
            error!.InnerException!.HResult != ElementNotAvailable,
            "The write failed with UIA_E_ELEMENTNOTAVAILABLE, so this did not prove the check that the control's " +
            "window is gone. " + outcome);
    }

    // Its counterpart: the same failure from a control that is still there claims no such thing.
    [Fact]
    public async Task T95_a_write_that_fails_while_the_control_still_exists_is_a_backend_failure()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(edit: EditFixture.ProviderThrows);
        using WindowsUiaBackend backend = new();
        SemanticNode edit = await FindEditAsync(backend, provider);
        Assert.Equal(provider.EditHandle, edit.WindowHandle);

        Exception? error = await Record.ExceptionAsync(() => WriteAsync(backend, edit));

        string outcome = Describe(error, provider);
        Assert.True(provider.ReceivedText == Written, "Premise: the provider did not receive the text. " + outcome);
        Assert.True(IsWindow(new IntPtr(provider.EditHandle)), "Premise: the control is gone. " + outcome);
        AssertBackendFailure(error, outcome);
    }

    // Real controls destroying themselves. Whether SetValue then fails at all is up to Windows. It varies between
    // machines (it failed on Windows 11 ARM and succeeded on Windows Server x64; why is not known) and, for the native
    // EDIT, with whether the managed UI Automation client has been used in the process (see ManagedUiaClientTests).
    // Success is truthful, since the application did receive the text. So these pin only that a failure is never
    // anything but ELEMENT_UNAVAILABLE; T94 is what proves that failures are reported that way.
    [Fact]
    public Task T83_a_textbox_that_disposes_itself_during_a_value_write_succeeds_or_is_element_unavailable() =>
        AssertSuccessOrElementUnavailableAsync(EditFixture.WinFormsDestroysItself);

    [Fact]
    public Task T92_a_native_edit_that_destroys_itself_during_a_value_write_succeeds_or_is_element_unavailable() =>
        AssertSuccessOrElementUnavailableAsync(EditFixture.NativeDestroysItself);

    private static async Task AssertSuccessOrElementUnavailableAsync(EditFixture fixture)
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(edit: fixture);
        using WindowsUiaBackend backend = new();
        SemanticNode edit = await FindEditAsync(backend, provider);

        Exception? error = await Record.ExceptionAsync(() => WriteAsync(backend, edit));

        string outcome = Describe(error, provider);
        AssertReceivedAndGone(provider, outcome);
        if (error is not null) AssertElementUnavailable(error, outcome);
    }

    private static void AssertReceivedAndGone(OutOfProcessStallWindow provider, string outcome)
    {
        Assert.True(provider.ReceivedText == Written, "Premise: the application did not receive the text. " + outcome);
        Assert.True(!IsWindow(new IntPtr(provider.EditHandle)), "Premise: the control still exists. " + outcome);
        Assert.True(IsWindow(new IntPtr(provider.WindowHandle)), "Premise: the parent window is gone. " + outcome);
    }

    private static void AssertElementUnavailable(Exception? error, string outcome)
    {
        Assert.True(error is SemanticElementUnavailableException, outcome);
        Assert.True(((SemanticException)error!).Code == SemanticErrorCodes.ElementUnavailable, outcome);
        Assert.True(error.Message.Contains("may have applied", StringComparison.OrdinalIgnoreCase), outcome);
        Assert.True(error.InnerException is not null, "The original error was not kept. " + outcome);
    }

    private static void AssertBackendFailure(Exception? error, string outcome)
    {
        Assert.True(error is SemanticBackendException, outcome);
        Assert.True(((SemanticException)error!).Code == SemanticErrorCodes.BackendFailure, outcome);
        Assert.False(error.Message.Contains("may have applied", StringComparison.OrdinalIgnoreCase), outcome);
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
        AssertBackendFailure(error, outcome);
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
