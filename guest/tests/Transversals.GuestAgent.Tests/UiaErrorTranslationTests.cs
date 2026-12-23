using System.Reflection;
using System.Runtime.InteropServices;
using Transversals.GuestAgent.Semantics;
using Xunit.Sdk;

namespace Transversals.GuestAgent.Tests;

// The native UI Automation client reports failures as COMException HRESULTs. The translation seam
// (UiaErrorTranslator.Translate(Exception, string), internal static, no UI Automation types) maps them to the
// semantic errors callers see, so it runs on macOS. Found by reflection so a missing seam fails only these tests.
public sealed class UiaErrorTranslationTests
{
    private const int UiaTimeout = unchecked((int)0x80131505);
    private const int UiaElementNotAvailable = unchecked((int)0x80040201);
    private const int EFail = unchecked((int)0x80004005);

    // HRESULT mapping
    [Fact]
    public void Native_uia_timeout_hresult_is_reported_as_timeout()
    {
        COMException timeout = new("Operation timed out", UiaTimeout);

        Exception translated = Translate(timeout, "UI Automation action 'value' failed.");

        SemanticContract.AssertTyped(translated, "SemanticOperationTimeoutException", "TIMEOUT");
        Assert.Equal("UI Automation action 'value' failed.", translated.Message);
        Assert.Same(timeout, translated.InnerException);
    }

    [Fact]
    public void Native_element_not_available_hresult_is_reported_as_element_unavailable()
    {
        COMException gone = new("Element not available", UiaElementNotAvailable);

        Exception translated = Translate(gone, "Could not read the UI Automation element.");

        SemanticContract.AssertTyped(translated, "SemanticElementUnavailableException", "ELEMENT_UNAVAILABLE");
        Assert.Same(gone, translated.InnerException);
    }

    [Fact]
    public void Any_other_com_failure_is_a_backend_failure()
    {
        COMException failure = new("Unspecified error", EFail);

        Exception translated = Translate(failure, "Could not capture the UI Automation snapshot.");

        SemanticContract.AssertTyped(translated, "SemanticBackendException", "BACKEND_FAILURE");
        Assert.Same(failure, translated.InnerException);
    }

    // Guards: behavior that exists today and must survive the move.
    [Fact]
    public void Managed_timeout_is_still_reported_as_timeout()
    {
        TimeoutException timeout = new("provider did not respond");

        Exception translated = Translate(timeout, "UI Automation action 'value' failed.");

        SemanticContract.AssertTyped(translated, "SemanticOperationTimeoutException", "TIMEOUT");
        Assert.Same(timeout, translated.InnerException);
    }

    [Fact]
    public void A_semantic_error_passes_through_unchanged()
    {
        SemanticNotFoundException semantic = new("No window matched the requested scope.");

        Assert.Same(semantic, Translate(semantic, "ignored"));
    }

    // Replaces the managed "ElementNotAvailableException is not an InvalidOperationException" guard: a vanished
    // native element is a COMException, which ReadOrNull must not swallow as "no readable content".
    [Fact]
    public void Vanished_element_during_a_read_is_not_swallowed_as_unreadable_content()
    {
        COMException gone = new("Element not available", UiaElementNotAvailable);

        COMException thrown = Assert.Throws<COMException>(() => WindowsUiaBackend.ReadOrNull(() => throw gone));

        Assert.Same(gone, thrown);
    }

    private static Exception Translate(Exception error, string message)
    {
        Type translator = typeof(WindowsUiaBackend).Assembly.GetType("Transversals.GuestAgent.Semantics.UiaErrorTranslator")
            ?? throw new XunitException("Missing seam: Transversals.GuestAgent.Semantics.UiaErrorTranslator.");
        MethodInfo method = translator.GetMethod(
                "Translate",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: [typeof(Exception), typeof(string)],
                modifiers: null)
            ?? throw new XunitException("Missing seam: UiaErrorTranslator.Translate(Exception error, string message).");
        return (Exception)method.Invoke(null, [error, message])!;
    }
}
