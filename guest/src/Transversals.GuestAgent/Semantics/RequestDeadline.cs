using System.Text.Json.Serialization;

namespace Transversals.GuestAgent.Semantics;

/// <summary>The point in time by which the current request's command must finish, read from a clock.</summary>
internal sealed class RequestDeadline
{
    private readonly ISemanticClock _clock;

    public RequestDeadline(ISemanticClock clock, DateTimeOffset at)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        At = at;
    }

    public DateTimeOffset At { get; }

    /// <summary>Time left before the deadline; zero or negative once it has passed.</summary>
    public TimeSpan Remaining => At - _clock.UtcNow;

    /// <summary>
    /// The smaller of an operation's own limit and the time left (never negative), and whether the request's
    /// deadline is the binding one (then running out means SemanticRequestDeadlineException, not the operation's
    /// own timeout). With no deadline the own limit applies.
    /// </summary>
    public static (TimeSpan Limit, bool RequestBound) Cap(RequestDeadline? deadline, TimeSpan own)
    {
        if (deadline is null) return (own, false);
        TimeSpan left = deadline.Remaining;
        if (left >= own) return (own, false);
        return (left > TimeSpan.Zero ? left : TimeSpan.Zero, true);
    }
}

/// <summary>
/// The ambient request deadline for the current logical call (AsyncLocal), so sessions and backends can read it
/// without a parameter. <see cref="Begin"/> sets it until the returned scope is disposed.
/// </summary>
internal static class SemanticRequestScope
{
    private static readonly AsyncLocal<RequestDeadline?> Ambient = new();

    public static RequestDeadline? Current => Ambient.Value;

    public static IDisposable Begin(RequestDeadline deadline)
    {
        ArgumentNullException.ThrowIfNull(deadline);
        RequestDeadline? previous = Ambient.Value;
        Ambient.Value = deadline;
        return new Scope(previous);
    }

    private sealed class Scope(RequestDeadline? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Ambient.Value = previous;
        }
    }
}

/// <summary>The request-wide deadline (not an operation's own budget) is why the command stopped (TIMEOUT).</summary>
public sealed class SemanticRequestDeadlineException : SemanticException
{
    public SemanticRequestDeadlineException(string message, Exception? innerException = null)
        : base(SemanticErrorCodes.Timeout, message, innerException) { }

    /// <summary>
    /// The command was refused before the command had any effect (no time for it), so it is reported as not
    /// started (inProgress null) rather than cut short.
    /// </summary>
    public bool NotStarted { get; init; }

    internal const string DefaultMessage =
        "The request ran out of time: the host's limit for this request was about to pass.";
}

/// <summary>TIMEOUT details for a batch the request deadline ended. inProgress is always written (null: none).</summary>
internal sealed record RequestDeadlineDetails(
    int Completed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? InProgress,
    int NotStarted)
{
    [JsonPropertyOrder(-1)]
    public string Reason => "request_deadline";
}
