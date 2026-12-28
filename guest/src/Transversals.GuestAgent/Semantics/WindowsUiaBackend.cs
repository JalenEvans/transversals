using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Transversals.GuestAgent.Host.Win32;
using static Transversals.GuestAgent.Host.Win32.NativeMethods;

namespace Transversals.GuestAgent.Semantics;

public sealed class WindowsUiaBackend : IScopedSemanticBackend, IRefreshableBackend, IDisposable
{
    private const int SelectionTraversalLimit = 1000;
    private static readonly IReadOnlyDictionary<string, object> NoElements = new Dictionary<string, object>();

    // The current snapshot's RegisteredElements by id; releases their native elements when replaced or disposed.
    private readonly UiaElementRegistry _registry = new(ReleaseRegistered);
    private readonly object _gate = new();
    private MtaWorker? _worker;
    private bool _disposed;

    // Created, warmed, and used only on the worker thread.
    private IUIAutomation6? _client;
    private long _generation;
    private int _valueReadBackCount;

    // The native client bounds every call into a provider itself (ConnectionTimeout, TransactionTimeout), so a
    // stalled provider fails the call with a timeout instead of holding it. Those two timeouts are PROCESS-WIDE:
    // the last value set, through any client, applies to every client, element and pattern in the process. So
    // there is one client, and every UI Automation call in the agent must stay on the single worker thread;
    // otherwise a call elsewhere could run under a value write's longer timeout. The budgets below are cooperative:
    // they are checked before each native call, so one can be overrun by at most one call. The whole request is
    // bounded separately (RequestDeadline).
    /// <summary>Budget for building one top-level window's tree.</summary>
    internal TimeSpan WindowBudget { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Budget for all window builds in one snapshot; windows left when it is spent are skipped.</summary>
    internal TimeSpan SnapshotBudget { get; init; } = TimeSpan.FromSeconds(22);

    /// <summary>Native client limit for connecting to a provider.</summary>
    internal TimeSpan ConnectionTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Native client limit for one call into a provider (reads, snapshots, and actions).</summary>
    internal TimeSpan TransactionTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Native limit for one value write; in force only while SetValue runs (see SetValueWithWriteTimeout).</summary>
    internal TimeSpan WriteTransactionTimeout { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Budget for one live read or action, checked before each native call (a call already started runs to its
    /// native timeout, see <see cref="NativeWorstCase"/>). A value write's SetValue starts within it; the
    /// confirmation after a write timeout (the wait and one read-back) is not under this budget but is capped by
    /// the request deadline. Worst case without a request deadline: LiveCallBudget + 1.3 x WriteTransactionTimeout +
    /// TransactionTimeout + 1.3 x TransactionTimeout.
    /// </summary>
    internal TimeSpan LiveCallBudget { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Budgeting factor. Measured: the native client reports UIA_E_TIMEOUT after about 1.2-1.3 x its timeout
    /// (SetValue at 12 s: 13.98-15.38 s, one outlier of 17.1 s; a read at 4 s: at most 5.36 s; a connection-bound
    /// call: 1.2-1.3 x ConnectionTimeout). The few calls that run past it are absorbed by the request margin
    /// (NdjsonProtocolHandler.RequestMargin).
    /// </summary>
    internal const double NativeTimeoutOvershoot = 1.3;

    /// <summary>The length to budget for one native UI Automation call with this timeout.</summary>
    internal static TimeSpan NativeWorstCase(TimeSpan timeout) => timeout * NativeTimeoutOvershoot;

    /// <summary>How many post-timeout value read-backs this backend has made (for tests).</summary>
    internal int ValueReadBackCount => Volatile.Read(ref _valueReadBackCount);

    public Task<SemanticNode> SnapshotAsync(CancellationToken cancellationToken) =>
        SnapshotAsync(new SemanticScope(), cancellationToken);

    public Task<SemanticNode> SnapshotAsync(SemanticScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.MaxDepth is < 0 or > 64) throw new ArgumentOutOfRangeException(nameof(scope.MaxDepth));
        if (scope.MaxNodes is <= 0 or > 10_000) throw new ArgumentOutOfRangeException(nameof(scope.MaxNodes));
        // The request deadline is ambient (AsyncLocal) and does not flow to the worker thread: capture it here.
        RequestDeadline? request = SemanticRequestScope.Current;
        return RunOnClientThread(() => Snapshot(scope, request, cancellationToken), cancellationToken);
    }

    // Re-reads one element of the current snapshot: its current properties under the same id, no children,
    // nothing registered.
    public Task<SemanticNode> ReadAsync(string backendId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequestDeadline? request = SemanticRequestScope.Current; // captured before the worker thread (see SnapshotAsync)
        return RunOnClientThread(() => Read(backendId, request), cancellationToken);
    }

    public Task InteractAsync(string id, SemanticAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        RequestDeadline? request = SemanticRequestScope.Current; // captured before the worker thread (see SnapshotAsync)
        return RunOnClientThread(
            () =>
            {
                Interact(id, action, request);
                return true;
            },
            cancellationToken);
    }

    /// <summary>Releases the held native elements and client and ends the worker thread.</summary>
    public void Dispose()
    {
        MtaWorker? worker;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            worker = _worker;
        }

        // Queued after any work already accepted, so nothing still running uses a released element.
        if (worker is null || !worker.TryPost(ReleaseNativeState)) ReleaseNativeState();
        worker?.Dispose();
    }

    private Task<T> RunOnClientThread<T>(Func<T> work, CancellationToken cancellationToken)
    {
        MtaWorker worker;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            worker = _worker ??= new MtaWorker("UI Automation client");
        }

        return worker.InvokeAsync(work, cancellationToken);
    }

    // Every operation gets the client from here before its first UI Automation call. Creating it sets the
    // (process-wide) timeouts, so after a failed restore dropped it (SetValueWithWriteTimeout) no call runs before
    // the read timeout is back in force.
    private IUIAutomation6 Client => _client ??= CreateClient();

    private const int ClassNotRegistered = unchecked((int)0x80040154); // REGDB_E_CLASSNOTREG

    private IUIAutomation6 CreateClient()
    {
        // IUIAutomation6 (and so settable timeouts) needs Windows 10 version 1809 or later. Report an older
        // system as an unsupported capability rather than a cast failure (BACKEND_FAILURE).
        object instance;
        try
        {
            instance = new CUIAutomation8();
        }
        catch (COMException error) when (error.HResult == ClassNotRegistered)
        {
            throw UnsupportedWindowsVersion();
        }

        if (instance is not IUIAutomation6 client)
        {
            ReleaseQuietly(instance);
            throw UnsupportedWindowsVersion();
        }

        client.ConnectionTimeout = Milliseconds(ConnectionTimeout);
        client.TransactionTimeout = Milliseconds(TransactionTimeout);
        // As the managed client did: pattern calls do not move focus (the 'focus' action still calls SetFocus).
        client.AutoSetFocus = 0;
        // A cold client's first calls can fail (E_FAIL) when made concurrently; warm it here, on the thread that
        // created it, before anything else uses it.
        ReleaseQuietly(client.GetRootElement());
        return client;
    }

    private static SemanticCapabilityException UnsupportedWindowsVersion() =>
        new("UI Automation semantics require Windows 10 version 1809 or later (IUIAutomation6 is not available).");

    private static uint Milliseconds(TimeSpan timeout) =>
        (uint)Math.Clamp(Math.Ceiling(timeout.TotalMilliseconds), 1, uint.MaxValue);

    private void ReleaseNativeState()
    {
        _registry.Dispose();
        DropClient();
    }

    private void DropClient()
    {
        ReleaseQuietly(_client);
        _client = null;
    }

    private SemanticNode Snapshot(SemanticScope scope, RequestDeadline? request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long generation = ++_generation;
        // The previous snapshot's ids stop resolving as soon as a new snapshot starts, even if it fails.
        _registry.Replace(NoElements);
        Dictionary<string, object> published = new(StringComparer.Ordinal);
        bool registered = false;
        try
        {
            IUIAutomation6 client = Client;
            Stopwatch snapshotClock = Stopwatch.StartNew();

            IUIAutomationElement desktop = client.GetRootElement();
            int remaining = scope.MaxNodes;
            HashSet<string> truncationReasons = new(StringComparer.Ordinal);
            int omittedNodes = 0;
            int buildIndex = 0;
            WindowBuild rootBuild = new(generation, buildIndex, IntPtr.Zero, remaining: 0, budget: TimeSpan.MaxValue);
            SemanticNode root = CreateNode(desktop, isTopLevel: true, rootBuild);
            root.Role = "Desktop";
            Commit(rootBuild, published);
            remaining--;
            bool requiresWindowMatch = scope.ProcessId is not null ||
                                       scope.WindowHandle is not null ||
                                       !string.IsNullOrWhiteSpace(scope.WindowName);
            bool matchedWindow = false;
            // Threads already found hung this snapshot: their other windows are skipped without another ping.
            HashSet<uint> hungThreads = [];
            // Skipped windows that could have matched the scope: an unmatched scope then fails as unreadable
            // (TIMEOUT), or as ELEVATED_TARGET if every one was elevated, rather than NOT_FOUND.
            int elevatedCandidates = 0;
            int unreadableCandidates = 0;
            // Elevation by process id, read once per snapshot.
            Dictionary<uint, bool> elevatedProcesses = [];

            foreach (IntPtr hwnd in TopLevelWindowHandles(scope))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsGhostWindow(hwnd))
                {
                    if (RecordUnreadableWindow(hwnd, scope, truncationReasons, ref omittedNodes)) unreadableCandidates++;
                    continue;
                }

                // A window of a process above the agent's integrity level cannot be read (UIPI). Checked before the
                // ping, so no message is sent to it; it is skipped and reported like an unreadable window.
                uint threadId = GetWindowThreadProcessId(hwnd, out uint processId);
                if (!elevatedProcesses.TryGetValue(processId, out bool elevated))
                {
                    elevated = ProcessIntegrity.IsElevated(processId);
                    elevatedProcesses[processId] = elevated;
                }

                if (elevated)
                {
                    if (RecordUnreadableWindow(hwnd, scope, truncationReasons, ref omittedNodes)) elevatedCandidates++;
                    continue;
                }

                // Once the snapshot budget is spent, the remaining windows are neither pinged nor read.
                // Also capped at what the request has left: windows past it are skipped the same way.
                TimeSpan snapshotLeft = SnapshotBudget - snapshotClock.Elapsed;
                if (request is not null && request.Remaining < snapshotLeft) snapshotLeft = request.Remaining;
                if (snapshotLeft <= TimeSpan.Zero)
                {
                    if (RecordUnreadableWindow(hwnd, scope, truncationReasons, ref omittedNodes)) unreadableCandidates++;
                    continue;
                }

                // A hung window makes every UIA call on it wait out the native timeouts. Detect it up front with a
                // cheap ping and skip it without touching UIA.
                // Any other ping failure (e.g. UIPI) counts as responsive: UIA tries, under the window-level catch.
                WindowPing.Response response =
                    hungThreads.Contains(threadId) ? WindowPing.Response.Hung : WindowPing.Send(hwnd);
                if (response == WindowPing.Response.Closed) continue;
                if (response == WindowPing.Response.Hung)
                {
                    if (threadId != 0) hungThreads.Add(threadId);
                    if (RecordUnreadableWindow(hwnd, scope, truncationReasons, ref omittedNodes)) unreadableCandidates++;
                    continue;
                }

                // The window is built into its own state, committed only if the build finishes, within what is
                // left of the snapshot budget. A window that fails or runs out of budget is dropped whole (its
                // elements released), so it leaves neither stale reasons nor ids.
                WindowBuild build = new(
                    generation,
                    ++buildIndex,
                    hwnd,
                    remaining,
                    snapshotLeft < WindowBudget ? snapshotLeft : WindowBudget);
                (WindowBuildResult Result, SemanticNode? Node) built;
                try
                {
                    built = BuildWindow(client, hwnd, desktop, scope, build, cancellationToken);
                }
                catch (Exception error) when (error is WindowBudgetExceededException || IsSkippableElementError(error))
                {
                    // Out of budget, a window that vanished or failed after the ping, or a UIA timeout inside it
                    // (skipped once rather than per element). knownMatch: UIA confirmed the scope match before the
                    // failure. A skipped window does not count as matched.
                    ReleaseElements(build);
                    if (RecordUnreadableWindow(
                            hwnd, scope, truncationReasons, ref omittedNodes, knownMatch: build.ScopeMatched))
                    {
                        unreadableCandidates++;
                    }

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

                Commit(build, published);
                remaining = build.Remaining;
                truncationReasons.UnionWith(build.Reasons);
                omittedNodes += build.OmittedNodes;
                matchedWindow = true;
                if (child is not null) root.Children.Add(child);
            }

            if (requiresWindowMatch && !matchedWindow)
            {
                // A skipped window could have matched: report it as unreadable (or elevated), not NOT_FOUND.
                if (elevatedCandidates + unreadableCandidates > 0)
                {
                    // The request has run out of time: report that, not the windows it left unread, as the reason.
                    if (request is not null && request.Remaining <= TimeSpan.Zero)
                        throw new SemanticRequestDeadlineException(SemanticRequestDeadlineException.DefaultMessage);
                    throw UnreadableScopeError(elevatedCandidates, unreadableCandidates);
                }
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

            _registry.Replace(published);
            registered = true;
            return root;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw Translate(error, "Could not capture the UI Automation snapshot.");
        }
        finally
        {
            if (!registered)
            {
                foreach (object element in published.Values) ReleaseQuietly(element);
            }
        }
    }

    private SemanticNode Read(string backendId, RequestDeadline? request)
    {
        try
        {
            Deadline deadline = LiveDeadline(request);
            // Window checks first: no UIA call is made for a closed or already hung window.
            RegisteredElement registered = LiveElement(backendId);
            EnsureAttached(registered, Client, deadline);
            SemanticNode node = ReadNode(registered.Element, deadline);
            node.Id = backendId;
            if (registered.IsDesktopRoot) node.Role = "Desktop"; // as in the snapshot
            return node;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw Translate(error, "Could not read the UI Automation element.");
        }
    }

    // A stalled action fails with TIMEOUT at the native timeout, but the provider may still complete it later
    // (e.g. a stalled Invoke that eventually fires).
    private void Interact(string id, SemanticAction action, RequestDeadline? request)
    {
        try
        {
            Deadline deadline = LiveDeadline(request);
            // A value write the request has no time for is refused before anything else, so nothing is sent to the
            // provider. Checked again just before SetValue (see WriteValue).
            if (string.Equals(action.Kind?.Trim(), "value", StringComparison.OrdinalIgnoreCase))
                EnsureTimeForValueWrite(request);
            // Window checks first: no UIA call is made for a closed or already hung window.
            RegisteredElement registered = LiveElement(id);
            EnsureAttached(registered, Client, deadline);
            Act(registered, action, deadline);
        }
        catch (Exception error) when (error is not OperationCanceledException && error is not SemanticException)
        {
            throw Translate(error, $"UI Automation action '{action.Kind}' failed.");
        }
    }

    // The live budget, capped at what the request has left; if that is the binding limit, running out is the
    // request's TIMEOUT.
    private Deadline LiveDeadline(RequestDeadline? request)
    {
        (TimeSpan limit, bool requestBound) = RequestDeadline.Cap(request, LiveCallBudget);
        if (requestBound)
        {
            return new Deadline(
                limit,
                () => new SemanticRequestDeadlineException(SemanticRequestDeadlineException.DefaultMessage),
                request);
        }

        TimeSpan budget = LiveCallBudget;
        return new Deadline(budget, request: request, expired: () => new SemanticOperationTimeoutException(
            $"UI Automation did not respond within {budget.TotalSeconds:0.#} s (the target may be slow or stalled)."));
    }

    private void Act(RegisteredElement registered, SemanticAction action, Deadline deadline)
    {
        IUIAutomationElement element = registered.Element;
        switch (action.Kind.Trim().ToLowerInvariant())
        {
            case "invoke":
            {
                IUIAutomationInvokePattern invoke =
                    Pattern<IUIAutomationInvokePattern>(element, UIA_PatternIds.UIA_InvokePatternId, "Invoke", deadline);
                deadline.Call(invoke.Invoke);
                break;
            }
            case "value":
            {
                if (action.Value is null) throw new SemanticProtocolException("Value actions require a value.");
                WriteValue(registered, action.Value, deadline);
                break;
            }
            case "focus":
                deadline.Call(element.SetFocus);
                break;
            case "toggle":
            {
                IUIAutomationTogglePattern toggle =
                    Pattern<IUIAutomationTogglePattern>(element, UIA_PatternIds.UIA_TogglePatternId, "Toggle", deadline);
                deadline.Call(toggle.Toggle);
                break;
            }
            case "select":
                Select(element, action.Value, Client, deadline);
                break;
            case "expand":
            {
                IUIAutomationExpandCollapsePattern expand = Pattern<IUIAutomationExpandCollapsePattern>(
                    element, UIA_PatternIds.UIA_ExpandCollapsePatternId, "Expand", deadline);
                deadline.Call(expand.Expand);
                break;
            }
            case "collapse":
            {
                IUIAutomationExpandCollapsePattern collapse = Pattern<IUIAutomationExpandCollapsePattern>(
                    element, UIA_PatternIds.UIA_ExpandCollapsePatternId, "Expand", deadline);
                deadline.Call(collapse.Collapse);
                break;
            }
            case "scroll":
                Scroll(element, action.Value, deadline);
                break;
            case "scrollintoview":
            {
                IUIAutomationScrollItemPattern scrollItem = Pattern<IUIAutomationScrollItemPattern>(
                    element, UIA_PatternIds.UIA_ScrollItemPatternId, "ScrollIntoView", deadline);
                deadline.Call(scrollItem.ScrollIntoView);
                break;
            }
            case "close":
            {
                IUIAutomationWindowPattern window =
                    Pattern<IUIAutomationWindowPattern>(element, UIA_PatternIds.UIA_WindowPatternId, "Window", deadline);
                deadline.Call(window.Close);
                break;
            }
            case "minimize":
            {
                IUIAutomationWindowPattern window =
                    Pattern<IUIAutomationWindowPattern>(element, UIA_PatternIds.UIA_WindowPatternId, "Window", deadline);
                if (deadline.Call(() => window.CurrentCanMinimize) == 0)
                    throw new SemanticCapabilityException("The window cannot be minimized.");
                deadline.Call(() => window.SetWindowVisualState(WindowVisualState.WindowVisualState_Minimized));
                break;
            }
            case "maximize":
            {
                IUIAutomationWindowPattern window =
                    Pattern<IUIAutomationWindowPattern>(element, UIA_PatternIds.UIA_WindowPatternId, "Window", deadline);
                if (deadline.Call(() => window.CurrentCanMaximize) == 0)
                    throw new SemanticCapabilityException("The window cannot be maximized.");
                deadline.Call(() => window.SetWindowVisualState(WindowVisualState.WindowVisualState_Maximized));
                break;
            }
            case "restore":
            {
                IUIAutomationWindowPattern window =
                    Pattern<IUIAutomationWindowPattern>(element, UIA_PatternIds.UIA_WindowPatternId, "Window", deadline);
                deadline.Call(() => window.SetWindowVisualState(WindowVisualState.WindowVisualState_Normal));
                break;
            }
            default:
                throw new SemanticCapabilityException($"Unknown semantic action '{action.Kind}'.");
        }
    }

    // SetValue starts only if the request has time for its worst case, so the request never cuts it off part way;
    // otherwise nothing is written (not started). The confirmation is capped separately (WriteValue).
    private void EnsureTimeForValueWrite(RequestDeadline? request)
    {
        if (request is not null && request.Remaining < NativeWorstCase(WriteTransactionTimeout))
            throw new SemanticRequestDeadlineException(
                "The request does not have enough time left for the value write; nothing was written.") { NotStarted = true };
    }

    // Only SetValue runs under the longer write timeout (it lets a late acknowledgement succeed); getting the
    // pattern before it and the read-back after it run under the read timeout, on the same pattern. If the write
    // times out, one read-back decides it (see SetValueTolerant). Every call up to and including SetValue starts
    // only within the live budget. The confirmation is capped by the request deadline instead: the wait leaves
    // room for the read-back, which starts only if its worst case fits; if the request runs out first, the
    // write's outcome is unknown and the result is a request deadline timeout (in progress).
    private void WriteValue(RegisteredElement registered, string expected, Deadline deadline)
    {
        RequestDeadline? request = deadline.Request;
        bool confirmationCut = false;
        IUIAutomationValuePattern valuePattern = Pattern<IUIAutomationValuePattern>(
            registered.Element, UIA_PatternIds.UIA_ValuePatternId, "Value", deadline);
        deadline.Check();
        EnsureTimeForValueWrite(request); // again: the time left has shrunk since the start
        try
        {
            SetValueTolerant(
                () => SetValueWithWriteTimeout(registered, valuePattern, expected),
                () =>
                {
                    // The read timeout could not be restored: a read-back would run under the write timeout, so
                    // the write stays unconfirmed (its original timeout).
                    if (_client is null) return null;

                    // The window's thread is usually still inside SetValue, and a read-back would queue behind it
                    // and use up its own timeout. Give the window a chance to finish first; read back either way.
                    WaitForWindowToAnswer(
                        registered.OwnHandle != IntPtr.Zero ? registered.OwnHandle : registered.Window,
                        ConfirmationWaitCap(TransactionTimeout, request?.Remaining));
                    if (request is not null && request.Remaining < NativeWorstCase(TransactionTimeout))
                    {
                        // A throw here would count as "not confirmed" (ValueApplied); the catch below reports it.
                        confirmationCut = true;
                        return null;
                    }

                    Interlocked.Increment(ref _valueReadBackCount);
                    return valuePattern.CurrentValue;
                },
                expected);
        }
        catch (Exception error) when (confirmationCut)
        {
            throw new SemanticRequestDeadlineException(
                "The request ran out of time before the value write could be confirmed; the write may have applied.",
                error);
        }
    }

    // Raises the process-wide transaction timeout for SetValue alone. A change applies at once to elements and
    // patterns already obtained, in both directions, and costs microseconds. The restore is in a finally, so it
    // has run before SetValueTolerant's catch body waits or reads back.
    private void SetValueWithWriteTimeout(
        RegisteredElement registered,
        IUIAutomationValuePattern valuePattern,
        string value)
    {
        IUIAutomation6 client = Client;
        try
        {
            client.TransactionTimeout = Milliseconds(WriteTransactionTimeout);
            try
            {
                valuePattern.SetValue(value);
            }
            catch (Exception error) when (ControlWentAway(error, registered.OwnHandle, registered.Window, IsWindow))
            {
                // Only around SetValue: a failure before it wrote nothing.
                throw new SemanticElementUnavailableException(
                    "The control went away during the value write; the write may have applied.", error);
            }
        }
        finally
        {
            try
            {
                client.TransactionTimeout = Milliseconds(TransactionTimeout);
            }
            catch (Exception)
            {
                // Never go on under the write timeout: without a client, this write is not read back, and the next
                // operation creates a new one, which sets the read timeout again or fails. The write's own result
                // stands: replacing it with this error would report an applied write as failed.
                DropClient();
            }
        }
    }

    // Whether a failed SetValue means the control went away while handling it (e.g. an app that closes an editor as
    // soon as it has the text), rather than rejected the write. Decided by whether its window still exists, since
    // the error varies by provider: its own window, or the top-level one if it has none. A timeout is not decided
    // here; the read-back is. Internal for tests; must not reference UIA types.
    internal static bool ControlWentAway(
        Exception error,
        IntPtr ownWindow,
        IntPtr topWindow,
        Func<IntPtr, bool> windowExists)
    {
        if (error is SemanticException || UiaErrorTranslator.IsTimeout(error)) return false;
        if (UiaErrorTranslator.IsElementUnavailable(error)) return true;
        IntPtr window = ownWindow != IntPtr.Zero ? ownWindow : topWindow;
        return window != IntPtr.Zero && !windowExists(window);
    }

    // How long to wait for the window after a timed-out write: at most one read timeout, leaving room in what the
    // request has left for the read-back's worst case plus slack for the wait's own overshoot.
    internal static TimeSpan ConfirmationWaitCap(TimeSpan transactionTimeout, TimeSpan? remaining)
    {
        if (remaining is not TimeSpan left) return transactionTimeout;
        TimeSpan cap = left - (NativeWorstCase(transactionTimeout) + ConfirmationSlack);
        if (cap <= TimeSpan.Zero) return TimeSpan.Zero;
        return cap < transactionTimeout ? cap : transactionTimeout;
    }

    private static readonly TimeSpan ConfirmationSlack = TimeSpan.FromSeconds(0.3);

    // Waits, up to the cap, for the window's thread to answer a WM_NULL, which it cannot while a call holds it.
    // Not WindowPing: SMTO_ABORTIFHUNG gives up at once on a window Windows already flags hung, the usual state
    // after a write timeout. Without it the wait lasts until the window recovers or the cap passes. Best effort.
    internal static void WaitForWindowToAnswer(IntPtr hwnd, TimeSpan cap)
    {
        if (hwnd == IntPtr.Zero || cap <= TimeSpan.Zero) return;
        _ = SendMessageTimeout(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_BLOCK, Milliseconds(cap), out _);
    }

    private enum WindowBuildResult { NotMatched, NoNodeBudget, Built }

    // Touches only its arguments, never the backend's fields. The window budget is checked before each native
    // call, so a window overruns it by at most one call.
    private static (WindowBuildResult Result, SemanticNode? Node) BuildWindow(
        IUIAutomation6 client,
        IntPtr hwnd,
        IUIAutomationElement desktop,
        SemanticScope scope,
        WindowBuild build,
        CancellationToken cancellationToken)
    {
        Deadline deadline = build.Deadline;
        IUIAutomationElement window = deadline.Call(() => client.ElementFromHandle(hwnd));
        bool kept = false;
        try
        {
            // Zero-area windows (e.g. Parallels prl_cc_* helpers) are not in UIA's control view.
            if (IsEmpty(deadline.Call(() => window.CurrentBoundingRectangle))) return (WindowBuildResult.NotMatched, null);
            // A window UIA nests under another window is not top-level; the scoped handle is taken as the root
            // child whatever its UIA parent.
            if (scope.WindowHandle is null && !IsDesktopChild(client, window, desktop, deadline))
                return (WindowBuildResult.NotMatched, null);
            if (!WindowMatches(hwnd, window, scope, deadline)) return (WindowBuildResult.NotMatched, null);
            build.ScopeMatched = true;
            if (build.Remaining <= 0) return (WindowBuildResult.NoNodeBudget, null);
            IUIAutomationTreeWalker walker = deadline.Call(() => client.ControlViewWalker);
            // From here the window element is registered by BuildTree (or released with the build on failure).
            kept = true;
            return (WindowBuildResult.Built, BuildTree(walker, window, depth: 0, scope.MaxDepth, build, cancellationToken));
        }
        finally
        {
            // Not matched, or failed before the walk: nothing registered it.
            if (!kept) ReleaseQuietly(window);
        }
    }

    private static SemanticNode? BuildTree(
        IUIAutomationTreeWalker walker,
        IUIAutomationElement element,
        int depth,
        int maxDepth,
        WindowBuild build,
        CancellationToken cancellationToken)
    {
        if (build.Remaining <= 0) return null;
        cancellationToken.ThrowIfCancellationRequested();

        SemanticNode node = CreateNode(element, isTopLevel: depth == 0, build);
        build.Remaining--;
        using IEnumerator<IUIAutomationElement> children = Children(walker, element, build.Deadline).GetEnumerator();
        if (depth >= maxDepth)
        {
            if (TryMoveNext(children, build.Reasons))
            {
                build.Reasons.Add("maxDepth");
                build.OmittedNodes++;
                ReleaseQuietly(children.Current); // the walk stops here
            }
            return node;
        }

        while (TryMoveNext(children, build.Reasons))
        {
            if (build.Remaining <= 0)
            {
                build.Reasons.Add("maxNodes");
                build.OmittedNodes++;
                ReleaseQuietly(children.Current); // the walk stops here
                break;
            }

            SemanticNode? childNode;
            try
            {
                childNode = BuildTree(walker, children.Current, depth + 1, maxDepth, build, cancellationToken);
            }
            catch (Exception error) when (IsSkippableWithinWindow(error))
            {
                // Only this child's own read can fail here (its children handle their own errors), so it was not
                // registered. It is not released: the walk continues from it to its next sibling.
                build.Reasons.Add("elementError");
                build.OmittedNodes++;
                continue;
            }

            if (childNode is not null) node.Children.Add(childNode);
        }

        return node;
    }

    private static SemanticNode CreateNode(IUIAutomationElement element, bool isTopLevel, WindowBuild build)
    {
        SemanticNode node = ReadNode(element, build.Deadline);
        node.Id = build.NextId();
        build.Elements[node.Id] = new RegisteredElement(
            element, build.Window, isTopLevel, new IntPtr(node.WindowHandle ?? 0));
        return node;
    }

    // Adds a finished build's elements to the snapshot's map, registered when the snapshot completes.
    private static void Commit(WindowBuild build, Dictionary<string, object> published)
    {
        foreach ((string id, RegisteredElement registered) in build.Elements) published[id] = registered;
    }

    // A dropped build's elements are never registered; release them now.
    private static void ReleaseElements(WindowBuild build)
    {
        foreach (RegisteredElement registered in build.Elements.Values) ReleaseQuietly(registered);
    }

    // One window's tree, built into its own state. The snapshot merges it only if the build finishes.
    private sealed class WindowBuild(long generation, int index, IntPtr window, int remaining, TimeSpan budget)
    {
        private int _sequence;

        public IntPtr Window { get; } = window;
        public int Remaining { get; set; } = remaining;
        public HashSet<string> Reasons { get; } = new(StringComparer.Ordinal);
        public int OmittedNodes { get; set; }
        public Dictionary<string, RegisteredElement> Elements { get; } = new(StringComparer.Ordinal);

        /// <summary>Set once UIA confirms the window matches the scope (by its UIA name, which can differ
        /// from the Win32 title), so a later failure is still reported.</summary>
        public bool ScopeMatched { get; set; }

        public Deadline Deadline { get; } = new(budget, () => new WindowBudgetExceededException());

        // Unique within the snapshot: each build has its own index.
        public string NextId() => $"uia-{generation:x}-{index:x}.{_sequence++:x}-{Guid.NewGuid():N}";
    }

    // A window build ran past its budget; the snapshot skips the window as unreadable.
    private sealed class WindowBudgetExceededException()
        : Exception("The window build ran past its budget.");

    /// <summary>
    /// A cooperative deadline, checked before each native call: a call already started may run past it (each is
    /// capped by the native client's timeouts), but no call starts after it. When spent, Check throws the
    /// exception the owner chose (TIMEOUT for a live call, a skipped window for a build).
    /// </summary>
    private sealed class Deadline(TimeSpan budget, Func<Exception> expired, RequestDeadline? request = null)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        /// <summary>The request deadline this call runs under, if any (for checks a plain budget cannot express).</summary>
        public RequestDeadline? Request => request;

        public void Check()
        {
            if (_clock.Elapsed >= budget) throw expired();
        }

        public T Call<T>(Func<T> call)
        {
            Check();
            return call();
        }

        public void Call(Action call)
        {
            Check();
            call();
        }
    }

