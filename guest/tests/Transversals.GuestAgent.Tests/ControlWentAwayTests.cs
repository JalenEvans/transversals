using System.Runtime.InteropServices;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// Whether a failed SetValue means the control went away while handling it, rather than rejected the write: the
// error says the element is gone, or the control's own window (without one, its top-level window) no longer
// exists. Timeouts are never decided here (the read-back decides them), nor are errors that are already semantic.
public sealed class ControlWentAwayTests
{
    private static readonly IntPtr Own = new(0x100);
    private static readonly IntPtr Top = new(0x200);

    // What a WinForms TextBox and a native EDIT destroying themselves gave on the VM.
    private static readonly Exception InvalidWindowHandle =
        new COMException("Invalid window handle.", unchecked((int)0x80070578));

    [Fact]
    public void T85_element_not_available_means_gone_even_while_the_windows_still_exist()
    {
        COMException error = new("gone", unchecked((int)0x80040201));

        Assert.True(WindowsUiaBackend.ControlWentAway(error, Own, Top, Existing(Own, Top)));
    }

    [Fact]
    public void T86_another_error_means_gone_when_the_controls_own_window_is_gone()
    {
        Assert.True(WindowsUiaBackend.ControlWentAway(InvalidWindowHandle, Own, Top, Existing(Top)));
    }

    // A rejected write: the control's own window decides, whatever happened to the top-level one.
    [Fact]
    public void T87_a_control_whose_own_window_exists_is_not_gone()
    {
        Assert.False(WindowsUiaBackend.ControlWentAway(InvalidWindowHandle, Own, Top, Existing(Own, Top)));
        Assert.False(WindowsUiaBackend.ControlWentAway(InvalidWindowHandle, Own, Top, Existing(Own)));
    }

    [Fact]
    public void T88_without_its_own_window_the_top_level_window_decides()
    {
        Assert.True(WindowsUiaBackend.ControlWentAway(InvalidWindowHandle, IntPtr.Zero, Top, Existing()));
        Assert.False(WindowsUiaBackend.ControlWentAway(InvalidWindowHandle, IntPtr.Zero, Top, Existing(Top)));
    }

    [Fact]
    public void T89_with_no_window_known_nothing_says_it_is_gone()
    {
        Assert.False(WindowsUiaBackend.ControlWentAway(InvalidWindowHandle, IntPtr.Zero, IntPtr.Zero, Existing()));
    }

    [Fact]
    public void T90_a_timeout_is_not_taken_for_a_control_that_went_away()
    {
        Exception[] timeouts =
        [
            new TimeoutException("not acknowledged"),
            new COMException("UIA_E_TIMEOUT", unchecked((int)0x80131505)),
        ];

        Assert.All(timeouts, error => Assert.False(WindowsUiaBackend.ControlWentAway(error, Own, Top, Existing())));
    }

    [Fact]
    public void T91_an_error_that_is_already_semantic_is_left_as_it_is()
    {
        SemanticBackendException error = new("already decided");

        Assert.False(WindowsUiaBackend.ControlWentAway(error, Own, Top, Existing()));
    }

    private static Func<IntPtr, bool> Existing(params IntPtr[] windows) => window => windows.Contains(window);
}
