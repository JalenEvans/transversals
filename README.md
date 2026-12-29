# Transversals

Transversals is a general-purpose MCP server that lets [OpenCode](https://opencode.ai) and Claude Code drive **your own Parallels Windows 11 ARM VM** (a "transversal" across Parallels). It runs PowerShell, takes screenshots, sends keyboard/mouse input, manages windows, and reads and operates the Windows UI through UI Automation.

Transversals is open source (MIT) and works only on Apple Silicon Macs with Parallels Windows 11 ARM VMs. The installer is an unsigned `.pkg` attached to each [GitHub Release](https://github.com/JalenEvans/transversals/releases); you can also build it yourself with `npm run pkg` (see [Development](#development)).

## Requirements

- Apple Silicon Mac
- Parallels Desktop with `prlctl` (an edition that supports `prlctl`)
- A **running** Windows 11 ARM VM with Parallels Tools and a user logged in to the Windows console
- Mac folder sharing available to the VM. Ideally the VM shares your Mac home folder (Parallels: shared folders on, "Host defined sharing" set to "User home directory"). Then `setup` copies the agent through `\\Mac\Home` and doesn't touch the VM's sharing settings. Otherwise it briefly adds a temporary read-only share (`transversals-provision`) and removes it after the copy. Changing sharing on a running VM may disturb Parallels' mount of the Windows drive on the Mac. If the guest can't see the share, run `prlctl set <vm> --shf-host on`.
- Claude Code and/or OpenCode

The guest agent is self-contained (an exe plus four native DLLs), so the VM needs no .NET runtime. Node is bundled in the package.

## Install

1. Download the `.pkg` from the [Releases page](https://github.com/JalenEvans/transversals/releases), or with the GitHub CLI:

   ```sh
   gh release download v<version> -R JalenEvans/transversals -p '*.pkg' -D ~/Downloads
   ```

   Then install it (`installer` only installs a local file; it doesn't download anything):

   ```sh
   sudo installer -pkg ~/Downloads/transversals-<version>.pkg -target /
   ```

   The package is unsigned, so Gatekeeper blocks a downloaded copy on double-click. Install it with the command above, or remove the quarantine flag first (`xattr -d com.apple.quarantine ~/Downloads/transversals-<version>.pkg`) and then double-click it. A package you built yourself isn't quarantined.

2. Run setup with the VM running and logged in:

   ```sh
   transversals setup [--vm "<name or uuid>"]
   ```

   `--vm` is optional only when you have exactly one VM. Setup:
   - copies the agent (the exe, then the rest of the agent folder: four native DLLs) to `%LOCALAPPDATA%\transversals\agent` in the guest. If the VM shares your home folder, setup stages the agent in `~/Library/Caches/transversals/provision`, copies it from `\\Mac\Home\Library\Caches\transversals\provision`, and then deletes the staging folder. It makes no changes to VM sharing. Otherwise it adds the temporary `transversals-provision` share for the copy, removes it afterwards, and prints a note that it's reconfiguring VM sharing.
   - verifies the agent responds, and warns if its version differs from the host's (the bundled agent is stale)
   - saves the VM and agent path to the config file
   - creates the `transversals-baseline` snapshot if it doesn't exist
   - registers `transversals` with Claude Code and OpenCode (skipped for a client that isn't installed; `--no-register` skips both, `transversals register [--client claude|opencode]` does it later)

3. Restart Claude Code / OpenCode.

Check everything with `transversals doctor`. It reports PASS/FAIL/SKIP for config, VM, VM running, Parallels Tools, guest agent, and baseline snapshot. The guest agent check compares the agent's version with the host's and **fails on any mismatch** (including an agent that reports "unknown"); the fix is to rerun `transversals setup`.

## Tools

All tools take the configured `vmId`.

| Tool | Purpose |
| --- | --- |
| `vm_status` | Get the VM's Parallels status. |
| `vm_start` | Start the VM. |
| `run_powershell` | Run bounded PowerShell (max 8,192 characters) in the guest's interactive session. Results include `stdoutTruncated` / `stderrTruncated` flags when output was cut. |
| `take_screenshot` | Capture the guest screen. Returns the image with `{imageWidth, imageHeight, screen}`. |
| `send_input` | Type text, press a key chord (e.g. `ctrl+shift+s`), or click at coordinates. |
| `list_windows` | List top-level windows with handles, titles, and owning processes. |
| `focus_window` | Bring a window to the foreground by handle from `list_windows`. |
| `capture_window` | Capture one window's client area as a PNG without changing focus. Takes a `handle` (from `list_windows` or a `WindowHandle` from `ui_find`/`ui_snapshot`) and optional `maxLongEdge`. Returns `{imageWidth, imageHeight, client}`. |
| `window_input` | Focus-free, message-based input to one window or control by `handle`: `settext`, `type`, `keys`, or `click`. Never moves focus or the cursor. |
| `ui_snapshot` | Capture a bounded UI Automation tree. |
| `ui_find` | Find one element with a semantic locator. If the snapshot skipped unreadable elements (`elementError`), the result carries the snapshot's truncation (its counts and reasons describe the whole snapshot, so the match may not be unique), and a `NOT_FOUND` adds "; some elements could not be read." |
| `ui_interact` | Run an ordered, fail-fast batch of 1–50 semantic commands (find, interact, assert, wait). Interact actions: `invoke`, `focus`, `toggle`, `expand`, `collapse`, `value`, `select`, `scroll`, `scrollIntoView`, `close`, `minimize`, `maximize`, `restore`. |
| `vm_restore` | Restore the VM to `transversals-baseline`. **Destructive**: requires `confirm: true` and discards all guest changes since the baseline. |

**Window capture and focus-free input.** `capture_window` image pixels map to `window_input` click coordinates (client-area pixels) with `x = px * client.width / imageWidth` (same for `y`). Limits:

- `capture_window`: minimized windows return `CAPABILITY_UNAVAILABLE` asking you to restore them first, and empty windows return the same code; GPU/DirectX content may capture black; right-to-left (mirrored) windows are unsupported, so use `take_screenshot`.
- `window_input`: success means the message was delivered, not that the app acted on it, with one exception: a `settext` that times out is confirmed by reading the text back (an exact match counts as success; a window that's already hung fails at once). `settext` to a target that doesn't respond, or `type` that runs past its 25 s limit, returns `TIMEOUT` instead of `BACKEND_FAILURE`. Before each character `type` checks that the target window responds (it waits up to 5 s for a busy window; a window Windows already flags as hung fails at once). If it doesn't, `type` fails with `TIMEOUT` and details `{ "reason": "input_target_unresponsive", "charactersQueued": <n> }`: `n` characters were already posted and may still be processed (a `\r\n` pair counts as one, and a character outside the Basic Multilingual Plane counts as two), so check the control before retrying. Because `type` keeps pace with the target, long text into a slow control can reach the 25 s limit (16,384 characters took about 6 s into a native edit, while a WPF `TextBox` can exceed 25 s); use `settext` for bulk text. Clicks hit-test to the deepest enabled child. `type` inserts at the control's caret/selection, so after `settext` the text may prepend or replace; use `settext` with the full text to set a value. `keys` don't apply modifiers: ctrl/shift chords deliver the plain key (`ctrl+a` types "a"), and alt chords may trigger menu access keys. Use `ui_interact` `invoke` for shortcuts and `keys` for navigation. Windows of a process running at a higher integrity level than the agent (elevated) reject messages (UIPI), so `window_input` refuses them with `ELEVATED_TARGET` before sending anything.
- `ui_interact`: `scroll` takes `value` of `up`, `down`, `left`, `right`, `pageup`, `pagedown`, `pageleft`, or `pageright`. The element must list the matching capability (`Scroll`, `ScrollIntoView`, or `Window` for `close`/`minimize`/`maximize`/`restore`). `minimize`, `maximize` and `restore` may change the foreground window.

**Click coordinates.** `send_input` click `x`/`y` are virtual-screen pixels, not screenshot pixels. For a point `(px, py)` in a screenshot:

```
x = screen.left + px * screen.width  / imageWidth
y = screen.top  + py * screen.height / imageHeight   (rounded to integers)
```

**Restore safety.** `vm_restore` only ever restores the snapshot named `transversals-baseline` that `setup` created. It fails if there isn't exactly one.

**Truncation.** `run_powershell` output is capped, with the `stdoutTruncated` / `stderrTruncated` flags above. `ui_snapshot` is bounded by depth, node count, and response size; a truncated snapshot includes truncation metadata (e.g. `reasons`, `includedNodes`, `omittedNodesAtLeast`, `truncatedFields`). An element that can't be read (a provider error, or it disappeared mid-snapshot) is skipped and counted in `omittedNodesAtLeast` with reason `elementError` instead of failing the snapshot. Each top-level window gets a quick responsiveness ping first, and a window that isn't responding (a hung app) is skipped right away and reported as `elementError`. DWM's "(Not Responding)" stand-in windows are skipped the same way in snapshots (but still appear in `list_windows`). A UI Automation timeout inside a window skips that whole window once. Each window has an ~8 s budget within a ~22 s budget for the snapshot. These are deadlines checked between native calls, so a snapshot overshoots by at most one call; a window that runs out is skipped as `elementError`. Windows of elevated processes are skipped without being contacted and counted as `elementError`, so an open elevated window (e.g. Task Manager on an admin account) makes unscoped snapshots and finds report `elementError` (finds get the truncation warning); scope to the target window to avoid it. A name-scoped snapshot reports only skipped windows that could have matched the scope. If every window that could match a scoped snapshot was skipped and all of those were elevated, the result is `ELEVATED_TARGET` (not retryable). If every such window was skipped and any was merely unreadable (hung, a stand-in, failed, or out of time), the result is `TIMEOUT`, since a matching window may exist but couldn't be read: `ui_interact` `wait` keeps polling through it and a one-shot assert fails with `TIMEOUT`. If a `wait` reaches its deadline and its last poll couldn't read the target window, it fails with `TIMEOUT` and details `{ "reason": "wait_target_unresponsive", "lastObserved": "<value>" }` instead of `ASSERTION_TIMEOUT`; `lastObserved` is the asserted property's value from the last successful poll (omitted if never read, capped at 1024 characters, never reported for password fields). If the last poll read the target (or found no match), it is `ASSERTION_TIMEOUT` as before. A scope that matches nothing stays `NOT_FOUND` ("No window matched…"). Unreadable values or text are left out of the node.

**Semantic locators** match on `role`, `name`, `text`, `value`, and `ancestor`/`descendant`/`sibling` context, with optional `fuzzy` and zero-based `index`. No match returns `NOT_FOUND`. An ambiguous match returns `AMBIGUOUS_MATCH` with a few candidates instead of guessing; locator-ambiguity candidates include the `processId` and `windowHandle` of their top-level window when known. To target one of several windows of the same app, set `scope.windowHandle` to a handle from `list_windows` (or a candidate's `windowHandle`). Scope filters (`processId`, `windowHandle`, `windowName`) must all match. `windowName` matches a top-level window's title (as `list_windows` shows it) or its UI Automation name, ignoring case. A handle that matches no window returns `NOT_FOUND`, and unknown scope keys return `INVALID_REQUEST`. A password field's `value` and `text` are never returned (in snapshots, find results, live reads, assert/wait, or error details), and locators can't match it by `value` or `text`. Asserting `value` or `text` on one behaves as if the property is absent: `exists: true`, `equals` and `contains` fail, `exists: false` and `notEquals` pass. Its `name` (label) is still reported, and it can still be written with the `value` action. If the agent can't tell whether a field is a password field, it treats it as one.

**Timeouts and live references.** A UI Automation call that times out (e.g. a provider that never responds) returns `TIMEOUT` instead of `BACKEND_FAILURE`: the native UI Automation client caps each call itself (set to 2 s to connect and 4 s per call; the real cutoff is up to about 1.3× that, so ~2.6 s and ~5 s), so a stalled provider fails the call rather than leaving it blocked. The call timeout is raised to 12 s only while a value is being set, then restored, so reads after a write keep the ~5 s cutoff. It requires Windows 10 version 1809 or later, otherwise UI Automation tools return `CAPABILITY_UNAVAILABLE`. A live read or interact by reference has an ~8 s overall budget, checked between calls (a call already started runs to its own cap), after which it returns `TIMEOUT`. A `TIMEOUT` from an interact means the outcome is unknown: the action may still take effect later, so check with a fresh find or assert before retrying non-idempotent actions (`invoke`, `toggle`). The 12 s write limit keeps slow-acknowledging apps from being cut off: a write is usually cut off at about 14–15 s, though this varies between runs (17 s has been seen). If it times out, the agent waits up to 4 s for the window (less when the request is short of time, to leave room for the read-back), then reads the value back once; an exact match counts as success. If the request runs out before the read-back, the result is `TIMEOUT` with `request_deadline` and the write in progress. A lone write to an app that stays stalled is answered in about 24 s, before the host's 30 s limit, with `TIMEOUT`: the outcome is unknown and the write may still apply later. Some third-party controls stall while applying a write; the cause is inside those apps. Each request to the agent has one deadline: the host's request timeout (30 s plus each `wait`'s `timeoutMs`, default 10 s, and any command's `timeoutMs`, capped at 300 s) minus a 6 s safety margin, so the agent answers before the host gives up. Each command gets the smaller of its own limit and the time left (`wait`, `exec`, `type`, `settext`, live reads and interacts, snapshots), and a `value` write isn't started unless about 16 s of the request remain, checked before the element is looked up and again just before writing. A write refused for lack of time counts as not started (`inProgress` is null). If the request runs out, the batch fails with `TIMEOUT` and details `{ "reason": "request_deadline", "completed": k, "inProgress": i or null, "notStarted": m }` (`completed` and `notStarted` are counts; `inProgress` is the index of the command that was cut short, or null if the deadline passed between commands); the commands before it completed, so their effects happened; the one in progress may have partly applied (e.g. some characters typed). An `exec` without `timeoutMs` effectively gets 24 s in a batch of its own. Split long work across requests. Asserting by `ref` re-reads the element live, so an assert right after a write in the same batch sees the new value. Before a live read or interact, an element whose window closed, or which the app removed from its parent, returns `ELEMENT_UNAVAILABLE` (it's no longer read or clicked; nothing was written), one whose window belongs to an elevated process returns `ELEVATED_TARGET`, and one whose window is hung returns `TIMEOUT`. By contrast, if a control goes away while a `value` write is being applied (e.g. it closes or destroys itself on change), the `ELEMENT_UNAVAILABLE` message says the write may have applied, so check the app before writing again. On some machines the same write is reported as a plain success instead. A control without its own window (e.g. WPF) that goes away mid-write can still return `BACKEND_FAILURE`, so check the app after that error too. If the agent can't read a process's integrity level (e.g. another account's elevated app, or protected/system processes), the process is treated as not elevated and behaves as before. Asserting by `ref` on a menu item after its menu closed fails rather than reading stale data. References are valid only for the current snapshot; `ref: "$last"` reuses the latest reference within a batch.

## Live stream

`transversals stream` is a CLI command (not an MCP tool) that streams the guest screen as MJPEG (concatenated JPEG frames) to stdout. It uses its own `prlctl exec` connection, so it doesn't block MCP tool calls.

```sh
transversals stream [--fps 1-30] [--max-size 320-1920] [--quality 30-95] [--vm <name|uuid>]
```

| Option | Default | Meaning |
| --- | --- | --- |
| `--fps` | 15 | Frames per second |
| `--max-size` | 800 | Longest image edge in pixels |
| `--quality` | 70 | JPEG quality |
| `--vm` | configured VM | VM name or UUID |

```sh
transversals stream | mpv --demuxer-lavf-format=mjpeg --profile=low-latency --untimed -
transversals stream | ffplay -f mjpeg -
```

- Needs a running VM with a logged-in user and the guest agent from this version (see Upgrading).
- Exits 0 on Ctrl-C/SIGTERM or when the consumer closes the pipe. Exits 1 if the first frame doesn't arrive within 10 s, if frames stall for more than 5 s, or if the relay dies.
- A slow consumer gets frames dropped, never partial JPEGs.
- Diagnostics go to stderr only; stdout is binary video.
- The guest side stops by itself when the host goes away (stdin closed, a failed write, or a write stalled for 5 s). The host also sends a heartbeat on the agent's stdin every second, and the guest exits after 5 s without one, which covers the host or `prlctl` being killed abruptly.
- On shutdown, the final flush of buffered output is bounded to 2 s.
- Pacing: a capture and encode takes ~27 ms, and in the VM a short wait wakes 15–20 ms late. The stream captures a slot that is late by less than one frame period instead of skipping it. Slots missed by a whole period are still dropped, never sent as a burst, and it never runs faster than `--fps`.
- Observed performance (not a guarantee; test VM with 4 vCPU, 2560×1402, version 0.2.2): `--fps 30` gave ≈29.6 fps at ~42% of one guest core, and `--fps 15` gave 15.0 fps at ~24% (~135 MB at 15 fps in an earlier measurement). The ceiling is ≈37 fps (the capture time); `--fps` still maxes out at 30.

## Guest agent lifecycle

The MCP server starts one agent per session over `prlctl exec` (NDJSON). The host says hello to each new agent, and for protocol 2 and later sends a blank keepalive line every 5 s; older agents get no keepalives. The agent exits after 30 s with no input, so it idles out 30 s after its host disappears.

## Configuration

Config file: `~/Library/Application Support/transversals/config.json`, with keys `vmId` and `agentExecutable`.

| Environment variable | Overrides |
| --- | --- |
| `TRANSVERSALS_VM_ID` | `vmId` |
| `TRANSVERSALS_UI_AGENT_EXECUTABLE` | `agentExecutable` |

```sh
transversals config                       # show effective config (env overrides the file)
transversals config set vmId <uuid>
transversals config set agentExecutable '<guest path to Transversals.GuestAgent.exe>'
```

## Upgrading

1. Download and install the new `.pkg` (see [Install](#install)).
2. Make sure no old agent is running. Setup reports "in use" otherwise. Close MCP sessions; note that the OpenCode service keeps an MCP `serve` alive, so you may also need to stop the agent in the guest: `Get-Process Transversals.GuestAgent | Stop-Process`.
3. Rerun `transversals setup`.
4. Refresh the baseline snapshot: the existing `transversals-baseline` is left unchanged and still holds the **old agent**, so `vm_restore` would bring it back. Delete the snapshot (Parallels Snapshot Manager, or `prlctl snapshot-delete <vm> --id <snapshot-id>`) and rerun `setup`. Setup warns about this, and `transversals doctor` flags a stale agent.

`capture_window`, `window_input`, the new `ui_interact` actions, and `scope.windowHandle` need the updated guest agent (an older agent ignores `windowHandle` and searches all windows). When building from source, run `npm run guest:publish` before `transversals setup`. Non-ASCII text (e.g. accented characters, emoji) sent to the guest also arrives intact only with the updated agent.

`transversals stream` needs the guest agent from the same version. Against an older agent, a stream trips the 10 s first-frame watchdog and prints a hint.

## Uninstall

```sh
transversals uninstall
```

This unregisters from Claude Code and OpenCode, removes `%LOCALAPPDATA%\transversals` from the VM (if running), offers to delete the baseline snapshot (default: no), and removes the config directory. It then prints the `sudo` commands that remove the package itself; run them yourself.

## Troubleshooting

- **`AGENT_UNAVAILABLE`**: run `transversals doctor`. Usual causes: VM stopped, nobody logged in to Windows, Parallels Tools not running, or a missing/outdated agent (rerun `setup`).
- **"installed guest agent is in use" during setup**: close MCP sessions using Transversals (or end `Transversals.GuestAgent.exe` in the guest with `Get-Process Transversals.GuestAgent | Stop-Process`), then rerun `setup`.
- **Guest can't see the agent during setup**:
  - Home-folder mode (`\\Mac\Home\...` in the error): make sure the VM still shares your Mac home folder and `\\Mac\Home` is reachable in the guest. `$HOME` must also be the home folder that Parallels shares. A leftover `~/Library/Caches/transversals/provision` is safe to delete.
  - Temporary-share mode (`\\Mac\transversals-provision`): make sure Mac folder sharing is on (`prlctl set <vm> --shf-host on`). To clear a stale share: `prlctl set <vm> --shf-host-del transversals-provision`.
  - From a source checkout, run `npm run guest:publish` first.
- **"No video frame from the guest agent for 10 s" / "5 s" (`transversals stream`)**: the guest isn't producing frames. Check that Windows is logged in and run `transversals doctor`; if the agent is outdated, rerun `transversals setup`.
- **Agent before 0.2.0 crashes immediately (exit 255; the Windows event log shows `wpfgfx_cor3.dll` with `0xc000001d`) after the VM was stopped abruptly**: its single-file extraction cache may be corrupt. Upgrade to 0.2.0+, which ships the native DLLs beside the exe and no longer extracts to `%TEMP%\.net`. For an old agent, delete `%TEMP%\.net\Transversals.GuestAgent\` in the guest (no agent running) and retry; leftover folders from old agents can be deleted.
- **`ELEVATED_TARGET`**: the target window belongs to an elevated process (higher integrity level than the agent), so the agent can't read or control it. Retrying won't help.
- **`SNAPSHOT_NOT_FOUND`**: run `transversals setup` to create `transversals-baseline`.
- **`SNAPSHOT_AMBIGUOUS`**: more than one `transversals-baseline` snapshot exists. Delete the extras in Parallels Snapshot Manager so exactly one remains.

## Development

Requires Node 22 and the .NET 8 SDK.

```sh
npm install
npm run build          # compile the host (tsc)
npm test               # host tests (vitest)
npm run verify         # tests, typecheck, build, guest tests and build
npm run guest:test:windows  # Windows-only UI Automation tests (run on Windows)
npm run guest:publish  # publish the self-contained win-arm64 agent to dist/guest/win-arm64
npm run pkg            # build out/transversals-<version>.pkg (unsigned, bundles Node 22 arm64)
```

The Windows UI Automation tests stall providers on purpose, using a small helper process (`guest/tests/Transversals.GuestAgent.StallHost`) that the Windows test project builds automatically.

`npm run pkg` needs the arm64 Node 22 build and a warm npm cache (production dependencies are installed offline).

Layout:

- `src/`: host MCP server (`index.ts`), CLI (`cli.ts`), stream relay (`stream.ts`), OpenCode config editing, guest-agent client
- `guest/`: .NET guest agent (`src/`) and its tests (`tests/`). With no arguments the agent runs the NDJSON session; `Transversals.GuestAgent.exe stream [--fps] [--max-long-edge] [--quality]` runs the frame stream used by `transversals stream`.
- `tests/`: host tests, including a fake guest agent
- `scripts/`: `build-pkg.sh`
- `docs/plans/`: design plans

## License

MIT, see [LICENSE](LICENSE).
