using System.Diagnostics;
using System.Runtime.InteropServices;
using Transversals.GuestAgent.Host.Win32;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

/// <summary>
/// An edit-like native window on its own message-loop thread. WM_SETTEXT busy-stalls for longer than the
/// messenger's 5 s send timeout without pumping messages, so the sender times out, and optionally applies
/// the text (like a provider that applies a write but never acknowledges it in time). WM_GETTEXT and
/// WM_GETTEXTLENGTH answer from the stored text once the stall ends.
/// </summary>
internal sealed class StallingEditWindow : IDisposable
{
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_SETTEXT = 0x000C;
    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_GETTEXTLENGTH = 0x000E;
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(5.5);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly bool _applyText;
    // Window procedures that native code may still call; held here (not just by the instance) until the
    // owning thread has ended.
    private static readonly HashSet<WindowProc> Rooted = [];

    private readonly WindowProc _windowProc;
    private readonly Thread _thread;
    private string _text = string.Empty;
    private bool _released;
    private IntPtr _handle;

    private delegate IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private StallingEditWindow(bool applyText)
    {
        _applyText = applyText;
        _windowProc = Handle;
        lock (Rooted) Rooted.Add(_windowProc);
        TaskCompletionSource<IntPtr> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() =>
        {
            try
            {
                _handle = NativeApplicationWindow.CreateHidden(
                    $"TransversalsStallingEdit_{Guid.NewGuid():N}",
                    Marshal.GetFunctionPointerForDelegate(_windowProc));
                ready.SetResult(_handle);
            }
            catch (Exception error)
            {
                ready.SetException(error);
                return;
            }

            while (GetMessageW(out MSG message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessageW(ref message);
            }
        })
        {
            IsBackground = true,
            Name = "Stalling edit window",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        // WaitAny does not wrap a faulted task in AggregateException; GetResult rethrows the original error.
        if (Task.WaitAny(new Task[] { ready.Task }, TimeSpan.FromSeconds(10)) < 0)
            throw new TimeoutException("The stalling edit window did not start.");
        try
        {
            WindowHandle = ready.Task.GetAwaiter().GetResult().ToInt64();
        }
        catch
        {
            // The thread exited without a window, so nothing can call the procedure any more.
            Unroot(_windowProc);
            throw;
        }
    }

    public long WindowHandle { get; }

    /// <summary>The text the window applied from WM_SETTEXT (empty if it ignores the text).</summary>
    public string Text => Volatile.Read(ref _text);

    /// <param name="applyText">True to store the text received; false to ignore it.</param>
    public static StallingEditWindow Start(bool applyText) => new(applyText);

    public void Dispose()
    {
        // End a stall in progress, then close the window; the thread's message loop ends on WM_DESTROY.
        Volatile.Write(ref _released, true);
        if (_handle != IntPtr.Zero) NativeMethods.PostMessageW(_handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        // Only let the delegate go once the thread has ended; if the join times out the window procedure
        // can still be called, so it stays rooted.
        if (_thread.Join(ShutdownTimeout)) Unroot(_windowProc);
    }

    private static void Unroot(WindowProc windowProc)
    {
        lock (Rooted) Rooted.Remove(windowProc);
    }

    private IntPtr Handle(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case WM_SETTEXT:
            {
                string text = Marshal.PtrToStringUni(lParam) ?? string.Empty;
                if (_applyText) Volatile.Write(ref _text, text);
                // Busy-spin, never wait: a wait on an STA thread pumps messages inside the CLR.
                Stopwatch clock = Stopwatch.StartNew();
                while (!Volatile.Read(ref _released) && clock.Elapsed < Stall) Thread.SpinWait(10_000);
                return new IntPtr(1);
            }

            case WM_GETTEXTLENGTH:
                return new IntPtr(Text.Length);

            case WM_GETTEXT:
            {
                string text = Text;
                int capacity = wParam.ToInt32();
                if (capacity <= 0) return IntPtr.Zero;
                int count = Math.Min(text.Length, capacity - 1);
                char[] buffer = new char[count + 1];
                text.CopyTo(0, buffer, 0, count);
                Marshal.Copy(buffer, 0, lParam, count + 1);
                return new IntPtr(count);
            }

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return DefWindowProcW(hwnd, message, wParam, lParam);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG message, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG message);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
