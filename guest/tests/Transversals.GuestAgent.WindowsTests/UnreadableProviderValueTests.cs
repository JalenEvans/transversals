using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

public sealed class UnreadableProviderValueTests
{
    // Mirrors the DevExpress password edit: Value pattern exposed, but the read throws InvalidOperationException.
    [Fact]
    public async Task Snapshot_keeps_an_element_whose_value_cannot_be_read_with_its_value_omitted()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() =>
            [FaultyProviderElements.UnreadableValue("unreadable-value", "Password")]);
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);

        SemanticNode window = Assert.Single(root.Children);
        SemanticNode edit = Assert.Single(Descendants(window), node => node.AutomationId == "unreadable-value");
        Assert.Equal("Edit", edit.Role);
        Assert.Equal("Password", edit.Name);
        Assert.Contains("Value", edit.Capabilities);
        Assert.Null(edit.Value);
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
