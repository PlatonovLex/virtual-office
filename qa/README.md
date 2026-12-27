# QA — bootstrap / durable context and work queue

This directory contains verification scripts for the **demo backend** and its durable SQLite context and manual work queue. HTTP integration tests below exercise the actual server and persisted database. They are not evidence of a live LLM integration, scheduler, full MVP, or visual acceptance. Use separate disposable databases and browser profiles for mutation tests.

## Running the checks (Windows)

### Real Claude Code smoke (explicit opt-in; not part of offline QA)

Run `Test-Virtual-Office-Claude.cmd` from the project root, or `powershell.exe -NoProfile -File qa/run-claude-live-check.ps1 -ConfirmLive`. The launcher uses built-in Windows PowerShell, no PowerShell 7 on PATH required. It sends at most two real synthetic text requests through Steve's Claude Code, may consume subscription quota, never opens the normal office database, and uses port 15217. It separately checks native resume/persistence and semantic use of a previously approved synthetic p95 latency criterion; if the response omits the criterion or it appeared in the local checkpoint, semantic recall is not independently confirmed (exit 2, native resume PASS). Real native session continuation was confirmed in the user's ordinary Windows environment on 2026-12-25; the earlier opaque marker was refused by the model, not a session transport failure. The revised natural engineering test is parser-tested, not yet live-executed. See `evidence.md`.

From the project root:

```powershell
node qa/static-check.mjs
node qa/browser-smoke.mjs
pwsh -NoProfile -File qa/run-isolated.ps1
```

- `static-check.mjs`: JavaScript syntax, local asset paths, unique HTML IDs, literal DOM references and named roster. It does not open a browser.
- `browser-smoke.mjs`: starts its own static preview at `127.0.0.1:4177` (must be free), launches an installed headless Chrome/Edge with a unique local profile, checks disconnected mode and interactive office/board/profile/chat/activity/reload behavior. Browser and preview processes created by this run are stopped at the end; artifacts/logs go to `qa/.runs/`. To choose Edge explicitly: `$env:OFFICE_TEST_BROWSER='C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe'`.
- `run-isolated.ps1`: sources `scripts/Initialize-LocalSdk.ps1` (portable .NET 10 SDK and offline NuGet feed; project-scoped caches). Requires Node.js 20+. Restores from the local feed and builds into `qa/.runs/<run>/artifacts/`, starts the backend on `127.0.0.1:15187` with a unique SQLite DB, runs real API and asset-delivery checks, then abruptly stops and restarts the same DB. It verifies provider identities, tasks, messages, event IDs, isolated employee contexts with revision conflicts, and work-queue lease recovery. It never connects to a user's existing database. Pass `-Port 15188` if needed, or `-BootstrapOnly` to omit the context/queue checks.
- `frontend-http.mjs`: verifies backend GET `/`, `/app.css` and `/app.js` return HTTP 200 with expected content types and source bytes, before and after restart. This does not render or interact with the UI.
- `context-smoke.mjs`: validates context identity, append with manual origin and task link, independent employee contexts, invalid input and stale revision rejection, a concurrent compare-and-swap append, explicit demo checkpoint attribution and exact restart persistence.
- `queue-smoke.mjs`: tests idempotent enqueue, concurrent claims, one running lease per employee, parallel leases for different employees, block/retry, fence enforcement, lease expiry, completion without automatic board status changes, rejection of completed tasks, and restart recovery/fencing. No AI provider is called.
- `run-orchestrator.ps1` (iteration 3, retained for regression): independently restores/builds the current backend and starts a disposable local DB/API on `127.0.0.1:15197`; rejects port 5187. Runs `runtime-smoke.mjs` against the server, deliberately kills the exact process while a slow demo run is in flight, and verifies recovery after a restart. Leaves logs, DB and witness in ignored `qa/.runs/`. Requires the existing offline SDK/feed, Node.js, and (migration only) Python 3 with stdlib SQLite. Claude is explicitly disabled; no external provider is invoked.
- `runtime-smoke.mjs`: exercises the opt-in deterministic runtime, successful and failed run persistence, distinct/stable employee session references and contexts, concurrent step fencing, explicit retry/handoff, four-stage scripted demo, worker start/stop, late-result rejection after manual board closure, and interrupted run restart recovery. It refuses the default user office port and requires an explicit loopback base; mutating modes still must only be used on disposable data. Simulation faults are marked in task title (`[demo:quota]`, `[demo:timeout]`, `[demo:unavailable]`, `[demo:failure]`, `[demo:slow]`).
- `verify-v2-migration.py`: historical script name, now snapshots all original tables/columns from a settled disposable V2 or V3 SQLite database and checks they are preserved after migration to the chosen V3/V4 schema; verifies `PRAGMA integrity_check`, foreign keys and schema version. Allows new tables/columns, not mutation of existing row data except the version setting. All paths must be inside `qa/.runs/`.

Iteration 4 isolated Claude / prior DEMO regression commands:

```powershell
# Real office HTTP path + newly built native, offline fake Claude CLI; no real provider calls
pwsh -NoProfile -File qa/run-claude-isolated.ps1 -Port 15207
# V3 DEMO regression on V4 backend, Claude forced disabled
pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15208
# V3->V4 migration on settled previous QA DB (source is read-only)
pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15209 `
  -MigrationSource 'qa/.runs/<v3-run>/office.db' -MigrationSourceVersion 3 -MigrationTargetVersion 4
