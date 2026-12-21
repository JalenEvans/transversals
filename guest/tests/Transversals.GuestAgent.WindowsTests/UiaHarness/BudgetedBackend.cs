using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

/// <summary>A <see cref="WindowsUiaBackend"/> with test-sized deadlines instead of the 8 s / 22 s / 8 s defaults.</summary>
internal static class BudgetedBackend
{
    public static WindowsUiaBackend Create(TimeSpan windowBudget, TimeSpan snapshotBudget, TimeSpan callBudget) =>
        new()
        {
            WindowBudget = windowBudget,
            SnapshotBudget = snapshotBudget,
            CallBudget = callBudget,
        };
}
