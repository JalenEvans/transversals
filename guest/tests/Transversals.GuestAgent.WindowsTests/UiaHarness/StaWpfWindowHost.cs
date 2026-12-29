using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Transversals.GuestAgent.Host.Win32;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

/// <summary>
/// Shows a WPF window on its own STA thread running a dispatcher loop. The UI Automation client
/// (the code under test) must call from a different thread: a client and provider sharing one
/// thread deadlock, because UIA dispatches provider calls onto the window's thread.
/// Tests should scope snapshots with <see cref="Environment.ProcessId"/> and <see cref="WindowHandle"/>.
/// </summary>
internal sealed class StaWpfWindowHost : IDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly Thread _thread;
    private readonly Dispatcher _dispatcher;
    private readonly Window _window;
    private readonly List<IntPtr> _nativeWindows = [];
    private bool _windowClosed;
    private bool _released;
    private bool _disposed;

    private StaWpfWindowHost(Thread thread, Dispatcher dispatcher, Window window, long windowHandle, string title)
    {
        _thread = thread;
        _dispatcher = dispatcher;
        _window = window;
        WindowHandle = windowHandle;
        Title = title;
    }

    public long WindowHandle { get; }

    public string Title { get; }

    /// <summary>
    /// Handle of the native TApplication-like owner window, or 0 when this host has none.
    /// Created and destroyed on the STA thread.
    /// </summary>
    public long NativeOwnerHandle { get; private set; }

    /// <summary>
    /// Shows a normal WPF window owned by a raw Win32 window shaped like Delphi's hidden TApplication window
    /// (visible, 0x0, untitled). <see cref="WindowHandle"/> is the owned window; the owner is
    /// <see cref="NativeOwnerHandle"/>.
    /// </summary>
    public static StaWpfWindowHost ShowOwnedByNativeApplicationWindow()
    {
        long nativeOwner = 0;
        StaWpfWindowHost host = Show(
            () => new UIElement[] { new Button { Content = "Owned" } },
            window =>
            {
                IntPtr owner = NativeApplicationWindow.Create();
                Volatile.Write(ref nativeOwner, owner.ToInt64());
                new WindowInteropHelper(window).Owner = owner;
            });
        host.NativeOwnerHandle = Volatile.Read(ref nativeOwner);
        return host;
    }

    /// <summary>
    /// Shows a window whose content is a vertical stack of the elements <paramref name="createContent"/>
    /// returns. The factory runs on the STA thread, so it must create the WPF elements itself.
    /// Returns once the window has been shown and rendered.
    /// </summary>
    public static StaWpfWindowHost Show(
        Func<IEnumerable<UIElement>> createContent,
        Action<Window>? configureWindow = null)
    {
        ArgumentNullException.ThrowIfNull(createContent);
        string title = $"Transversals UIA harness {Guid.NewGuid():N}";
        TaskCompletionSource<(Dispatcher Dispatcher, Window Window, long Handle)> ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher? threadDispatcher = null;
        Thread thread = new(() =>
        {
            Volatile.Write(ref threadDispatcher, Dispatcher.CurrentDispatcher);
            Window window;
            try
            {
                StackPanel panel = new();
                foreach (UIElement element in createContent()) panel.Children.Add(element);
                window = new Window
                {
                    Title = title,
                    Content = panel,
                    Width = 360,
                    Height = 240,
                    Left = 0,
                    Top = 0,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    ShowActivated = false,
                };
                configureWindow?.Invoke(window);
                window.Show();
                long handle = new WindowInteropHelper(window).Handle.ToInt64();
                Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                // Signal only after the first layout/render pass has drained.
                dispatcher.BeginInvoke(
                    DispatcherPriority.ApplicationIdle,
                    () => ready.TrySetResult((dispatcher, window, handle)));
            }
            catch (Exception error)
            {
                ready.TrySetException(error);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
                return;
            }

            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "UIA harness STA",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        // Task.Wait(timeout) would itself throw AggregateException on a faulted task; WaitAny does not.
        if (Task.WaitAny(new Task[] { ready.Task }, StartupTimeout) < 0)
        {
            // Best effort: stop the STA dispatcher so the window and thread are not leaked.
            Volatile.Read(ref threadDispatcher)?.BeginInvokeShutdown(DispatcherPriority.Send);
            throw new TimeoutException($"The harness window did not render within {StartupTimeout.TotalSeconds:0} s.");
        }

        // Completed: GetResult rethrows the original startup exception, not an AggregateException.
        (Dispatcher dispatcher, Window shown, long windowHandle) = ready.Task.GetAwaiter().GetResult();
        return new StaWpfWindowHost(thread, dispatcher, shown, windowHandle, title);
    }

    /// <summary>
    /// Blocks this window's dispatcher thread until <see cref="Dispose"/> (or a ~30 s cap), so the window
    /// stops answering messages, like a hung application. Returns once SendMessageTimeout(WM_NULL) to the
    /// window fails, i.e. the window is demonstrably unresponsive.
    /// </summary>
    public void Hang()
    {
        // Busy-spin: on an STA thread, WaitHandle waits and Thread.Sleep both pump COM/sent messages inside
        // the CLR, which would keep the window answering WM_NULL. Thread.SpinWait does not pump.
        _dispatcher.BeginInvoke(
            DispatcherPriority.Send,
            () =>
            {
                Stopwatch clock = Stopwatch.StartNew();
                while (!Volatile.Read(ref _released) && clock.Elapsed < TimeSpan.FromSeconds(30))
                    Thread.SpinWait(10_000);
            });

        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (IsResponsive(WindowHandle))
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The harness window never became unresponsive.");
            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// Shows a responsive, visible, normally sized native top-level window of the given Win32 class on the
    /// same STA thread, destroyed on <see cref="Dispose"/>. Use class "Ghost" for DWM's "(Not Responding)"
    /// stand-in window.
    /// </summary>
    public long ShowNativeWindow(string className, string title)
    {
        IntPtr handle = _dispatcher.Invoke(() => NativeApplicationWindow.CreateTopLevel(className, title));
        _nativeWindows.Add(handle);
        return handle.ToInt64();
    }

    /// <summary>Creates a visible native BUTTON child of a native window from <see cref="ShowNativeWindow"/>.</summary>
    public long ShowNativeButton(long parentHandle, string text) =>
        _dispatcher.Invoke(() => NativeApplicationWindow.CreateChildButton(new IntPtr(parentHandle), text)).ToInt64();

    /// <summary>Creates a visible native EDIT child of a native window from <see cref="ShowNativeWindow"/>.</summary>
    public long ShowNativeEdit(long parentHandle) =>
        _dispatcher.Invoke(() => NativeApplicationWindow.CreateChildEdit(new IntPtr(parentHandle))).ToInt64();

    /// <summary>
    /// Makes this window's UI thread busy (not pumping messages) for <paramref name="duration"/>, then lets it
    /// recover, like an application that is briefly slow. Returns once the thread is busy.
    /// </summary>
    public void BlockFor(TimeSpan duration)
    {
        using ManualResetEventSlim started = new();
        _dispatcher.BeginInvoke(
            DispatcherPriority.Send,
            () =>
            {
                started.Set();
                Stopwatch clock = Stopwatch.StartNew();
                while (!Volatile.Read(ref _released) && clock.Elapsed < duration)
                    Thread.SpinWait(10_000);
            });
        if (!started.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("The harness window's UI thread never started blocking.");
    }

    /// <summary>Destroys a native window on its creating (STA) thread, as an app disposing a control does.</summary>
    public void DestroyNativeWindow(long handle) =>
        _dispatcher.Invoke(() => NativeApplicationWindow.Destroy(new IntPtr(handle)));

    /// <summary>Runs <paramref name="action"/> on the window's STA thread and waits for it to finish.</summary>
    public void Invoke(Action action) => _dispatcher.Invoke(action);

    /// <summary>Closes the window on its STA thread, as a user would; <see cref="Dispose"/> then skips closing it.</summary>
    public void CloseWindow()
    {
        _dispatcher.Invoke(_window.Close);
        _windowClosed = true;
    }

    /// <summary>Shows a second visible window owned by this one, on the same STA thread.</summary>
    public long ShowOwnedWindow(string title)
    {
        return _dispatcher.Invoke(() =>
        {
            Window owned = new()
            {
                Title = title,
                Owner = _window,
                Width = 200,
                Height = 120,
                Left = 20,
                Top = 20,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowActivated = false,
            };
            owned.Show();
            return new WindowInteropHelper(owned).Handle.ToInt64();
        });
    }

    private static bool IsResponsive(long handle) =>
        NativeMethods.SendMessageTimeout(
            new IntPtr(handle),
            NativeMethods.WM_NULL,
            IntPtr.Zero,
            IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG | NativeMethods.SMTO_BLOCK,
            200,
            out _) != IntPtr.Zero;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Unblock a hung dispatcher first so the shutdown below can run.
        Volatile.Write(ref _released, true);

        try
        {
            if (!_dispatcher.HasShutdownStarted)
            {
                if (!_windowClosed)
                    _dispatcher.Invoke(_window.Close, DispatcherPriority.Send, CancellationToken.None, ShutdownTimeout);
                if (NativeOwnerHandle != 0 || _nativeWindows.Count > 0)
                {
                    IntPtr nativeOwner = new(NativeOwnerHandle);
                    IntPtr[] nativeWindows = [.. _nativeWindows];
                    _dispatcher.Invoke(
                        () =>
                        {
                            foreach (IntPtr window in nativeWindows) NativeApplicationWindow.Destroy(window);
                            NativeApplicationWindow.Destroy(nativeOwner);
                        },
                        DispatcherPriority.Send,
                        CancellationToken.None,
                        ShutdownTimeout);
                }

                _dispatcher.InvokeShutdown();
            }
        }
        finally
        {
            // Background thread: a hung provider cannot keep the test process alive.
            _thread.Join(ShutdownTimeout);
        }
    }
}
