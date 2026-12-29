using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

/// <summary>
/// A <see cref="WindowsUiaBackend"/> with test-sized deadlines instead of the production defaults. The native
/// UI Automation client bounds every call itself: <paramref name="connectionTimeout"/> and
/// <paramref name="transactionTimeout"/> for reads and snapshots, <paramref name="writeTransactionTimeout"/>
/// (default: the transaction timeout) for value writes. The window and snapshot budgets are cooperative
/// deadline checks inside the walk.
/// </summary>
internal static class BudgetedBackend
{
    public static WindowsUiaBackend Create(
        TimeSpan windowBudget,
        TimeSpan snapshotBudget,
        TimeSpan connectionTimeout,
        TimeSpan transactionTimeout,
        TimeSpan? writeTransactionTimeout = null) =>
        new()
        {
            WindowBudget = windowBudget,
            SnapshotBudget = snapshotBudget,
            ConnectionTimeout = connectionTimeout,
            TransactionTimeout = transactionTimeout,
            WriteTransactionTimeout = writeTransactionTimeout ?? transactionTimeout,
        };
}
