using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// A window-name scope matches a top-level window by either of the names it has: its UI Automation Name or its
// Win32 title. Apps often differ (Delphi/VCL set one, UIA reports another), and a caller only sees one of them.
// WindowsUiaBackend.WindowNameMatches takes plain strings, so it runs on macOS.
public sealed class WindowNameMatchTests
{
    [Theory]
    [InlineData("UIA name", "Win32 title", "UIA name")]
    [InlineData("UIA name", "Win32 title", "Win32 title")]
    [InlineData("UIA name", "Win32 title", "uia NAME")]
    [InlineData("UIA name", "Win32 title", "WIN32 TITLE")]
    [InlineData(null, "Win32 title", "Win32 title")]
    [InlineData("UIA name", null, "UIA name")]
    [InlineData("", "Win32 title", "Win32 title")]
    public void T28_a_window_matches_by_either_its_uia_name_or_its_win32_title_ignoring_case(
        string? uiaName, string? title, string requested)
    {
        Assert.True(WindowsUiaBackend.WindowNameMatches(uiaName, title, requested));
    }

    [Theory]
    [InlineData("UIA name", "Win32 title", "Other")]
    [InlineData("UIA name", "Win32 title", "UIA")]
    [InlineData(null, null, "Anything")]
    [InlineData("", "", "Anything")]
    public void T29_a_window_matches_neither_name_it_does_not_have(string? uiaName, string? title, string requested)
    {
        Assert.False(WindowsUiaBackend.WindowNameMatches(uiaName, title, requested));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void T30_a_blank_requested_name_imposes_no_name_filter(string? requested)
    {
        Assert.True(WindowsUiaBackend.WindowNameMatches("UIA name", "Win32 title", requested));
        Assert.True(WindowsUiaBackend.WindowNameMatches(null, null, requested));
    }
}
