using System.Runtime.InteropServices;
using static Transversals.GuestAgent.Host.Win32.NativeMethods;

namespace Transversals.GuestAgent.Host.Win32;

/// <summary>
/// A fast responsiveness check for a window: one WM_NULL sent with SMTO_ABORTIFHUNG | SMTO_BLOCK. It fails within
/// the timeout on a window whose thread has stopped pumping messages, or at once if Windows already flags it hung.
/// Shared by the UI Automation snapshot prefilter and window_input typing.
/// </summary>
internal static class WindowPing
{
    internal enum Response { Responsive, Hung, Closed }

    internal const uint DefaultTimeoutMs = 500;

    internal static Response Send(IntPtr hwnd, uint timeoutMs = DefaultTimeoutMs)
    {
        if (SendMessageTimeout(
                hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG | SMTO_BLOCK, timeoutMs, out _) !=
            IntPtr.Zero)
        {
            return Response.Responsive;
        }

        int error = Marshal.GetLastWin32Error();
        // On a window already flagged hung, SMTO_ABORTIFHUNG can fail with last error 0.
        if (error == ERROR_TIMEOUT || IsHungAppWindow(hwnd)) return Response.Hung;
        if (!IsWindow(hwnd)) return Response.Closed;
        // Any other failure (e.g. UIPI access denied on an elevated window) is not a hang.
        return Response.Responsive;
    }
}
