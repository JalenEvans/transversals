using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Host;

/// <summary>
/// Validates and dispatches host-level protocol commands (hello, exec, screenshot, input, windows, capture_window,
/// window_input).
/// </summary>
internal static class HostCommands
{
    internal const int DefaultExecTimeoutMs = 30_000;
    internal const int MaxExecTimeoutMs = 120_000;
    internal const int MaxScriptLength = 8_192;
    internal const int MaxOutputBytes = 65_536;
    internal const int DefaultMaxLongEdge = 1_568;
    internal const int MinMaxLongEdge = 320;
    internal const int MaxMaxLongEdge = 3_840;
    internal const int MaxTypeTextLength = 16_384;
    internal const int MaxChordKeys = 6;

    public static bool IsHostCommand(string type) =>
        type is "hello" or "exec" or "screenshot" or "input" or "windows" or "capture_window" or "window_input";

    public static async Task<object?> ExecuteAsync(
        string type,
        JsonElement command,
        GuestHostPorts ports,
        int resultByteBudget,
        JsonSerializerOptions jsonOptions,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (type)
        {
            case "hello":
                return new
                {
                    agentVersion = ports.Info.AgentVersion,
                    protocolVersion = ports.Info.ProtocolVersion,
                    sessionId = ports.Info.SessionId,
                    interactiveSession = ports.Info.IsInteractiveSession,
                    missingNativeFiles = ports.Info.MissingNativeFiles,
                };

            case "exec":
                return await ExecAsync(command, ports.Process, cancellationToken).ConfigureAwait(false);

            case "screenshot":
                return Screenshot(command, ports.Screen, resultByteBudget, jsonOptions);

            case "input":
                return Input(command, ports.Input, ports.Screen);

            case "windows":
                return Windows(command, ports.Windows);

            case "capture_window":
                return CaptureWindow(command, ports.WindowCapture, resultByteBudget, jsonOptions);

            case "window_input":
                return WindowInput(command, ports.WindowMessenger);

            default:
                throw new InvalidOperationException($"'{type}' is not a host command.");
        }
    }

    private static async Task<ExecResult> ExecAsync(JsonElement command, IProcessRunner runner, CancellationToken cancellationToken)
    {
        string? script = ReadOptionalString(command, "script");
        if (string.IsNullOrEmpty(script))
            throw new SemanticProtocolException("exec: 'script' must be a non-empty string.");
        if (script.Length > MaxScriptLength)
            throw new SemanticProtocolException($"exec: 'script' must be at most {MaxScriptLength} characters.");

        int timeoutMs = ReadOptionalInt32(command, "timeoutMs", "exec") ?? DefaultExecTimeoutMs;
        if (timeoutMs is < 1 or > MaxExecTimeoutMs)
            throw new SemanticProtocolException($"exec: 'timeoutMs' must be between 1 and {MaxExecTimeoutMs}.");

        // Capped at what the request has left; a timeout on that shortened limit is the request's TIMEOUT, one on
        // the command's own timeout is its normal timedOut result.
        (TimeSpan limit, bool requestBound) =
            RequestDeadline.Cap(SemanticRequestScope.Current, TimeSpan.FromMilliseconds(timeoutMs));
        if (limit <= TimeSpan.Zero)
            throw new SemanticRequestDeadlineException(SemanticRequestDeadlineException.DefaultMessage) { NotStarted = true };
        ProcessRunResult run = await runner
            .RunPowerShellAsync(new ProcessRunRequest(script, limit, MaxOutputBytes), cancellationToken)
            .ConfigureAwait(false);
        if (run.TimedOut && requestBound)
            throw new SemanticRequestDeadlineException(SemanticRequestDeadlineException.DefaultMessage);
        return new ExecResult
        {
            ExitCode = run.ExitCode,
            Stdout = run.Stdout,
            Stderr = run.Stderr,
            StdoutTruncated = run.StdoutTruncated,
            StderrTruncated = run.StderrTruncated,
            TimedOut = run.TimedOut,
        };
    }