    // An element registered by a snapshot: its top-level window (zero for the desktop root) and whether it is
    // that window (or the desktop root) itself.
    // OwnHandle: the element's own HWND when it is window-backed (e.g. a WinForms/VCL control), else zero.
    private sealed record RegisteredElement(
        IUIAutomationElement Element,
        IntPtr Window,
        bool IsTopLevel,
        IntPtr OwnHandle)
    {
        public bool IsDesktopRoot => IsTopLevel && Window == IntPtr.Zero;
    }

    private static void ReleaseRegistered(object item) =>
        Marshal.ReleaseComObject(item is RegisteredElement registered ? registered.Element : item);

    private static void ReleaseQuietly(object? item)
    {
        if (item is null) return;
        try
        {
            object native = item is RegisteredElement registered ? registered.Element : item;
            if (Marshal.IsComObject(native)) Marshal.ReleaseComObject(native);
        }
        catch (Exception)
        {
            // Releasing is best effort; the finalizer releases anything left.
        }
    }

    // Order: stale id -> window liveness (no UIA call) -> detachment (EnsureAttached). UIA keeps answering for a
    // cached element after it is removed from its parent or its window closes, so read/act would silently hit a
    // ghost.
    private RegisteredElement LiveElement(string backendId)
    {
        if (_registry.Get(backendId) is not RegisteredElement registered)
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
            // UIPI blocks reading or driving it; checked without sending a message.
            GetWindowThreadProcessId(registered.Window, out uint processId);
            if (ProcessIntegrity.IsElevated(processId))
                throw new SemanticElevatedTargetException(SemanticElevatedTargetException.WindowMessage);
            // Fail fast instead of waiting out the native timeouts (and again in the read or action that follows).
            if (IsHungAppWindow(registered.Window))
                throw new SemanticOperationTimeoutException("The UI Automation element's window is not responding.");
        }

