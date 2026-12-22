using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using static Transversals.GuestAgent.Host.Win32.NativeMethods;

namespace Transversals.GuestAgent.Semantics;

public sealed class WindowsUiaBackend : IScopedSemanticBackend, IRefreshableBackend
{
    private const int SelectionTraversalLimit = 1000;
    private readonly Dictionary<string, RegisteredElement> _elements = new(StringComparer.Ordinal);
    private long _generation;

    // UI Automation calls into a window that stalls block for as long as the stall lasts, so UIA work runs on a
    // deadline worker (TryRunWithDeadline). These bound each snapshot and each live call so one stays inside the
    // host's 30 s request limit; they do not bound a whole request, so a multi-command batch can still exceed it
    // (known limit).
    /// <summary>Deadline for building one top-level window's tree.</summary>
    internal TimeSpan WindowBudget { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Deadline for all window builds in one snapshot; windows left when it is spent are skipped.</summary>
    internal TimeSpan SnapshotBudget { get; init; } = TimeSpan.FromSeconds(22);

    /// <summary>Deadline for one live read or action on an element.</summary>
    internal TimeSpan CallBudget { get; init; } = TimeSpan.FromSeconds(8);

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
            long generation = ++_generation;
            _elements.Clear();
            Stopwatch snapshotClock = Stopwatch.StartNew();

            AutomationElement desktop = AutomationElement.RootElement;
            int remaining = scope.MaxNodes;
            HashSet<string> truncationReasons = new(StringComparer.Ordinal);
            int omittedNodes = 0;
            int buildIndex = 0;
            WindowBuild rootBuild = new(generation, buildIndex, IntPtr.Zero, remaining: 0);
            SemanticNode root = CreateNode(desktop, isTopLevel: true, rootBuild);
            root.Role = "Desktop";
            Commit(rootBuild);
            remaining--;
            bool requiresWindowMatch = scope.ProcessId is not null ||
                                       scope.WindowHandle is not null ||
                                       !string.IsNullOrWhiteSpace(scope.WindowName);
            bool matchedWindow = false;
            // Threads already found hung this snapshot: their other windows are skipped without another ping.
            HashSet<uint> hungThreads = [];
            // Set when a skipped window could have matched the scope; an unmatched scope then fails as
            // unreadable (TIMEOUT) rather than NOT_FOUND.
            bool unreadableCandidate = false;

            foreach (IntPtr hwnd in TopLevelWindowHandles(scope))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsGhostWindow(hwnd))
                {
                    unreadableCandidate |= RecordUnreadableWindow(hwnd, scope, truncationReasons, ref omittedNodes);
                    continue;
                }

                // Once the snapshot budget is spent, the remaining windows are neither pinged nor started.
                if (snapshotClock.Elapsed >= SnapshotBudget)
                {
                    unreadableCandidate |= RecordUnreadableWindow(hwnd, scope, truncationReasons, ref omittedNodes);
                    continue;
                }

                // UIA does not throw on a hung window; every call on it stalls for 10-30 s. Detect it up
                // front with a cheap ping and skip it without touching UIA.
                uint threadId = GetWindowThreadProcessId(hwnd, out _);
                WindowResponse response = hungThreads.Contains(threadId) ? WindowResponse.Hung : Ping(hwnd);
                if (response == WindowResponse.Closed) continue;
                if (response == WindowResponse.Hung)
                {
                    if (threadId != 0) hungThreads.Add(threadId);
                    unreadableCandidate |= RecordUnreadableWindow(hwnd, scope, truncationReasons, ref omittedNodes);
                    continue;
                }

                // A stall that starts after the ping would hold UIA for as long as it lasts, so the window's UIA
                // work runs on a deadline worker, within what is left of the snapshot budget. The window is built
                // into its own state, committed only if the build finishes in time, so a skipped or abandoned
                // window neither starves later windows nor leaves stale reasons or ids.
                TimeSpan snapshotLeft = SnapshotBudget - snapshotClock.Elapsed;
                WindowBuild build = new(generation, ++buildIndex, hwnd, remaining);
                bool finished;
                (WindowBuildResult Result, SemanticNode? Node) built;
                try
                {
                    finished = TryRunWithDeadline(
                        () => BuildWindow(hwnd, desktop, scope, build, cancellationToken),
                        snapshotLeft < WindowBudget ? snapshotLeft : WindowBudget,
                        cancellationToken,
                        out built);
                }
                catch (Exception error) when (IsSkippableElementError(error))
                {
                    // A window that vanished or failed after the ping, or a UIA timeout inside it (skipped once
                    // rather than per element). knownMatch: UIA confirmed the scope match before the failure.
                    // A skipped window does not count as matched.
                    unreadableCandidate |= RecordUnreadableWindow(
                        hwnd, scope, truncationReasons, ref omittedNodes, knownMatch: build.ScopeMatched);
                    continue;
                }

