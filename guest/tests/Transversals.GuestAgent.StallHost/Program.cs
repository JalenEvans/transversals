using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Transversals.GuestAgent.StallHost;

/// <summary>
/// Usage: StallHost.exe &lt;flagFile&gt; [--ack-delay-ms=N] [--transform=upper] [--call-delay-ms=N] &lt;title&gt;...
/// Shows one window per title, each on its own STA thread, containing
/// - an element (AutomationId "stalling-element") whose UI Automation name read blocks while the flag file
///   exists (30 s cap), and
/// - an edit-like element (AutomationId "value-element") whose Value pattern stores a written value (upper-cased
///   with --transform=upper), then keeps SetValue from returning for N ms.
/// - with --call-delay-ms=N, three elements ("slow-element-0".."2") whose every property read takes N ms while the
///   file "&lt;flagFile&gt;.slow" exists: a provider that is slow on each call but never stalls.
/// Prints "HWND=&lt;handle&gt;" per window once it has rendered. Exits by itself after two minutes.
/// </summary>
internal static class Program
{
    private static readonly object OutputLock = new();

    private static int Main(string[] args)
    {
        string[] titles = args.Skip(1).Where(argument => !argument.StartsWith("--", StringComparison.Ordinal)).ToArray();
        if (args.Length < 2 || titles.Length == 0)
        {
            Console.Error.WriteLine("usage: StallHost <flagFile> [--ack-delay-ms=N] [--transform=upper] [--call-delay-ms=N] <title>...");
            return 1;
        }

        string flagFile = args[0];
        TimeSpan ackDelay = TimeSpan.FromMilliseconds(int.Parse(
            Option(args, "--ack-delay-ms=") ?? "0",
            CultureInfo.InvariantCulture));
        bool upperCase = Option(args, "--transform=") == "upper";
        TimeSpan callDelay = TimeSpan.FromMilliseconds(int.Parse(
            Option(args, "--call-delay-ms=") ?? "0",
            CultureInfo.InvariantCulture));
        foreach (string title in titles)
        {
            Thread thread = new(() => RunWindow(title, flagFile, ackDelay, upperCase, callDelay))
            {
                IsBackground = true,
                Name = $"StallHost {title}",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        // Backstop if the test process never cleans up; the windows run on background threads.
        Thread.Sleep(TimeSpan.FromMinutes(2));
        return 2;
    }

    private static string? Option(string[] args, string prefix) =>
        args.FirstOrDefault(argument => argument.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    private static void RunWindow(string title, string flagFile, TimeSpan ackDelay, bool upperCase, TimeSpan callDelay)
    {
        StallingNameElement stalling = new(flagFile) { Width = 160, Height = 24 };
        AutomationProperties.SetAutomationId(stalling, "stalling-element");
        ValueElement value = new(ackDelay, upperCase) { Width = 160, Height = 24 };
        AutomationProperties.SetAutomationId(value, "value-element");
        StackPanel panel = new() { Children = { stalling, value } };
        if (callDelay > TimeSpan.Zero)
        {
            for (int index = 0; index < 3; index++)
            {
                SlowElement slow = new(flagFile + ".slow", callDelay) { Width = 160, Height = 24 };
                AutomationProperties.SetAutomationId(slow, $"slow-element-{index}");
                AutomationProperties.SetName(slow, $"Slow {index}");
                panel.Children.Add(slow);
            }
        }

        Window window = new()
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
        window.Show();
        long handle = new WindowInteropHelper(window).Handle.ToInt64();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            lock (OutputLock)
            {
                Console.Out.WriteLine($"HWND={handle}");
                Console.Out.Flush();
            }
        });
        Dispatcher.Run();
    }

    private sealed class StallingNameElement(string flagFile) : FrameworkElement
    {
        public string FlagFile { get; } = flagFile;

        protected override AutomationPeer OnCreateAutomationPeer() => new StallingNamePeer(this);
    }

    private sealed class StallingNamePeer(StallingNameElement owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore()
        {
            StallWhileFlagged(((StallingNameElement)Owner).FlagFile);
            return base.GetNameCore();
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;

        protected override string GetClassNameCore() => nameof(StallingNameElement);

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;
    }

    private sealed class ValueElement(TimeSpan ackDelay, bool upperCase) : FrameworkElement
    {
        public TimeSpan AckDelay { get; } = ackDelay;
        public bool UpperCase { get; } = upperCase;
        public string Stored { get; set; } = string.Empty;

        protected override AutomationPeer OnCreateAutomationPeer() => new ValuePeer(this);
    }

    // The provider applies the write first, then holds the call open: it acknowledges late, like a provider
    // that applies a value but is slow to answer.
    private sealed class ValuePeer(ValueElement owner) : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        public string Value => ((ValueElement)Owner).Stored;

        public bool IsReadOnly => false;

        public void SetValue(string value)
        {
            ValueElement element = (ValueElement)Owner;
            element.Stored = element.UpperCase ? value.ToUpperInvariant() : value;
            BusySpin(element.AckDelay);
        }

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;

        protected override string GetClassNameCore() => nameof(ValueElement);

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;
    }

    private sealed class SlowElement(string slowFlagFile, TimeSpan callDelay) : FrameworkElement
    {
        public void Delay()
        {
            if (File.Exists(slowFlagFile)) BusySpin(callDelay);
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new SlowPeer(this);
    }

    // Every property a client reads takes a while, but none stalls past a transaction timeout.
    private sealed class SlowPeer(SlowElement owner) : FrameworkElementAutomationPeer(owner)
    {
        private T Slow<T>(T value)
        {
            ((SlowElement)Owner).Delay();
            return value;
        }

        protected override string GetNameCore() => Slow(base.GetNameCore());

        protected override string GetAutomationIdCore() => Slow(base.GetAutomationIdCore());

        protected override string GetClassNameCore() => Slow(nameof(SlowElement));

        protected override AutomationControlType GetAutomationControlTypeCore() => Slow(AutomationControlType.Custom);

        protected override bool IsControlElementCore() => Slow(true);

        protected override bool IsContentElementCore() => Slow(true);

        protected override bool IsEnabledCore() => Slow(base.IsEnabledCore());

        protected override bool IsKeyboardFocusableCore() => Slow(false);

        protected override bool HasKeyboardFocusCore() => Slow(false);

        protected override bool IsOffscreenCore() => Slow(base.IsOffscreenCore());
    }

    // Busy-spin between flag checks: a wait or sleep on an STA thread pumps messages inside the CLR, which
    // would keep the window answering instead of stalling the provider call.
    private static void StallWhileFlagged(string flagFile)
    {
        Stopwatch cap = Stopwatch.StartNew();
        while (File.Exists(flagFile) && cap.Elapsed < TimeSpan.FromSeconds(30))
            BusySpin(TimeSpan.FromMilliseconds(50));
    }

    private static void BusySpin(TimeSpan duration)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.Elapsed < duration) Thread.SpinWait(10_000);
    }
}
