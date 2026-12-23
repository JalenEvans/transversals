using System.Diagnostics;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// A provider that answers every call slowly but never past the transaction timeout never trips the native
// timeouts, so the only bound is the backend's own deadline checks between calls: LiveCallBudget for one live
// read or action, WindowBudget for one window's build. (A live read costs about 17 provider calls per element.)
// The provider lives in the StallHost helper (UI Automation calls serialize within one process).
public sealed class SlowProviderTests
{
    private static readonly TimeSpan CallDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan TransactionTimeout = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task Live_read_of_an_element_whose_every_call_is_slow_is_cut_off_by_the_live_call_budget()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(callDelay: CallDelay);
        WindowsUiaBackend backend = new()
        {
            ConnectionTimeout = TimeSpan.FromSeconds(0.5),
            TransactionTimeout = TransactionTimeout,
            LiveCallBudget = TimeSpan.FromSeconds(1.2),
        };
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
            CancellationToken.None);
        SemanticNode element = Assert.Single(Descendants(root), node => node.AutomationId == OutOfProcessStallWindow.SlowElementId);
        provider.SlowDown();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticOperationTimeoutException error = await Assert.ThrowsAsync<SemanticOperationTimeoutException>(() =>
            backend.ReadAsync(element.Id, CancellationToken.None));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
        // The budget plus one transaction and slack; reading the whole element would take ~5 s.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3.5), $"ReadAsync took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    [Fact]
    public async Task Snapshot_of_a_window_whose_every_call_is_slow_gives_up_on_it_at_the_window_budget()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(callDelay: CallDelay);
        WindowsUiaBackend backend = new()
        {
            WindowBudget = TimeSpan.FromSeconds(1),
            SnapshotBudget = TimeSpan.FromSeconds(3),
            ConnectionTimeout = TimeSpan.FromSeconds(0.5),
            TransactionTimeout = TransactionTimeout,
        };
        provider.SlowDown();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticWindowUnreadableException error = await Assert.ThrowsAsync<SemanticWindowUnreadableException>(() =>
            backend.SnapshotAsync(
                new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
                CancellationToken.None));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
        // The window budget plus one transaction and slack; reading the whole tree would take ~15 s.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3.5), $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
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
