using System.ComponentModel;
using System.Diagnostics;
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
    private const uint ReadBackTimeoutMs = 10_000;
    private const int MaxChildDepth = 64;
    private static readonly TimeSpan QueueBackoffStart = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan QueueBackoffCap = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan QueueStallLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Overall budget for one TypeText call. The host (src/semantic-agent-client.ts) gives a window_input request
    /// BASE_REQUEST_TIMEOUT_MS = 30 s; stopping at 25 s leaves 5 s for the relay, the Exists check, and the
    /// response, so the caller gets this error instead of a host timeout while typing carries on unseen.
    /// </summary>
    private static readonly TimeSpan TypeTextDeadline = TimeSpan.FromSeconds(25);

    public bool Exists(long handle) => handle != 0 && IsWindow(new IntPtr(handle));

    public bool IsKnownKey(string key) => VirtualKeyMap.Keys.ContainsKey(key);

    public void SetText(long handle, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        IntPtr hwnd = new(handle);
        // Already hung: SMTO_ABORTIFHUNG would fail at once without delivering the text, so a read-back cannot
        // confirm it and would only block for ReadBackTimeoutMs. Fail now with a timeout (still TIMEOUT).
        if (IsHungAppWindow(hwnd))
            throw new TimeoutException($"WM_SETTEXT to window {handle} not sent: the target is not responding (hung).");
        SetTextTolerant(
            () =>
            {
                if (SendMessageTimeoutString(hwnd, WM_SETTEXT, IntPtr.Zero, text, SMTO_ABORTIFHUNG, SendTimeoutMs, out _) == IntPtr.Zero)
                    throw SendFailure(Marshal.GetLastWin32Error(), "WM_SETTEXT", handle);
            },
            () => ReadTextBack(hwnd, text.Length),
            text);
    }

    // Some controls apply WM_SETTEXT but stall before acknowledging it, so the send times out. On timeout, read
    // the text back: if it equals what was written (ordinal), the write succeeded. Otherwise the exception filter
    // is false and the original TimeoutException propagates unchanged. Mirrors WindowsUiaBackend.SetValueTolerant.
    // Internal for tests; must not call Win32 so it is callable on macOS.
    internal static void SetTextTolerant(Action set, Func<string?> readBack, string expected)
    {
        try
        {
            set();
        }
        catch (TimeoutException) when (TextApplied(readBack, expected))
        {
        }
    }

    // Any read failure means "not confirmed".
    private static bool TextApplied(Func<string?> readBack, string expected)
    {
        try
        {
            return string.Equals(readBack(), expected, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// One blocking WM_GETTEXT, or null if it fails. Flags 0, not SMTO_ABORTIFHUNG: during the stall that made
    /// WM_SETTEXT time out, Windows flags the window hung and an ABORTIFHUNG send fails at once. Worst case is
    /// SendTimeoutMs + ReadBackTimeoutMs (15 s), under the host's 30 s request limit.
    /// </summary>
    private static string? ReadTextBack(IntPtr hwnd, int expectedLength)
    {
        // One extra char so longer text reads back as a mismatch, plus the terminator. Not capped: settext
        // input is already bounded upstream.
        char[] buffer = new char[expectedLength + 2];
        if (SendMessageTimeoutBuffer(hwnd, WM_GETTEXT, new IntPtr(buffer.Length), buffer, 0, ReadBackTimeoutMs, out IntPtr copied) ==
            IntPtr.Zero)
        {
            return null;
        }

        int length = (int)Math.Clamp(copied.ToInt64(), 0, buffer.Length - 1);
        return new string(buffer, 0, length);
    }

    public void TypeText(long handle, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        IntPtr hwnd = new(handle);
        IntPtr root = GetAncestor(hwnd, GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;
        // Time of the last successful post; a full queue is only fatal once it has stalled for QueueStallLimit.
        long started = Stopwatch.GetTimestamp();
        long lastProgress = started;
        TimeSpan backoff = QueueBackoffStart;
        for (int index = 0; index < text.Length; index++)
        {
            if (Stopwatch.GetElapsedTime(started) >= TypeTextDeadline) throw TypeTextTooSlow(handle, index, text);
            char character = text[index];
            if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n') continue;
            // '\n' and a lone '\r' are Enter; '\t' and every other UTF-16 code unit (surrogate halves included) go as-is.
            char posted = character == '\n' ? '\r' : character;

            while (true)
            {
                int error = TryPost(hwnd, WM_CHAR, posted, 1);
                if (error == 0)
                {
                    lastProgress = Stopwatch.GetTimestamp();
                    backoff = QueueBackoffStart;
                    break;
                }
                if (error != ERROR_NOT_ENOUGH_QUOTA) throw PostFailure(error, WM_CHAR, handle);

                // The target's queue is full (a slow consumer): wait for it to drain and retry the same character.
                if (IsHungAppWindow(root))
                    throw QueueStalled(handle, index, text, "the window is not responding");
                if (Stopwatch.GetElapsedTime(lastProgress) >= QueueStallLimit)
                    throw QueueStalled(
                        handle, index, text, $"its message queue stayed full for {QueueStallLimit.TotalSeconds:0} s");
                TimeSpan remaining = TypeTextDeadline - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) throw TypeTextTooSlow(handle, index, text);
                Thread.Sleep(backoff < remaining ? backoff : remaining);
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, QueueBackoffCap.Ticks));
            }
        }
    }

    private static TimeoutException TypeTextTooSlow(long handle, int index, string text) =>
        new(
            $"Window {handle} is processing input too slowly: typing stopped after {TypeTextDeadline.TotalSeconds:0} s " +
            $"at input index {index} of {text.Length} {PostedSuffix(index, text)}");

    private static InvalidOperationException QueueStalled(long handle, int index, string text, string reason) =>
        new(
            $"Window {handle} stopped accepting typed text ({reason}): typing stopped at input index {index} of {text.Length} " +
            PostedSuffix(index, text));

    /// <summary>The shared tail of a TypeText stop message, flagging a stop between the halves of a surrogate pair.</summary>
    private static string PostedSuffix(int index, string text)
    {
        bool splitsPair = index > 0 && index < text.Length &&
            char.IsHighSurrogate(text[index - 1]) && char.IsLowSurrogate(text[index]);
        return "(characters before that index were posted" +
            (splitsPair ? "; this may leave a partial character" : string.Empty) +
            "). Use action settext for bulk text.";
    }

    public void SendChord(long handle, IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        IntPtr hwnd = new(handle);
        ushort[] virtualKeys = keys.Select(VirtualKeyMap.Resolve).ToArray();
        bool withAlt = virtualKeys.Contains(VirtualKeyMap.VK_MENU);
        uint down = withAlt ? WM_SYSKEYDOWN : WM_KEYDOWN;
        uint up = withAlt ? WM_SYSKEYUP : WM_KEYUP;

        int pressed = 0;
        try
        {
            foreach (ushort vk in virtualKeys)
            {
                Post(hwnd, handle, down, vk, KeyLParam(vk, isUp: false, withAlt));
                pressed++;
            }

            for (; pressed > 0; pressed--)
            {
                ushort vk = virtualKeys[pressed - 1];
                Post(hwnd, handle, up, vk, KeyLParam(vk, isUp: true, withAlt));
            }
        }
        catch
        {
            // Best effort: release whatever was pressed, in reverse, so the target does not see stuck keys.
            for (int index = pressed - 1; index >= 0; index--)
                TryPost(hwnd, up, virtualKeys[index], KeyLParam(virtualKeys[index], isUp: true, withAlt));
            throw;
        }
    }

    // UIPI drops messages from this agent to a window of a higher-integrity process. No message is sent here.
    public bool IsElevatedTarget(long handle)
    {
        if (handle == 0) return false;
        GetWindowThreadProcessId(new IntPtr(handle), out uint processId);
        return Semantics.ProcessIntegrity.IsElevated(processId);
    }

    public void Click(long handle, int? x, int? y, MouseButton button, bool isDouble)
    {
        IntPtr hwnd = new(handle);
        if (x is null || y is null)
        {
            if (x is not null || y is not null)
                throw new ArgumentException("x and y must both be set or both be null.");
            // Posted, not sent: a click that opens a modal dialog would block a sent BM_CLICK until the dialog closes.
            Post(hwnd, handle, BM_CLICK, 0, 0);
            return;
        }

        (uint downMessage, uint upMessage, uint doubleMessage, uint keyState) = button switch
        {
            MouseButton.Left => (WM_LBUTTONDOWN, WM_LBUTTONUP, WM_LBUTTONDBLCLK, MK_LBUTTON),
            MouseButton.Right => (WM_RBUTTONDOWN, WM_RBUTTONUP, WM_RBUTTONDBLCLK, MK_RBUTTON),
            _ => throw new ArgumentOutOfRangeException(nameof(button)),
        };

        (IntPtr target, POINT point) = DeepestChildAt(hwnd, new POINT { X = x.Value, Y = y.Value });
        long targetHandle = target.ToInt64();
        // MAKELPARAM(x, y): client coordinates as 16-bit words.
        long lParam = (uint)(ushort)point.X | ((long)(ushort)point.Y << 16);
        Post(target, targetHandle, downMessage, keyState, lParam);
        Post(target, targetHandle, upMessage, 0, lParam);
        if (isDouble)
        {
            Post(target, targetHandle, doubleMessage, keyState, lParam);
            Post(target, targetHandle, upMessage, 0, lParam);
        }
    }

    /// <summary>
    /// Walks down from <paramref name="window"/> to the deepest child under <paramref name="point"/> (client
    /// coordinates), returning it with the point in its client coordinates.
    /// </summary>
    /// <remarks>
    /// RealChildWindowFromPoint skips hidden children and see-through group boxes (HTTRANSPARENT), so a click inside
    /// a group box lands on the control under it. It does not skip disabled children, so the walk stops above a
    /// disabled child and the click goes to its enabled parent, matching where Windows routes real mouse input.
    /// </remarks>
    private static (IntPtr Window, POINT Point) DeepestChildAt(IntPtr window, POINT point)
    {
        for (int depth = 0; depth < MaxChildDepth; depth++)
        {
            IntPtr child = RealChildWindowFromPoint(window, point);
            if (child == IntPtr.Zero || child == window) break;
            if (!IsWindowEnabled(child)) break;

            POINT mapped = point;
            Marshal.SetLastPInvokeError(0);
            if (MapWindowPoints(window, child, ref mapped, 1) == 0)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != 0) throw new Win32Exception(error, "MapWindowPoints failed while resolving the click target.");
            }

            window = child;
            point = mapped;
        }

        return (window, point);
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

    /// <summary>Posts a message; returns 0 on success or the Win32 error code.</summary>
    private static int TryPost(IntPtr hwnd, uint message, uint wParam, long lParam) =>
        PostMessageW(hwnd, message, new IntPtr(wParam), new IntPtr(lParam)) ? 0 : Math.Max(1, Marshal.GetLastWin32Error());

    private static void Post(IntPtr hwnd, long handle, uint message, uint wParam, long lParam)
    {
        int error = TryPost(hwnd, message, wParam, lParam);
        if (error != 0) throw PostFailure(error, message, handle);
    }

    private static Win32Exception PostFailure(int error, uint message, long handle) =>
        new(
            error,
            $"PostMessage 0x{message:X4} to window {handle} failed (window closed, or blocked by UIPI because the target is elevated?).");

    private static Exception SendFailure(int error, string message, long handle) =>
        error == ERROR_TIMEOUT
            ? new TimeoutException($"{message} to window {handle} timed out after {SendTimeoutMs} ms (target hung?).")
            : new Win32Exception(
                error,
                $"{message} to window {handle} failed (window closed, or blocked by UIPI because the target is elevated?).");
}
