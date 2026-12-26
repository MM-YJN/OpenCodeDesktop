# WI-021 Fork sessions and expose staged revert

## Details

- Type: Implementation
- Related requirements: [SES-04, REV-02 and interaction reliability](../requirements/overview.md)
- Priority: P1
- Dependencies: [WI-016](WI-016-review-repository-session-changes.md), [WI-018](WI-018-organize-session-history.md), [WI-020](WI-020-manage-queued-inputs.md)
- Status: See the [active work item index](README.md)

## Goal and baseline

Let users branch from supported history boundaries and review/revert work with explicit effects. Use Changes and queue visibility to explain the impact on files, conversation history and parked input.

## Scope

- Verify pinned fork and staged revert stage/clear/commit contracts, supported message boundaries, copied history/session relationships, effects on files/history/inbox, stage persistence, conflicts and repeated/stale mutations. Record exact semantics before implementing user-facing descriptions.
- Offer Fork from supported loaded history boundaries. Create and load the new server session within its actual owning project; retain the original session/draft and select the fork only after successful authoritative loading.
- Offer staged revert only for an inactive session with no pending interactions, queued inputs or unresolved delivery, revalidated before mutation. Expose a server-backed preview in Changes showing affected turns/files and the precise effects established by probes.
- Keep stage, clear and commit distinct. Require an explicit final user action after preview for commit; do not imply that staging is non-mutating unless runtime evidence proves that. Explain any immediate stage effects before staging.
- On clear/commit/fork success, reconcile metadata, history, changes, inbox and attention. On conflicts/lost responses/reconnect, re-query staged/server state and prevent another mutation until the outcome is understood.

## Exclusions and deliverables

No cross-project session movement, worktree creation, arbitrary Git reset/checkout, automatic commit or guarantees of undo beyond the verified server contract. Deliver sanitized pinned evidence, Core history-operation models/state, Infrastructure mapping, native boundary/preview actions and meaningful regressions. If the contract cannot establish safe effects or recoverable stage identity, record a blocker rather than expose an ambiguous destructive control.

## Acceptance criteria

- [x] Forking from each supported boundary yields the verified history/session relationship; original content/drafts remain usable and failures preserve prior selection.
- [x] Unsupported boundaries and active/waiting/queued/uncertain states disable revert with a clear reason; server races are reconciled.
- [x] Before stage/commit, users can see the exact target and verified effects; Changes shows an authoritative preview and exposes distinct clear/commit actions.
- [x] Stage, clear and commit fixture outcomes match the documented file/history/inbox effects; no unrelated project/files are changed.
- [x] Reconnect/restart, external edits, stale targets and uncertain responses cannot cause blind replay or falsely report a completed revert.
- [ ] Contract probes, controlled regressions, x64 build and native fork/preview/clear/explicit-commit acceptance pass.

## Verification requirements

