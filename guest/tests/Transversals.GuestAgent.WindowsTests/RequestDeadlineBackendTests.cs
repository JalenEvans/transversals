using System.Diagnostics;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// The backend reads the request deadline the handler opened for the current command (SemanticRequestScope), and
// stops with SemanticRequestDeadlineException when that deadline, not its own budget, is why it cannot go on.
// The provider is out of process (UI Automation calls serialize within one process).
public sealed class RequestDeadlineBackendTests
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan TransactionTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WriteTransactionTimeout = TimeSpan.FromSeconds(3);

    // SetValue is only started if the time left covers the worst case of its own native call, 1.3 x the write
    // timeout (3.9 s here: 3 s write timeout), so the request deadline can never cut it off half way. With less
    // than that left the write is refused and reported as not started.
    [Fact]
    public async Task A_value_write_is_not_started_when_less_time_is_left_than_its_worst_case()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start();
        WindowsUiaBackend backend = WriteBackend();
        SemanticNode element = await FindValueElementAsync(backend, provider);
        string? before = (await backend.ReadAsync(element.Id, CancellationToken.None)).Value;

        Stopwatch clock = Stopwatch.StartNew();
        SemanticRequestDeadlineException error = await Assert.ThrowsAsync<SemanticRequestDeadlineException>(async () =>
        {
            using IDisposable scope = Begin(TimeSpan.FromSeconds(3));
            await backend.InteractAsync(
                element.Id,
                new SemanticAction { Kind = "Value", Value = "abc" },
                CancellationToken.None);
        });
        clock.Stop();

        Assert.True(error.NotStarted);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"The refusal took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(before, (await backend.ReadAsync(element.Id, CancellationToken.None)).Value);
    }

    // Guard: with the worst case (3.9 s) comfortably covered, the same write goes ahead.
    [Fact]
    public async Task A_value_write_with_enough_time_left_goes_ahead()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start();
        WindowsUiaBackend backend = WriteBackend();
        SemanticNode element = await FindValueElementAsync(backend, provider);

        using (Begin(TimeSpan.FromSeconds(10)))
        {
            await backend.InteractAsync(
                element.Id,
                new SemanticAction { Kind = "Value", Value = "abc" },
                CancellationToken.None);
        }

        Assert.Equal("abc", (await backend.ReadAsync(element.Id, CancellationToken.None)).Value);
    }

    // The check comes before anything else: every provider call blocks here (the UI thread of the window is
    // spinning), so a write that looked anything up first, even through its write client, would take seconds.
    [Fact]
    public async Task A_value_write_that_has_too_little_time_is_refused_before_any_provider_call()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start();
        WindowsUiaBackend backend = WriteBackend();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
            CancellationToken.None);
        SemanticNode element = Assert.Single(Descendants(root), node => node.AutomationId == OutOfProcessStallWindow.ValueElementId);
        string? before = (await backend.ReadAsync(element.Id, CancellationToken.None)).Value;

        // Make the window's UI thread spin: arm the stall and let a separate backend touch the stalling element.
        provider.Arm();
        Task trigger = Task.Run(async () =>
        {
            WindowsUiaBackend other = BudgetedBackend.Create(
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), ConnectionTimeout, TransactionTimeout);
            try
            {
                await other.SnapshotAsync(
                    new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
                    CancellationToken.None);
            }
            catch (SemanticException)
            {
            }
        });
        await Task.Delay(1000);

        Stopwatch clock = Stopwatch.StartNew();
        SemanticRequestDeadlineException error = await Assert.ThrowsAsync<SemanticRequestDeadlineException>(async () =>
        {
            using IDisposable scope = Begin(TimeSpan.FromSeconds(3));
            await backend.InteractAsync(
                element.Id,
                new SemanticAction { Kind = "Value", Value = "abc" },
                CancellationToken.None);
        });
        clock.Stop();

        Assert.True(error.NotStarted);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"The refusal took {clock.Elapsed.TotalSeconds:0.0} s.");
        provider.Release();
        await trigger;
        Assert.Equal(before, (await backend.ReadAsync(element.Id, CancellationToken.None)).Value);
    }

    // The confirmation after a timed-out write (waiting for the stalled call to end, then one read-back) is
    // bounded by the request too. The write starts with the time it has (SetValue needs 1.3 x 1 s), then the
    // request loses 5 s (the test clock jumps) while SetValue is stalled, so about 2 s are left when the write
    // times out. The wait is capped at that, and a read-back needs 1.3 x the 2 s read timeout (2.6 s) so it never
    // starts: the confirmation stops at the deadline and reports it, instead of waiting out its own timeouts and
    // reading back past the deadline. The provider applied the write and acknowledges it late, so the write did
    // take effect: the failure is "in progress", not "not started".
    [Fact]
    public async Task The_confirmation_of_a_timed_out_value_write_is_cut_off_by_the_request_deadline()
    {
        TimeSpan ackDelay = TimeSpan.FromSeconds(7);
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(valueAckDelay: ackDelay);
        WindowsUiaBackend backend = BudgetedBackend.Create(
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            ConnectionTimeout,
            transactionTimeout: TimeSpan.FromSeconds(2),
            writeTransactionTimeout: TimeSpan.FromSeconds(1));
        SemanticNode element = await FindValueElementAsync(backend, provider);
        SkewClock clock = new();
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            clock.Skew = TimeSpan.FromSeconds(5);
        });

        Stopwatch elapsed = Stopwatch.StartNew();
        SemanticRequestDeadlineException error = await Assert.ThrowsAsync<SemanticRequestDeadlineException>(async () =>
        {
            using IDisposable scope = SemanticRequestScope.Begin(
                new RequestDeadline(clock, clock.UtcNow + TimeSpan.FromSeconds(8)));
            await backend.InteractAsync(
                element.Id,
                new SemanticAction { Kind = "Value", Value = "abc" },
                CancellationToken.None);
        });
        elapsed.Stop();

        Assert.False(error.NotStarted);

        // Write timeout (1 s) plus the ~2 s the request had left, with room for scheduling.
        // Confirming on its own timeouts would take 1 + 2 + 2 = 5 s.
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(4), $"The write took {elapsed.Elapsed.TotalSeconds:0.0} s.");

        // The write did reach the provider: once its stall is over the value is what was written.
        await Task.Delay(ackDelay);
        Assert.Equal("abc", (await backend.ReadAsync(element.Id, CancellationToken.None)).Value);
    }

    // A clock that reads real time plus a skew the test can change: the request "loses" time instantly.
    private sealed class SkewClock : ISemanticClock
    {
        private long _skewTicks;

        public TimeSpan Skew
        {
            get => TimeSpan.FromTicks(Interlocked.Read(ref _skewTicks));
            set => Interlocked.Exchange(ref _skewTicks, value.Ticks);
        }

        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow + Skew;

        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken) =>
            Task.Delay(duration, cancellationToken);
    }

    // A snapshot scoped to one window that the request deadline stopped is the request's timeout, not the
    // "window could not be read" one that a window which is genuinely unreadable gets.
    [Fact]
    public async Task A_scoped_snapshot_with_the_request_deadline_already_passed_is_a_request_timeout()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => [new System.Windows.Controls.Button { Content = "Ok" }]);

        await Assert.ThrowsAsync<SemanticRequestDeadlineException>(async () =>
        {
            using IDisposable scope = Begin(TimeSpan.FromMilliseconds(-100));
            await new WindowsUiaBackend().SnapshotAsync(
                new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
                CancellationToken.None);
        });
    }

    // Guard: with time left the same snapshot reads the window.
    [Fact]
    public async Task A_scoped_snapshot_with_time_left_reads_the_window()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => [new System.Windows.Controls.Button { Content = "Ok" }]);

        SemanticNode root;
        using (Begin(TimeSpan.FromSeconds(60)))
        {
            root = await new WindowsUiaBackend().SnapshotAsync(
                new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
                CancellationToken.None);
        }

        Assert.Equal(host.WindowHandle, Assert.Single(root.Children).WindowHandle);
    }

    // Every provider call takes 0.3 s but none stalls, so only the deadline between calls can stop a live read.
    // The backend's own live-read budget (8 s) is far longer than the 1 s the request has left.
    [Fact]
    public async Task A_live_read_is_cut_off_by_the_request_deadline_when_that_is_the_shorter_limit()
    {
        using OutOfProcessStallWindow provider = OutOfProcessStallWindow.Start(callDelay: TimeSpan.FromMilliseconds(300));
        WindowsUiaBackend backend = new() { ConnectionTimeout = ConnectionTimeout, TransactionTimeout = TransactionTimeout };
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
            CancellationToken.None);
        SemanticNode element = Assert.Single(Descendants(root), node => node.AutomationId == OutOfProcessStallWindow.SlowElementId);
        provider.SlowDown();

        Stopwatch clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<SemanticRequestDeadlineException>(async () =>
        {
            using IDisposable scope = Begin(TimeSpan.FromSeconds(1));
            await backend.ReadAsync(element.Id, CancellationToken.None);
        });
        clock.Stop();

        // The deadline plus one transaction and slack; reading the whole element would take ~5 s.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3.5), $"ReadAsync took {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    private static WindowsUiaBackend WriteBackend() => BudgetedBackend.Create(
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        ConnectionTimeout,
        TransactionTimeout,
        WriteTransactionTimeout);

    private static IDisposable Begin(TimeSpan remaining)
    {
        SystemSemanticClock clock = new();
        return SemanticRequestScope.Begin(new RequestDeadline(clock, clock.UtcNow + remaining));
    }

    private static async Task<SemanticNode> FindValueElementAsync(WindowsUiaBackend backend, OutOfProcessStallWindow provider)
    {
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = provider.ProcessId, WindowHandle = provider.WindowHandle },
            CancellationToken.None);
        return Assert.Single(Descendants(root), node => node.AutomationId == OutOfProcessStallWindow.ValueElementId);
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
