using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Transversals.GuestAgent.Host.Win32;
using Transversals.GuestAgent.Semantics;
using Transversals.GuestAgent.WindowsTests.UiaHarness;

namespace Transversals.GuestAgent.WindowsTests;

// Typing into a window that has stopped answering must fail fast with a TIMEOUT that says nothing was queued,
// instead of posting every character into a dead window and reporting success. (A hang that starts part-way
// through the text is covered by the TypeTextCore tests on macOS; reproducing it here would need a native window
// that stops pumping after N messages.)
public sealed class TypeTextUnresponsiveTests
{
    [Fact]
    public void T53_typing_into_a_hung_window_fails_fast_as_a_timeout_with_nothing_queued()
    {
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => new UIElement[] { new TextBox { Width = 160 } });
        host.Hang();
        WindowsWindowMessenger messenger = new();

        Stopwatch clock = Stopwatch.StartNew();
        SemanticOperationTimeoutException error = Assert.Throws<SemanticOperationTimeoutException>(() =>
            messenger.TypeText(host.WindowHandle, "hello world"));
        clock.Stop();

        Assert.Equal("TIMEOUT", error.Code);
        JsonElement details = JsonSerializer.SerializeToElement(
            error.Details,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Equal("input_target_unresponsive", details.GetProperty("reason").GetString());
        Assert.Equal(0, details.GetProperty("charactersQueued").GetInt32());
        // Windows' own definition of hung: flagged hung after ~5 s without pumping, or the ping's own 5 s wait.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(7), $"Typing took {clock.Elapsed.TotalSeconds:0.0} s to fail.");
    }

    // A window that is only briefly busy is not hung: the responsiveness check waits for it (up to Windows'
    // 5 s) instead of failing typing that would have worked.
    [Fact]
    public void T55_typing_into_a_window_that_is_busy_for_a_moment_waits_and_types_everything()
    {
        const string Text = "hello world";
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => []);
        long parent = host.ShowNativeWindow("TransversalsTypeTarget", $"{host.Title} type target");
        long edit = host.ShowNativeEdit(parent);
        host.BlockFor(TimeSpan.FromSeconds(1.5));

        new WindowsWindowMessenger().TypeText(edit, Text);

        Assert.True(
            SpinWait.SpinUntil(() => ReadText(edit) == Text, TimeSpan.FromSeconds(5)),
            $"The edit ended with '{ReadText(edit)}'.");
    }

    private static string ReadText(long handle)
    {
        StringBuilder buffer = new(256);
        GetWindowTextW(new IntPtr(handle), buffer, buffer.Capacity);
        return buffer.ToString();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int maxCount);

    // Guard: a responsive window is typed into as before.
    [Fact]
    public void T54_typing_into_a_responsive_window_still_succeeds()
    {
        const string Text = "hello world";
        using StaWpfWindowHost host = StaWpfWindowHost.Show(() => []);
        long parent = host.ShowNativeWindow("TransversalsTypeTarget", $"{host.Title} type target");
        long edit = host.ShowNativeEdit(parent);

        new WindowsWindowMessenger().TypeText(edit, Text);

        Assert.True(
            SpinWait.SpinUntil(() => ReadText(edit) == Text, TimeSpan.FromSeconds(5)),
            $"The edit ended with '{ReadText(edit)}'.");
    }
}
