using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

/// <summary>
/// What UI Automation itself lists under the desktop, for checking how a harness window was built. Read through
/// the native COM client: the managed one (System.Windows.Automation) changes how UI Automation behaves for the
/// whole process (see ManagedUiaClientTests).
/// </summary>
internal static class RawUiaDesktop
{
    private const int ElementNotAvailable = unchecked((int)0x80040201);

    /// <summary>
    /// The native window handles of the desktop's children. Call from an MTA thread (the thread pool). It sets no
    /// client timeouts, which are process-wide.
    /// </summary>
    public static HashSet<long> ChildWindowHandles()
    {
        CUIAutomation8 client = new();
        IUIAutomationElement desktop = client.GetRootElement();
        IUIAutomationCondition any = client.CreateTrueCondition();
        IUIAutomationElementArray children = desktop.FindAll(TreeScope.TreeScope_Children, any);
        try
        {
            HashSet<long> handles = new();
            for (int index = 0; index < children.Length; index++)
            {
                IUIAutomationElement child = children.GetElement(index);
                try { handles.Add(child.CurrentNativeWindowHandle.ToInt64()); }
                catch (COMException error) when (error.HResult == ElementNotAvailable) { }
                finally { Marshal.ReleaseComObject(child); }
            }

            return handles;
        }
        finally
        {
            Marshal.ReleaseComObject(children);
            Marshal.ReleaseComObject(any);
            Marshal.ReleaseComObject(desktop);
            Marshal.ReleaseComObject(client);
        }
    }
}
