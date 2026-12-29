using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// scope.windowName matches a top-level window by its UI Automation Name or its Win32 title. The hosted window's
// UIA name is set apart from its title, so the two differ the way they do in Delphi/VCL apps.
public sealed class WindowNameScopeTests
{
    private const string UiaName = "Harness UIA name";

    [Fact]
    public async Task T31_scoping_by_the_win32_title_finds_a_window_whose_uia_name_differs()
    {
        using StaWpfWindowHost host = ShowWindowWithDistinctUiaName();

        SemanticNode root = await SnapshotAsync(host.Title);

        Assert.Equal(host.WindowHandle, Assert.Single(root.Children).WindowHandle);
    }

    [Fact]
    public async Task T31_scoping_by_the_title_ignores_case()
    {
        using StaWpfWindowHost host = ShowWindowWithDistinctUiaName();

        SemanticNode root = await SnapshotAsync(host.Title.ToUpperInvariant());

        Assert.Equal(host.WindowHandle, Assert.Single(root.Children).WindowHandle);
    }

    // Guard: the UIA name keeps working.
    [Fact]
    public async Task T31_scoping_by_the_uia_name_still_finds_the_window()
    {
        using StaWpfWindowHost host = ShowWindowWithDistinctUiaName();

        SemanticNode root = await SnapshotAsync(UiaName.ToLowerInvariant());

        Assert.Equal(host.WindowHandle, Assert.Single(root.Children).WindowHandle);
    }

    // Guard: a name that is neither is still a plain NOT_FOUND.
    [Fact]
    public async Task T31_scoping_by_a_name_the_window_does_not_have_is_not_found()
    {
        using StaWpfWindowHost host = ShowWindowWithDistinctUiaName();

        SemanticNotFoundException error = await Assert.ThrowsAsync<SemanticNotFoundException>(() =>
            SnapshotAsync($"{host.Title} (other)"));

        Assert.Equal(SemanticErrorCodes.NotFound, error.Code);
        Assert.Equal("No window matched the requested scope.", error.Message);
    }

    private static StaWpfWindowHost ShowWindowWithDistinctUiaName() => StaWpfWindowHost.Show(
        () => new UIElement[] { new Button { Content = "Harness Button" } },
        window => AutomationProperties.SetName(window, UiaName));

    private static Task<SemanticNode> SnapshotAsync(string windowName) =>
        new WindowsUiaBackend().SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowName = windowName },
            CancellationToken.None);
}