    private static ScreenshotResult Screenshot(
        JsonElement command,
        IScreenCapture screen,
        int resultByteBudget,
        JsonSerializerOptions jsonOptions)
    {
        int maxLongEdge = ReadOptionalInt32(command, "maxLongEdge", "screenshot") ?? DefaultMaxLongEdge;
        if (maxLongEdge is < MinMaxLongEdge or > MaxMaxLongEdge)
            throw new SemanticProtocolException(
                $"screenshot: 'maxLongEdge' must be between {MinMaxLongEdge} and {MaxMaxLongEdge}.");

        // The source rect lets clients map image pixels back to virtual-screen coordinates.
        ScreenBounds source = screen.VirtualScreen;
        return FitToByteBudget(
            maxLongEdge,
            edge =>
            {
                CapturedImage image = screen.Capture(edge);
                return new ScreenshotResult
                {
                    Width = image.Width,
                    Height = image.Height,
                    Screen = new ScreenRect
                    {
                        Left = source.Left,
                        Top = source.Top,
                        Width = source.Width,
                        Height = source.Height,
                    },
                    Data = Convert.ToBase64String(image.Png),
                };
            },
            "Screenshot",
            resultByteBudget,
            jsonOptions);
    }

    private static CaptureWindowResult CaptureWindow(
        JsonElement command,
        IWindowCapture capture,
        int resultByteBudget,
        JsonSerializerOptions jsonOptions)
    {
        long handle = ReadRequiredHandle(command, "capture_window");
        int maxLongEdge = ReadOptionalInt32(command, "maxLongEdge", "capture_window") ?? DefaultMaxLongEdge;
        if (maxLongEdge is < MinMaxLongEdge or > MaxMaxLongEdge)
            throw new SemanticProtocolException(
                $"capture_window: 'maxLongEdge' must be between {MinMaxLongEdge} and {MaxMaxLongEdge}.");

        // The client size lets clients map image pixels back to window client coordinates (window_input click).
        return FitToByteBudget(
            maxLongEdge,
            edge =>
            {
                WindowCaptureResult captured = capture.Capture(handle, edge)
                    ?? throw new SemanticNotFoundException($"capture_window: no window with handle {handle}.");
                return new CaptureWindowResult
                {
                    Width = captured.Image.Width,
                    Height = captured.Image.Height,
                    Client = new ClientSize { Width = captured.ClientWidth, Height = captured.ClientHeight },
                    Data = Convert.ToBase64String(captured.Image.Png),
                };
            },
            "Window capture",
            resultByteBudget,
            jsonOptions);
    }

