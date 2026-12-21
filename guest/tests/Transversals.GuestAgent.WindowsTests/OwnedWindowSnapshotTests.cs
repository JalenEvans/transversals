using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// Top-level membership follows UI Automation's own rule (a root child), not window ownership. Delphi/VCL
// apps own every form by a hidden visible zero-size TApplication window that is not in the UIA tree, so
// the forms they own are still desktop children.
public sealed class OwnedWindowSnapshotTests
{
    [Fact]
    public async Task Snapshot_reports_a_window_owned_by_a_zero_size_owner_as_top_level()
    {
        // A normal window owned by a raw Win32 "TApplication"-like window (visible, 0x0, untitled).
        using StaWpfWindowHost host = StaWpfWindowHost.ShowOwnedByNativeApplicationWindow();
        long ownedHandle = host.WindowHandle;

        // Premise of the construction, checked against raw UIA: the native owner is not a desktop
        // child, but the window it owns is. If this fails the harness shape is wrong, not the backend.
        HashSet<long> rootChildHandles = await Task.Run(RawRootChildHandles);
        Assert.NotEqual(0, host.NativeOwnerHandle);
        Assert.DoesNotContain(host.NativeOwnerHandle, rootChildHandles);
        Assert.Contains(ownedHandle, rootChildHandles);

        IScopedSemanticBackend backend = new WindowsUiaBackend();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId },
            CancellationToken.None);

        Assert.Contains(root.Children, window => window.WindowHandle == ownedHandle);
    }

    // A window UIA nests under its owner is not reported as top-level.
    [Fact]
    public async Task Snapshot_does_not_report_an_owned_window_as_a_top_level_window()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Owner" } });
        long ownedHandle = host.ShowOwnedWindow($"{host.Title} owned");
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId },
            CancellationToken.None);

        Assert.Contains(root.Children, window => window.WindowHandle == host.WindowHandle);
        Assert.DoesNotContain(root.Children, window => window.WindowHandle == ownedHandle);
    }

    [Fact]
    public async Task Snapshot_scoped_to_an_owned_window_returns_exactly_that_window()
    {
        using StaWpfWindowHost owner = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Owner" } });
        long ownedHandle = owner.ShowOwnedWindow($"{owner.Title} owned");
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = ownedHandle },
            CancellationToken.None);

        SemanticNode window = Assert.Single(root.Children);
        Assert.Equal(ownedHandle, window.WindowHandle);
    }

    private static HashSet<long> RawRootChildHandles()
    {
        HashSet<long> handles = new();
        foreach (AutomationElement child in AutomationElement.RootElement.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition))
        {
            try { handles.Add(child.Current.NativeWindowHandle); }
            catch (ElementNotAvailableException) { }
        }
        return handles;
    }
}
