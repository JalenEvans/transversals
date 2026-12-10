using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

public sealed class VanishingElementSnapshotTests
{
    // One element that fails while it is being read (here: it vanishes) must not fail the whole snapshot:
    // it is skipped and reported, and its siblings stay usable.
    [Fact]
    public async Task Snapshot_skips_an_element_that_vanishes_while_read_and_reports_it_as_truncation()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() =>
        {
            Button button = new() { Content = "Harness Button" };
            AutomationProperties.SetAutomationId(button, "harness-button");
            return new UIElement[] { button, FaultyProviderElements.VanishingName("vanishing-name") };
        });
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);

        SemanticNode window = Assert.Single(root.Children);
        SemanticNode button = Assert.Single(Descendants(window), node => node.AutomationId == "harness-button");
        Assert.Equal("Harness Button", button.Name);
        Assert.NotNull(root.Truncation);
        Assert.Contains("elementError", root.Truncation.Reasons);
        Assert.True(root.Truncation.OmittedNodesAtLeast >= 1);

        SemanticNode found = new SemanticResolver().Resolve(
            root,
            new SemanticLocator { Role = "Button", Name = "Harness Button" });
        Assert.Equal(button.Id, found.Id);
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
