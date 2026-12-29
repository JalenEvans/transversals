using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// UI Automation does not throw on a hung top-level window; every call stalls for 10-30 s. A snapshot must
// detect the hung window up front, skip it, and stay responsive.
public sealed class HungWindowSnapshotTests
{
    private static readonly TimeSpan TimeBound = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task Snapshot_skips_a_hung_window_quickly_and_reports_it_as_truncation()
    {
        using StaWpfWindowHost healthy = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Healthy" } });
        using StaWpfWindowHost hung = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Hung" } });
        hung.Hang();
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId },
            CancellationToken.None);
        clock.Stop();

        Assert.True(clock.Elapsed < TimeBound, $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Contains(root.Children, window => window.WindowHandle == healthy.WindowHandle);
        Assert.DoesNotContain(root.Children, window => window.WindowHandle == hung.WindowHandle);
        Assert.NotNull(root.Truncation);
        Assert.Contains("elementError", root.Truncation.Reasons);
        Assert.True(root.Truncation.OmittedNodesAtLeast >= 1);
    }

    // The only window that could match is hung: that is a TIMEOUT (retry later), not a NOT_FOUND.
    [Fact]
    public async Task Snapshot_scoped_to_a_hung_window_handle_fails_quickly_as_timeout()
    {
        using StaWpfWindowHost hung = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Hung" } });
        hung.Hang();

        await AssertUnreadableAsync(new SemanticScope
        {
            ProcessId = Environment.ProcessId,
            WindowHandle = hung.WindowHandle,
        });
    }

    [Fact]
    public async Task Snapshot_scoped_to_a_hung_windows_title_fails_quickly_as_timeout()
    {
        using StaWpfWindowHost hung = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Hung" } });
        hung.Hang();

        await AssertUnreadableAsync(new SemanticScope
        {
            ProcessId = Environment.ProcessId,
            WindowName = hung.Title,
        });
    }

    private static async Task AssertUnreadableAsync(SemanticScope scope)
    {
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticWindowUnreadableException error = await Assert.ThrowsAsync<SemanticWindowUnreadableException>(() =>
            backend.SnapshotAsync(scope, CancellationToken.None));
        clock.Stop();

        Assert.True(clock.Elapsed < TimeBound, $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(SemanticErrorCodes.Timeout, error.Code);
    }

    // A skipped window leaves no trace when it could not have matched the scope.
    [Fact]
    public async Task Snapshot_scoped_to_a_healthy_windows_title_ignores_a_hung_window_without_truncation()
    {
        using StaWpfWindowHost healthy = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Healthy" } });
        using StaWpfWindowHost hung = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Hung" } });
        hung.Hang();
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowName = healthy.Title },
            CancellationToken.None);
        clock.Stop();

        Assert.True(clock.Elapsed < TimeBound, $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
        SemanticNode window = Assert.Single(root.Children);
        Assert.Equal(healthy.WindowHandle, window.WindowHandle);
        Assert.True(root.Truncation is null || !root.Truncation.Reasons.Contains("elementError"));
        Assert.True(root.Truncation is null || root.Truncation.OmittedNodesAtLeast == 0);
    }

    // A hung window could not have matched a title it does not have, so the plain NOT_FOUND applies.
    [Fact]
    public async Task Snapshot_scoped_to_a_name_no_hung_window_could_match_reports_plain_not_found()
    {
        using StaWpfWindowHost hung = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Hung" } });
        hung.Hang();
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticNotFoundException error = await Assert.ThrowsAsync<SemanticNotFoundException>(() =>
            backend.SnapshotAsync(
                new SemanticScope { ProcessId = Environment.ProcessId, WindowName = $"no such window {Guid.NewGuid():N}" },
                CancellationToken.None));
        clock.Stop();

        Assert.True(clock.Elapsed < TimeBound, $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(SemanticErrorCodes.NotFound, error.Code);
        Assert.Equal("No window matched the requested scope.", error.Message);
    }
}
