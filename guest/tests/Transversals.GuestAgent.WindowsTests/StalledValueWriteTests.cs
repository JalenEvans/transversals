using System.Diagnostics;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// A provider can apply a value write and still be slow to acknowledge it. When the call deadline passes, the
// backend reads the value back once (under the same CallBudget): an exact match means the write succeeded,
// anything else stays TIMEOUT.
// The provider lives in the StallHost process (UI Automation calls serialize within one process).
public sealed class StalledValueWriteTests
{
    private static readonly TimeSpan WindowBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SnapshotBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(2);

    // Timing: the read-back starts at CallBudget and queues behind the stalled SetValue on the provider's UI
    // thread, so it confirms only if the remaining stall (AckDelay - CallBudget, here ~0.4 s) is well under
    // CallBudget; the margin absorbs a cold start that delays the SetValue dispatch.
    private static readonly TimeSpan AckDelay = TimeSpan.FromSeconds(2.4);

    // The call deadline plus the rest of the stall (~2.5 s), with room for scheduling.
    private static readonly TimeSpan WriteBound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Value_write_that_the_provider_applied_but_acknowledged_late_succeeds_after_the_deadline()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(valueAckDelay: AckDelay);
        WindowsUiaBackend backend = BudgetedBackend.Create(WindowBudget, SnapshotBudget, CallBudget);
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
        WindowsUiaBackend backend = BudgetedBackend.Create(WindowBudget, SnapshotBudget, CallBudget);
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
