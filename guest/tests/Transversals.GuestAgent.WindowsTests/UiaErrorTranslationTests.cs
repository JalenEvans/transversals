using System.Windows.Automation;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.WindowsTests;

// Translate references UIA exception types, so it can only run where UI Automation loads.
public sealed class UiaErrorTranslationTests
{
    [Fact]
    public void Ui_automation_timeout_is_reported_as_timeout()
    {
        TimeoutException timeout = new("provider did not respond");

        SemanticException translated = WindowsUiaBackend.Translate(timeout, "UI Automation action 'value' failed.");

        Assert.Equal(SemanticErrorCodes.Timeout, translated.Code);
        Assert.Equal("UI Automation action 'value' failed.", translated.Message);
        Assert.Same(timeout, translated.InnerException);
    }

    [Fact]
    public void Vanished_element_is_still_reported_as_element_unavailable()
    {
        ElementNotAvailableException gone = new();

        SemanticException translated = WindowsUiaBackend.Translate(gone, "Could not capture the UI Automation snapshot.");

        Assert.Equal(SemanticErrorCodes.ElementUnavailable, translated.Code);
        Assert.Same(gone, translated.InnerException);
    }
}
