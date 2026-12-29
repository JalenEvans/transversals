using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// The backend redacts at the source: a node UI Automation reports as a password field has no Value and no Text,
// whatever its provider exposes. A WPF PasswordBox exposes no value at all, so these tests use an Edit whose
// provider does expose a Value (as the DevExpress password edit does) and sets IsPassword.
public sealed class PasswordRedactionBackendTests
{
    private const string Secret = "hunter2-secret";
    private const string FieldId = "secret-field";

    [Fact]
    public async Task A_password_provider_that_exposes_its_value_is_reported_without_it()
    {
        using StaWpfWindowHost host = ShowField(isPassword: true);

        SemanticNode root = await SnapshotAsync(host);
        SemanticNode field = Assert.Single(Descendants(root), node => node.AutomationId == FieldId);

        Assert.Equal("Secret field", field.Name);
        Assert.Null(field.Value);
        Assert.Null(field.Text);
        Assert.Contains("Value", field.Capabilities);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(root));
    }

    [Fact]
    public async Task A_live_read_of_a_password_field_is_reported_without_its_content()
    {
        using StaWpfWindowHost host = ShowField(isPassword: true);
        WindowsUiaBackend backend = new();
        SemanticNode root = await backend.SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);
        SemanticNode field = Assert.Single(Descendants(root), node => node.AutomationId == FieldId);

        SemanticNode live = await backend.ReadAsync(field.Id, CancellationToken.None);

        Assert.Equal("Secret field", live.Name);
        Assert.Null(live.Value);
        Assert.Null(live.Text);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(live));
    }

    // Guard: the same provider without IsPassword is read in full, so the tests above are about the flag and
    // the harness really does expose the value.
    [Fact]
    public async Task The_same_provider_without_the_password_flag_exposes_its_value()
    {
        using StaWpfWindowHost host = ShowField(isPassword: false);

        SemanticNode root = await SnapshotAsync(host);
        SemanticNode field = Assert.Single(Descendants(root), node => node.AutomationId == FieldId);

        Assert.Equal(Secret, field.Value);
    }

    // Guard: a real WPF PasswordBox never exposes what was typed into it.
    [Fact]
    public async Task A_real_password_box_never_reports_its_password()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() =>
        {
            PasswordBox box = new() { Password = Secret, Width = 160 };
            AutomationProperties.SetAutomationId(box, "real-password");
            AutomationProperties.SetName(box, "Real password");
            return new UIElement[] { box };
        });

        SemanticNode root = await SnapshotAsync(host);

        Assert.Single(Descendants(root), node => node.AutomationId == "real-password");
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(root));
    }

    private static StaWpfWindowHost ShowField(bool isPassword) =>
        StaWpfWindowHost.Show(() => new UIElement[] { PasswordProviderElements.Create(FieldId, "Secret field", Secret, isPassword) });

    private static Task<SemanticNode> SnapshotAsync(StaWpfWindowHost host) =>
        new WindowsUiaBackend().SnapshotAsync(
            new SemanticScope { ProcessId = Environment.ProcessId, WindowHandle = host.WindowHandle },
            CancellationToken.None);

    private static IEnumerable<SemanticNode> Descendants(SemanticNode node)
    {
        foreach (SemanticNode child in node.Children)
        {
            yield return child;
            foreach (SemanticNode descendant in Descendants(child)) yield return descendant;
        }
    }
}

/// <summary>An Edit whose provider exposes a Value and reports IsPassword as requested. Call on the harness STA thread.</summary>
internal static class PasswordProviderElements
{
    public static UIElement Create(string automationId, string name, string value, bool isPassword)
    {
        FieldElement element = new(value, isPassword) { Width = 160, Height = 24 };
        AutomationProperties.SetAutomationId(element, automationId);
        AutomationProperties.SetName(element, name);
        return element;
    }

    private sealed class FieldElement(string value, bool isPassword) : FrameworkElement
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new FieldPeer(this, value, isPassword);
    }

    private sealed class FieldPeer(FrameworkElement owner, string value, bool isPassword)
        : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        public string Value => value;

        public bool IsReadOnly => false;

        public void SetValue(string newValue)
        {
        }

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;

        protected override string GetClassNameCore() => "SecretField";

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;

        protected override bool IsPasswordCore() => isPassword;
    }
}
