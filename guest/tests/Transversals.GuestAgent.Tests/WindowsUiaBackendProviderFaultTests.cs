using System.Runtime.InteropServices;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// These seams take delegates instead of UIA types, so they run on macOS where UI Automation cannot load.
public sealed class WindowsUiaBackendProviderFaultTests
{
    [Fact]
    public void Read_that_the_provider_refuses_with_invalid_operation_yields_no_value()
    {
        string? value = WindowsUiaBackend.ReadOrNull(() => throw new InvalidOperationException("refused"));

        Assert.Null(value);
    }

    [Theory]
    [InlineData("secret")]
    [InlineData("")]
    [InlineData(null)]
    public void Successful_read_passes_the_value_through_unchanged(string? expected)
    {
        Assert.Equal(expected, WindowsUiaBackend.ReadOrNull(() => expected));
    }

    [Fact]
    public void Com_failure_during_a_read_propagates()
    {
        COMException failure = new("provider crashed", unchecked((int)0x80004005));

        COMException thrown = Assert.Throws<COMException>(() => WindowsUiaBackend.ReadOrNull(() => throw failure));

        Assert.Same(failure, thrown);
    }

    [Fact]
    public void Timed_out_write_whose_value_reads_back_exactly_succeeds()
    {
        WindowsUiaBackend.SetValueTolerant(
            () => throw new TimeoutException("not acknowledged"),
            () => "COM7",
            "COM7");
    }

    [Theory]
    [InlineData("com7")]
    [InlineData("COM7 ")]
    [InlineData("")]
    [InlineData(null)]
    public void Timed_out_write_whose_read_back_differs_rethrows_the_original_timeout(string? readBack)
    {
        TimeoutException timeout = new("not acknowledged");

        TimeoutException thrown = Assert.Throws<TimeoutException>(() =>
            WindowsUiaBackend.SetValueTolerant(() => throw timeout, () => readBack, "COM7"));

        Assert.Same(timeout, thrown);
    }

    [Fact]
    public void Timed_out_write_whose_read_back_fails_rethrows_the_original_timeout()
    {
        TimeoutException timeout = new("not acknowledged");

        TimeoutException thrown = Assert.Throws<TimeoutException>(() =>
            WindowsUiaBackend.SetValueTolerant(
                () => throw timeout,
                () => throw new InvalidOperationException("refused"),
                "COM7"));

        Assert.Same(timeout, thrown);
    }

    // The setter raises the process-wide read timeout and restores it in a finally, so the read-back may only run
    // once the setter has fully unwound. An exception filter would run before that finally.
    [Fact]
    public void Timed_out_write_is_read_back_only_after_the_setter_has_unwound()
    {
        List<string> calls = [];

        WindowsUiaBackend.SetValueTolerant(
            () =>
            {
                try
                {
                    calls.Add("set");
                    throw new TimeoutException("not acknowledged");
                }
                finally
                {
                    calls.Add("set finally");
                }
            },
            () =>
            {
                calls.Add("read");
                return "COM7";
            },
            "COM7");

        Assert.Equal(["set", "set finally", "read"], calls);
    }

    [Fact]
    public void Acknowledged_write_does_not_read_the_value_back()
    {
        int writes = 0;
        int reads = 0;

        WindowsUiaBackend.SetValueTolerant(
            () => writes++,
            () =>
            {
                reads++;
                return "COM7";
            },
            "COM7");

        Assert.Equal(1, writes);
        Assert.Equal(0, reads);
    }
}
