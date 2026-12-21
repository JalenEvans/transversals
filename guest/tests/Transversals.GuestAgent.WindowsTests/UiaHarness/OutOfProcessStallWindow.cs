using System.Diagnostics;
using System.IO;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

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
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly Process _process;
    private readonly string _flagFile = Path.Combine(Path.GetTempPath(), $"transversals-stall-{Guid.NewGuid():N}.flag");

    private OutOfProcessStallWindow(int windowCount, bool armed, TimeSpan? valueAckDelay, bool upperCaseValue)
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
        };
        start.ArgumentList.Add(_flagFile);
        if (valueAckDelay is TimeSpan delay)
            start.ArgumentList.Add($"--ack-delay-ms={(int)delay.TotalMilliseconds}");
        if (upperCaseValue) start.ArgumentList.Add("--transform=upper");
        for (int index = 0; index < windowCount; index++)
            start.ArgumentList.Add($"Transversals stall host {Guid.NewGuid():N}");
        _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the StallHost helper.");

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
                if (text is null) throw new InvalidOperationException("The StallHost helper exited before showing its windows.");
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

    public int ProcessId => _process.Id;

    /// <summary>The handles of the helper's windows, in the order they finished rendering.</summary>
    public IReadOnlyList<long> WindowHandles { get; private set; } = [];

    public long WindowHandle => WindowHandles[0];

    /// <param name="windowCount">Windows to show, each on its own thread.</param>
    /// <param name="armed">True to stall name reads from the start.</param>
    /// <param name="valueAckDelay">
    /// How long each window's <see cref="ValueElementId"/> element keeps SetValue from returning after it has
    /// stored the value (a provider that applies a write but acknowledges it late).
    /// </param>
    /// <param name="upperCaseValue">True to make that element store the value upper-cased instead.</param>
    public static OutOfProcessStallWindow Start(
        int windowCount = 1,
        bool armed = false,
        TimeSpan? valueAckDelay = null,
        bool upperCaseValue = false) =>
        new(windowCount, armed, valueAckDelay, upperCaseValue);

    /// <summary>Makes every name read of the helper's elements block until <see cref="Release"/>.</summary>
    public void Arm() => File.WriteAllText(_flagFile, string.Empty);

    public void Release()
    {
        try { File.Delete(_flagFile); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        Release();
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