                if (!finished)
                {
                    // Overran its deadline: tell the abandoned worker to stop walking; its state is dropped.
                    build.Abandoned = true;
                    unreadableCandidate |= RecordUnreadableWindow(
                        hwnd, scope, truncationReasons, ref omittedNodes, knownMatch: build.ScopeMatched);
                    continue;
                }

                (WindowBuildResult result, SemanticNode? child) = built;

                if (result == WindowBuildResult.NotMatched) continue;
                if (result == WindowBuildResult.NoNodeBudget)
                {
                    matchedWindow = true;
                    truncationReasons.Add("maxNodes");
                    omittedNodes++;
                    break;
                }

                Commit(build);
                remaining = build.Remaining;
                truncationReasons.UnionWith(build.Reasons);
                omittedNodes += build.OmittedNodes;
                matchedWindow = true;
                if (child is not null) root.Children.Add(child);
            }

            if (requiresWindowMatch && !matchedWindow)
            {
                // A skipped window could have matched: report TIMEOUT (unreadable), not NOT_FOUND (absent).
                if (unreadableCandidate) throw new SemanticWindowUnreadableException();
                throw new SemanticNotFoundException("No window matched the requested scope.");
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

        try
        {
            // Fast checks on this thread; no worker is started for a closed or already hung window.
            RegisteredElement registered = LiveElement(id);
            // On overrun the worker is abandoned and the caller gets TIMEOUT, but the action may still complete
            // later (e.g. a stalled Invoke that eventually fires).
            bool finished = TryRunWithDeadline(
                () =>
                {
                    EnsureAttached(registered);
                    Act(registered.Element, action);
                    return true;
                },
                CallBudget,
                cancellationToken,
                out _);
            if (finished) return Task.CompletedTask;

            SemanticOperationTimeoutException overrun = DeadlineExceeded(CallBudget);
            // A provider that applies a value write but stalls its acknowledgement (CLE: 10-11 s) outlasts the
            // deadline before UIA's own TimeoutException, so SetValueTolerant's read-back never runs. Do one
            // bounded read-back here instead: an exact (ordinal) match counts as success, as it does there.
            // Anything else (mismatch, read failure, a second overrun) is the original TIMEOUT. Worst case is
            // about 2 x CallBudget.
            if (action.Value is not null &&
                string.Equals(action.Kind.Trim(), "value", StringComparison.OrdinalIgnoreCase) &&
                TryRunWithDeadline(
                    () => ValueApplied(() => ReadValue(registered.Element), action.Value),
                    CallBudget,
                    cancellationToken,
                    out bool applied) &&
                applied)
            {
                return Task.CompletedTask;
            }

            throw overrun;
        }
        catch (Exception error) when (error is not OperationCanceledException && error is not SemanticException)
        {
            throw Translate(error, $"UI Automation action '{action.Kind}' failed.");
        }
    }

    private static void Act(AutomationElement element, SemanticAction action)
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
    }

    private enum WindowBuildResult { NotMatched, NoNodeBudget, Built }

    // Runs on a deadline worker: touches only its arguments, never the backend's fields.
    private static (WindowBuildResult Result, SemanticNode? Node) BuildWindow(
        IntPtr hwnd,
        AutomationElement desktop,
        SemanticScope scope,
        WindowBuild build,
        CancellationToken cancellationToken)
    {
        AutomationElement window = AutomationElement.FromHandle(hwnd);
        // Zero-area windows (e.g. Parallels prl_cc_* helpers) are not in UIA's control view.
        if (IsEmpty(window.Current.BoundingRectangle)) return (WindowBuildResult.NotMatched, null);
        // A window UIA nests under another window is not top-level; the scoped handle is taken as the root
        // child whatever its UIA parent.
        if (scope.WindowHandle is null && !IsDesktopChild(window, desktop)) return (WindowBuildResult.NotMatched, null);
        if (!WindowMatches(window, scope)) return (WindowBuildResult.NotMatched, null);
        build.ScopeMatched = true;
        if (build.Remaining <= 0) return (WindowBuildResult.NoNodeBudget, null);
        return (WindowBuildResult.Built, BuildTree(window, depth: 0, scope.MaxDepth, build, cancellationToken));
    }

    private static SemanticNode? BuildTree(
        AutomationElement element,
        int depth,
        int maxDepth,
        WindowBuild build,
        CancellationToken cancellationToken)
    {
        if (build.Remaining <= 0) return null;
        cancellationToken.ThrowIfCancellationRequested();
        // A worker that recovers after its deadline stops here instead of walking on; its result is dropped.
        if (build.Abandoned) throw new OperationCanceledException("The window build was abandoned at its deadline.");

        SemanticNode node = CreateNode(element, isTopLevel: depth == 0, build);
        build.Remaining--;
        using IEnumerator<AutomationElement> children = Children(element).GetEnumerator();
        if (depth >= maxDepth)
        {
            if (TryMoveNext(children, build.Reasons))
            {
                build.Reasons.Add("maxDepth");
                build.OmittedNodes++;
            }
            return node;
        }

        while (TryMoveNext(children, build.Reasons))
        {
            if (build.Remaining <= 0)
            {
                build.Reasons.Add("maxNodes");
                build.OmittedNodes++;
                break;
            }

            SemanticNode? childNode;
            try
            {
                childNode = BuildTree(children.Current, depth + 1, maxDepth, build, cancellationToken);
            }
            catch (Exception error) when (IsSkippableWithinWindow(error))
            {
                // Only this child's own read can fail here (its children handle their own errors); any id
                // it registered is never returned, and _elements is cleared at the next snapshot.
                build.Reasons.Add("elementError");
                build.OmittedNodes++;
                continue;
            }

            if (childNode is not null) node.Children.Add(childNode);
        }

        return node;
    }

    // Re-reads one element of the current snapshot: its current properties under the same id, no children,
    // nothing registered.
    public Task<SemanticNode> ReadAsync(string backendId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // Fast checks on this thread; no worker is started for a closed or already hung window.
            RegisteredElement registered = LiveElement(backendId);
            if (!TryRunWithDeadline(
                    () =>
                    {
                        EnsureAttached(registered);
                        return ReadNode(registered.Element);
                    },
                    CallBudget,
                    cancellationToken,
                    out SemanticNode node))
            {
                throw DeadlineExceeded(CallBudget);
            }

            node.Id = backendId;
            if (registered.IsDesktopRoot) node.Role = "Desktop"; // as in the snapshot
            return Task.FromResult(node);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw Translate(error, "Could not read the UI Automation element.");
        }
    }

    private static SemanticNode CreateNode(AutomationElement element, bool isTopLevel, WindowBuild build)
    {
        SemanticNode node = ReadNode(element);
        node.Id = build.NextId();
        build.Elements[node.Id] = new RegisteredElement(
            element, build.Window, isTopLevel, new IntPtr(node.WindowHandle ?? 0));
        return node;
    }

    // Publishes a finished build's elements; called on the snapshot thread only.
    private void Commit(WindowBuild build)
    {
        foreach ((string id, RegisteredElement registered) in build.Elements) _elements[id] = registered;
    }

    // One window's tree, built (possibly on a deadline worker) into its own state. The snapshot merges it only
    // if the build finished in time, so an abandoned worker writes only into this object, which is dropped.
    private sealed class WindowBuild(long generation, int index, IntPtr window, int remaining)
    {
        private int _sequence;
        // Shared between the snapshot thread and a worker that may still be running after its deadline.
        private volatile bool _scopeMatched;
        private volatile bool _abandoned;

        public IntPtr Window { get; } = window;
        public int Remaining { get; set; } = remaining;
        public HashSet<string> Reasons { get; } = new(StringComparer.Ordinal);
        public int OmittedNodes { get; set; }
        public Dictionary<string, RegisteredElement> Elements { get; } = new(StringComparer.Ordinal);

        /// <summary>Set once UIA confirms the window matches the scope (by its UIA name, which can differ
        /// from the Win32 title), so a later failure is still reported.</summary>
        public bool ScopeMatched
        {
            get => _scopeMatched;
            set => _scopeMatched = value;
        }

        /// <summary>Set by the snapshot thread when the build overruns; the worker stops at the next node.</summary>
        public bool Abandoned
        {
            get => _abandoned;
            set => _abandoned = value;
        }

        // Unique within the snapshot: each build has its own index.
        public string NextId() => $"uia-{generation:x}-{index:x}.{_sequence++:x}-{Guid.NewGuid():N}";
    }

    /// <summary>
    /// Runs <paramref name="work"/> under a deadline (see <see cref="TryRunWithDeadline{T}"/>); on overrun throws
    /// <see cref="SemanticOperationTimeoutException"/> (TIMEOUT). Must not reference UIA types so it is callable
    /// where UIA is unavailable (tests). Not overloaded: tests find it by name.
    /// </summary>
    internal static T RunWithDeadline<T>(Func<T> work, TimeSpan budget) =>
        TryRunWithDeadline(work, budget, CancellationToken.None, out T result) ? result : throw DeadlineExceeded(budget);

    private static SemanticOperationTimeoutException DeadlineExceeded(TimeSpan budget) =>
        new($"UI Automation did not respond within {budget.TotalSeconds:0.#} s (the target may be stalled).");

    /// <summary>
    /// Runs <paramref name="work"/> on a new dedicated background thread (not the thread pool, which blocked
    /// threads would starve) and waits up to <paramref name="budget"/>. Returns true with the result if it
    /// finishes in time; a worker exception is rethrown unchanged. Returns false on overrun (a non-positive
    /// budget starts no thread) and abandons the thread: it may finish later, but it only writes into its own
    /// outcome object, which nobody reads. Throws OperationCanceledException if the token is cancelled first.
    /// A background thread does not keep the process alive.
    /// </summary>
    private static bool TryRunWithDeadline<T>(
        Func<T> work,
        TimeSpan budget,
        CancellationToken cancellationToken,
        out T result)
    {
        ArgumentNullException.ThrowIfNull(work);
        cancellationToken.ThrowIfCancellationRequested();
        result = default!;
        if (budget <= TimeSpan.Zero) return false;

        DeadlineOutcome<T> outcome = new();
        Thread worker = new(() =>
        {
            try
            {
                outcome.Result = work();
            }
            catch (Exception error)
            {
                // Caught so an abandoned worker's failure never surfaces as an unhandled exception.
                outcome.Failure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                // The caller disposes Done only after seeing it set; for an abandoned worker it never does, since
                // the worker may still set it (the finalizer frees it then).
                outcome.Done.Set();
            }
        })
        {
            IsBackground = true,
            Name = "UI Automation deadline worker",
        };
        worker.Start();

        bool completed = cancellationToken.CanBeCanceled
            ? WaitHandle.WaitAny([outcome.Done, cancellationToken.WaitHandle], budget) == 0
            : outcome.Done.WaitOne(budget);
        if (!completed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        // Done was set after the worker's writes, so they are visible here. The worker is finished with Done (a
        // Set still returning is safe: the SafeHandle is ref-counted), so it can be disposed.
        ExceptionDispatchInfo? failure = outcome.Failure;
        result = outcome.Result!;
        outcome.Done.Dispose();
        failure?.Throw();
        return true;
    }

    private sealed class DeadlineOutcome<T>
    {
        public T? Result { get; set; }
        public ExceptionDispatchInfo? Failure { get; set; }
        public ManualResetEvent Done { get; } = new(false);
    }

    private static string? ReadValue(AutomationElement element) =>
        ((ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;

    // An element registered by a snapshot: its top-level window (zero for the desktop root) and whether it is
    // that window (or the desktop root) itself.
    // OwnHandle: the element's own HWND when it is window-backed (e.g. a WinForms/VCL control), else zero.
    private sealed record RegisteredElement(AutomationElement Element, IntPtr Window, bool IsTopLevel, IntPtr OwnHandle)
    {
        public bool IsDesktopRoot => IsTopLevel && Window == IntPtr.Zero;
    }

    // Order: stale id -> window liveness (here, on the caller's thread) -> detachment (EnsureAttached, on the
    // deadline worker). UIA keeps answering for a cached element after it is removed from its parent or its
    // window closes, so read/act would silently hit a ghost.
    private RegisteredElement LiveElement(string backendId)
    {
        if (!_elements.TryGetValue(backendId, out RegisteredElement? registered))
            throw new SemanticStaleReferenceException("The UI Automation element is not in the current snapshot.");
        EnsureWindowAvailable(registered);
        return registered;
    }

    private static void EnsureWindowAvailable(RegisteredElement registered)
    {
        if (registered.Window != IntPtr.Zero)
        {
            // Neither call sends a message, so both are safe on a hung window.
            if (!IsWindow(registered.Window))
                throw new SemanticElementUnavailableException("The UI Automation element's window has closed.");
            // Fail fast instead of stalling 10-30 s in UIA (and again in the read or action that follows).
            if (IsHungAppWindow(registered.Window))
                throw new SemanticOperationTimeoutException("The UI Automation element's window is not responding.");
        }

        // A window-backed control the app destroyed while its top-level window stays open. UIA's stale proxy
        // does not report this consistently (an action can fail with a generic error), so check the HWND.
        if (registered.OwnHandle != IntPtr.Zero && !IsWindow(registered.OwnHandle))
            throw new SemanticElementUnavailableException("The UI Automation element's control has been destroyed.");
    }

    // The element is still a child of its parent (top-level window and desktop nodes are not checked).
    // FindFirst filters by the control view (the default cache request's TreeFilter); every registered element
    // was found through the control view, so while attached it is among its raw parent's control-view
    // children. Unexpected failures fail open (treated as attached), except a timeout, which propagates
    // (translated to TIMEOUT by the caller).
    private static void EnsureAttached(RegisteredElement registered)
    {
        if (registered.IsTopLevel) return;
        AutomationElement element = registered.Element;
        AutomationElement? found;
        try
        {
            AutomationElement? parent = TreeWalker.RawViewWalker.GetParent(element);
            if (parent is null) return;
            found = parent.FindFirst(
                TreeScope.Children,
                new PropertyCondition(AutomationElement.RuntimeIdProperty, element.GetRuntimeId()));
        }
        catch (ElementNotAvailableException error)
        {
            throw new SemanticElementUnavailableException("The UI Automation element is no longer available.", error);
        }
        catch (Exception error) when (error is not OperationCanceledException and not TimeoutException)
        {
            return;
        }

        if (found is null)
            throw new SemanticElementUnavailableException("The UI Automation element is no longer in its window.");
    }

    // Reads an element's properties and capabilities into a node without an id; does not touch _elements.
    private static SemanticNode ReadNode(AutomationElement element)
    {
        AutomationElement.AutomationElementInformation current = element.Current;
        SemanticNode node = new()
        {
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

    // Within a window, a UIA timeout (~10s each) is not skipped per element: it propagates so the whole
    // top-level window is skipped once, keeping it from stacking timeouts past the host's request limit.
    // (A hung window is caught earlier by Ping; this covers genuine UIA provider timeouts.)
    private static bool IsSkippableWithinWindow(Exception error) =>
        IsSkippableElementError(error) && error is not TimeoutException;

    // Advances a child walk. If the walk itself fails with a skippable error, stops walking this parent
    // and records it; children already built are kept. omittedNodes is not incremented: no node is
    // known to exist past the failure, and the count must stay a lower bound.
    private static bool TryMoveNext(IEnumerator<AutomationElement> children, HashSet<string> truncationReasons)
    {
        try
        {
            return children.MoveNext();
        }
        catch (Exception error) when (IsSkippableWithinWindow(error))
        {
            truncationReasons.Add("elementError");
            return false;
        }
    }

    // Candidate top-level windows in Z-order, prefiltered with Win32 only (no UIA, no messages). Whether a
    // candidate is a UIA desktop child is decided later, after the ping. A scoped handle is considered
    // alone: any visible root window, owned or not.
    private static List<IntPtr> TopLevelWindowHandles(SemanticScope scope)
    {
        List<IntPtr> handles = [];
        if (scope.WindowHandle is long handle)
        {
            IntPtr hwnd = new(handle);
            if (IsWindow(hwnd) && GetAncestor(hwnd, GA_ROOT) == hwnd && IsCandidate(hwnd, scope))
                handles.Add(hwnd);
            return handles;
        }

        bool Visit(IntPtr hwnd, IntPtr _)
        {
            if (IsCandidate(hwnd, scope)) handles.Add(hwnd);
            return true;
        }

        EnumWindowsProc callback = Visit;
        if (!EnumWindows(callback, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "EnumWindows failed.");
        GC.KeepAlive(callback);
        return handles;
    }

    private static bool IsCandidate(IntPtr hwnd, SemanticScope scope)
    {
        if (!IsWindowVisible(hwnd) || IsCloaked(hwnd)) return false;
        if (scope.ProcessId is int processId)
        {
            GetWindowThreadProcessId(hwnd, out uint windowProcessId);
            if (windowProcessId != (uint)processId) return false;
        }
        return true;
    }

    // UIA's own top-level rule: the window is a control-view child of the desktop. Ownership alone does
    // not decide it (e.g. VCL forms owned by the 0x0 TApplication window are still desktop children).
    private static bool IsDesktopChild(AutomationElement window, AutomationElement desktop)
    {
        AutomationElement? parent = TreeWalker.ControlViewWalker.GetParent(window);
        return parent is not null && Automation.Compare(parent, desktop);
    }

    // Whether a skipped (unread) window could have satisfied the scope, using Win32 only so it is safe on
    // a hung window. ProcessId is already prefiltered, and a scoped handle is the window itself.
    private static bool CouldMatchScope(IntPtr hwnd, SemanticScope scope) =>
        string.IsNullOrWhiteSpace(scope.WindowName) ||
        string.Equals(ReadTitleWithoutMessages(hwnd), scope.WindowName, StringComparison.OrdinalIgnoreCase);

    // Records a skipped unreadable top-level window (Ghost, hung, or failed). It counts as elementError only
    // if it could have matched the scope (knownMatch: UIA already confirmed it did); one that could not is
    // skipped silently. Returns whether it could.
    private static bool RecordUnreadableWindow(
        IntPtr hwnd,
        SemanticScope scope,
        HashSet<string> truncationReasons,
        ref int omittedNodes,
        bool knownMatch = false)
    {
        if (!knownMatch && !CouldMatchScope(hwnd, scope)) return false;
        truncationReasons.Add("elementError");
        omittedNodes++;
        return true;
    }

    // InternalGetWindowText reads the stored title without sending WM_GETTEXT to the window.
    private static string ReadTitleWithoutMessages(IntPtr hwnd)
    {
        char[] buffer = new char[1024];
        int length = InternalGetWindowText(hwnd, buffer, buffer.Length);
        return length <= 0 ? string.Empty : new string(buffer, 0, length);
    }

    // DWM shows a "Ghost" window, which belongs to dwm.exe's process, as the "(Not Responding)" stand-in
    // for a hung window. It answers the ping, but it stands for an unreadable window, so it is skipped like
    // a hung one. Its thread is dwm's, so it is not added to hungThreads. Both checks send no message to
    // the window; the process check runs only for the rare "Ghost"-class window.
    private static bool IsGhostWindow(IntPtr hwnd)
    {
        char[] buffer = new char[16];
        int length = GetClassNameW(hwnd, buffer, buffer.Length);
        if (length <= 0 || new string(buffer, 0, length) != "Ghost") return false;
        GetWindowThreadProcessId(hwnd, out uint processId);
        return processId != 0 && IsDwmProcess(processId);
    }

    // Whether a process id is the Desktop Window Manager (dwm.exe). Test seam: Windows tests replace it to
    // treat their own "Ghost"-class window as DWM's, and must restore the default afterwards.
    internal static Func<uint, bool> IsDwmProcess { get; set; } = IsDwmProcessDefault;

    private static bool IsDwmProcessDefault(uint processId)
    {
        try
        {
            using Process process = Process.GetProcessById((int)processId);
            return string.Equals(process.ProcessName, "dwm", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // The process exited or cannot be inspected: not provably DWM.
            return false;
        }
    }

    private enum WindowResponse { Responsive, Hung, Closed }

    // WM_NULL fails fast on a hung window: within 500 ms, or at once if Windows already flags it hung.
    private const uint PingTimeoutMs = 500;

    private static WindowResponse Ping(IntPtr hwnd)
    {
        if (SendMessageTimeout(
                hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG | SMTO_BLOCK, PingTimeoutMs, out _) !=
            IntPtr.Zero)
        {
            return WindowResponse.Responsive;
        }

        int error = Marshal.GetLastWin32Error();
        // On a window already flagged hung, SMTO_ABORTIFHUNG can fail with last error 0.
        if (error == ERROR_TIMEOUT || IsHungAppWindow(hwnd)) return WindowResponse.Hung;
        if (!IsWindow(hwnd)) return WindowResponse.Closed;
        // Any other failure (e.g. UIPI access denied on an elevated window) is not a hang; let UIA try,
        // under the window-level error catch.
        return WindowResponse.Responsive;
    }

    private static bool IsEmpty(System.Windows.Rect rect) => rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0;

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
