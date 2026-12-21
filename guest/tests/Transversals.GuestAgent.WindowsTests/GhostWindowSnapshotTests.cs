using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// DWM replaces a hung app's window with a "Ghost"-class stand-in titled "(Not Responding)". It answers
// messages, so the hung-window ping passes, but it is not the real window: it is skipped like a hung one.
// The stand-in here is a responsive native window of class "Ghost".
//
// Only a Ghost owned by DWM is skipped, so the tests that expect the skip make this process stand in for
// DWM through the IsDwmProcess seam. The seam is static; the assembly runs tests one at a time
// (AssemblyInfo.cs), and each test restores it on dispose.
public sealed class GhostWindowSnapshotTests : IDisposable
{
    private const string GhostClass = "Ghost";
    private static readonly TimeSpan TimeBound = TimeSpan.FromSeconds(3);

    private readonly Func<uint, bool> _originalIsDwmProcess = WindowsUiaBackend.IsDwmProcess;

    public void Dispose() => WindowsUiaBackend.IsDwmProcess = _originalIsDwmProcess;

    private static void ActAsDwm() =>
        WindowsUiaBackend.IsDwmProcess = processId => processId == (uint)Environment.ProcessId;

    // Guard for the hardening: a Ghost-class window that DWM does not own is a real application window.
    [Fact]
    public async Task Snapshot_keeps_a_ghost_class_window_that_dwm_does_not_own()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Healthy" } });
        long ghostHandle = host.ShowNativeWindow(GhostClass, $"{host.Title} ghost");
        HashSet<long> rootChildHandles = await Task.Run(RawRootChildHandles);
        Assert.Contains(ghostHandle, rootChildHandles);
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId },
            CancellationToken.None);

        Assert.Contains(root.Children, window => window.WindowHandle == host.WindowHandle);
        Assert.Contains(root.Children, window => window.WindowHandle == ghostHandle);
        Assert.True(root.Truncation is null || !root.Truncation.Reasons.Contains("elementError"));
    }

    [Fact]
    public async Task Snapshot_skips_a_ghost_window_and_reports_it_as_truncation()
    {
        ActAsDwm();
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Healthy" } });
        long ghostHandle = host.ShowNativeWindow(GhostClass, $"{host.Title} ghost");

        // Premise, checked against raw UIA: the Ghost-class window is a desktop child, so only the backend's
        // rule (Ghost class name plus a DWM-owned process) can keep it out of the snapshot.
        HashSet<long> rootChildHandles = await Task.Run(RawRootChildHandles);
        Assert.Contains(ghostHandle, rootChildHandles);

        IScopedSemanticBackend backend = new WindowsUiaBackend();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId },
            CancellationToken.None);

        Assert.Contains(root.Children, window => window.WindowHandle == host.WindowHandle);
        Assert.DoesNotContain(root.Children, window => window.WindowHandle == ghostHandle);
        Assert.NotNull(root.Truncation);
        Assert.Contains("elementError", root.Truncation.Reasons);
        Assert.True(root.Truncation.OmittedNodesAtLeast >= 1);
    }

    [Fact]
    public async Task Snapshot_scoped_to_a_ghost_window_fails_quickly_as_unreadable()
    {
        ActAsDwm();
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Healthy" } });
        long ghostHandle = host.ShowNativeWindow(GhostClass, $"{host.Title} ghost");
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticWindowUnreadableException error = await Assert.ThrowsAsync<SemanticWindowUnreadableException>(() =>
            backend.SnapshotAsync(
                new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = ghostHandle },
                CancellationToken.None));
        clock.Stop();

        Assert.True(clock.Elapsed < TimeBound, $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
    }

    private static HashSet<long> RawRootChildHandles()
    {
        HashSet<long> handles = new();
        foreach (AutomationElement child in AutomationElement.RootElement.FindAll(
                     TreeScope.Children, System.Windows.Automation.Condition.TrueCondition))
        {
            try { handles.Add(child.Current.NativeWindowHandle); }
            catch (ElementNotAvailableException) { }
        }
        return handles;
    }
}
