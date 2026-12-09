using System.ComponentModel;
using System.Runtime.InteropServices;
using static Transversals.GuestAgent.Host.Win32.NativeMethods;

namespace Transversals.GuestAgent.Host.Win32;

/// <summary>
/// Delivers text, keys, and clicks to a specific window with window messages. Focus-free by design: never uses
/// SendInput, SetForegroundWindow, SetFocus, SetCursorPos, or AttachThreadInput.
/// </summary>
public sealed class WindowsWindowMessenger : IWindowMessenger
{
    private const uint SendTimeoutMs = 5_000;

    public bool Exists(long handle) => handle != 0 && IsWindow(new IntPtr(handle));

    public bool IsKnownKey(string key) => VirtualKeyMap.Keys.ContainsKey(key);

    public void SetText(long handle, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        IntPtr hwnd = new(handle);
        if (SendMessageTimeoutString(hwnd, WM_SETTEXT, IntPtr.Zero, text, SMTO_ABORTIFHUNG, SendTimeoutMs, out _) == IntPtr.Zero)
            throw SendFailure(Marshal.GetLastWin32Error(), "WM_SETTEXT", handle);
    }

    public void TypeText(long handle, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        IntPtr hwnd = new(handle);
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            switch (character)
            {
                case '\r':
                    if (index + 1 < text.Length && text[index + 1] == '\n') continue;
                    Post(hwnd, handle, WM_CHAR, '\r', 1);
                    break;
                case '\n':
                    Post(hwnd, handle, WM_CHAR, '\r', 1);
                    break;
                default:
                    // '\t' and every other UTF-16 code unit (surrogate halves included) go through as-is.
                    Post(hwnd, handle, WM_CHAR, character, 1);
                    break;
            }
        }
    }

    public void SendChord(long handle, IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        IntPtr hwnd = new(handle);
        ushort[] virtualKeys = keys.Select(VirtualKeyMap.Resolve).ToArray();
        bool withAlt = virtualKeys.Contains(VirtualKeyMap.VK_MENU);
        uint down = withAlt ? WM_SYSKEYDOWN : WM_KEYDOWN;
        uint up = withAlt ? WM_SYSKEYUP : WM_KEYUP;

        foreach (ushort vk in virtualKeys)
            Post(hwnd, handle, down, vk, KeyLParam(vk, isUp: false, withAlt));
        for (int index = virtualKeys.Length - 1; index >= 0; index--)
            Post(hwnd, handle, up, virtualKeys[index], KeyLParam(virtualKeys[index], isUp: true, withAlt));
    }

    public void Click(long handle, int? x, int? y, MouseButton button, bool isDouble)
    {
        IntPtr hwnd = new(handle);
        if (x is null || y is null)
        {
            if (x is not null || y is not null)
                throw new ArgumentException("x and y must both be set or both be null.");
            if (SendMessageTimeoutW(hwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, SendTimeoutMs, out _) == IntPtr.Zero)
                throw SendFailure(Marshal.GetLastWin32Error(), "BM_CLICK", handle);
            return;
        }

        (uint downMessage, uint upMessage, uint doubleMessage, uint keyState) = button switch
        {
            MouseButton.Left => (WM_LBUTTONDOWN, WM_LBUTTONUP, WM_LBUTTONDBLCLK, MK_LBUTTON),
            MouseButton.Right => (WM_RBUTTONDOWN, WM_RBUTTONUP, WM_RBUTTONDBLCLK, MK_RBUTTON),
            _ => throw new ArgumentOutOfRangeException(nameof(button)),
        };

        // MAKELPARAM(x, y): client coordinates as signed 16-bit words.
        long point = (x.Value & 0xFFFF) | ((long)(y.Value & 0xFFFF) << 16);
        Post(hwnd, handle, downMessage, keyState, point);
        Post(hwnd, handle, upMessage, 0, point);
        if (isDouble)
        {
            Post(hwnd, handle, doubleMessage, keyState, point);
            Post(hwnd, handle, upMessage, 0, point);
        }
    }

    /// <summary>Keystroke lParam: repeat 1, scan code, extended bit, alt context, and previous/transition bits on key-up.</summary>
    private static long KeyLParam(ushort vk, bool isUp, bool withAlt)
    {
        long scan = MapVirtualKeyW(vk, MAPVK_VK_TO_VSC) & 0xFF;
        long lParam = 1 | (scan << 16);
        if (VirtualKeyMap.IsExtended(vk)) lParam |= 1L << 24;
        if (withAlt) lParam |= 1L << 29;
        if (isUp) lParam |= (1L << 30) | (1L << 31);
        return lParam;
    }

    private static void Post(IntPtr hwnd, long handle, uint message, uint wParam, long lParam)
    {
        if (!PostMessageW(hwnd, message, new IntPtr(wParam), new IntPtr(lParam)))
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                $"PostMessage 0x{message:X4} to window {handle} failed (window closed, or blocked by UIPI because the target is elevated?).");
    }

    private static Exception SendFailure(int error, string message, long handle) =>
        error == ERROR_TIMEOUT
            ? new TimeoutException($"{message} to window {handle} timed out after {SendTimeoutMs} ms (target hung?).")
            : new Win32Exception(
                error,
                $"{message} to window {handle} failed (window closed, or blocked by UIPI because the target is elevated?).");
}
