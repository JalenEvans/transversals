using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Transversals.GuestAgent.Semantics;

public sealed class WindowsUiaBackend : IScopedSemanticBackend
{
    private const int SelectionTraversalLimit = 1000;
    private readonly Dictionary<string, AutomationElement> _elements = new(StringComparer.Ordinal);
    private long _generation;
    private int _sequence;

    public Task<SemanticNode> SnapshotAsync(CancellationToken cancellationToken) =>
        SnapshotAsync(new SemanticScope(), cancellationToken);

    public Task<SemanticNode> SnapshotAsync(SemanticScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.MaxDepth is < 0 or > 64) throw new ArgumentOutOfRangeException(nameof(scope.MaxDepth));
        if (scope.MaxNodes is <= 0 or > 10_000) throw new ArgumentOutOfRangeException(nameof(scope.MaxNodes));

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _generation++;
            _sequence = 0;
            _elements.Clear();

            AutomationElement desktop = AutomationElement.RootElement;
            int remaining = scope.MaxNodes;
            HashSet<string> truncationReasons = new(StringComparer.Ordinal);
            int omittedNodes = 0;
            SemanticNode root = CreateNode(desktop);
            root.Role = "Desktop";
            remaining--;
            bool requiresWindowMatch = scope.ProcessId is not null ||
                                       scope.WindowHandle is not null ||
                                       !string.IsNullOrWhiteSpace(scope.WindowName);
            bool matchedWindow = false;

            using IEnumerator<AutomationElement> windows = Children(desktop).GetEnumerator();
            // A failure (including a timeout) while walking the desktop stops the walk; windows already
            // built are kept.
            while (TryMoveNext(windows, IsSkippableElementError, truncationReasons))
            {
                AutomationElement window = windows.Current;
                cancellationToken.ThrowIfCancellationRequested();
                SemanticNode? child;
                // The window is built against its own budget and truncation state, committed only if it
                // succeeds, so a skipped window neither starves later windows nor leaves stale reasons.
                int remainingBeforeWindow = remaining;
                HashSet<string> windowReasons = new(StringComparer.Ordinal);
                int windowOmittedNodes = 0;
                try
                {
                    if (!WindowMatches(window, scope)) continue;
                    if (remaining <= 0)
                    {
                        matchedWindow = true;
                        truncationReasons.Add("maxNodes");
                        omittedNodes++;
                        break;
                    }

                    child = BuildTree(
                        window,
                        depth: 0,
                        scope.MaxDepth,
                        ref remaining,
                        windowReasons,
                        ref windowOmittedNodes,
                        cancellationToken);
                }
                catch (Exception error) when (IsSkippableElementError(error))
                {
                    // Timeouts inside the window propagate to here, so a hung window costs one timeout,
                    // not one per element. A skipped window does not count as matched.
                    remaining = remainingBeforeWindow;
                    truncationReasons.Add("elementError");
                    omittedNodes++;
                    continue;
                }

                truncationReasons.UnionWith(windowReasons);
                omittedNodes += windowOmittedNodes;
                matchedWindow = true;
                if (child is not null) root.Children.Add(child);
            }

            if (requiresWindowMatch && !matchedWindow)
            {
                throw new SemanticNotFoundException(truncationReasons.Contains("elementError")
                    ? "No readable window matched the requested scope; some windows could not be read."
                    : "No window matched the requested scope.");
            }

            if (scope.WindowLocator is not null)
            {
                SemanticNode windowIndex = new() { Id = "window-index", Role = "Desktop" };
                windowIndex.Children.AddRange(root.Children.Select(WithoutDescendants));
                SemanticNode selected = new SemanticResolver().Resolve(windowIndex, scope.WindowLocator);
                SemanticNode selectedTree = root.Children.Single(node => node.Id == selected.Id);
                root.Children = [selectedTree];
            }

