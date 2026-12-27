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

## V8.1 local engineering workspaces

`qa/workspace-isolated.ps1` runs native Git against a disposable synthetic repository only, with isolated DB/port and real providers disabled. Covers default-off policy, allowlist/role/status and legacy queue guards, pinned committed non-HEAD base, independent worktrees, idempotency, redacted failures, interruption recovery and additive V7→V8 migration. Never run on port 5187. `-NegativeOnly` deliberately skips normal successful cloning/checkout and uses synthetic reserved-state data only in the disposable DB; it cannot pass the full native acceptance. See evidence.md for actual results. `frontend/tests/engineering-task-logic.mjs` covers the UI using mock HTTP and DOM; it is not a browser acceptance test.

## V8.2 bounded team work

`qa/team-work-isolated.ps1` uses only freshly compiled fake native CLI processes and a disposable DB/port (15230 by default; never 5187). Covers fixed live-route employee bindings, exactly three sequential calls, session separation, task/previous-output sharing, handoff events, protected lease/queue, idempotence, quota stop, crash/restart, and V8→V9 exact prior-table preservation. No provider auth, model quotas or real live response are verified. `frontend/tests/team-work-logic.mjs` tests UI with mock HTTP/DOM and qa/browser-smoke.mjs checks disconnected/demo guarding when browser is available. The workspace negative suite supports final V9 schema; no positive clone test in the restricted session.

## V8.3 token accounting

```powershell
powershell -NoProfile -File qa/token-usage-isolated.ps1 -Port 15232
```

The isolated runner configures only a freshly built fake native CLI with a unique database under `qa/.runs/`. It verifies additive V9 → V10 migration with historical real runs whose usage stays unknown, persistence of both providers' reported token fields and normalized totals, partial quota usage, DEMO exclusion, no duplicate consumption records on conflicting dispatch, read-only local reports, and exact day/week/month boundaries in Asia/Tbilisi (including exclusive end, known zero, failed attempts and restart). A second disposable database tests exact raw-JSON aggregation above `Int64.MaxValue`. It rejects port 5187 and may reuse a compiled V8.3 API DLL only from `qa/.runs/`. No provider account, subscription, real output or live usage response is tested.

## V8.4 four fixed roles and product workflow

```powershell
.\qa\product-work-isolated.ps1 -Port 15242
```

Freshly compiled fake CLI only, test directories and dummy credential metadata markers inside qa/.runs. Tests missing independent auth while existing slots stay available, explicit binding and cross-employee rejection, no converting old script demo into paid invocation, separate role context/session/direct chats and reported usage, explicit bounded PO/PM dispatch, approval and atomic backlog insert, revision and malformed PO, invalid PM batch all-or-none, local API guards, idempotent repeats, crash during Sam after valid PO followed by restart/blocked/no replay, SQLite integrity/FK. No actual authorization, provider account, production SQLite, Git mutation or browser acceptance. Run existing team/token/workspace regression suites with V8.4/v11. The native positive Git clone remains a separately blocked acceptance.
## V8.5 explicit product revision / V12 migration

```powershell
.\qa\product-revision-isolated.ps1
```

Disposable run directory in `qa/.runs`, fake provider only, separate loopback port 15243 (production 5187 refused). Compiles API and synthetic CLI, verifies initial PO reason and return to Steve, reconstructs V11 rejected-plan database and checks exactly-once V12 routing without provider calls or rewriting original run outputs. Explicit revision accepts only checked round/client UUID; Steve→Kitty→Sam runs once if Kitty approves, another rejection permits a later explicit round. Checks all stage roles and isolated native-session/context markers, real-fixture feedback and revised plan, immutable initial evidence, hidden tasks and generic-route guards, concurrent/stale/replay guards, validated atomic PM backlog and no partial invalid PM cards, crash during PM followed by blocked/no retry after restart, SQLite integrity. Does not consume real subscription quota or access production.

## V8.7 structured Sam results / V14 migration and explicit recovery

```powershell
.\qa\product-revision-isolated.ps1
.\qa\product-work-isolated.ps1
.\qa\token-usage-isolated.ps1
```

The revision suite now reconstructs a disposable V13 blocked PM stage with a successful clipped run and a matching synthetic native transcript in its dedicated Sam config. It checks V14 migration without changing the original run/checkpoint, exact six-card recovery in the same round without new provider calls, missing/tampered/ambiguous/wrong-session/time/cwd/model/tool transcript rejection, and concurrent/stale replay guards. The fresh structured-answer tests verify fenced JSON longer than 4,000 characters and full six-card descriptions, with a separately stored complete payload and bounded ordinary context checkpoint; malformed, extra prose, duplicate titles, invalid assignee, and >12,000-character responses leave the board unchanged. The initial PO→PM route also tests six-card long results, and existing token-meter, role/session, crash/restart and SQLite integrity assertions remain active. All transcript data, native binaries, and database files are synthetic and isolated under `qa/.runs`.

## V8.8 GitHub and engineering readiness

- `Test-Virtual-Office-GitHub.cmd` in the normal Windows user session runs `qa/github-readiness.ps1`. It checks the exact registered GitHub origin and local committed `main` without updating the real source or index, reports whether the source is dirty, and tries a **synthetic** independent local Git clone, pinned to committed main with the dirty/untracked source excluded. On denial the fixture stops; no retry, permission change or fallback shell.
- The launcher asks separately whether to check authenticated **read** access to the fixed GitHub repository. Choose **N** to stay offline; choose **Y** to use `git ls-remote` with noninteractive SSH, already trusted host key and native existing credentials. It does not read private-key/token contents, assume write rights, establish rulesets, push anything, or update local refs. A successful read proves remote `main` reachability only; compare its returned commit to local committed `main` and independently check branch protection and write authorization later.
- `qa/workspace-isolated.ps1 -Port 15253 -NegativeOnly` now also verifies the V8.8 owner attachment/clarification endpoint in a disposable DB: existing untouched Developer/Tech Lead backlog card, no added task/AI run/workspace, exact original ID/description, idempotent concurrent replay, stale/conflicting/wrong-role/status/queue/project/hidden-chat and HTTP guards, restart and V7→V14 migration. The positive native **office API** workspace acceptance still requires running the same suite without `-NegativeOnly` in a normal Windows environment with allowed Git process/metadata access. Passing the standalone synthetic clone does not establish that API acceptance, remote push, or actual agent code execution.