Apply the [shared checks](README.md#shared-execution-and-verification-requirements). Use only disposable repositories and deterministic task histories with known contents, clean/dirty states and multiple boundaries. Capture before/stage/clear/commit file hashes, history, queue and staged-state reads; exercise external changes and stale IDs. Test mutation state machines, ownership, blocked conditions, failed fork loading and lost acknowledgements. Native checks must demonstrate intelligible effects, keyboard access, focus after actions and a reviewable preview before commit; use no real user repository for destructive probes.

## Contract and client decisions

The [runtime paths and schemas](../integration/contracts/opencode-2.1.4-history.openapi.json) and [fixture evidence](../integration/contracts/opencode-2.1.4-history-evidence.json) apply to OpenCode 2.1.4 on Windows. Paths below are relative to `/api/session/{sessionID}`.

- `POST /fork` takes `{"before":"<messageID>"}` (exclusive) or `{}` (through the last record). The client offers completed user, assistant, idle, agent-switch and model-switch records in loaded history. The child has new message IDs, the same project and directory, no copied inbox and a `fork.sessionID` plus `fork.boundary` referencing the original message. Repeating the request creates a distinct child. An empty full fork returned 400 and missing or removed boundaries returned 404. Validate the returned relationship, reload the child and hydrate its task before switching. Preserve the source draft, queued inputs and any later navigation.
- `POST /revert/stage` takes `messageID` and `files`. HTTP 200 and the session's `revert` field expose the target, optional snapshot and file patches across restart. History remains. Omitting `files` can immediately overwrite even an edited target. A fresh stage always sends an explicit boolean and defaults to history only. Restaging, including switching to history only, can rewrite files. The client requires clearing first and only offers user turns, although the server accepted some non-user records.
- `DELETE /revert` returns 204, keeps the turns and restores staged files to their pre-stage versions. It can overwrite edits to those paths. A history-only clear kept edits. A repeated clear can add an idle record. `POST /revert/commit` returns 204, removes the target and suffix including parked input, and leaves current files alone. A second commit without a stage had no further effect. Even a new parked prompt can implicitly commit. Sending and queue delivery changes are blocked while staged. Cancelling a parked input was safe.
- Revert operations returned 409 during an active permission wait, but a parked inbox alone did not block the server. Check ownership, live activity, permissions, forms, delivery and inbox before writing. Re-read the affected range, previous boundary, stage and file comparison before applying a reviewed action. Show the target, turns, paths and patch in Changes. Commit requires separate confirmation with Cancel as the default.
- Limit file restoration to complete, matching paths with supported Git text patches and verifiable current server bytes or confirmed absence. Check the Git post-image again after staging. If verification fails, disable file restoration or finalization of an existing file stage. Users can refresh after resolving edits. Abbreviated Git object IDs and separate reads cannot guarantee atomicity. Concurrent changes during the final request, remote/POSIX services and non-text restores remain unverified.
- Reconcile fresh project sessions, task state, history, inbox and Changes on replies and events. Treat a lost response as uncertain. Check server state without replay, preserve unresolved intents across reconnect and require another check if reads fail. A fork with no returned ID requires inspecting the refreshed session list. Never guess which child to open.

## Verification (2026-12-26)

Ran from the repository root with .NET 10.0.402, PowerShell 7, Node.js and the [pinned 2.1.4 Windows x64 CLI](../integration/contracts/README.md). The two live suites used their own disposable servers.

```powershell
$cli = (Resolve-Path artifacts/wi006/runtime/package/bin/opencode.exe).Path
& docs/integration/verify-session-history.ps1 -ExecutablePath $cli -OutputDirectory "$env:TEMP/opencode/wi021/probes"
& docs/integration/verify-session-history.ps1 -ExecutablePath $cli -OutputDirectory "$env:TEMP/opencode/wi021/recheck"
$env:OPENCODE_CONNECTION_TEST_EXECUTABLE = $cli
$env:OPENCODE_TASK_TEST_EXECUTABLE = $cli
dotnet test --project tests/OpenCodeDesktop.Core.Tests/OpenCodeDesktop.Core.Tests.csproj
dotnet test --project tests/OpenCodeDesktop.Infrastructure.Tests/OpenCodeDesktop.Infrastructure.Tests.csproj
dotnet test --project tests/OpenCodeDesktop.Presentation.Tests/OpenCodeDesktop.Presentation.Tests.csproj
dotnet build OpenCodeDesktop.slnx -p:Platform=x64
git diff --check
```

- Both [verifier](../integration/verify-session-history.ps1) runs passed 56 assertions with 50 state snapshots, 226 recorded HTTP statuses and four event types. The retained four-path slice matched the runtime schema. All 27 schema references resolve. Fixtures covered clean and dirty files, an unrelated file, parked and pending input, restart, stale IDs and repeat requests.
- Core passed 266/266, Infrastructure 161/162 and Presentation 64/64. Only the opt-in discovery test for this PC's installed service was skipped. The pinned client integration exercised fork, stage, clear and commit. Controlled tests cover ownership, late navigation, conflicts, paged targets, unsupported responses, edited files, lost acknowledgements, reconnect, external commit and prevention of implicit commit.
- A new cross-page clear regression failed before the fix and passed afterward. A separate Core run exposed a race in an event-stream test's initial read. Subscribing before writing the events fixed the test. Repeated `OpenCodeDesktop.Core.Tests.exe --filter-method '*UnrelatedEventsAndGlobalActivityDoNotRefreshTrackedSessions'` ten times with one pass per run.
- The x64 solution build passed with 165 warnings and zero errors. Package locks are unchanged. Whitespace and local link checks passed.

### Native verification

Used `winapp find-api ContentDialog ComboBox CheckBox ScrollViewer --project-dir ./src/OpenCodeDesktop --json` and `winapp find-ui --id gallery-contentdialog-2 gallery-combobox-2 --json`. Discovery used SDK 26100 for target 19041 and excluded mismatched App SDK metadata. Built and launched locally with `winapp run ./src/OpenCodeDesktop/OpenCodeDesktop.csproj --arch x64 --detach --json`. Used `winapp ui` inspect, invoke, focus, send-keys, get-focused, scroll and screenshot on the launched processes. Both runs used a disposable loopback provider and repository in the current dark theme at 200% scaling. Evidence below is under `%TEMP%/opencode/wi021/`, outside Git.

- `native/` PID 80844, HWND 35196664, 1440×900 and 640×480 effective pixels. The header menu focused the boundary picker. Entire conversation and a non-user record enabled Fork and explained why revert was disabled. A message action selected the exact turn. Enter forked before turn two, opened a six-record child with an empty draft and focused the composer. The original retained its exact draft (`all-history`, `non-user`, `keyboard-fork-proof.json`, `keyboard-return-proof.json`). A synthetic background Enter once inserted whitespace in the draft. Foreground Enter and UIA Invoke preserved it.
- Changes focused Refresh, supported keyboard navigation and scrolling, showed the affected prompts, ID and patch, and required opting in to restore files. Stage changed the file from turn three to one immediately. Clear restored turn three and kept the turns. Cancel left all 26 records and the stage intact. Explicit Commit retained the first six records, the turn-one file and the original draft, refreshed Changes and returned focus to the composer (`order-preview`, `order-staged`, `reorder-cleared`, `small-patch`, `explicit-confirm`, `explicit-cancel-proof.json`, `committed-proof.json`, `compact-commit-focus.json`). Earlier runs verified a parked input blocked revert and an external file edit disabled both final actions until refreshed with matching bytes (`blocked-queue`, `external`, `external-refresh.json`).
- Staging after returning from a newer fork initially crashed WinUI while reordering the selected tree row. Reproduced under `winapp run ./src/OpenCodeDesktop/OpenCodeDesktop.csproj --arch x64 --no-build --debug-output --symbols` on the same build. Automatic triage lacked JSProvider.dll. Two matching dump frames resolved to `TreeViewItem.MeasureOverride` (`native/symbols-resolved.log`). Creating a fresh visual for a moved row and restoring selection passed the same sequence at both sizes. Diagnostic dumps were removed.
- `native-long/` PID 98848, HWND 40176060, both sizes. A persisted history-only stage started at turn two, 60 records from the end. The preview listed all 15 affected prompts. Clear confirmed all 66 original IDs in order plus one idle record, with unchanged file hashes. This covered the corrected cross-page result check. Fork before turn 15 produced a 58-record child. In the compact window, file staging restored turn 14 immediately and retained all 67 records. Confirming removed only the suffix, leaving precisely the original first 58 IDs. The child conversation, empty inbox and unrelated file were unchanged (`pages.json`, `old-preview`, `old-cleared`, `child-proof.json`, `compact-files`, `after-stage-proof.json`, `compact-confirm`, `post-commit-proof.json`, `wide-result`).
- Both `cleanup.json` records confirm byte-for-byte restoration of workspace settings, zero added credentials, removal of fixtures and stopped servers. The owned apps and providers also exited.

The user requested local verification without changing Windows themes. Light and high contrast at both sizes remain open. UIA and screenshots cover accessible names and focus. Narrator and live XAML attachment were not run.