```

`run-claude-isolated.ps1` builds `qa/FakeClaudeCli/` as a native apphost (`claude.exe`) inside a unique run directory; it configures only that fresh **fake executable**, never a real installed CLI. It checks V4 disabled/enabled binding and step, actual process flags/arguments, prompt context isolation, session reuse/masking, explicit handoff, errors, cross-origin/content guards, hidden provider session identifiers and forced restart while an actual HTTP request and fake process are active. The fake process is network-free. The runner stops only its own process and checks the fixture executable path before cleaning up a surviving child process. A successful test is not a successful live Claude answer. See `evidence.md` for separate actual authentication probe outcome.

Previous DEMO runtime and manual regression commands (now build the current V4 backend):

```powershell
# Fresh V3 runtime, forced restart and recovery
pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15197
# Regression of all prior V2 HTTP/context/manual-queue features against V3
pwsh -NoProfile -File qa/run-isolated.ps1 -Port 15196
# Migration from an existing settled disposable V2 QA DB to current V4; source is read-only
pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15198 `
  -MigrationSource 'qa/.runs/<v2-run>/office.db' -MigrationSourceVersion 2 -MigrationTargetVersion 4
```

The `MigrationSource` mode creates a consistent copy before starting the current backend, tests read-only startup and verifies all original data. Choose source version 2 or 3 and target version 4 for current builds (historical V3 builds can use target version 3). The source must be settled without an active running work lease. Use only previous **QA artifacts**, not the user's live office. For adapter unit/contract tests without live network calls, see `scripts/Test-RuntimeAdapter.ps1`.

To test a migration on a **copy of a previous disposable V1 database**, provide both the database and its prior smoke witness. Both must reside inside `qa/.runs/`. The runner uses Python's SQLite online backup API, so it preserves committed WAL changes without modifying the source and then verifies original data before new writes. Example (replace the placeholder paths with actual QA artifacts):

```powershell
pwsh -NoProfile -File qa/run-isolated.ps1 -Port 15188 `
  -MigrationSource 'qa/.runs/<v1-run>/office.db' `
  -MigrationWitness 'qa/.runs/<v1-run>/witness.json'
```

For an independently running disposable API:

```powershell
node qa/smoke.mjs --base http://127.0.0.1:5187
node qa/smoke.mjs --write --capture qa/.runs/witness.json
# Restart backend with the same test DB, then:
node qa/smoke.mjs --verify-restart qa/.runs/witness.json
```

The first command is read-only. `--capture-state <path>` writes a local witness without mutating the API; `context-smoke.mjs` and `queue-smoke.mjs` take their own `--write --capture <path>` and `--verify-restart <path>` options. **Never run `--write` against production/live office data.** A witness path must not already exist. The restart check validates a captured snapshot and assumes no other concurrent clients modifying it. Queue `--verify-restart` deliberately claims and completes the recovered test item, so it also requires a disposable test database.

## Manual acceptance checklist — development build

| Check | Required observation |
|---|---|
| Light pixel-art visual style | Original readable 2D office, no dark background; no cropped major regions at ordinary window sizes. |
| Roster | Китти, Сэм (PM), Сквирри (System Analyst), Анна, Стив (Tech Lead), Виктор, Фокси, Луис shown with human names. |
| Idle state | `zzz` appears above idle staff and disappears during actual work/conversation; no autonomous decorative walking. |
| Agent profile | Click character and roster entry. Matching name, role, runtime/provider explicitly labeled demo; skills, current activity and dialog history. Distinct stable IDs/context references should remain consistent. |
| Employee context | In the API-backed office, view isolated notes/checkpoints/decisions, revision and origin; append a manual entry linked to a task; refresh after a stale update without overwriting another employee's context. |
| Physical task board | Click drawn board in canvas; open Kanban columns backlog, in progress, review, done. Create named task, assign staff, update allowed status, verify card moves. Direct backlog→done rejected; review→in progress allowed. |
| Work queue | Enqueue a board task once, claim a manual lease, block/retry or complete it. The queue record must display genuine status/fence and not imply provider work or bypass board review/QA gates. |
| Agent interactions | Explicit demo step creates recorded assignment/consultation/review/message. Sender visibly walks to recipient, then returns; verify recorded event and actors match animation (no claim of actual AI). Clicking activity opens corresponding dialog/profile where supported. |
| Dialogs | Send manual demo message, verify sender/recipient attribution and profile history, note manual origin rather than internal AI action. |
| History | Open full activity log, compare recent events to office state. No fabricated real-agent events. |
| Mode | Static preview unmistakably disconnect/demo; backend mode also identified as demo until real provider integrations are proven. No invented model/provider identity. |
| Reload | Browser-only demo data survives ordinary reload if persistent demo storage enabled. Separate backend test proves SQLite persistence (not the browser demo). |
| Failure | Stop backend while connected; report offline and do not silently switch to simulated data or claim a sent action. |
| Layout | Verify desktop and narrower viewport, readable labels, accessible board and profile links, no horizontal clipping. |

## Scope / release gate

VO-001 now has evidence of an actual offline build and local startup; durable storage, per-employee context and manual work-queue slices have actual integration and restart evidence. Iteration 3 adds verified **scripted DEMO** scheduling, session references, recorded outcomes, explicit handoff/retry and restart fencing. The DEMO workflow is not real work or independent review. This does not prove all requirements in VO-003-020: real provider execution, native provider sessions, multiple live providers, runtime access to real tools, policy-driven retries, backup/restore of user data, inbox/outbox, policy controls, Scrum/retro improvement workflow, quality gates, operational telemetry and complete production acceptance remain outside the verified scope. The static UI is not the planned React/TypeScript/Phaser implementation, and asset/static checks do not establish browser acceptance.

See [evidence.md](evidence.md) for actual executions.


## V7 direct chat
The existing run-claude-isolated.ps1 also runs owner-chat-smoke.mjs and verifies both employees, idempotency, context isolation, hidden task/work records and persistence after restart. It configures only the compiled CLI fixture on a disposable database and rejects port 5187.
