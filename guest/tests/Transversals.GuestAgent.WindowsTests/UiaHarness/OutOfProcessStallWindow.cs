using System.Diagnostics;
using System.IO;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

/// <summary>The edit controls the helper can show in place of its WPF elements.</summary>
internal enum EditFixture
{
    /// <summary>A native EDIT that records the text it received, then destroys itself in its change handler.</summary>
    NativeDestroysItself,

    /// <summary>The same with a WinForms TextBox disposing itself in TextChanged.</summary>
    WinFormsDestroysItself,

    /// <summary>A read-only native EDIT.</summary>
    ReadOnly,

    /// <summary>A provider-backed edit whose SetValue records the text, destroys its window, then throws.</summary>
    ProviderDestroysItselfAndThrows,

    /// <summary>The same provider throwing with its window left standing.</summary>
    ProviderThrows,
}

/// <summary>
/// WPF windows in a separate StallHost process whose provider stalls on a name read while <see cref="Arm"/>ed.
/// Out of process on purpose: UI Automation calls from other client threads in the same process block while
/// one is stuck in an in-process provider call, which would stall the healthy windows too. Every window has an
/// element with AutomationId <see cref="ElementId"/> (its name read stalls while armed) and an edit-like
/// element with AutomationId <see cref="ValueElementId"/> (its Value pattern can acknowledge a write late).
/// </summary>
internal sealed class OutOfProcessStallWindow : IDisposable
{
    public const string ElementId = "stalling-element";
    public const string ValueElementId = "value-element";
    public const string SlowElementId = "slow-element-0";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly Process _process;
    private readonly System.Text.StringBuilder _stderr = new();
    private readonly string _flagFile = Path.Combine(Path.GetTempPath(), $"transversals-stall-{Guid.NewGuid():N}.flag");

