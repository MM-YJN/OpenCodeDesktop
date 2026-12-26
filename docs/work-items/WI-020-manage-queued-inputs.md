# WI-020 Inspect and manage queued inputs

## Details

- Type: Implementation
- Related requirements: [EXE-03, EXE-01 and SYN-02](../requirements/overview.md#functional-requirements)
- Priority: P1
- Dependencies: [WI-014](WI-014-verify-native-reliability-accessibility.md), [WI-008](WI-008-implement-live-task-workflow.md), [WI-009](WI-009-implement-session-recovery.md)
- Status: See the [active work item index](README.md)

## Goal and baseline

Expose the server's pending inputs and supported edits/cancellation. The current task snapshot retains only inbox IDs and the composer shows a count; sending remains gated while execution or uncertain delivery exists.

## Scope

- Verify pinned inbox list/update/cancel operations, editable fields, admission/delivery identities, attachment handling, stale-item errors and races with delivery. Retain the verified subset and evidence.
- Replace count-only inspection with queued item details in the central task workflow: readable text, delivery state and supported attachment summary without revealing internal metadata.
- Allow explicit editing of verified mutable fields and cancelling still-pending inputs. Retain edits on recoverable errors; reconcile missing/delivered/conflicting items before offering further action.
- Refresh authoritative inbox/history/execution after mutations and events. Distinguish cancellation of an inbox entry from interrupting an active task or removing delivered history.
- Preserve stable submission identity and uncertain-delivery protections. Unknown payload variants remain visible as unsupported with safe refresh; they are never overwritten by partial editors.

## Exclusions and deliverables

No new enqueue-while-running policy, reordering, priority, automatic resume, bulk cancellation or retry of uncertain mutations. Deliver typed inbox models, verified transport operations, Core state transitions, native queue UI and regressions. WI-017's richer attachments may be summarized when available but are not a prerequisite for text queue management.

## Acceptance criteria

- [x] Server-created queued text inputs are inspectable with correct owning session, content and delivery status after live updates and reconnect.
- [x] Editing a pending supported item changes the authoritative payload; cancellation removes that pending item without changing delivered history or interrupting work.
- [x] Delivery during edit/cancel, stale IDs, validation errors and lost acknowledgements produce reconciled actionable state without duplicate submission or automatic mutation retry.
- [x] Queue controls cannot target another backend/session through late responses; unsaved edits survive recoverable failure and navigation during the app lifetime.
- [x] Unsupported payloads are not silently truncated or overwritten; existing text-send gating and uncertain-delivery safeguards remain intact.
- [ ] Contract probes, automated checks, x64 build and native queue interaction/accessibility evidence pass.

## Verification requirements

Apply the [shared checks](README.md#shared-execution-and-verification-requirements). Use the existing deterministic provider and parked-input fixtures to create durable queues without enabling a new composer policy. Probe update/cancel and authoritative postconditions against 2.1.4. Controlled tests cover payload mapping, races, lost responses, cancellation versus interruption, reconnect and session ownership. Native checks cover edit/save/cancel, validation focus, delivered-during-edit feedback and navigation with unsaved edits.

## Decisions and contract (2026-12-26)

The requested UI is a compact list directly above the conversation composer. Each row shows a one-line preview, attachment count, delivery mode and available actions. The row opens a flyout for the full prompt, safe file names and delivery selection. The list scrolls after four rows, two in a short window or one when a pending question also needs space. Cancellation requires confirmation and defaults to Keep. Normal success is visible in the updated row or history. Conflicts, unexpected delivery and uncertain writes have a dismissible message with refresh.

The [verified 2.1.4 contract](../integration/contracts/README.md#queued-inputs-wi-020) only supports changing delivery. The app sends a single-field PATCH and never reconstructs text or attachments. Steer warns that execution can begin immediately. User text with verified inline or server text attachments is supported. Richer or unknown variants are read-only with refresh. Only safe display fields cross the transport boundary. The existing 4 MiB inbox response limit and send gates remain in place.

Edits belong to the connection's session state. A fresh read checks the session, directory, project, revision and input before each write. After an event, mutation or lost response, authoritative inbox, paged history and execution state resolve delivery by stable ID. A retained write is reconciled without replay. A confirmed cancellation can retire its own admitted submission without manufacturing a history message. The server has no atomic compare-and-set precondition. Delivery within an HTTP write and lost acknowledgements were simulated in controlled tests. Native checks exercised delivery with the editor or confirmation open. Synthetic, compaction and move mutations, remote servers and POSIX runtimes were not probed.

## Verification (2026-12-26)

Ran `& docs/integration/verify-inbox.ps1 -ExecutablePath artifacts/wi006/runtime/package/bin/opencode.exe -OutputDirectory "$env:TEMP/opencode/wi020/probes"` against the hash-checked binary and isolated loopback provider. All 34 [cases and 12 events](../integration/contracts/opencode-2.1.4-inbox-evidence.json) passed, including attachment preservation, ignored text changes, metadata, 400/404/409 responses, late and repeated DELETE, steering and cancellation during execution. Structural comparison with the retained [two paths and 28 schemas](../integration/contracts/opencode-2.1.4-inbox.openapi.json) passed.

Ran the suites sequentially from the repository root with .NET SDK 10.0.402. Logs are under `%TEMP%\opencode\wi020\verified-*.log`.

```powershell
$env:OPENCODE_CONNECTION_TEST_EXECUTABLE = (Resolve-Path artifacts/wi006/runtime/package/bin/opencode.exe).Path
$env:OPENCODE_TASK_TEST_EXECUTABLE = $env:OPENCODE_CONNECTION_TEST_EXECUTABLE
dotnet test --project tests/OpenCodeDesktop.Core.Tests/OpenCodeDesktop.Core.Tests.csproj
dotnet test --project tests/OpenCodeDesktop.Infrastructure.Tests/OpenCodeDesktop.Infrastructure.Tests.csproj
dotnet test --project tests/OpenCodeDesktop.Presentation.Tests/OpenCodeDesktop.Presentation.Tests.csproj
dotnet build OpenCodeDesktop.slnx -p:Platform=x64
git diff --check
```

Core passed 231/231, Infrastructure passed 151/152 and Presentation passed 62/62. The one skip was opt-in discovery of the user's installed local service. The pinned integration test exercised a real parked input, delivery update, server restart, recovery and cancellation by a fresh client. Controlled tests cover late and foreign responses, stale identity, older history, read-only variants, lost responses, draft retention and send gates. The x64 build passed with 165 warnings and zero errors. Whitespace and local link checks passed. Package locks are unchanged.

### Native verification

Used repository-scoped `winapp find-api` and gallery samples from `winapp find-ui` for controls, selection, dialogs and layout. Metadata used SDK 26100 for target 19041 and excluded mismatched installed Windows App Runtime 2.7 metadata. Compiled and launched with `winapp run ./src/OpenCodeDesktop/OpenCodeDesktop.csproj --arch x64 --detach --json`. The final local packaged process was PID 30616, HWND 2951544, AUMID `5b997942-1d29-4b4a-b547-ef4205349465_xqhx3qy4qq3eg!App`, under `bin/Debug/net10.0-windows10.0.19041.0/win-x64/AppX`. Evidence is outside source control in `%TEMP%\opencode\wi020\native`.

- Used `winapp ui inspect --depth 22`, `invoke`, `send-keys --via post-message`, `get-focused`, `get-value`, `set-value` and `screenshot` with the launched PID or window. Client bounds measured 1440×900 and 640×480 effective pixels at 200% scale. Inspected screenshots and UIA names, focus and bounds in `ui-wide`, `ui-compact`, `ui-compact-edit`, `ui-scroll` and `ui-unsupported`. An earlier six-input run verified arrow and Tab navigation across the scroll boundary (`overflow-scrolled`, `overflow-wide`).
- Verified full multiline Chinese text and file name, unchanged-mode validation focus, Escape back to the row, independent queues across sessions, unsaved mode on return and keyboard save. The server retained ID, text and attachment data. Keep preserved both entries and cancellation removed only the selected one. In a short window with a waiting question the initial layout clipped the composer. After the fix, scrolling to the answer buttons left the queue, draft and interrupt control visible together. Cancellation preserved the form, running task, history and other entry (`ui-confirmed`).
- Delivery while editing closed the flyout, announced delivery and appeared once in history (`ui-delivered`). An earlier packaged run also verified automatic dismissal during cancel confirmation (`review-cancel-delivered`). A real metadata-bearing input exposed refresh only, retained its metadata and hid internal values. Sending was disabled until the queue emptied and the draft survived (`draft-check.json`).
- Stopped owned app, provider and server processes. The original workspace settings were restored byte-for-byte, with zero extra credentials and the isolated fixture removed (`cleanup.json`).

The user requested local verification only and no change to the current dark theme. Light and high contrast remain unverified, so the combined native acceptance criterion is open. Keyboard and accessibility evidence is from UI Automation and screenshots. Narrator and live XAML attachment were not run.
