using System.Text.Json;
using System.Text.Json.Serialization;
using Transversals.GuestAgent.Host;

namespace Transversals.GuestAgent.Semantics;

public sealed class NdjsonProtocolHandler
{
    public const int DefaultResponseByteBudget = 3 * 1024 * 1024;
    private const int MinimumResponseByteBudget = 64 * 1024;
    private const int MaximumEnvelopeReserveBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly SemanticSession _session;
    private readonly int _responseByteBudget;
    private readonly GuestHostPorts? _ports;

    public NdjsonProtocolHandler(SemanticSession session)
        : this(session, DefaultResponseByteBudget) { }

    public NdjsonProtocolHandler(SemanticSession session, int responseByteBudget)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        if (responseByteBudget < MinimumResponseByteBudget)
            throw new ArgumentOutOfRangeException(nameof(responseByteBudget));
        _responseByteBudget = responseByteBudget;
    }

    public NdjsonProtocolHandler(
        SemanticSession session,
        GuestHostPorts ports,
        int responseByteBudget = DefaultResponseByteBudget)
        : this(session, responseByteBudget)
    {
        _ports = ports ?? throw new ArgumentNullException(nameof(ports));
    }

    /// <summary>The clock the request deadline reads (tests give it the session's).</summary>
    internal ISemanticClock Clock { get; init; } = new SystemSemanticClock();

    // Mirrors the host's request timeout (src/semantic-agent-client.ts): min(30 s + allowances, 300 s). The guest
    // ends 6 s earlier so one native call overshooting its budget still lands inside the host's limit.
    private static readonly TimeSpan HostBaseTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HostMaxTimeout = TimeSpan.FromSeconds(300);
    // Must stay above the longest UI Automation call that can start just before the deadline: one under the read
    // timeout (WindowsUiaBackend.TransactionTimeout, 4 s), measured at up to 5.36 s. Changing TransactionTimeout
    // means revisiting this. (SetValue, under the longer write timeout, starts only if 1.3 x that timeout fits.)
    private static readonly TimeSpan RequestMargin = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The request-wide budget: min(30 s + sum of allowances, 300 s) - 6 s, where a wait's allowance is its
    /// timeoutMs (10 s if absent) and any other command's is its numeric timeoutMs (0 if absent or not a number).
    /// </summary>
    // The host has two formulas (src/semantic-agent-client.ts): `execute` counts only waits' timeoutMs and `send`
    // counts every numeric timeoutMs. One formula covering both is safe only because `send` never carries a wait and
    // `execute` never puts timeoutMs on a non-wait command. If either changes, this budget could exceed the host's
    // limit for the request.
    internal static TimeSpan RequestBudget(JsonElement commands)
    {
        double allowanceMs = 0;
        if (commands.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement command in commands.EnumerateArray())
            {
                if (command.ValueKind != JsonValueKind.Object) continue;
                bool isWait = command.TryGetProperty("type", out JsonElement type) &&
                    type.ValueKind == JsonValueKind.String &&
                    string.Equals(type.GetString(), "wait", StringComparison.OrdinalIgnoreCase);
                bool numeric = command.TryGetProperty("timeoutMs", out JsonElement timeout) &&
                    timeout.ValueKind == JsonValueKind.Number && timeout.TryGetDouble(out _);
                if (numeric) allowanceMs += Math.Max(0, timeout.GetDouble());
                else if (isWait) allowanceMs += DefaultWaitTimeout.TotalMilliseconds;
            }
        }

        double hostMs = Math.Min(HostBaseTimeout.TotalMilliseconds + allowanceMs, HostMaxTimeout.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(hostMs) - RequestMargin;
    }

    public async Task<string> HandleLineAsync(string line, CancellationToken cancellationToken)
    {
        string? requestId = null;
        int commandIndex = -1;
        int commandCount = 0;
        bool commandStarted = false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new SemanticProtocolException("Request must be a JSON object.");

            requestId = ReadOptionalString(root, "id");
            if (!root.TryGetProperty("commands", out JsonElement commands) || commands.ValueKind != JsonValueKind.Array)
                throw new SemanticProtocolException("Request must contain a commands array.");

            commandCount = commands.GetArrayLength();
            if (commandCount is < 1 or > 50)
                throw new SemanticProtocolException("Request must contain between 1 and 50 commands.");
            int envelopeReserve = Math.Min(MaximumEnvelopeReserveBytes, _responseByteBudget / 8);
            int resultByteBudget = Math.Max(
                512,
                (_responseByteBudget - envelopeReserve) / Math.Max(1, commandCount));
            SemanticSnapshotBudget snapshotBudget = new(resultByteBudget);
            List<object?> results = [];
            string? lastReference = null;
            // One deadline for the whole request. A command starts only while time is left and gets at most what is
            // left (it reads the ambient scope); one that finishes keeps its result even if it ran late.
            RequestDeadline requestDeadline = new(Clock, Clock.UtcNow + RequestBudget(commands));
            foreach (JsonElement command in commands.EnumerateArray())
            {
                commandIndex++;
                if (requestDeadline.Remaining <= TimeSpan.Zero)
                    throw new SemanticRequestDeadlineException(SemanticRequestDeadlineException.DefaultMessage) { NotStarted = true };
                object? result;
                commandStarted = true;
                using (SemanticRequestScope.Begin(requestDeadline))
                {
                    result = await ExecuteAsync(command, lastReference, resultByteBudget, cancellationToken).ConfigureAwait(false);
                }
                commandStarted = false;
                if (result is SemanticNode node) result = snapshotBudget.Apply(node);
                results.Add(result);
                lastReference = ExtractReference(result) ?? lastReference;
            }

            string response = JsonSerializer.Serialize(new { id = requestId, status = "ok", results }, JsonOptions);
            if (System.Text.Encoding.UTF8.GetByteCount(response) > _responseByteBudget)
                throw new SemanticBackendException("Semantic response exceeded its UTF-8 byte budget.");
            return response;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            string code = error switch
            {
                SemanticException semantic => semantic.Code,
                JsonException => SemanticErrorCodes.InvalidRequest,
                // A host command whose target did not respond in time (e.g. window_input to a stalled window).
                TimeoutException => SemanticErrorCodes.Timeout,
                _ => SemanticErrorCodes.BackendFailure,
            };
            // A command refused before it started anything counts as not started, like one never begun.
            bool inProgress = commandStarted && error is SemanticRequestDeadlineException { NotStarted: false };
            object? details = error is SemanticRequestDeadlineException
                ? new RequestDeadlineDetails(
                    Completed: commandIndex,
                    InProgress: inProgress ? commandIndex : null,
                    NotStarted: commandCount - commandIndex - (inProgress ? 1 : 0))
                : (error as SemanticException)?.Details;
            return JsonSerializer.Serialize(new
            {
                id = requestId,
                status = "error",
                error = new { commandIndex, code, message = error.Message, details },
            }, JsonOptions);
        }
    }

    private async Task<object?> ExecuteAsync(
        JsonElement command,
        string? lastReference,
        int resultByteBudget,
        CancellationToken cancellationToken)
    {
        if (command.ValueKind != JsonValueKind.Object)
            throw new SemanticProtocolException("Each command must be a JSON object.");

        string type = ReadRequiredString(command, "type").ToLowerInvariant();
        if (HostCommands.IsHostCommand(type))
        {
            if (_ports is null)
                throw new SemanticCapabilityException($"Host command '{type}' is unavailable in this agent configuration.");
            return await HostCommands.ExecuteAsync(type, command, _ports, resultByteBudget, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
        }

        SemanticScope? scope = DeserializeOptional<SemanticScope>(command, "scope");
        switch (type)
        {
            case "snapshot":
                return scope is null
                    ? await _session.SnapshotAsync(cancellationToken).ConfigureAwait(false)
                    : await _session.SnapshotAsync(scope, cancellationToken).ConfigureAwait(false);

            case "find":
            {
                SemanticLocator locator = DeserializeRequired<SemanticLocator>(command, "locator");
                return scope is null
                    ? await _session.FindAsync(locator, cancellationToken).ConfigureAwait(false)
                    : await _session.FindAsync(locator, scope, cancellationToken).ConfigureAwait(false);
            }

            case "interact":
            {
                string reference = ResolveReference(ReadRequiredString(command, "ref"), lastReference);
                SemanticAction action = DeserializeRequired<SemanticAction>(command, "action");
                await _session.InteractAsync(reference, action, cancellationToken).ConfigureAwait(false);
                return new { reference, completed = true };
            }

            case "assert":
            {
                SemanticAssertion assertion = DeserializeRequired<SemanticAssertion>(command, "assertion");
                if (!command.TryGetProperty("locator", out _))
                {
                    string reference = ResolveReference(ReadRequiredString(command, "ref"), lastReference);
                    return await _session.AssertAsync(reference, assertion, cancellationToken).ConfigureAwait(false);
                }

                SemanticLocator locator = DeserializeRequired<SemanticLocator>(command, "locator");
                return scope is null
                    ? await _session.AssertAsync(locator, assertion, cancellationToken).ConfigureAwait(false)
                    : await _session.AssertAsync(locator, assertion, scope, cancellationToken).ConfigureAwait(false);
            }

            case "wait":
            {
                SemanticLocator locator = DeserializeRequired<SemanticLocator>(command, "locator");
                SemanticAssertion assertion = DeserializeRequired<SemanticAssertion>(command, "assertion");
                TimeSpan timeout = ReadDuration(command, "timeoutMs", TimeSpan.FromSeconds(10));
                TimeSpan interval = ReadDuration(command, "pollIntervalMs", TimeSpan.FromMilliseconds(100));
                return scope is null
                    ? await _session.WaitForAsync(locator, assertion, timeout, interval, cancellationToken).ConfigureAwait(false)
                    : await _session.WaitForAsync(locator, assertion, timeout, interval, scope, cancellationToken).ConfigureAwait(false);
            }

            default:
                throw new SemanticProtocolException($"Unknown command type '{type}'.");
        }
    }

    private static string? ExtractReference(object? result) =>
        result?.GetType().GetProperty(nameof(SemanticNode.Reference))?.GetValue(result) as string;

    private static string ResolveReference(string value, string? lastReference) => value == "$last"
        ? lastReference ?? throw new SemanticProtocolException("$last is unavailable before a reference-producing command.")
        : value;

    private static string ReadRequiredString(JsonElement owner, string property)
    {
        string? value = ReadOptionalString(owner, property);
        return string.IsNullOrWhiteSpace(value)
            ? throw new SemanticProtocolException($"'{property}' must be a non-empty string.")
            : value;
    }

    private static string? ReadOptionalString(JsonElement owner, string property)
    {
        if (!owner.TryGetProperty(property, out JsonElement value)) return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new SemanticProtocolException($"'{property}' must be a string.");
        return value.GetString();
    }

    private static T DeserializeRequired<T>(JsonElement owner, string property)
    {
        if (!owner.TryGetProperty(property, out JsonElement value))
            throw new SemanticProtocolException($"Command is missing '{property}'.");
        return value.Deserialize<T>(JsonOptions)
            ?? throw new SemanticProtocolException($"'{property}' has an invalid value.");
    }

    private static T? DeserializeOptional<T>(JsonElement owner, string property) where T : class =>
        owner.TryGetProperty(property, out JsonElement value) ? value.Deserialize<T>(JsonOptions) : null;

    private static TimeSpan ReadDuration(JsonElement owner, string property, TimeSpan fallback)
    {
        if (!owner.TryGetProperty(property, out JsonElement value)) return fallback;
        if (!value.TryGetDouble(out double milliseconds) || milliseconds < 0)
            throw new SemanticProtocolException($"'{property}' must be a non-negative number.");
        return TimeSpan.FromMilliseconds(milliseconds);
    }
}
