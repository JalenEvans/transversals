using System.Reflection;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.WindowsTests;

// Using AutomationElement.RootElement, from the managed UI Automation client (System.Windows.Automation), loads
// UIAutomationClientSideProviders into the process, and from then on, where a native EDIT that destroys itself during
// a value write otherwise fails (Windows 11 ARM), it reports success (likely because the managed EDIT provider
// replaces the native one).
// That call is the only one confirmed to do it; the whole managed client is banned as a precaution, in the tests and
// in the agent, which references WPF and so could take it up unnoticed. Read through the native COM client instead
// (in the tests, UiaHarness/RawUiaDesktop). Provider-side types (AutomationPeer, IRawElementProviderSimple,
// AutomationProperties) are fine.
public sealed class ManagedUiaClientTests
{
    // Checked from each assembly's references, so it does not depend on which tests ran before.
    [Fact]
    public void T93_neither_the_agent_nor_the_tests_use_the_managed_ui_automation_client()
    {
        Assembly[] assemblies = [typeof(WindowsUiaBackend).Assembly, typeof(ManagedUiaClientTests).Assembly];

        IEnumerable<string?> offenders = assemblies
            .Where(assembly => assembly.GetReferencedAssemblies().Any(name => name.Name == "UIAutomationClient"))
            .Select(assembly => assembly.GetName().Name);

        Assert.True(
            !offenders.Any(),
            $"These assemblies reference the managed UI Automation client (UIAutomationClient): {string.Join(", ", offenders)}.");
    }
}