        // A window-backed control the app destroyed while its top-level window stays open. UIA's stale proxy
        // does not report this consistently (an action can fail with a generic error), so check the HWND.
        if (registered.OwnHandle != IntPtr.Zero && !IsWindow(registered.OwnHandle))
            throw new SemanticElementUnavailableException("The UI Automation element's control has been destroyed.");
    }

    // The element is still a child of its parent: found again among its raw parent's children, by runtime id.
    // Every registered element was found through the control view, so while attached it is among its raw
    // parent's children. Not found: ELEMENT_UNAVAILABLE. Top-level window and desktop nodes are not checked.
    // Unexpected failures fail open (treated as attached), except a timeout (TIMEOUT) and a spent live budget.
    // The parent and the element found are released at once; other transient objects (patterns, conditions,
    // walkers) are left to the finalizer, which can release them from any thread since this client lives in the MTA.
    private static void EnsureAttached(RegisteredElement registered, IUIAutomation6 client, Deadline deadline)
    {
        if (registered.IsTopLevel) return;
        IUIAutomationElement element = registered.Element;
        IUIAutomationElement? parent = null;
        IUIAutomationElement? found;
        try
        {
            parent = deadline.Call(() => client.RawViewWalker.GetParentElement(element));
            if (parent is null) return;
            int[] runtimeId = deadline.Call(element.GetRuntimeId);
            found = deadline.Call(() => parent.FindFirst(
                TreeScope.TreeScope_Children,
                client.CreatePropertyCondition(UIA_PropertyIds.UIA_RuntimeIdPropertyId, runtimeId)));
        }
        catch (Exception error) when (UiaErrorTranslator.IsElementUnavailable(error))
        {
            throw new SemanticElementUnavailableException("The UI Automation element is no longer available.", error);
        }
        catch (Exception error) when (error is not OperationCanceledException &&
                                      error is not SemanticException &&
                                      !UiaErrorTranslator.IsTimeout(error))
        {
            return;
        }
        finally
        {
            ReleaseQuietly(parent);
        }

        if (found is null)
            throw new SemanticElementUnavailableException("The UI Automation element is no longer in its window.");
        ReleaseQuietly(found);
    }

    // Reads an element's properties and capabilities into a node without an id; does not register anything. The
    // deadline is checked before each native call.
    private static SemanticNode ReadNode(IUIAutomationElement element, Deadline deadline)
    {
        SemanticNode node = new()
        {
            Role = Role(deadline.Call(() => element.CurrentControlType)),
            Name = EmptyToNull(deadline.Call(() => element.CurrentName)),
            AutomationId = EmptyToNull(deadline.Call(() => element.CurrentAutomationId)),
            ClassName = EmptyToNull(deadline.Call(() => element.CurrentClassName)),
            ProcessId = deadline.Call(() => element.CurrentProcessId),
            WindowHandle = NativeWindowHandle(element, deadline),
            IsEnabled = deadline.Call(() => element.CurrentIsEnabled) != 0,
            IsOffscreen = deadline.Call(() => element.CurrentIsOffscreen) != 0,
            HasKeyboardFocus = deadline.Call(() => element.CurrentHasKeyboardFocus) != 0,
            IsPassword = ReadIsPassword(element, deadline),
        };

        // A password field's content never leaves the guest: its Value and Text are not even read (the Value
        // capability and the Name, its label, are still reported).
        if (PatternOrNull<IUIAutomationValuePattern>(element, UIA_PatternIds.UIA_ValuePatternId, deadline)
            is { } valuePattern)
        {
            if (!node.IsPassword) node.Value = EmptyToNull(ReadOrNull(() => deadline.Call(() => valuePattern.CurrentValue)));
            node.Capabilities.Add("Value");
        }

        if (!node.IsPassword &&
            PatternOrNull<IUIAutomationTextPattern>(element, UIA_PatternIds.UIA_TextPatternId, deadline) is { } textPattern)
        {
            string? text = ReadOrNull(() => ReadText(textPattern, deadline))?.TrimEnd('\r', '\n');
            node.Text = EmptyToNull(text);
        }

        AddCapability(element, UIA_PatternIds.UIA_InvokePatternId, "Invoke", node, deadline);
        AddCapability(element, UIA_PatternIds.UIA_TogglePatternId, "Toggle", node, deadline);
        AddCapability(element, UIA_PatternIds.UIA_SelectionItemPatternId, "Select", node, deadline);
        AddCapability(element, UIA_PatternIds.UIA_SelectionPatternId, "Select", node, deadline);
        AddCapability(element, UIA_PatternIds.UIA_ExpandCollapsePatternId, "Expand", node, deadline);
        AddCapability(element, UIA_PatternIds.UIA_ScrollPatternId, "Scroll", node, deadline);
        AddCapability(element, UIA_PatternIds.UIA_ScrollItemPatternId, "ScrollIntoView", node, deadline);
        AddCapability(element, UIA_PatternIds.UIA_WindowPatternId, "Window", node, deadline);
        if (deadline.Call(() => element.CurrentIsKeyboardFocusable) != 0) node.Capabilities.Add("Focus");

        return node;
    }

    // Fails closed: a failed read counts as a password, so the element's content is never reported (IsPassword is
    // used only for redaction). A UIA timeout still propagates like any other read.
    private static bool ReadIsPassword(IUIAutomationElement element, Deadline deadline)
    {
        deadline.Check();
        try
        {
            return element.CurrentIsPassword != 0;
        }
        catch (Exception error) when (!UiaErrorTranslator.IsTimeout(error))
        {
            return true;
        }
    }

    private static string? ReadText(IUIAutomationTextPattern textPattern, Deadline deadline)
    {
        IUIAutomationTextRange range = deadline.Call(() => textPattern.DocumentRange);
        return deadline.Call(() => range.GetText(4096));
    }

    // The handle as the managed client reported it: a 32-bit value, sign-extended.
    private static long? NativeWindowHandle(IUIAutomationElement element, Deadline deadline)
    {
        int handle = unchecked((int)deadline.Call(() => element.CurrentNativeWindowHandle).ToInt64());
        return handle == 0 ? null : handle;
    }

    private static void AddCapability(
        IUIAutomationElement element,
        int patternId,
        string capability,
        SemanticNode node,
        Deadline deadline)
    {
        if (deadline.Call(() => element.GetCurrentPattern(patternId)) is not null &&
            !node.Capabilities.Contains(capability))
        {
            node.Capabilities.Add(capability);
        }
    }

    // Some providers (e.g. DevExpress password edits) expose Value/Text patterns but refuse the read with
    // InvalidOperationException (UIA_E_INVALIDOPERATION). Treat that as "no readable content" so one node cannot
    // fail the whole snapshot. A vanished element (UIA_E_ELEMENTNOTAVAILABLE) or any other COMException still
    // propagates.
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

    // Some providers (e.g. DevExpress edits) apply the write but acknowledge it only after the client's timeout.
    // On a timeout (UIA_E_TIMEOUT, as TimeoutException or COMException), read the value back once: if it equals
    // what was written, the write succeeded. Otherwise the original exception is rethrown.
    // The read-back must stay in the catch body, not in the exception filter: a filter runs before the finally
    // blocks inside `set`, so it would read back before `set` has restored the read timeout.
    // Internal for tests; must not reference UIA types so it is callable where UIA is unavailable.
    internal static void SetValueTolerant(Action set, Func<string?> read, string expected)
    {
        try
        {
            set();
        }
        catch (Exception error) when (UiaErrorTranslator.IsTimeout(error))
        {
            if (!ValueApplied(read, expected)) throw;
        }
    }

    // Exact (ordinal) match only; any read failure means "not confirmed".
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

    private static T? PatternOrNull<T>(IUIAutomationElement element, int patternId, Deadline deadline) where T : class =>
        deadline.Call(() => element.GetCurrentPattern(patternId)) as T;

    private static T Pattern<T>(IUIAutomationElement element, int patternId, string capability, Deadline deadline)
        where T : class =>
        PatternOrNull<T>(element, patternId, deadline) ??
        throw new SemanticCapabilityException($"The element does not expose the '{capability}' UI Automation pattern.");

    private static void Scroll(IUIAutomationElement element, string? direction, Deadline deadline)
    {
        (bool vertical, ScrollAmount amount) = direction?.Trim().ToLowerInvariant() switch
        {
            "up" => (true, ScrollAmount.ScrollAmount_SmallDecrement),
            "down" => (true, ScrollAmount.ScrollAmount_SmallIncrement),
            "pageup" => (true, ScrollAmount.ScrollAmount_LargeDecrement),
            "pagedown" => (true, ScrollAmount.ScrollAmount_LargeIncrement),
            "left" => (false, ScrollAmount.ScrollAmount_SmallDecrement),
            "right" => (false, ScrollAmount.ScrollAmount_SmallIncrement),
            "pageleft" => (false, ScrollAmount.ScrollAmount_LargeDecrement),
            "pageright" => (false, ScrollAmount.ScrollAmount_LargeIncrement),
            _ => throw new SemanticProtocolException(
                "Scroll actions require a value of up, down, left, right, pageup, pagedown, pageleft, or pageright."),
        };

        IUIAutomationScrollPattern scroll =
            Pattern<IUIAutomationScrollPattern>(element, UIA_PatternIds.UIA_ScrollPatternId, "Scroll", deadline);
        int scrollable = deadline.Call(() =>
            vertical ? scroll.CurrentVerticallyScrollable : scroll.CurrentHorizontallyScrollable);
        if (scrollable == 0)
            throw new SemanticCapabilityException(
                $"The element is not {(vertical ? "vertically" : "horizontally")} scrollable.");

        if (vertical)
            deadline.Call(() => scroll.Scroll(ScrollAmount.ScrollAmount_NoAmount, amount));
        else
            deadline.Call(() => scroll.Scroll(amount, ScrollAmount.ScrollAmount_NoAmount));
    }

    private static void Select(
        IUIAutomationElement element,
        string? requestedValue,
        IUIAutomation6 client,
        Deadline deadline)
    {
        if (PatternOrNull<IUIAutomationSelectionItemPattern>(
                element, UIA_PatternIds.UIA_SelectionItemPatternId, deadline) is { } direct)
        {
            deadline.Call(direct.Select);
            return;
        }

        if (string.IsNullOrWhiteSpace(requestedValue))
            throw new SemanticCapabilityException("Selecting from a container requires a semantic value.");

        IUIAutomationTreeWalker walker = deadline.Call(() => client.ControlViewWalker);
        List<(IUIAutomationSelectionItemPattern Pattern, SemanticCandidateSummary Summary)> matches = [];
        Stack<IUIAutomationElement> pending = new(Children(walker, element, deadline).Reverse());
        int visited = 0;
        while (pending.Count > 0 &&
               visited < SelectionTraversalLimit &&
               matches.Count < SemanticLimits.AmbiguousCandidateSummaries)
        {
            IUIAutomationElement candidate = pending.Pop();
            visited++;
            string? name = deadline.Call(() => candidate.CurrentName);
            string? automationId = deadline.Call(() => candidate.CurrentAutomationId);
            if ((string.Equals(name?.Trim(), requestedValue.Trim(), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(automationId?.Trim(), requestedValue.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                PatternOrNull<IUIAutomationSelectionItemPattern>(
                    candidate, UIA_PatternIds.UIA_SelectionItemPatternId, deadline) is { } selectionItem)
            {
                matches.Add((selectionItem, CandidateSummary(candidate, name, automationId, deadline)));
            }

            foreach (IUIAutomationElement child in Children(walker, candidate, deadline).Reverse()) pending.Push(child);
        }

        bool traversalComplete = pending.Count == 0;
        int selected = ContainerSelectionResolver.ResolveUnique(
            matches.Select(match => match.Summary).ToList(),
            traversalComplete,
            requestedValue);
        deadline.Call(matches[selected].Pattern.Select);
    }

    private static SemanticCandidateSummary CandidateSummary(
        IUIAutomationElement element,
        string? name,
        string? automationId,
        Deadline deadline)
    {
        // A password field's text is never read into a candidate summary.
        string? text = null;
        if (!ReadIsPassword(element, deadline) &&
            PatternOrNull<IUIAutomationTextPattern>(element, UIA_PatternIds.UIA_TextPatternId, deadline) is { } textPattern)
        {
            text = EmptyToNull(ReadOrNull(() => ReadText(textPattern, deadline))?.TrimEnd('\r', '\n'));
        }

        return new SemanticCandidateSummary(
            null,
            Role(deadline.Call(() => element.CurrentControlType)),
            EmptyToNull(name),
            text,
            EmptyToNull(automationId));
    }

    // Errors a single element can raise while it is read or walked (it vanished, its provider failed or timed
    // out). The snapshot skips that element and reports "elementError" instead of failing whole. Timeout and
    // element-not-available are matched by HRESULT, whatever exception type carries them.
    private static bool IsSkippableElementError(Exception error) =>
        error is InvalidOperationException or COMException ||
        UiaErrorTranslator.IsTimeout(error) ||
        UiaErrorTranslator.IsElementUnavailable(error);

    // Within a window, a UIA timeout is not skipped per element: it propagates so the whole top-level window is
    // skipped once, keeping it from stacking timeouts past the host's request limit. (A hung window is caught
    // earlier by Ping; this covers providers that stall inside a call.)
    private static bool IsSkippableWithinWindow(Exception error) =>
        IsSkippableElementError(error) && !UiaErrorTranslator.IsTimeout(error);

    // Advances a child walk. If the walk itself fails with a skippable error, stops walking this parent and
    // records it; children already built are kept. omittedNodes is not incremented: no node is known to exist
    // past the failure, and the count must stay a lower bound.
    private static bool TryMoveNext(IEnumerator<IUIAutomationElement> children, HashSet<string> truncationReasons)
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
    private static bool IsDesktopChild(
        IUIAutomation6 client,
        IUIAutomationElement window,
        IUIAutomationElement desktop,
        Deadline deadline)
    {
        IUIAutomationElement? parent = deadline.Call(() => client.ControlViewWalker.GetParentElement(window));
        if (parent is null) return false;
        try
        {
            return deadline.Call(() => client.CompareElements(parent, desktop)) != 0;
        }
        finally
        {
            ReleaseQuietly(parent);
        }
    }

    // The error for a scope whose matching windows were all skipped. ELEVATED_TARGET (not retryable) only if every
    // skipped match was elevated: waiting does not change that. If any was unreadable for another reason (hung,
    // failed, Ghost, out of budget) it may recover, so it stays the retryable TIMEOUT.
    internal static SemanticException UnreadableScopeError(int elevatedMatches, int otherUnreadableMatches) =>
        elevatedMatches > 0 && otherUnreadableMatches == 0
            ? new SemanticElevatedTargetException(
                "Every window matching the requested scope belongs to a process running at a higher integrity level " +
                "(elevated); the agent cannot read or control it.")
            : new SemanticWindowUnreadableException();

    // Whether a skipped (unread) window could have satisfied the scope, using Win32 only so it is safe on
    // a hung window. ProcessId is already prefiltered, and a scoped handle is the window itself.
    private static bool CouldMatchScope(IntPtr hwnd, SemanticScope scope) =>
        WindowNameMatches(uiaName: null, ReadTitleWithoutMessages(hwnd), scope.WindowName);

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

    private static bool IsEmpty(tagRECT rect) => rect.right - rect.left <= 0 || rect.bottom - rect.top <= 0;

    private static IEnumerable<IUIAutomationElement> Children(
        IUIAutomationTreeWalker walker,
        IUIAutomationElement parent,
        Deadline deadline)
    {
        IUIAutomationElement? child = deadline.Call(() => walker.GetFirstChildElement(parent));
        while (child is not null)
        {
            yield return child;
            IUIAutomationElement current = child;
            child = deadline.Call(() => walker.GetNextSiblingElement(current));
        }
    }

    private static bool WindowMatches(IntPtr hwnd, IUIAutomationElement element, SemanticScope scope, Deadline deadline)
    {
        if (scope.ProcessId is int processId && deadline.Call(() => element.CurrentProcessId) != processId) return false;
        if (scope.WindowHandle is long windowHandle && (NativeWindowHandle(element, deadline) ?? 0) != windowHandle)
            return false;
        return string.IsNullOrWhiteSpace(scope.WindowName) ||
               WindowNameMatches(deadline.Call(() => element.CurrentName), ReadTitleWithoutMessages(hwnd), scope.WindowName);
    }

    // A window-name scope matches a top-level window by either of its names: its UIA Name or its Win32 title (apps
    // can differ, e.g. VCL, and a caller may know only one). Ordinal, ignoring case, no trimming; a blank request
    // imposes no filter. Internal for tests; must not reference UIA types.
    internal static bool WindowNameMatches(string? uiaName, string? win32Title, string? requested) =>
        string.IsNullOrWhiteSpace(requested) ||
        string.Equals(uiaName, requested, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(win32Title, requested, StringComparison.OrdinalIgnoreCase);

    // The managed client's ControlType.ProgrammaticName without its "ControlType." prefix, by native control
    // type id (UIA_*ControlTypeId).
    private static string Role(int controlTypeId) => controlTypeId switch
    {
        50000 => "Button",
        50001 => "Calendar",
        50002 => "CheckBox",
        50003 => "ComboBox",
        50004 => "Edit",
        50005 => "Hyperlink",
        50006 => "Image",
        50007 => "ListItem",
        50008 => "List",
        50009 => "Menu",
        50010 => "MenuBar",
        50011 => "MenuItem",
        50012 => "ProgressBar",
        50013 => "RadioButton",
        50014 => "ScrollBar",
        50015 => "Slider",
        50016 => "Spinner",
        50017 => "StatusBar",
        50018 => "Tab",
        50019 => "TabItem",
        50020 => "Text",
        50021 => "ToolBar",
        50022 => "ToolTip",
        50023 => "Tree",
        50024 => "TreeItem",
        50025 => "Custom",
        50026 => "Group",
        50027 => "Thumb",
        50028 => "DataGrid",
        50029 => "DataItem",
        50030 => "Document",
        50031 => "SplitButton",
        50032 => "Window",
        50033 => "Pane",
        50034 => "Header",
        50035 => "HeaderItem",
        50036 => "Table",
        50037 => "TitleBar",
        50038 => "Separator",
        50039 => "SemanticZoom",
        50040 => "AppBar",
        _ => "Custom",
    };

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
        IsPassword = source.IsPassword,
    };

    internal static SemanticException Translate(Exception error, string message) =>
        UiaErrorTranslator.Translate(error, message);
}
