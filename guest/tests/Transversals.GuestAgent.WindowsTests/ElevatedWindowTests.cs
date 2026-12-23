using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Transversals.GuestAgent.Host.Win32;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// A window of a process at a higher integrity level than the agent is skipped without UI Automation touching it
// (no messages sent); if every window that could match the scope is such a window, the snapshot fails with
// ELEVATED_TARGET. The ProcessIntegrity seam stands in for real integrity levels: the hosted windows belong to
// this test process, which the seam reports as elevated. A real elevated app is checked on the VM.
//
// The seam is static; the assembly runs tests one at a time (AssemblyInfo.cs), and each test restores it.
public sealed class ElevatedWindowTests : IDisposable
{
    private const int Medium = 0x2000;
    private const int High = 0x3000;

    private readonly Func<uint, int?> _originalLevelOf = ProcessIntegrity.LevelOf;
    private readonly int _originalOwnLevel = ProcessIntegrity.OwnLevel;

    public void Dispose()
    {
        ProcessIntegrity.LevelOf = _originalLevelOf;
        ProcessIntegrity.OwnLevel = _originalOwnLevel;
    }

    private static void ThisProcessRunsAt(int? level, int own = Medium)
    {
        ProcessIntegrity.OwnLevel = own;
        ProcessIntegrity.LevelOf = processId => processId == (uint)Environment.ProcessId ? level : null;
    }

    [Fact]
    public async Task T32_snapshot_scoped_to_an_elevated_process_fails_as_elevated_target()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Elevated" } });
        ThisProcessRunsAt(High);

        Stopwatch clock = Stopwatch.StartNew();
        SemanticElevatedTargetException error = await Assert.ThrowsAsync<SemanticElevatedTargetException>(() =>
            new WindowsUiaBackend().SnapshotAsync(
                new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
                CancellationToken.None));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.ElevatedTarget, error.Code);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    [Fact]
    public async Task T32_snapshot_scoped_by_process_alone_fails_as_elevated_target()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Elevated" } });
        ThisProcessRunsAt(High);

        await Assert.ThrowsAsync<SemanticElevatedTargetException>(() =>
            new WindowsUiaBackend().SnapshotAsync(
                new SemanticScope { ProcessId = Environment.ProcessId },
                CancellationToken.None));
    }

    // Without a scope nothing has to match: the elevated window is skipped and reported, the rest is read.
    [Fact]
    public async Task T33_unscoped_snapshot_skips_an_elevated_window_and_reports_it()
    {
        using StaWpfWindowHost elevated = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Elevated" } });
        using OutOfProcessStallWindow normal = OutOfProcessStallWindow.Start();
        ThisProcessRunsAt(High);

        SemanticNode root = await new WindowsUiaBackend().SnapshotAsync(new SemanticScope(), CancellationToken.None);

        Assert.Contains(root.Children, window => window.WindowHandle == normal.WindowHandle);
        Assert.DoesNotContain(root.Children, window => window.WindowHandle == elevated.WindowHandle);
        Assert.NotNull(root.Truncation);
        Assert.Contains("elementError", root.Truncation.Reasons);
        Assert.True(root.Truncation.OmittedNodesAtLeast >= 1);
    }

    // Guards: equal, lower, and unknown levels are read as before.
    [Theory]
    [InlineData(Medium)]
    [InlineData(0x1000)]
    [InlineData(null)]
    public async Task T34_a_window_that_is_not_above_the_agent_is_read_normally(int? level)
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Normal" } });
        ThisProcessRunsAt(level);

        SemanticNode root = await new WindowsUiaBackend().SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);

        Assert.Equal(host.WindowHandle, Assert.Single(root.Children).WindowHandle);
        Assert.Null(root.Truncation);
    }

    // The element was read before its process became elevated (or was replaced by an elevated one).
    [Fact]
    public async Task T35_live_read_and_interact_on_an_element_of_an_elevated_window_fail_as_elevated_target()
    {
        int clicks = 0;
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() =>
        {
            Button button = new() { Content = "Go" };
            System.Windows.Automation.AutomationProperties.SetAutomationId(button, "go-button");
            button.Click += (_, _) => Interlocked.Increment(ref clicks);
            return new UIElement[] { button };
        });
        WindowsUiaBackend backend = new();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);
        SemanticNode button = Assert.Single(Descendants(root), node => node.AutomationId == "go-button");
        ThisProcessRunsAt(High);

        SemanticElevatedTargetException read = await Assert.ThrowsAsync<SemanticElevatedTargetException>(() =>
            backend.ReadAsync(button.Id, CancellationToken.None));
        SemanticElevatedTargetException interact = await Assert.ThrowsAsync<SemanticElevatedTargetException>(() =>
            backend.InteractAsync(button.Id, new SemanticAction { Kind = "Invoke" }, CancellationToken.None));

        Assert.Equal(SemanticErrorCodes.ElevatedTarget, read.Code);
        Assert.Equal(SemanticErrorCodes.ElevatedTarget, interact.Code);
        await Task.Delay(300);
        Assert.Equal(0, Volatile.Read(ref clicks));
    }

    // window_input: the messenger reports whether a handle's process is above the agent, from the same seam.
    [Fact]
    public void T36_the_window_messenger_reports_a_window_of_an_elevated_process_as_an_elevated_target()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Target" } });
        WindowsWindowMessenger messenger = new();

        ThisProcessRunsAt(High);
        Assert.True(messenger.IsElevatedTarget(host.WindowHandle));

        ThisProcessRunsAt(Medium);
        Assert.False(messenger.IsElevatedTarget(host.WindowHandle));

        ThisProcessRunsAt(null);
        Assert.False(messenger.IsElevatedTarget(host.WindowHandle));
        Assert.False(messenger.IsElevatedTarget(0));
    }

    private static IEnumerable<SemanticNode> Descendants(SemanticNode node)
    {
        foreach (SemanticNode child in node.Children)
        {
            yield return child;
            foreach (SemanticNode descendant in Descendants(child)) yield return descendant;
        }
    }
}