            if (truncationReasons.Count > 0)
            {
                root.Truncation = new SemanticTruncation
                {
                    Reasons = truncationReasons.ToList(),
                    IncludedNodes = CountNodes(root),
                    OmittedNodesAtLeast = omittedNodes,
                };
            }

            return Task.FromResult(root);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw Translate(error, "Could not capture the UI Automation snapshot.");
        }
    }

    public Task InteractAsync(string id, SemanticAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_elements.TryGetValue(id, out AutomationElement? element))
            throw new SemanticStaleReferenceException("The UI Automation element is not in the current snapshot.");

        try
        {
            switch (action.Kind.Trim().ToLowerInvariant())
            {
                case "invoke":
                    Pattern<InvokePattern>(element, InvokePattern.Pattern, "Invoke").Invoke();
                    break;
                case "value":
                {
                    if (action.Value is null) throw new SemanticProtocolException("Value actions require a value.");
                    ValuePattern valuePattern = Pattern<ValuePattern>(element, ValuePattern.Pattern, "Value");
                    SetValueTolerant(
                        () => valuePattern.SetValue(action.Value),
                        () => valuePattern.Current.Value,
                        action.Value);
                    break;
                }
                case "focus":
                    element.SetFocus();
                    break;
                case "toggle":
                    Pattern<TogglePattern>(element, TogglePattern.Pattern, "Toggle").Toggle();
                    break;
                case "select":
                    Select(element, action.Value);
                    break;
                case "expand":
                    Pattern<ExpandCollapsePattern>(element, ExpandCollapsePattern.Pattern, "Expand").Expand();
                    break;
                case "collapse":
                    Pattern<ExpandCollapsePattern>(element, ExpandCollapsePattern.Pattern, "Expand").Collapse();
                    break;
                case "scroll":
                    Scroll(element, action.Value);
                    break;
                case "scrollintoview":
                    Pattern<ScrollItemPattern>(element, ScrollItemPattern.Pattern, "ScrollIntoView").ScrollIntoView();
                    break;
                case "close":
                    Pattern<WindowPattern>(element, WindowPattern.Pattern, "Window").Close();
                    break;
                case "minimize":
                {
                    WindowPattern window = Pattern<WindowPattern>(element, WindowPattern.Pattern, "Window");
                    if (!window.Current.CanMinimize)
                        throw new SemanticCapabilityException("The window cannot be minimized.");
                    window.SetWindowVisualState(WindowVisualState.Minimized);
                    break;
                }
                case "maximize":
                {
                    WindowPattern window = Pattern<WindowPattern>(element, WindowPattern.Pattern, "Window");
                    if (!window.Current.CanMaximize)
                        throw new SemanticCapabilityException("The window cannot be maximized.");
                    window.SetWindowVisualState(WindowVisualState.Maximized);
                    break;
                }
                case "restore":
                    Pattern<WindowPattern>(element, WindowPattern.Pattern, "Window")
                        .SetWindowVisualState(WindowVisualState.Normal);
                    break;
                default:
                    throw new SemanticCapabilityException($"Unknown semantic action '{action.Kind}'.");
            }

            return Task.CompletedTask;
        }
        catch (Exception error) when (error is not OperationCanceledException && error is not SemanticException)
        {
            throw Translate(error, $"UI Automation action '{action.Kind}' failed.");
        }
    }

    private SemanticNode? BuildTree(
        AutomationElement element,
        int depth,
        int maxDepth,
        ref int remaining,
        HashSet<string> truncationReasons,
        ref int omittedNodes,
        CancellationToken cancellationToken)
    {
        if (remaining <= 0) return null;
        cancellationToken.ThrowIfCancellationRequested();

        SemanticNode node = CreateNode(element);
        remaining--;
        using IEnumerator<AutomationElement> children = Children(element).GetEnumerator();
        if (depth >= maxDepth)
        {
            if (TryMoveNext(children, IsSkippableWithinWindow, truncationReasons))
            {
                truncationReasons.Add("maxDepth");
                omittedNodes++;
            }
            return node;
        }

        while (TryMoveNext(children, IsSkippableWithinWindow, truncationReasons))
        {
            if (remaining <= 0)
            {
                truncationReasons.Add("maxNodes");
                omittedNodes++;
                break;
            }

            SemanticNode? childNode;
            try
            {
                childNode = BuildTree(
                    children.Current,
                    depth + 1,
                    maxDepth,
                    ref remaining,
                    truncationReasons,
                    ref omittedNodes,
                    cancellationToken);
            }
            catch (Exception error) when (IsSkippableWithinWindow(error))
            {
                // Only this child's own read can fail here (its children handle their own errors); any
                // id it registered is never returned, and _elements is cleared at the next snapshot.
                truncationReasons.Add("elementError");
                omittedNodes++;
                continue;
            }

            if (childNode is not null) node.Children.Add(childNode);
        }

        return node;
    }

    private SemanticNode CreateNode(AutomationElement element)
    {
        AutomationElement.AutomationElementInformation current = element.Current;
        string id = $"uia-{_generation:x}-{_sequence++:x}-{Guid.NewGuid():N}";
        _elements[id] = element;

        SemanticNode node = new()
        {
            Id = id,
            Role = Role(current.ControlType),
            Name = EmptyToNull(current.Name),
            AutomationId = EmptyToNull(current.AutomationId),
            ClassName = EmptyToNull(current.ClassName),
            ProcessId = current.ProcessId,
            WindowHandle = current.NativeWindowHandle == 0 ? null : current.NativeWindowHandle,
            IsEnabled = current.IsEnabled,
            IsOffscreen = current.IsOffscreen,
            HasKeyboardFocus = current.HasKeyboardFocus,
        };

        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object? valuePattern))
        {
            node.Value = EmptyToNull(ReadOrNull(() => ((ValuePattern)valuePattern).Current.Value));
            node.Capabilities.Add("Value");
        }

        if (element.TryGetCurrentPattern(TextPattern.Pattern, out object? textPattern))
        {
            string? text = ReadOrNull(() => ((TextPattern)textPattern).DocumentRange.GetText(4096))?.TrimEnd('\r', '\n');
            node.Text = EmptyToNull(text);
        }

        AddCapability<InvokePattern>(element, InvokePattern.Pattern, "Invoke", node);
        AddCapability<TogglePattern>(element, TogglePattern.Pattern, "Toggle", node);
        AddCapability<SelectionItemPattern>(element, SelectionItemPattern.Pattern, "Select", node);
        AddCapability<SelectionPattern>(element, SelectionPattern.Pattern, "Select", node);
        AddCapability<ExpandCollapsePattern>(element, ExpandCollapsePattern.Pattern, "Expand", node);
        AddCapability<ScrollPattern>(element, ScrollPattern.Pattern, "Scroll", node);
        AddCapability<ScrollItemPattern>(element, ScrollItemPattern.Pattern, "ScrollIntoView", node);
        AddCapability<WindowPattern>(element, WindowPattern.Pattern, "Window", node);
        if (current.IsKeyboardFocusable) node.Capabilities.Add("Focus");

        return node;
    }

    private static void AddCapability<T>(
        AutomationElement element,
        AutomationPattern pattern,
        string capability,
        SemanticNode node)
    {
        if (element.TryGetCurrentPattern(pattern, out _) && !node.Capabilities.Contains(capability))
            node.Capabilities.Add(capability);
    }

    // Some providers (e.g. DevExpress password edits) expose Value/Text patterns but refuse the read
    // with InvalidOperationException. Treat that as "no readable content" so one node cannot fail the
    // whole snapshot. ElementNotAvailableException (ELEMENT_UNAVAILABLE) and COMException derive from
    // SystemException, not InvalidOperationException, so both still propagate.
    // Internal for tests; must not reference UIA types so it is callable where UIA is unavailable.
    internal static string? ReadOrNull(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // Some providers (e.g. DevExpress edits) apply the write but never acknowledge it, so UIA times out
    // afterwards. On timeout, read the value back: if it equals what was written, the write succeeded.
    // Otherwise the exception filter is false and the original TimeoutException propagates unchanged.
    // Internal for tests; must not reference UIA types so it is callable where UIA is unavailable.
    internal static void SetValueTolerant(Action set, Func<string?> read, string expected)
    {
        try
        {
            set();
        }
        catch (TimeoutException) when (ValueApplied(read, expected))
        {
        }
    }

    // Any read failure means "not confirmed".
    private static bool ValueApplied(Func<string?> read, string expected)
    {
        try
        {
            return string.Equals(read(), expected, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static T Pattern<T>(AutomationElement element, AutomationPattern pattern, string capability)
    {
        if (!element.TryGetCurrentPattern(pattern, out object? implementation) || implementation is not T typed)
            throw new SemanticCapabilityException($"The element does not expose the '{capability}' UI Automation pattern.");
        return typed;
    }

    private static void Scroll(AutomationElement element, string? direction)
    {
        (bool vertical, ScrollAmount amount) = direction?.Trim().ToLowerInvariant() switch
        {
            "up" => (true, ScrollAmount.SmallDecrement),
            "down" => (true, ScrollAmount.SmallIncrement),
            "pageup" => (true, ScrollAmount.LargeDecrement),
            "pagedown" => (true, ScrollAmount.LargeIncrement),
            "left" => (false, ScrollAmount.SmallDecrement),
            "right" => (false, ScrollAmount.SmallIncrement),
            "pageleft" => (false, ScrollAmount.LargeDecrement),
            "pageright" => (false, ScrollAmount.LargeIncrement),
            _ => throw new SemanticProtocolException(
                "Scroll actions require a value of up, down, left, right, pageup, pagedown, pageleft, or pageright."),
        };

        ScrollPattern scroll = Pattern<ScrollPattern>(element, ScrollPattern.Pattern, "Scroll");
        if (vertical ? !scroll.Current.VerticallyScrollable : !scroll.Current.HorizontallyScrollable)
            throw new SemanticCapabilityException(
                $"The element is not {(vertical ? "vertically" : "horizontally")} scrollable.");

        if (vertical)
            scroll.Scroll(ScrollAmount.NoAmount, amount);
        else
            scroll.Scroll(amount, ScrollAmount.NoAmount);
    }

    private static void Select(AutomationElement element, string? requestedValue)
    {
        if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? direct))
        {
            ((SelectionItemPattern)direct).Select();
            return;
        }

        if (string.IsNullOrWhiteSpace(requestedValue))
            throw new SemanticCapabilityException("Selecting from a container requires a semantic value.");

        List<(SelectionItemPattern Pattern, SemanticCandidateSummary Summary)> matches = [];
        Stack<AutomationElement> pending = new(Children(element).Reverse());
        int visited = 0;
        while (pending.Count > 0 &&
               visited < SelectionTraversalLimit &&
               matches.Count < SemanticLimits.AmbiguousCandidateSummaries)
        {
            AutomationElement candidate = pending.Pop();
            visited++;
            AutomationElement.AutomationElementInformation current = candidate.Current;
            if ((string.Equals(current.Name?.Trim(), requestedValue.Trim(), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(current.AutomationId?.Trim(), requestedValue.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                candidate.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? pattern) &&
                pattern is SelectionItemPattern selectionItem)
            {
                matches.Add((selectionItem, CandidateSummary(candidate, current)));
            }

            foreach (AutomationElement child in Children(candidate).Reverse()) pending.Push(child);
        }

        bool traversalComplete = pending.Count == 0;
        int selected = ContainerSelectionResolver.ResolveUnique(
            matches.Select(match => match.Summary).ToList(),
            traversalComplete,
            requestedValue);
        matches[selected].Pattern.Select();
    }

    private static SemanticCandidateSummary CandidateSummary(
        AutomationElement element,
        AutomationElement.AutomationElementInformation current)
    {
        string? text = null;
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out object? pattern) && pattern is TextPattern textPattern)
            text = EmptyToNull(ReadOrNull(() => textPattern.DocumentRange.GetText(4096))?.TrimEnd('\r', '\n'));
        return new SemanticCandidateSummary(
            null,
            Role(current.ControlType),
            EmptyToNull(current.Name),
            text,
            EmptyToNull(current.AutomationId));
    }

    // Errors a single element can raise while it is read or walked (it vanished, its provider failed or
    // timed out). The snapshot skips that element and reports "elementError" instead of failing whole.
    private static bool IsSkippableElementError(Exception error) =>
        error is InvalidOperationException or COMException or TimeoutException or ElementNotAvailableException;

    // Within a window, a timeout (~10s each) is not skipped per element: it propagates so the whole
    // top-level window is skipped once, keeping a hung window from stacking timeouts past the host's
    // request limit.
    private static bool IsSkippableWithinWindow(Exception error) =>
        IsSkippableElementError(error) && error is not TimeoutException;

    // Advances a child walk. If the walk itself fails with a skippable error, stops walking this parent
    // and records it; children already built are kept. omittedNodes is not incremented: no node is
    // known to exist past the failure, and the count must stay a lower bound.
    private static bool TryMoveNext(
        IEnumerator<AutomationElement> children,
        Func<Exception, bool> isSkippable,
        HashSet<string> truncationReasons)
    {
        try
        {
            return children.MoveNext();
        }
        catch (Exception error) when (isSkippable(error))
        {
            truncationReasons.Add("elementError");
            return false;
        }
    }

    private static IEnumerable<AutomationElement> Children(AutomationElement parent)
    {
        TreeWalker walker = TreeWalker.ControlViewWalker;
        AutomationElement? child = walker.GetFirstChild(parent);
        while (child is not null)
        {
            yield return child;
            child = walker.GetNextSibling(child);
        }
    }

    private static bool WindowMatches(AutomationElement element, SemanticScope scope)
    {
        AutomationElement.AutomationElementInformation current = element.Current;
        if (scope.ProcessId is int processId && current.ProcessId != processId) return false;
        if (scope.WindowHandle is long windowHandle && current.NativeWindowHandle != windowHandle) return false;
        return string.IsNullOrWhiteSpace(scope.WindowName) ||
               string.Equals(current.Name, scope.WindowName, StringComparison.OrdinalIgnoreCase);
    }

    private static string Role(ControlType controlType)
    {
        const string prefix = "ControlType.";
        string name = controlType.ProgrammaticName;
        return name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name;
    }

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static int CountNodes(SemanticNode root)
    {
        int count = 0;
        Stack<SemanticNode> pending = new();
        pending.Push(root);
        while (pending.Count > 0)
        {
            SemanticNode node = pending.Pop();
            count++;
            foreach (SemanticNode child in node.Children) pending.Push(child);
        }
        return count;
    }

    private static SemanticNode WithoutDescendants(SemanticNode source) => new()
    {
        Id = source.Id,
        Role = source.Role,
        Name = source.Name,
        AutomationId = source.AutomationId,
        ClassName = source.ClassName,
        ProcessId = source.ProcessId,
        WindowHandle = source.WindowHandle,
        IsEnabled = source.IsEnabled,
        IsOffscreen = source.IsOffscreen,
        HasKeyboardFocus = source.HasKeyboardFocus,
        Value = source.Value,
        Text = source.Text,
        Capabilities = [.. source.Capabilities],
    };

    internal static SemanticException Translate(Exception error, string message) => error switch
    {
        SemanticException semantic => semantic,
        ElementNotAvailableException => new SemanticElementUnavailableException(message, error),
        UnauthorizedAccessException => new SemanticAccessException(message, error),
        TimeoutException => new SemanticOperationTimeoutException(message, error),
        _ => new SemanticBackendException(message, error),
    };
}
