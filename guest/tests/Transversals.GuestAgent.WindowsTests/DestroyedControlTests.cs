using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// An HWND-backed control (as in WinForms/VCL) that the app destroys after the snapshot, while its top-level
// window stays open, is gone: live reads and actions report ELEMENT_UNAVAILABLE, never BACKEND_FAILURE.
public sealed class DestroyedControlTests
{
    [Theory]
    [InlineData("Invoke")]
    [InlineData("Focus")]
    public async Task InteractAsync_on_a_destroyed_child_control_is_unavailable(string kind)
    {
        (StaWpfWindowHost host, WindowsUiaBackend backend, SemanticNode button) = await StartAsync();
        using StaWpfWindowHost hosted = host;

        SemanticElementUnavailableException error = await Assert.ThrowsAsync<SemanticElementUnavailableException>(() =>
            backend.InteractAsync(button.Id, new SemanticAction { Kind = kind }, CancellationToken.None));

        Assert.Equal(SemanticErrorCodes.ElementUnavailable, error.Code);
    }

    // Guard: a live read of a destroyed control is unavailable.
    [Fact]
    public async Task ReadAsync_on_a_destroyed_child_control_is_unavailable()
    {
        (StaWpfWindowHost host, WindowsUiaBackend backend, SemanticNode button) = await StartAsync();
        using StaWpfWindowHost hosted = host;

        await Assert.ThrowsAsync<SemanticElementUnavailableException>(() =>
            backend.ReadAsync(button.Id, CancellationToken.None));
    }

    // Snapshots a native top-level window holding a BUTTON child, then destroys the child.
    private static async Task<(StaWpfWindowHost Host, WindowsUiaBackend Backend, SemanticNode Button)> StartAsync()
    {
        StaWpfWindowHost host = StaWpfWindowHost.Show(() => []);
        try
        {
            string title = $"{host.Title} native parent";
            long parent = host.ShowNativeWindow("TransversalsNativeParent", title);
            string text = $"Destroy me {Guid.NewGuid():N}";
            long child = host.ShowNativeButton(parent, text);
            WindowsUiaBackend backend = new();
            SemanticNode root = await backend.SnapshotAsync(
                new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = parent },
                CancellationToken.None);
            SemanticNode button = Assert.Single(Descendants(root), node => node.Name == text);
            Assert.Contains("Invoke", button.Capabilities);

            host.DestroyNativeWindow(child);
            return (host, backend, button);
        }
        catch
        {
            host.Dispose();
            throw;
        }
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
