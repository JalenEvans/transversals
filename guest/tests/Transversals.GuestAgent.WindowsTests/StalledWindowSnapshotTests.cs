using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// A provider that stalls inside UI Automation's call (while the window itself still answers the ping) would
// otherwise hold the whole snapshot for 10-30 s per call. Each window is built under its own budget and the
// snapshot under a total one; a window that overruns is abandoned and reported.
//
// The stalling windows live in a helper process (OutOfProcessStallWindow): UI Automation calls from other
// client threads in the same process block while one is stuck in an in-process provider call, which would
// stall the healthy window too. Production snapshots are always out of process.
public sealed class StalledWindowSnapshotTests
{
    private static readonly TimeSpan WindowBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SnapshotBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan TransactionTimeout = TimeSpan.FromSeconds(1);

    // Generous over the 1 s budgets (UIA cold start, scheduling) yet far under the 10-30 s stall.
    private static readonly TimeSpan SnapshotBound = TimeSpan.FromSeconds(2.5);

    // (a) The scope cannot name both processes, so the snapshot is unscoped and judged by handle.
    [Fact]
    public async Task Snapshot_abandons_a_window_that_stalls_mid_build_and_keeps_the_healthy_one()
    {
        using StaWpfWindowHost healthy = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Healthy" } });
        using OutOfProcessStallWindow stalling = OutOfProcessStallWindow.Start(armed: true);
        WindowsUiaBackend backend = BudgetedBackend.Create(WindowBudget, SnapshotBudget, ConnectionTimeout, TransactionTimeout);

        Stopwatch clock = Stopwatch.StartNew();
        SemanticNode root = await backend.SnapshotAsync(new SemanticScope(), CancellationToken.None);
        clock.Stop();

        Assert.True(clock.Elapsed < SnapshotBound, $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Contains(root.Children, window => window.WindowHandle == healthy.WindowHandle);
        Assert.DoesNotContain(root.Children, window => window.WindowHandle == stalling.WindowHandle);
        Assert.NotNull(root.Truncation);
        Assert.Contains("elementError", root.Truncation.Reasons);
        Assert.True(root.Truncation.OmittedNodesAtLeast >= 1);
    }

    // (b)
    [Fact]
    public async Task Snapshot_scoped_to_a_window_that_stalls_mid_build_fails_as_unreadable()
    {
        using OutOfProcessStallWindow stalling = OutOfProcessStallWindow.Start(armed: true);
        WindowsUiaBackend backend = BudgetedBackend.Create(WindowBudget, SnapshotBudget, ConnectionTimeout, TransactionTimeout);

        Stopwatch clock = Stopwatch.StartNew();
        SemanticWindowUnreadableException error = await Assert.ThrowsAsync<SemanticWindowUnreadableException>(() =>
            backend.SnapshotAsync(
                new SemanticScope { ProcessId = stalling.ProcessId, WindowHandle = stalling.WindowHandle },
                CancellationToken.None));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
        Assert.True(clock.Elapsed < SnapshotBound, $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    // (c) The total budget bounds the snapshot however many windows stall. Every candidate window was
    // unreadable, so the process-scoped snapshot is TIMEOUT rather than an empty tree. The helper's two
    // windows run on separate threads, so each passes the ping and stalls in its own build.
    [Fact]
    public async Task Snapshot_stays_within_the_total_budget_when_several_windows_stall()
    {
        using OutOfProcessStallWindow stalling = OutOfProcessStallWindow.Start(windowCount: 2, armed: true);
        WindowsUiaBackend backend = BudgetedBackend.Create(
            WindowBudget,
            snapshotBudget: TimeSpan.FromSeconds(1.5),
            ConnectionTimeout,
            TransactionTimeout);

        Stopwatch clock = Stopwatch.StartNew();
        SemanticWindowUnreadableException error = await Assert.ThrowsAsync<SemanticWindowUnreadableException>(() =>
            backend.SnapshotAsync(new SemanticScope { ProcessId = stalling.ProcessId }, CancellationToken.None));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3.5), $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    // (d) Guard: a window built on a worker thread still yields elements that can be acted on afterwards.
    [Fact]
    public async Task Element_of_a_normally_built_window_can_be_invoked_after_the_snapshot()
    {
        int clicks = 0;
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() =>
        {
            Button button = new() { Content = "Go" };
            AutomationProperties.SetAutomationId(button, "go-button");
            button.Click += (_, _) => Interlocked.Increment(ref clicks);
            return new UIElement[] { button };
        });
        WindowsUiaBackend backend = new();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);
        SemanticNode button = Assert.Single(Descendants(root), node => node.AutomationId == "go-button");

        await backend.InteractAsync(button.Id, new SemanticAction { Kind = "Invoke" }, CancellationToken.None);

        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (Volatile.Read(ref clicks) == 0 && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.Equal(1, Volatile.Read(ref clicks));
    }

    // (e) A live read on an element that starts stalling after the snapshot is bounded by the call budget.
    [Fact]
    public async Task Live_read_of_an_element_that_stalls_after_the_snapshot_fails_as_timeout()
    {
        using OutOfProcessStallWindow stalling = OutOfProcessStallWindow.Start();
        WindowsUiaBackend backend = BudgetedBackend.Create(WindowBudget, SnapshotBudget, ConnectionTimeout, TransactionTimeout);
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = stalling.ProcessId, WindowHandle = stalling.WindowHandle },
            CancellationToken.None);
        SemanticNode element = Assert.Single(
            Descendants(root),
            node => node.AutomationId == OutOfProcessStallWindow.ElementId);
        stalling.Arm();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticOperationTimeoutException error = await Assert.ThrowsAsync<SemanticOperationTimeoutException>(() =>
            backend.ReadAsync(element.Id, CancellationToken.None));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
        Assert.True(clock.Elapsed < SnapshotBound, $"ReadAsync took {clock.Elapsed.TotalSeconds:0.0} s.");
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
