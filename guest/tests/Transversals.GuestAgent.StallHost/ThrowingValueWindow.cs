using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Transversals.GuestAgent.StallHost;

/// <summary>
/// A window holding a child window that is its own UI Automation provider: an edit whose SetValue records the text
/// to a file and then throws, after destroying its window if asked to. The failure comes from this provider and does
/// not depend on how Windows treats a destroyed control.
/// </summary>
internal static class ThrowingValueWindow
{
    private const int WsOverlappedWindow = 0x00CF0000;
    private const int WsVisible = 0x10000000;
    private const int WsChild = 0x40000000;
    private const int WmGetObject = 0x003D;

    /// <summary>Runs on the calling STA thread. Prints "EDIT=&lt;handle&gt;" then "HWND=&lt;handle&gt;".</summary>
    public static void Run(string title, string receivedFile, bool destroyOnWrite, object outputLock)
    {
        HwndSource top = new(new HwndSourceParameters(title, 360, 240)
        {
            WindowStyle = WsOverlappedWindow | WsVisible,
            PositionX = 0,
            PositionY = 0,
        });
        HwndSource child = new(new HwndSourceParameters("throwing-edit", 240, 24)
        {
            ParentWindow = top.Handle,
            WindowStyle = WsChild | WsVisible,
            PositionX = 20,
            PositionY = 20,
        });
        IntPtr edit = child.Handle;
        Provider provider = new(edit, receivedFile, destroyOnWrite);
        child.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message != WmGetObject || unchecked((int)lParam.ToInt64()) != AutomationInteropProvider.RootObjectId)
                return IntPtr.Zero;
            handled = true;
            return AutomationInteropProvider.ReturnRawElementProvider(hwnd, wParam, lParam, provider);
        });

        long handle = top.Handle.ToInt64();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            lock (outputLock)
            {
                Console.Out.WriteLine($"EDIT={edit.ToInt64().ToString(CultureInfo.InvariantCulture)}");
                Console.Out.WriteLine($"HWND={handle.ToString(CultureInfo.InvariantCulture)}");
                Console.Out.Flush();
            }
        });
        Dispatcher.Run();
        GC.KeepAlive(top);
        GC.KeepAlive(child);
    }

    // UseComThreading brings the calls to the window's own thread, the only one that may destroy it.
    private sealed class Provider(IntPtr window, string receivedFile, bool destroyOnWrite)
        : IRawElementProviderSimple, IValueProvider
    {
        public ProviderOptions ProviderOptions =>
            ProviderOptions.ServerSideProvider | ProviderOptions.UseComThreading;

        public IRawElementProviderSimple HostRawElementProvider =>
            AutomationInteropProvider.HostProviderFromHandle(window);

        public object? GetPatternProvider(int patternId) =>
            patternId == ValuePatternIdentifiers.Pattern.Id ? this : null;

        public object? GetPropertyValue(int propertyId)
        {
            if (propertyId == AutomationElementIdentifiers.ControlTypeProperty.Id) return ControlType.Edit.Id;
            if (propertyId == AutomationElementIdentifiers.NameProperty.Id) return "Throwing edit";
            if (propertyId == AutomationElementIdentifiers.IsEnabledProperty.Id) return true;
            // Said outright: the agent treats a field it cannot tell about as a password field.
            if (propertyId == AutomationElementIdentifiers.IsPasswordProperty.Id) return false;
            if (propertyId == AutomationElementIdentifiers.IsControlElementProperty.Id) return true;
            if (propertyId == AutomationElementIdentifiers.IsContentElementProperty.Id) return true;
            return null;
        }

        public bool IsReadOnly => false;

        public string Value => string.Empty;

        public void SetValue(string value)
        {
            File.WriteAllText(receivedFile, value);
            if (destroyOnWrite && !DestroyWindow(window))
                Console.Error.WriteLine($"DestroyWindow failed: {Marshal.GetLastWin32Error()}.");
            throw new InvalidOperationException("The provider fails this write.");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr window);
}
