using System.Diagnostics;
using System.Runtime.InteropServices;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// UI Automation's transaction timeout is process-wide (the last one set wins), so a longer limit for value writes
// must be in force only while SetValue runs. These pin what a caller sees, not how the backend arranges it.
//
// Both StallHost fixtures apply the value first and then busy-spin on the window's UI thread, which stops pumping
// messages: the WPF value element inside its provider's SetValue, the native EDIT inside its change handler (the
// shape of an application with a busy TextChanged handler, behind the system's HWND-based provider).
public sealed class ValueWriteTimeoutTests
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(6);

    // A 1 s read timeout overruns to at most 1.3 s; at the 6 s write timeout the same read takes about 7 s.
    private static readonly TimeSpan ReadBound = TimeSpan.FromSeconds(3.5);

    // Production timeouts at full length, so these two are deliberately slow. 24 s is what a lone command gets
    // of the host's 30 s; answering later than that ends in the host killing the agent.
    [Theory]
    [InlineData(30)]
    [InlineData(40)]
    public async Task T76_a_value_write_to_a_stalled_application_ends_within_the_request(int stallSeconds)
    {
        using OutOfProcessStallWindow provider =
            OutOfProcessStallWindow.Start(editStall: TimeSpan.FromSeconds(stallSeconds));
        using WindowsUiaBackend backend = new();
        SemanticNode root = await SnapshotAsync(backend, provider);
        SemanticNode edit = Assert.Single(Descendants(root), node => node.ClassName == "Edit");
        SystemSemanticClock clock = new();
        Task<bool> flaggedHung = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            return IsHungAppWindow(new IntPtr(provider.WindowHandle));
        });

        Stopwatch elapsed = Stopwatch.StartNew();
        Exception? error;
        using (SemanticRequestScope.Begin(new RequestDeadline(clock, clock.UtcNow + TimeSpan.FromSeconds(24))))
        {
            error = await Record.ExceptionAsync(() => WriteAsync(backend, edit));
        }

        elapsed.Stop();
        bool stalled = await flaggedHung;

        string outcome =
            $"The write ended after {elapsed.Elapsed.TotalSeconds:0.0} s; outcome: " +
            (error is null ? "success" : $"{error.GetType().FullName}: {error.Message}") +
            $"; window flagged hung at 10 s: {stalled}.";
        Assert.True(stalled, "Premise: the write never stalled the window. " + outcome);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(25.5), outcome);
        Assert.True(error is SemanticException { Code: SemanticErrorCodes.Timeout }, outcome);
    }

    [Fact]
    public async Task T77_after_a_successful_value_write_a_stalled_read_is_cut_off_by_the_read_timeout()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start();
        using WindowsUiaBackend backend = TestBackend();
        SemanticNode root = await SnapshotAsync(backend, provider);
        await WriteAsync(backend, Element(root, OutOfProcessStallWindow.ValueElementId));

        await AssertStalledReadUsesTheReadTimeoutAsync(backend, provider, Element(root, OutOfProcessStallWindow.ElementId));
    }

    // SetValue throws here (it times out), so the read timeout has to be restored on that path too.
    [Fact]
    public async Task T78_after_a_timed_out_value_write_a_stalled_read_is_cut_off_by_the_read_timeout()
    {
        TimeSpan stall = TimeSpan.FromSeconds(10);
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(valueAckDelay: stall);
        using WindowsUiaBackend backend = TestBackend();
        SemanticNode root = await SnapshotAsync(backend, provider);

        Stopwatch writing = Stopwatch.StartNew();
        Exception? error = await Record.ExceptionAsync(
            () => WriteAsync(backend, Element(root, OutOfProcessStallWindow.ValueElementId)));
        // Whether the confirmation succeeded is not the point; that the write itself timed out is.
        Assert.True(error is null or SemanticException { Code: SemanticErrorCodes.Timeout }, $"Unexpected: {error}");
        Assert.Equal(1, backend.ValueReadBackCount);

        // Let the provider finish SetValue, so the next stall is the only one.
        TimeSpan left = stall - writing.Elapsed;
        await Task.Delay((left > TimeSpan.Zero ? left : TimeSpan.Zero) + TimeSpan.FromSeconds(1));

        await AssertStalledReadUsesTheReadTimeoutAsync(backend, provider, Element(root, OutOfProcessStallWindow.ElementId));
    }

    // Guard for the contract "after a write timeout, wait for the window (up to one read timeout), then read back".
    // A 6 s write timeout fires at 6.96-8.58 s (1.16 x, and up to 1.43 x has been seen), after Windows has flagged
    // the window hung (5 s). The stall starts when the provider gets SetValue, a few ms after the call, and lasts
    // 9.7 s: at least 1.1 s past the latest write timeout, and at least 1.2 s short of the earliest end of the
    // 4 s wait (6.96 + 4 = 10.96 s). It does not prove that the wait waits: a read-back queued behind the stall
    // (4.6 s or more) would outlast it too.
    [Fact]
    public async Task T79_a_write_whose_stall_ends_within_the_wait_after_the_write_timeout_is_confirmed_as_success()
    {
        using OutOfProcessStallWindow provider =
            OutOfProcessStallWindow.Start(valueAckDelay: TimeSpan.FromSeconds(9.7));
        using WindowsUiaBackend backend = BudgetedBackend.Create(
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ConnectionTimeout, TimeSpan.FromSeconds(4), WriteTimeout);
        SemanticNode root = await SnapshotAsync(backend, provider);
        SemanticNode value = Element(root, OutOfProcessStallWindow.ValueElementId);
        SystemSemanticClock clock = new();
        Task<bool> flaggedHung = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(6.5));
            return IsHungAppWindow(new IntPtr(provider.WindowHandle));
        });

        using (SemanticRequestScope.Begin(new RequestDeadline(clock, clock.UtcNow + TimeSpan.FromSeconds(30))))
        {
            await WriteAsync(backend, value);
        }

        Assert.True(await flaggedHung, "Premise: the window should have been flagged hung before the write timed out.");
        Assert.Equal(1, backend.ValueReadBackCount);
        Assert.Equal("abc", (await backend.ReadAsync(value.Id, CancellationToken.None)).Value);
    }

    private static WindowsUiaBackend TestBackend() => BudgetedBackend.Create(
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        ConnectionTimeout,
        ReadTimeout,
        WriteTimeout);

    private static async Task AssertStalledReadUsesTheReadTimeoutAsync(
        WindowsUiaBackend backend,
        OutOfProcessStallWindow provider,
        SemanticNode stalling)
    {
        provider.Arm();

        Stopwatch clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<SemanticOperationTimeoutException>(() =>
            backend.ReadAsync(stalling.Id, CancellationToken.None));
        clock.Stop();

        Assert.True(clock.Elapsed < ReadBound, $"The stalled read took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    private static Task WriteAsync(WindowsUiaBackend backend, SemanticNode element) =>
        backend.InteractAsync(
            element.Id,
            new SemanticAction { Kind = "Value", Value = "abc" },
            CancellationToken.None);

    private static Task<SemanticNode> SnapshotAsync(WindowsUiaBackend backend, OutOfProcessStallWindow provider) =>
        backend.SnapshotAsync(
            new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
            CancellationToken.None);

    private static SemanticNode Element(SemanticNode root, string automationId) =>
        Assert.Single(Descendants(root), node => node.AutomationId == automationId);

    private static IEnumerable<SemanticNode> Descendants(SemanticNode node)
    {
        foreach (SemanticNode child in node.Children)
        {
            yield return child;
            foreach (SemanticNode descendant in Descendants(child)) yield return descendant;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr window);
}