    /// <summary>
    /// Builds an image result at <paramref name="maxLongEdge"/>, halving the edge (floor <see cref="MinMaxLongEdge"/>)
    /// until the serialized result fits <paramref name="resultByteBudget"/>.
    /// </summary>
    private static T FitToByteBudget<T>(
        int maxLongEdge,
        Func<int, T> build,
        string label,
        int resultByteBudget,
        JsonSerializerOptions jsonOptions)
    {
        int edge = maxLongEdge;
        while (true)
        {
            T result = build(edge);
            int bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(result, jsonOptions));
            if (bytes <= resultByteBudget) return result;
            if (edge <= MinMaxLongEdge)
                throw new SemanticBackendException(
                    $"{label} exceeded the {resultByteBudget}-byte result budget even at maxLongEdge {MinMaxLongEdge}.");
            edge = Math.Max(MinMaxLongEdge, edge / 2);
        }
    }

    private static object WindowInput(JsonElement command, IWindowMessenger messenger)
    {
        long handle = ReadRequiredHandle(command, "window_input");
        string action = ReadRequiredAction(command, "window_input");

        // Validate every argument before touching the window, then check existence once, then dispatch.
        Action send;
        switch (action)
        {
            case "settext":
            {
                string? text = ReadOptionalString(command, "text");
                if (text is null || text.Length > MaxTypeTextLength)
                    throw new SemanticProtocolException(
                        $"window_input settext: 'text' must be a string of 0 to {MaxTypeTextLength} characters.");
                send = () => messenger.SetText(handle, text);
                break;
            }

            case "type":
            {
                string? text = ReadOptionalString(command, "text");
                if (text is null || text.Length is < 1 or > MaxTypeTextLength)
                    throw new SemanticProtocolException(
                        $"window_input type: 'text' must be a string of 1 to {MaxTypeTextLength} characters.");
                send = () => messenger.TypeText(handle, text);
                break;
            }

            case "keys":
            {
                string keys = ReadOptionalString(command, "keys")
                    ?? throw new SemanticProtocolException("window_input keys: 'keys' must be a string such as \"ctrl+s\".");
                string[] chord = keys.Split('+').Select(key => key.Trim().ToLowerInvariant()).ToArray();
                if (chord.Length is < 1 or > MaxChordKeys)
                    throw new SemanticProtocolException($"window_input keys: a chord must contain 1 to {MaxChordKeys} keys.");
                foreach (string key in chord)
                {
                    if (key.Length == 0 || !messenger.IsKnownKey(key))
                        throw new SemanticProtocolException($"window_input keys: unknown key '{key}' in chord '{keys}'.");
                }
                send = () => messenger.SendChord(handle, chord);
                break;
            }

            case "click":
            {
                int? x = ReadOptionalInt32(command, "x", "window_input click");
                int? y = ReadOptionalInt32(command, "y", "window_input click");
                if (x.HasValue != y.HasValue)
                    throw new SemanticProtocolException("window_input click: 'x' and 'y' must be given together or not at all.");
                if (x < 0 || y < 0)
                    throw new SemanticProtocolException("window_input click: 'x' and 'y' must be non-negative client coordinates.");

                string? button = ReadOptionalString(command, "button")?.ToLowerInvariant();
                MouseButton mouseButton = (button ?? "left") switch
                {
                    "left" => MouseButton.Left,
                    "right" => MouseButton.Right,
                    _ => throw new SemanticProtocolException("window_input click: 'button' must be 'left' or 'right'."),
                };
                bool isDouble = ReadOptionalBoolean(command, "double", "window_input click") ?? false;
                if (x is null && (mouseButton != MouseButton.Left || isDouble))
                    throw new SemanticProtocolException(
                        "window_input click: without 'x' and 'y' only a left single click (BM_CLICK) is supported.");
                send = () => messenger.Click(handle, x, y, mouseButton, isDouble);
                break;
            }

            default:
                throw new SemanticProtocolException(
                    $"window_input: unsupported action '{action}'. Expected settext, type, keys, or click.");
        }

        if (!messenger.Exists(handle))
            throw new SemanticNotFoundException($"window_input: no window with handle {handle}.");
        // Windows would silently drop the messages (UIPI); refuse before sending anything.
        if (messenger.IsElevatedTarget(handle))
            throw new SemanticElevatedTargetException(SemanticElevatedTargetException.WindowMessage);
        send();
        return new { completed = true };
    }

    private static long ReadRequiredHandle(JsonElement command, string commandName)
    {
        if (!command.TryGetProperty("handle", out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt64(out long handle) ||
            handle <= 0)
            throw new SemanticProtocolException($"{commandName}: 'handle' must be a positive integer.");
        return handle;
    }

    private static object Input(JsonElement command, IInputSender input, IScreenCapture screen)
    {
        string action = ReadRequiredAction(command, "input");
        switch (action)
        {
            case "type":
            {
                string? text = ReadOptionalString(command, "text");
                if (text is null || text.Length is < 1 or > MaxTypeTextLength)
                    throw new SemanticProtocolException(
                        $"input type: 'text' must be a string of 1 to {MaxTypeTextLength} characters.");
                input.TypeText(text);
                break;
            }

            case "keys":
            {
                string keys = ReadOptionalString(command, "keys")
                    ?? throw new SemanticProtocolException("input keys: 'keys' must be a string such as \"ctrl+s\".");
                string[] chord = keys.Split('+').Select(key => key.Trim().ToLowerInvariant()).ToArray();
                if (chord.Length is < 1 or > MaxChordKeys)
                    throw new SemanticProtocolException($"input keys: a chord must contain 1 to {MaxChordKeys} keys.");
                foreach (string key in chord)
                {
                    if (key.Length == 0 || !input.IsKnownKey(key))
                        throw new SemanticProtocolException($"input keys: unknown key '{key}' in chord '{keys}'.");
                }
                input.SendChord(chord);
                break;
            }

            case "click":
            {
                int x = ReadRequiredInt32(command, "x", "input click");
                int y = ReadRequiredInt32(command, "y", "input click");
                ScreenBounds bounds = screen.VirtualScreen;
                if (x < bounds.Left || x >= bounds.Left + bounds.Width || y < bounds.Top || y >= bounds.Top + bounds.Height)
                    throw new SemanticProtocolException(
                        $"input click: ({x}, {y}) is outside the virtual screen " +
                        $"({bounds.Left}, {bounds.Top}, {bounds.Width}x{bounds.Height}).");

                string button = ReadOptionalString(command, "button")?.ToLowerInvariant() ?? "left";
                MouseButton mouseButton = button switch
                {
                    "left" => MouseButton.Left,
                    "right" => MouseButton.Right,
                    _ => throw new SemanticProtocolException("input click: 'button' must be 'left' or 'right'."),
                };
                bool isDouble = ReadOptionalBoolean(command, "double", "input click") ?? false;
                input.Click(x, y, mouseButton, isDouble);
                break;
            }

            default:
                throw new SemanticProtocolException($"input: unsupported action '{action}'. Expected type, keys, or click.");
        }

        return new { completed = true };
    }

    private static object Windows(JsonElement command, IWindowManager windows)
    {
        string action = ReadRequiredAction(command, "windows");
        switch (action)
        {
            case "list":
                return new
                {
                    windows = windows.List().Select(window => new
                    {
                        handle = window.Handle,
                        title = window.Title,
                        processId = window.ProcessId,
                        processName = window.ProcessName,
                        isForeground = window.IsForeground,
                    }).ToArray(),
                };

            case "focus":
            {
                long handle = ReadRequiredHandle(command, "windows focus");
                if (!windows.Focus(handle))
                    throw new SemanticNotFoundException($"windows focus: no window with handle {handle}.");
                return new { completed = true };
            }

            default:
                throw new SemanticProtocolException($"windows: unsupported action '{action}'. Expected list or focus.");
        }
    }

    private static string ReadRequiredAction(JsonElement command, string commandName)
    {
        string? action = ReadOptionalString(command, "action");
        return string.IsNullOrWhiteSpace(action)
            ? throw new SemanticProtocolException($"{commandName}: 'action' must be a non-empty string.")
            : action.ToLowerInvariant();
    }

    private static string? ReadOptionalString(JsonElement owner, string property)
    {
        if (!owner.TryGetProperty(property, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new SemanticProtocolException($"'{property}' must be a string.");
        return value.GetString();
    }

    private static int? ReadOptionalInt32(JsonElement owner, string property, string commandName)
    {
        if (!owner.TryGetProperty(property, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
            throw new SemanticProtocolException($"{commandName}: '{property}' must be an integer.");
        return result;
    }

    private static int ReadRequiredInt32(JsonElement owner, string property, string commandName) =>
        ReadOptionalInt32(owner, property, commandName)
        ?? throw new SemanticProtocolException($"{commandName}: '{property}' is required.");

    private static bool? ReadOptionalBoolean(JsonElement owner, string property, string commandName)
    {
        if (!owner.TryGetProperty(property, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new SemanticProtocolException($"{commandName}: '{property}' must be a boolean."),
        };
    }

    private sealed class ExecResult
    {
        /// <summary>Always serialized, as explicit null when the process timed out or was killed.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public int? ExitCode { get; init; }

        public string Stdout { get; init; } = string.Empty;
        public string Stderr { get; init; } = string.Empty;
        public bool StdoutTruncated { get; init; }
        public bool StderrTruncated { get; init; }
        public bool TimedOut { get; init; }
    }

    private sealed class ScreenshotResult
    {
        public string MimeType { get; init; } = "image/png";
        public int Width { get; init; }
        public int Height { get; init; }
        public ScreenRect Screen { get; init; } = new();
        public string Data { get; init; } = string.Empty;
    }

    private sealed class CaptureWindowResult
    {
        public string MimeType { get; init; } = "image/png";
        public int Width { get; init; }
        public int Height { get; init; }
        public ClientSize Client { get; init; } = new();
        public string Data { get; init; } = string.Empty;
    }

    private sealed class ClientSize
    {
        public int Width { get; init; }
        public int Height { get; init; }
    }

    private sealed class ScreenRect
    {
        public int Left { get; init; }
        public int Top { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
    }
}
