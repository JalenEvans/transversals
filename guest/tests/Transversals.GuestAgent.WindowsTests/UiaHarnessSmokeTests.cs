using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

public sealed class UiaHarnessSmokeTests
{
    [Fact]
    public async Task Snapshot_scoped_to_the_hosted_window_finds_a_named_button_through_real_ui_automation()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() =>
        {
            Button button = new() { Content = "Harness Button" };
            AutomationProperties.SetAutomationId(button, "harness-button");
            return new UIElement[] { button };
        });
        IScopedSemanticBackend backend = new WindowsUiaBackend();

        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);

        SemanticNode window = Assert.Single(root.Children);
        Assert.Equal(host.WindowHandle, window.WindowHandle);
        Assert.Equal(host.Title, window.Name);
        SemanticNode button = Assert.Single(Descendants(window), node => node.AutomationId == "harness-button");
        Assert.Equal("Button", button.Role);
        Assert.Equal("Harness Button", button.Name);
        Assert.Contains("Invoke", button.Capabilities);
        Assert.Null(root.Truncation);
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
