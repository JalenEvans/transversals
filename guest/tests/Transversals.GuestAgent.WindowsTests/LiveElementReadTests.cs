using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Transversals.GuestAgent.Host.Win32;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// IRefreshableBackend.ReadAsync(id) re-reads one element through UI Automation as it is now. UIA keeps
// answering for a control removed from its parent (properties read, Invoke still fires), so a cached element
// that is no longer among its parent's children is reported as unavailable by ReadAsync and InteractAsync.
public sealed class LiveElementReadTests
{
    [Fact]
    public async Task ReadAsync_returns_the_current_name_and_leaves_the_id_usable()
    {
        (StaWpfWindowHost host, Button button, WindowsUiaBackend backend, SemanticNode snapshotNode, Counter clicks) =
            await StartAsync("Before");
        using StaWpfWindowHost hosted = host;
        Assert.Equal("Before", snapshotNode.Name);

        host.Invoke(() => button.Content = "After");
        SemanticNode live = await ReadAsync(backend, snapshotNode.Id);

        Assert.Equal("After", live.Name);
        Assert.Equal(snapshotNode.Id, live.Id);
        await backend.InteractAsync(snapshotNode.Id, new SemanticAction { Kind = "Invoke" }, CancellationToken.None);
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (clicks.Value == 0 && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.Equal(1, clicks.Value);
    }

    [Fact]
    public async Task ReadAsync_reports_an_element_removed_since_the_snapshot_as_unavailable()
    {
        (StaWpfWindowHost host, Button button, WindowsUiaBackend backend, SemanticNode snapshotNode, _) =
            await StartAsync("Doomed");
        using StaWpfWindowHost hosted = host;

        host.Invoke(() => ((Panel)button.Parent).Children.Remove(button));

        await Assert.ThrowsAsync<SemanticElementUnavailableException>(() => ReadAsync(backend, snapshotNode.Id));
    }

    [Fact]
    public async Task InteractAsync_on_an_element_removed_since_the_snapshot_is_unavailable_and_does_not_fire()
    {
        (StaWpfWindowHost host, Button button, WindowsUiaBackend backend, SemanticNode snapshotNode, Counter clicks) =
            await StartAsync("Doomed");
        using StaWpfWindowHost hosted = host;

        host.Invoke(() => ((Panel)button.Parent).Children.Remove(button));

        await Assert.ThrowsAsync<SemanticElementUnavailableException>(() =>
            backend.InteractAsync(snapshotNode.Id, new SemanticAction { Kind = "Invoke" }, CancellationToken.None));
        await Task.Delay(300);
        Assert.Equal(0, clicks.Value);
    }

    // Guard (fail open): the top-level window's parent is the desktop, which is not checked for membership.
    [Fact]
    public async Task ReadAsync_on_the_top_level_window_node_still_succeeds()
    {
        (StaWpfWindowHost host, _, WindowsUiaBackend backend, _, _, SemanticNode root) = await StartWithRootAsync("Any");
        using StaWpfWindowHost hosted = host;
        SemanticNode window = Assert.Single(root.Children);

        SemanticNode live = await ReadAsync(backend, window.Id);

        Assert.Equal(host.Title, live.Name);
    }

    // Guard: a closed window already makes UIA throw; that stays ELEMENT_UNAVAILABLE.
    [Fact]
    public async Task ReadAsync_on_an_element_of_a_closed_window_is_unavailable()
    {
        (StaWpfWindowHost host, _, WindowsUiaBackend backend, SemanticNode snapshotNode, _) = await StartAsync("Closing");
        using StaWpfWindowHost hosted = host;

        host.CloseWindow();

        await Assert.ThrowsAsync<SemanticElementUnavailableException>(() => ReadAsync(backend, snapshotNode.Id));
    }

    // A window that hung after the snapshot would stall every UIA call on its elements; a live read or
    // interact fails fast with TIMEOUT instead.
    [Fact]
    public async Task ReadAsync_on_an_element_of_a_window_that_hung_after_the_snapshot_fails_fast_as_timeout()
    {
        (StaWpfWindowHost host, _, WindowsUiaBackend backend, SemanticNode snapshotNode, _) = await StartAsync("Hanging");
        using StaWpfWindowHost hosted = host;
        await HangUntilFlaggedAsync(host);

        Stopwatch clock = Stopwatch.StartNew();
        SemanticOperationTimeoutException error =
            await Assert.ThrowsAsync<SemanticOperationTimeoutException>(() => ReadAsync(backend, snapshotNode.Id));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
        Assert.True(clock.Elapsed < FailFastBound, $"ReadAsync took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    [Fact]
    public async Task InteractAsync_on_an_element_of_a_window_that_hung_after_the_snapshot_fails_fast_as_timeout()
    {
        (StaWpfWindowHost host, _, WindowsUiaBackend backend, SemanticNode snapshotNode, _) = await StartAsync("Hanging");
        using StaWpfWindowHost hosted = host;
        await HangUntilFlaggedAsync(host);

        Stopwatch clock = Stopwatch.StartNew();
        SemanticOperationTimeoutException error = await Assert.ThrowsAsync<SemanticOperationTimeoutException>(() =>
            backend.InteractAsync(snapshotNode.Id, new SemanticAction { Kind = "Invoke" }, CancellationToken.None));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
        Assert.True(clock.Elapsed < FailFastBound, $"InteractAsync took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    private static readonly TimeSpan FailFastBound = TimeSpan.FromSeconds(2);

    // Hang() returns once the window stops answering messages; Windows only flags it as hung after about 5 s
    // without pumping, which is what IsHungAppWindow reports.
    private static async Task HangUntilFlaggedAsync(StaWpfWindowHost host)
    {
        host.Hang();
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!NativeMethods.IsHungAppWindow(new IntPtr(host.WindowHandle)))
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Windows never flagged the hung harness window as not responding.");
            await Task.Delay(100);
        }
    }

    private sealed class Counter
    {
        private int _value;
        public int Value => Volatile.Read(ref _value);
        public void Increment() => Interlocked.Increment(ref _value);
    }

    private static async Task<(StaWpfWindowHost Host, Button Button, WindowsUiaBackend Backend, SemanticNode Node, Counter Clicks)>
        StartAsync(string content)
    {
        (StaWpfWindowHost host, Button button, WindowsUiaBackend backend, SemanticNode node, Counter clicks, _) =
            await StartWithRootAsync(content);
        return (host, button, backend, node, clicks);
    }

    private static async Task<(StaWpfWindowHost Host, Button Button, WindowsUiaBackend Backend, SemanticNode Node, Counter Clicks, SemanticNode Root)>
        StartWithRootAsync(string content)
    {
        Counter clicks = new();
        Button? button = null;
        StaWpfWindowHost host = StaWpfWindowHost.Show(() =>
        {
            button = new Button { Content = content };
            AutomationProperties.SetAutomationId(button, "live-button");
            button.Click += (_, _) => clicks.Increment();
            return new UIElement[] { button };
        });
        WindowsUiaBackend backend = new();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);
        SemanticNode node = Assert.Single(Descendants(root), candidate => candidate.AutomationId == "live-button");
        return (host, button!, backend, node, clicks, root);
    }

    // Reflection keeps this project building on its own; the call is IRefreshableBackend.ReadAsync on the
    // UI Automation backend.
    private static async Task<SemanticNode> ReadAsync(WindowsUiaBackend backend, string id)
    {
        MethodInfo method = typeof(WindowsUiaBackend).GetMethod("ReadAsync", [typeof(string), typeof(CancellationToken)])
            ?? throw new Xunit.Sdk.XunitException(
                "Missing contract: WindowsUiaBackend.ReadAsync(string backendId, CancellationToken).");
        Task<SemanticNode> task;
        try
        {
            task = (Task<SemanticNode>)method.Invoke(backend, [id, CancellationToken.None])!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }

        return await task;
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
