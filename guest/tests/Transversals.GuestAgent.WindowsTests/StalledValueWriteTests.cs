using System.Diagnostics;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// A provider can apply a value write and still be slow to acknowledge it. Value writes use their own native
// client with a longer WriteTransactionTimeout, so a late ack within that window is a plain success. If the
// write still times out, the backend reads the value back once (under TransactionTimeout): an exact match means
// the write succeeded, anything else stays TIMEOUT.
// The provider lives in the StallHost process (UI Automation calls serialize within one process).
public sealed class StalledValueWriteTests
{
    private static readonly TimeSpan WindowBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SnapshotBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(1);

    // Timing for the read-back tests: the write times out at the transaction timeout, and the read-back queues
    // behind the stalled SetValue on the provider's UI thread, so it confirms only if the remaining stall
    // (AckDelay - timeout, here ~0.4 s) is well under TransactionTimeout; the margin absorbs a cold start.
    private static readonly TimeSpan SharedTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AckDelay = TimeSpan.FromSeconds(2.4);

    // The timeout plus the rest of the stall (~2.5 s), with room for scheduling.
    private static readonly TimeSpan WriteBound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Value_write_that_the_provider_applied_but_acknowledged_late_succeeds_after_the_deadline()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(valueAckDelay: AckDelay);
        WindowsUiaBackend backend = BudgetedBackend.Create(
            WindowBudget, SnapshotBudget, ConnectionTimeout, SharedTimeout);
        SemanticNode element = await FindValueElementAsync(backend, provider);

        Stopwatch clock = Stopwatch.StartNew();
        await backend.InteractAsync(
            element.Id,
            new SemanticAction { Kind = "Value", Value = "abc" },
            CancellationToken.None);
        clock.Stop();

        Assert.True(clock.Elapsed < WriteBound, $"The write took {clock.Elapsed.TotalSeconds:0.0} s.");
        SemanticNode live = await backend.ReadAsync(element.Id, CancellationToken.None);
        Assert.Equal("abc", live.Value);
    }

    // The provider stores something other than what was written, so the read-back does not confirm it.
    [Fact]
    public async Task Value_write_whose_read_back_differs_stays_a_timeout()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(
            valueAckDelay: AckDelay,
            upperCaseValue: true);
        WindowsUiaBackend backend = BudgetedBackend.Create(
            WindowBudget, SnapshotBudget, ConnectionTimeout, SharedTimeout);
        SemanticNode element = await FindValueElementAsync(backend, provider);

        Stopwatch clock = Stopwatch.StartNew();
        SemanticOperationTimeoutException error = await Assert.ThrowsAsync<SemanticOperationTimeoutException>(() =>
            backend.InteractAsync(
                element.Id,
                new SemanticAction { Kind = "Value", Value = "abc" },
                CancellationToken.None));
        clock.Stop();

        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
        Assert.True(clock.Elapsed < WriteBound, $"The write took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    // Reads time out after 1 s but writes are allowed 5 s, so a 3 s ack is just a slow success, with no
    // read-back. This also pins that two native clients in one process keep separate timeouts.
    [Fact]
    public async Task Write_acknowledged_within_the_write_timeout_succeeds_without_a_read_back()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(valueAckDelay: TimeSpan.FromSeconds(3));
        WindowsUiaBackend backend = BudgetedBackend.Create(
            WindowBudget,
            SnapshotBudget,
            ConnectionTimeout,
            transactionTimeout: TimeSpan.FromSeconds(1),
            writeTransactionTimeout: TimeSpan.FromSeconds(5));
        SemanticNode element = await FindValueElementAsync(backend, provider);

        Stopwatch clock = Stopwatch.StartNew();
        await backend.InteractAsync(
            element.Id,
            new SemanticAction { Kind = "Value", Value = "abc" },
            CancellationToken.None);
        clock.Stop();

        Assert.Equal(0, backend.ValueReadBackCount);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4.5), $"The write took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal("abc", (await backend.ReadAsync(element.Id, CancellationToken.None)).Value);
    }

    // Control for the counter above: a write timeout shorter than the ack does take the read-back path, once.
    [Fact]
    public async Task Write_that_times_out_is_confirmed_by_exactly_one_read_back()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(valueAckDelay: TimeSpan.FromSeconds(3));
        WindowsUiaBackend backend = BudgetedBackend.Create(
            WindowBudget,
            SnapshotBudget,
            ConnectionTimeout,
            transactionTimeout: TimeSpan.FromSeconds(4),
            writeTransactionTimeout: TimeSpan.FromSeconds(1));
        SemanticNode element = await FindValueElementAsync(backend, provider);

        await backend.InteractAsync(
            element.Id,
            new SemanticAction { Kind = "Value", Value = "abc" },
            CancellationToken.None);

        Assert.Equal(1, backend.ValueReadBackCount);
    }

    private static async Task<SemanticNode> FindValueElementAsync(
        WindowsUiaBackend backend,
        OutOfProcessStallWindow provider)
    {
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
            CancellationToken.None);
        SemanticNode element = Assert.Single(
            Descendants(root),
            node => node.AutomationId == OutOfProcessStallWindow.ValueElementId);
        Assert.Contains("Value", element.Capabilities);
        return element;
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
