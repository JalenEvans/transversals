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

    [Fact]
    public async Task Snapshot_scoped_to_a_hung_window_fails_quickly_as_not_found()
    {
        using StaWpfWindowHost hung = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Hung" } });
        hung.Hang();
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticNotFoundException error = await Assert.ThrowsAsync<SemanticNotFoundException>(() =>
            backend.SnapshotAsync(
                new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = hung.WindowHandle },
                CancellationToken.None));
        clock.Stop();

        Assert.True(clock.Elapsed < TimeBound, $"Snapshot took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(SemanticErrorCodes.NotFound, error.Code);
        Assert.Equal("No readable window matched the requested scope; some windows could not be read.", error.Message);
    }

    // Regression guard: a window owned by another visible window is not a top-level window of its own.
    [Fact]
    public async Task Snapshot_does_not_report_an_owned_window_as_a_top_level_window()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new Button { Content = "Owner" } });
        long ownedHandle = host.ShowOwnedWindow($"{host.Title} owned");
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId },
            CancellationToken.None);

        Assert.Contains(root.Children, window => window.WindowHandle == host.WindowHandle);
        Assert.DoesNotContain(root.Children, window => window.WindowHandle == ownedHandle);
    }
}