    private OutOfProcessStallWindow(int windowCount, bool armed, TimeSpan? valueAckDelay, bool upperCaseValue, TimeSpan? callDelay, TimeSpan? editStall, EditFixture? edit)
    {
        string helper = Path.Combine(AppContext.BaseDirectory, "StallHost", "Transversals.GuestAgent.StallHost.exe");
        if (!File.Exists(helper))
            throw new FileNotFoundException("The StallHost helper was not copied next to the tests.", helper);

        if (armed) Arm();
        ProcessStartInfo start = new(helper)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(_flagFile);
        if (valueAckDelay is TimeSpan delay)
            start.ArgumentList.Add($"--ack-delay-ms={(int)delay.TotalMilliseconds}");
        if (upperCaseValue) start.ArgumentList.Add("--transform=upper");
        if (callDelay is TimeSpan perCall) start.ArgumentList.Add($"--call-delay-ms={(int)perCall.TotalMilliseconds}");
        if (editStall is TimeSpan onChange) start.ArgumentList.Add($"--edit-stall-ms={(int)onChange.TotalMilliseconds}");
        if (edit is EditFixture fixture)
        {
            start.ArgumentList.Add(fixture switch
            {
                EditFixture.NativeDestroysItself => "--edit-destroy=native",
                EditFixture.WinFormsDestroysItself => "--edit-destroy=winforms",
                EditFixture.ProviderDestroysItselfAndThrows => "--edit-throw=destroys",
                EditFixture.ProviderThrows => "--edit-throw=survives",
                _ => "--edit-readonly",
            });
        }

        for (int index = 0; index < windowCount; index++)
            start.ArgumentList.Add($"Transversals stall host {Guid.NewGuid():N}");
        _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the StallHost helper.");
        // Kept (and drained, so a chatty helper cannot block on a full pipe) to explain an early exit.
        _process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is null) return;
            lock (_stderr) _stderr.AppendLine(args.Data);
        };
        _process.BeginErrorReadLine();

        try
        {
            List<long> handles = [];
            DateTime deadline = DateTime.UtcNow + StartupTimeout;
            while (handles.Count < windowCount)
            {
                Task<string?> line = _process.StandardOutput.ReadLineAsync();
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || Task.WaitAny(new Task[] { line }, remaining) < 0)
                    throw new TimeoutException($"The StallHost helper showed {handles.Count} of {windowCount} windows in time.");
                // GetResult rethrows a read failure as itself, not wrapped in an AggregateException.
                string? text = line.GetAwaiter().GetResult();
                if (text is null) throw new InvalidOperationException(DescribeEarlyExit(handles.Count, windowCount));
                if (text.StartsWith("EDIT=", StringComparison.Ordinal))
                    EditHandle = long.Parse(text["EDIT=".Length..], System.Globalization.CultureInfo.InvariantCulture);
                if (text.StartsWith("HWND=", StringComparison.Ordinal))
                    handles.Add(long.Parse(text["HWND=".Length..], System.Globalization.CultureInfo.InvariantCulture));
            }

            WindowHandles = handles;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // The helper closed its output before every window was shown: say how it ended and what it wrote to stderr.
    private string DescribeEarlyExit(int shown, int expected)
    {
        string exit = _process.WaitForExit(2000) ? $"exit code {_process.ExitCode}" : "still running after closing its output";
        string errors;
        lock (_stderr) errors = _stderr.ToString().Trim();
        return $"The StallHost helper exited before showing its windows ({shown} of {expected} shown; {exit}; " +
               $"stderr: {(errors.Length == 0 ? "<empty>" : errors)}).";
    }

    public int ProcessId => _process.Id;

    /// <summary>The handles of the helper's windows, in the order they finished rendering.</summary>
    public IReadOnlyList<long> WindowHandles { get; private set; } = [];

    public long WindowHandle => WindowHandles[0];

    /// <summary>The edit control of the (last) window, when started with <c>editStall</c> or <c>edit</c>; else 0.</summary>
    public long EditHandle { get; private set; }

    /// <summary>The text a self-destroying edit recorded as received, or null if it never got one.</summary>
    public string? ReceivedText => File.Exists(_flagFile + ".received") ? File.ReadAllText(_flagFile + ".received") : null;

    public bool HasExited => _process.HasExited;

    /// <summary>Ends a running change-handler stall of the native EDIT, and prevents later ones.</summary>
    public void ReleaseEditStall() => File.WriteAllText(_flagFile + ".release", string.Empty);

    /// <param name="windowCount">Windows to show, each on its own thread.</param>
    /// <param name="armed">True to stall name reads from the start.</param>
    /// <param name="valueAckDelay">
    /// How long each window's <see cref="ValueElementId"/> element keeps SetValue from returning after it has
    /// stored the value (a provider that applies a write but acknowledges it late).
    /// </param>
    /// <param name="upperCaseValue">True to make that element store the value upper-cased instead.</param>
    /// <param name="callDelay">Per-call delay for the slow elements while <see cref="SlowDown"/> is active.</param>
    /// <param name="editStall">
    /// Shows a native EDIT instead of the WPF elements; each new text written to it stalls the window's UI thread
    /// this long, in the change handler, after the text is applied.
    /// </param>
    public static OutOfProcessStallWindow Start(
        int windowCount = 1,
        bool armed = false,
        TimeSpan? valueAckDelay = null,
        bool upperCaseValue = false,
        TimeSpan? callDelay = null,
        TimeSpan? editStall = null,
        EditFixture? edit = null) =>
        new(windowCount, armed, valueAckDelay, upperCaseValue, callDelay, editStall, edit);

    /// <summary>
    /// Makes every property read of the three slow elements ("slow-element-0".."2", present when started with
    /// <c>callDelay</c>) take that long, until <see cref="Restore"/>: slow on each call, never stalled.
    /// </summary>
    public void SlowDown() => File.WriteAllText(_flagFile + ".slow", string.Empty);

    public void Restore() => DeleteQuietly(_flagFile + ".slow");

    /// <summary>Makes every name read of the helper's elements block until <see cref="Release"/>.</summary>
    public void Arm() => File.WriteAllText(_flagFile, string.Empty);

    public void Release()
    {
        DeleteQuietly(_flagFile);
        Restore();
    }

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        Release();
        DeleteQuietly(_flagFile + ".release");
        DeleteQuietly(_flagFile + ".received");
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit(ShutdownTimeout);
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
        finally
        {
            _process.Dispose();
        }
    }
}
