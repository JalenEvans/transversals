using System.Windows.Automation;

namespace Transversals.GuestAgent.WindowsTests;

public sealed class ElementNotAvailableExceptionTests
{
    // WindowsUiaBackend.ReadOrNull swallows InvalidOperationException only. Vanished elements must still
    // surface as ELEMENT_UNAVAILABLE, which holds only while this type is not an InvalidOperationException.
    [Fact]
    public void Element_not_available_is_not_swallowed_as_an_invalid_operation()
    {
        Exception error = new ElementNotAvailableException();

        Assert.IsNotAssignableFrom<InvalidOperationException>(error);
    }
}
