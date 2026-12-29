using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Transversals.GuestAgent.Semantics;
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
        SetTextCore(
            text,
            SemanticRequestScope.Current,
            limit =>
            {
                if (SendMessageTimeoutString(
                        hwnd, WM_SETTEXT, IntPtr.Zero, text, SMTO_ABORTIFHUNG, TimeoutMilliseconds(limit), out _) == IntPtr.Zero)
                    throw SendFailure(Marshal.GetLastWin32Error(), "WM_SETTEXT", handle);
            },
            limit => ReadTextBack(hwnd, text.Length, TimeoutMilliseconds(limit)));
    }

    private static uint TimeoutMilliseconds(TimeSpan limit) =>
        (uint)Math.Clamp(Math.Ceiling(limit.TotalMilliseconds), 1, uint.MaxValue);

    /// <summary>
    /// WM_SETTEXT (own limit <see cref="SendTimeoutMs"/>) and, if it times out, one read-back (own limit
    /// <see cref="ReadBackTimeoutMs"/>) that confirms it if the text equals what was written (ordinal). Each limit
    /// is capped at what the request has left, evaluated just before that step. When the request's deadline is the
    /// binding limit - no time to send, a send cut off, or a capped read-back that did not confirm - the result is
    /// SemanticRequestDeadlineException; otherwise an unconfirmed send keeps its original TimeoutException.
    /// send(limit) throws TimeoutException on a timeout; readBack(limit) returns the text or null. Pure (no Win32);
    /// internal for tests.
    /// </summary>
    internal static void SetTextCore(
        string text,
        RequestDeadline? deadline,
        Action<TimeSpan> send,
        Func<TimeSpan, string?> readBack)
    {
        ArgumentNullException.ThrowIfNull(text);
        (TimeSpan sendLimit, bool sendBound) =
            RequestDeadline.Cap(deadline, TimeSpan.FromMilliseconds(SendTimeoutMs));
        if (sendLimit <= TimeSpan.Zero)
            throw new SemanticRequestDeadlineException(
                SemanticRequestDeadlineException.DefaultMessage + " The text was not sent.") { NotStarted = true };
        try
        {
            send(sendLimit);
        }
        catch (TimeoutException error)
        {
            // Cut off by the request: there is no time left to read back with.
            if (sendBound) throw new SemanticRequestDeadlineException(SemanticRequestDeadlineException.DefaultMessage, error);
            (TimeSpan readLimit, bool readBound) =
                RequestDeadline.Cap(deadline, TimeSpan.FromMilliseconds(ReadBackTimeoutMs));
            if (readLimit > TimeSpan.Zero && TextApplied(() => readBack(readLimit), text)) return;
            if (readBound) throw new SemanticRequestDeadlineException(SemanticRequestDeadlineException.DefaultMessage, error);
            throw;
        }
    }

    // A read-back equal to what was written (ordinal) confirms it; any read failure means "not confirmed".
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
    /// SendTimeoutMs + ReadBackTimeoutMs (15 s), both also capped at what the request has left (SetTextCore).
    /// </summary>
    private static string? ReadTextBack(IntPtr hwnd, int expectedLength, uint timeoutMs)
    {
        // One extra char so longer text reads back as a mismatch, plus the terminator. Not capped: settext
        // input is already bounded upstream.
        char[] buffer = new char[expectedLength + 2];
        if (SendMessageTimeoutBuffer(hwnd, WM_GETTEXT, new IntPtr(buffer.Length), buffer, 0, timeoutMs, out IntPtr copied) ==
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
        // Capped at what the request has left; running out of that shortened time is the request's TIMEOUT.
        (TimeSpan deadline, bool requestBound) = RequestDeadline.Cap(SemanticRequestScope.Current, TypeTextDeadline);
        if (deadline <= TimeSpan.Zero && requestBound)
            throw new SemanticRequestDeadlineException(
                SemanticRequestDeadlineException.DefaultMessage + " Nothing was typed.") { NotStarted = true };
        long started = Stopwatch.GetTimestamp();
        try
        {
            TypeTextCore(
                handle,
                text,
                character => TryPost(hwnd, WM_CHAR, character, 1),
                // A closed window counts as responsive: the next post fails and reports it as before.
                () => IsResponsiveForTyping(
                    deadline - Stopwatch.GetElapsedTime(started),
                    timeoutMs => WindowPing.Send(root, timeoutMs) == WindowPing.Response.Hung,
                    () => IsHungAppWindow(root)),
                () => Stopwatch.GetElapsedTime(started),
                Thread.Sleep,
                deadline);
        }
        catch (TimeoutException error) when (requestBound)
        {
            throw new SemanticRequestDeadlineException(SemanticRequestDeadlineException.DefaultMessage, error);
        }
    }

    /// <summary>
    /// How long a typing target may take to answer a WM_NULL before it counts as not responding: Windows' own hung
    /// definition, so a window that is briefly busy (e.g. a 1.5 s UI-thread stall) is waited for. A window Windows
    /// already flags as hung still fails at once (SMTO_ABORTIFHUNG). The snapshot prefilter keeps its 500 ms ping.
    /// </summary>
    private static readonly TimeSpan TypingPingTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether a typing target counts as responsive. The WM_NULL ping (<paramref name="pingFailed"/>, called at
    /// most once, true = hung) is capped at the time left before TypeText's overall deadline, so it can never push
    /// typing past it. Only a failure with the full <see cref="TypingPingTimeout"/> is conclusive; a shortened ping
    /// that fails counts as unresponsive only if Windows flags the window hung (<paramref name="isFlaggedHung"/>),
    /// otherwise as responsive, so the core's deadline check reports "too slow" (TypeTextTooSlow, no details). With
    /// no time left nothing is pinged and the target counts as responsive, for the same reason. Pure; internal for tests.
    /// </summary>
    internal static bool IsResponsiveForTyping(TimeSpan remaining, Func<uint, bool> pingFailed, Func<bool> isFlaggedHung)
    {
        if (remaining <= TimeSpan.Zero) return true;
        TimeSpan timeout = remaining < TypingPingTimeout ? remaining : TypingPingTimeout;
        uint timeoutMs = (uint)Math.Max(1, Math.Ceiling(timeout.TotalMilliseconds));
        if (!pingFailed(timeoutMs)) return true;
        return timeoutMs < (uint)TypingPingTimeout.TotalMilliseconds && !isFlaggedHung();
    }

    /// <summary>
    /// Posts <paramref name="text"/> one WM_CHAR at a time ("\r\n", "\n" and a lone "\r" as one Enter; everything
    /// else, surrogate halves included, as-is). Before each character it checks the target is responsive, so a
    /// window that stops answering is noticed within one character: TIMEOUT with details
    /// { reason = "input_target_unresponsive", charactersQueued } (characters posted so far). A full queue waits
    /// for the target to drain (re-checking responsiveness): a responsive window whose queue stays full for
    /// <see cref="QueueStallLimit"/> fails as stalled; the overall <paramref name="deadline"/> fails with a plain
    /// TimeoutException (no details); any other post failure is a Win32Exception with its native code.
    /// Pure (no Win32): tryPost returns 0 or a Win32 error, elapsed is a monotonic clock, sleep waits.
    /// Internal for tests.
    /// </summary>
    internal static void TypeTextCore(
        long handle,
        string text,
        Func<char, int> tryPost,
        Func<bool> isResponsive,
        Func<TimeSpan> elapsed,
        Action<TimeSpan> sleep,
        TimeSpan deadline)
    {
        ArgumentNullException.ThrowIfNull(text);
        TimeSpan started = elapsed();
        // Time of the last successful post; a full queue is only fatal once it has stalled for QueueStallLimit.
        TimeSpan lastProgress = started;
        TimeSpan backoff = QueueBackoffStart;
        int queued = 0;
        for (int index = 0; index < text.Length; index++)
        {
            if (elapsed() - started >= deadline) throw TypeTextTooSlow(handle, index, text, deadline);
            char character = text[index];
            if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n') continue;
            char posted = character == '\n' ? '\r' : character;
            if (!isResponsive()) throw InputTargetUnresponsive(handle, queued);

            while (true)
            {
                int error = tryPost(posted);
                if (error == 0)
                {
                    queued++;
                    lastProgress = elapsed();
                    backoff = QueueBackoffStart;
                    break;
                }
                if (error != ERROR_NOT_ENOUGH_QUOTA) throw PostFailure(error, WM_CHAR, handle);

                // The target's queue is full: a dead window will not drain it, a slow one will.
                if (!isResponsive()) throw InputTargetUnresponsive(handle, queued);
                if (elapsed() - lastProgress >= QueueStallLimit)
                    throw QueueStalled(
                        handle, index, text, $"its message queue stayed full for {QueueStallLimit.TotalSeconds:0} s");
                TimeSpan remaining = deadline - (elapsed() - started);
                if (remaining <= TimeSpan.Zero) throw TypeTextTooSlow(handle, index, text, deadline);
                sleep(backoff < remaining ? backoff : remaining);
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, QueueBackoffCap.Ticks));
            }
        }
    }

    private static SemanticOperationTimeoutException InputTargetUnresponsive(long handle, int queued) =>
        new(
            $"Window {handle} stopped responding while typing; {queued} character(s) had been posted. " +
            "Check the target before retrying, since posted characters may still be processed.",
            new { reason = "input_target_unresponsive", charactersQueued = queued },
            innerException: null);

    private static TimeoutException TypeTextTooSlow(long handle, int index, string text, TimeSpan deadline) =>
        new(
            $"Window {handle} is processing input too slowly: typing stopped after {deadline.TotalSeconds:0} s " +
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
