using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

/// <summary>Factories for WPF elements whose UI Automation providers misbehave. Call on the harness STA thread.</summary>
internal static class FaultyProviderElements
{
    /// <summary>
    /// An Edit that exposes the Value pattern but throws <see cref="InvalidOperationException"/> when
    /// the value is read, like the DevExpress password edit that failed whole snapshots.
    /// </summary>
    public static UIElement UnreadableValue(string automationId, string name) =>
        Named(new UnreadableValueElement(), automationId, name);

    /// <summary>
    /// An element that reports itself gone when its name is read: the client sees
    /// <see cref="ElementNotAvailableException"/>. (WPF swallows <see cref="InvalidOperationException"/>
    /// thrown from peer Core property methods, so that cannot provoke a client-side failure.)
    /// </summary>
    public static UIElement VanishingName(string automationId) =>
        Named(new VanishingNameElement(), automationId, name: null);

    private static UIElement Named(FrameworkElement element, string automationId, string? name)
    {
        element.Width = 160;
        element.Height = 24;
        AutomationProperties.SetAutomationId(element, automationId);
        if (name is not null) AutomationProperties.SetName(element, name);
        return element;
    }

    private sealed class UnreadableValueElement : FrameworkElement
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new UnreadableValuePeer(this);
    }

    private sealed class UnreadableValuePeer(FrameworkElement owner)
        : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        public string Value => throw new InvalidOperationException("Harness: the provider refuses to read its value.");

        public bool IsReadOnly => false;

        public void SetValue(string value)
        {
        }

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;

        protected override string GetClassNameCore() => nameof(UnreadableValueElement);

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;
    }

    private sealed class VanishingNameElement : FrameworkElement
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new VanishingNamePeer(this);
    }

    private sealed class VanishingNamePeer(FrameworkElement owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() =>
            throw new ElementNotAvailableException("Harness: the element vanished while its name was read.");

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;

        protected override string GetClassNameCore() => nameof(VanishingNameElement);

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;
    }
}
