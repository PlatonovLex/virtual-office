# QA evidence

## 2026-12-25 — user Windows native session resume PASS; semantic marker refused

Founder ran the fixed Windows PowerShell launcher (`qa/.runs/claude-live-20261225-125706-541c43de`). Both real model calls completed, including the `--resume` invocation after backend restart, and both persisted. The final strict marker comparison failed (exit 1); read-only examination of the isolated SQLite and the single exact matching local native session transcript showed the two run rows have the same session UUID, two completed work items, two `claude-code` checkpoints, both user turns and corresponding assistant replies in one transcript, including the second user turn linked to the first assistant response. Claude explicitly identified the two-turn opaque-marker QA request as a potential prompt injection, declined to reproduce it, and offered a security improvement recommendation. It did not actually send an inter-agent message. These observations verify native session continuation, not exact semantic recall of the marker. No user production data was sent; only the disposable synthetic test transcript was inspected.

Revised the live smoke test to use ordinary synthetic engineering facts (a p95 latency decision followed by acceptance criteria), rather than extracting opaque strings. The test now reports native resume success and semantic recall independently, including inconclusive cases. PowerShell 5.1 parser and numeric matching passed; the revised semantic scenario was not run live. No extra vendor calls required to diagnose the submitted result, no changes to agent security instructions. User office unchanged.

## 2026-12-25 — real Claude Code, initial success; native resume unverified

**Verdict:** user re-authenticated. Real Steve execution through a disposable office succeeded: model output `READY`, fixed runtime, durable run, completed queue work, exactly one `claude-code` checkpoint and stored internal session reference. No real office tasks/files sent. After API restart that record persisted; continuation of the native session failed and was not replayed. No corresponding transcript found in default Claude profile; cause is unconfirmed (possible profile write restrictions in execution environment). User office and DB remained untouched.

| Check | Result | Evidence |
|---|---|---|
| `claude auth status` | PASS | Claude.ai Pro, logged in; actual first model response also confirms authorized access. |
| `qa/run-claude-live-check.ps1 -ConfirmLive -Port 15217` | PARTIAL | `qa/.runs/claude-live-20261225-115113-66e74d80`: 0 build errors/warnings; real first run succeeded, output `READY`, SQLite inspected read-only confirmed queue completed and checkpoint persisted. Harness failed its PowerShell array lookup AFTER real success, corrected without repeating first request. |
| Same runner with `-ResumeEvidence` on the exact disposable folder | BLOCKED | Reused previous run and checkpoint, confirmed API restart persistence; second real CLI invocation returned normalized `failed`. Session reference remained saved; no transcript file with exact ID found in default profile; no auto replay. |
| `scripts/Test-RuntimeAdapter.ps1` | PASS | 20 CLI contract groups (new missing-native-session error redaction) and 22 existing HTTP mocks. Separate live runner parses successfully. |

The user can explicitly run `Test-Virtual-Office-Claude.cmd` in their usual Windows environment to check native session storage. It requests confirmation, builds isolated artifacts, never uses port 5187, sends only synthetic tasks and limits to two calls. Live QA remains separate from routine fake/regression tests. The later user-run evidence above independently verifies native session persistence; the original strict marker recall did not pass.

Launcher correction (2026-12-25): the user's normal Windows PATH did not contain `pwsh` (exit 9009). The `.cmd` now explicitly invokes the built-in Windows PowerShell executable; the live smoke runner passed the Windows PowerShell 5.1 parser. No additional real requests were made during this correction.

## 2026-12-24 - iteration 4 (Steve / Claude Code)

**Verdict:** the V4 office-to-native-CLI execution path passes isolated integration with a freshly compiled **fake local Claude CLI** (zero external calls). This proves local orchestration, not a verified real Claude response. The Bootstrap Lead separately made two minimal live authentication probes; both failed, and the diagnostic repeat reported HTTP 401 / expired OAuth access token. Re-login and a conscious live test are still required. No successful live Claude execution. No user database or running office process was touched by QA.

| Actual execution | Result | Evidence |
|---|---|---|
| `pwsh -NoProfile -File qa/run-claude-isolated.ps1 -Port 15207` | PASS | `qa/.runs/claude-v4-20261224-175640-6d5cb2dd/` (final rerun including explicit MCP disallow flag and request-guard checks). API and freshly compiled fake apphost build: 0 warnings/errors. **12 grouped integration checks**: disabled 1, enabled/crash 7, restart-disabled 2, restart-enabled 2. Four isolated API starts, one forced termination while actual HTTP and child process in flight; seven fake CLI invocations, no actual provider. Earlier initial suite also passed (`claude-v4-20261224-175505-e17a1755`). |
| `pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15208` | PASS | `qa/.runs/runtime-v3-20261224-175645-6cb7e305/`: V3 DEMO regression on V4 backend, 15 runtime integration/restart + 6 HTTP asset checks, **21 grouped checks**; 0 build warnings/errors. |
| `pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15209 -MigrationSource 'qa/.runs/runtime-v3-20261224-174333-9fd91c33/office.db' -MigrationSourceVersion 3 -MigrationTargetVersion 4` | PASS | `qa/.runs/runtime-v3-20261224-175651-a20ed037/`: settled prior V3 DB copied using SQLite backup; 11 storage + 1 runtime read-only + 3 HTTP asset, **15 grouped checks**. V3->V4 schema migration, SQLite integrity/FK pass; all 222 prior rows and columns (8 agents, 13 tasks, 12 messages, 137 events, 12 context entries, 12 work items, 2 settings, 18 runs, 7 sessions, 1 workflow) preserved, schema version excepted. 0 build warnings/errors. |
| `node qa/static-check.mjs`; parser checks for 3 PowerShell runners, Python source | PASS | 51 unique DOM IDs, expected roster, local assets, DOM references, JS syntax including Claude suite; all harness source parsers pass. No browser rendering claim. |
| `scripts/Test-RuntimeAdapter.ps1` (Bootstrap Lead's suite) | PASS | 19 Claude parser/config/preflight groups plus 22 existing mocked OpenAI-compatible groups; builds 0 warnings/errors. No live call in contract suite. |
| Two separate minimal live Claude authentication probes (Bootstrap Lead, not the QA fixture) | BLOCKED | Both failed; diagnostic repeat confirmed HTTP 401 / expired OAuth access token. No successful live Claude answer/verification. |

### Verified by V4 API / fake native executable tests

- Disabled by default: unavailable provider prevents binding/step with zero mutation or process launches. Steve-only one-way binding is explicitly requested, refuses repeated or active-lease binding, preserves employee context, skills and instructions, and leaves all other employee identities unchanged. Cross-site/foreign and other-local-port origins rejected (403), non-JSON rejected (415), missing targeted work rejected. Legacy older DEMO step cannot simulate Steve after binding.
- Automatic DEMO scheduler and targeted DEMO cannot execute live-bound Steve. The same DEMO scheduler still processes another employee. Explicit Claude request cannot target a different runtime. Two competing targeted live steps produce exactly one success and one conflict.
- Fixture sees a single first-session GUID argument and identical `--resume` GUID on the following requests, even after restart. CLI execution verifies fixed model, JSON stdout, stdin prompt, empty tools/setting sources, MCP disable/disallow, non-interactive permissions, one turn, fixed budget, hook and slash-command controls. Own manually seeded context and prior `claude-code`-attributed fixture checkpoint are supplied; Kitty's private marker is absent. Session reference is null publicly; even when fake output echoes exact UUID, it is masked in public output, events, context and queue.
- Run/checkpoint/events recorded with `claude-code` attribution, board not auto-closed. Fake quota and process failure block task, save normalized error, do not write successful checkpoint, reveal raw stderr, automatically retry or change employee. Explicit manual handoff after quota advances fence and permits another employee's DEMO run without moving Steve's private context, runtime or session.
- Forced API process stop with in-flight native fake and live HTTP request: current manual lease complete/block/handoff refused; process termination results in persisted `interrupted` run, blocked queue and advanced fence; no invented result/checkpoint/message or auto replay. Disabled restart keeps fixed Steve binding and refuses fallback. Enabled restart allows an explicitly requested **new** work item with stored session resume; interrupted old item stays blocked. Old terminal run records and message IDs persist exactly.

### V4 limits

No verified live model answer, native vendor-side session persistence, actual subscription/quota consumption, network behavior or independent code review is claimed. The native fake has no network implementation. The mocked CLI flags are verified as actual arguments sent, not evidence that every deployed Claude version honors them. The live authentication issue and browser/visual acceptance are separate from API integration. No production security, load, multi-user or complete Scrum/retro acceptance claim.

## 2026-12-24 - iteration 3 (actual backend, deterministic runtime)

**Verdict:** V3 opt-in **DEMO** runtime execution, recorded employee workflow, persisted run outcomes and session references, explicit retry/handoff, fenced result commit, and forced restart recovery pass isolated HTTP integration. Existing V2 features also pass regression; a V2 database copy migrates to V3 without changing old data apart from the schema version. No real AI provider or user database was accessed.

| Actual execution | Result | Evidence |
|---|---|---|
| `pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15197` | PASS | `qa/.runs/runtime-v3-20261224-174333-9fd91c33/`: isolated offline build, 0 warnings/errors; **11 initial runtime** + **4 restart runtime** grouped checks; 6 additional HTTP asset checks before/after restart, 21 in total. Deliberately terminated the disposable server with a slow run in flight. |
| `pwsh -NoProfile -File qa/run-isolated.ps1 -Port 15196` | PASS | `qa/.runs/20261224-174350-faba3bc9/`: isolated V3 build, 0 warnings/errors; V2 regression **34 API/restart groups** (9 bootstrap, 6 context, 7 queue, 3 capture, 4 bootstrap restart, 2 context restart, 3 queue restart), 6 HTTP asset checks; 40 in total. |
| `pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15198 -MigrationSource 'qa/.runs/20261223-124234-bc790487/office.db'` | PASS | `qa/.runs/runtime-v3-20261224-174428-106ed949/`: consistent SQLite backup of disposable settled V2 DB, isolated V3 build with 0 warnings/errors; 3 asset + 1 runtime read-only + 8 storage groups, **12 grouped checks**. Version 2->3; SQLite integrity and FK checks OK, all 70 original rows (8 agents, 6 tasks, 3 messages, 42 events, 5 context entries, 4 work items, 2 settings) preserved in original columns except schema version. |
| `node qa/static-check.mjs`; PowerShell parser and Python source compile | PASS | 41 unique DOM IDs, expected roster, local assets and element references, JS syntax including `runtime-smoke.mjs`; harness PS and Python parse. Source-only, not a browser acceptance claim. |
| `scripts/Test-RuntimeAdapter.ps1` (Bootstrap Lead's separate contract suite) | PASS | 22 mocked HTTP transport/response contract checks, 0 build warnings/errors; not a live external-provider call. External adapter is source-only, unavailable from office execution API. |
| `pwsh -NoProfile -File qa/run-orchestrator.ps1 -Port 15197` (final backend/UI integration rerun) | PASS | `qa/.runs/runtime-v3-20261224-174602-d4acc3ae/`: final post-deadline-guard build, 0 warnings/errors; all 15 runtime groups and 6 HTTP asset checks passed again. |
| `node frontend/tests/context-logic.mjs`; `node frontend/tests/runtime-logic.mjs`; `node --check frontend/app.js` (frontend subagent) | PASS | Mock logic and source checks for runtime, old/offline API and handoff; not live browser acceptance. |

First migration attempt `qa/.runs/runtime-v3-20261224-174345-b6259bd9/` built and started correctly, then its verifier hit a Python CP1252 console `UnicodeEncodeError` when printing an arrow. ASCII output fixed the harness; direct re-verification of that copy and a complete clean rerun both passed. The installed Python wrapper printed `Failed to find real location of C:\Users\Lex\miniconda3\python.exe` warnings but completed SQLite backup/verification with exit code 0 in the clean run. These are test-environment/harness issues, not failed database migration assertions.

### Verified behavior

- Disabled-on-start worker; queue remains untouched without opt-in; explicit manual step and automatic start/stop; repeated/concurrent targeted step admits exactly one successful run. Available runtime registry entries are simulation-only.
- Persisted terminal outcome, timestamps, output/error, employee/runtime IDs, session reference, fence and attempt; same employee retains its session reference across two tasks, distinct employees remain independent. Exactly one task checkpoint and unchanged pre-existing context entries on success. Never auto-closes the board task.
- First-attempt scripted quota, timeout, unavailable and failure block work; no successful checkpoint or silent reassignment. Explicit handoff advances fence, records text and owner, keeps both employees' original context and runtime bindings, and permits a second attempt by the selected employee. Explicit retry succeeds after scripted failure. An empty eligible queue returns null.
- Dedicated scripted scenario passes the same work item through Kitty -> Sam -> Victor -> Foxy; four separate run records/checkpoints, coworker messages with `scripted-demo` attribution, no real review/AI or automatic Done claim.
- Runtime-owned lease rejects manual complete, block and handoff. Legal manual closure of the board task while a slow run computes invalidates its late result: interrupted, queue blocked with advanced fence, no checkpoint/message, cannot retry/handoff a done task.
- Abrupt process termination preserves terminal records, employee context and message IDs; abandoned run becomes `interrupted`, requeues at higher fence, rejects stale claim/complete, and permits one new successful run/checkpoint. Worker remains disabled after restart.

### Limits

The worker intentionally uses the deterministic fixture, not a real model, filesystem/shell task environment, or genuine code review. Scripted quota/timeout do not establish actual provider behavior. The optional OpenAI-compatible adapter was contract-tested behind a mocked transport but is not enabled/registered for dispatch; credentials, real network/session behavior and multiple live providers remain unverified. No throughput, load, deep security, production multi-user, full Scrum/retro, or user-data backup/restore acceptance. HTTP asset delivery and static parsing do not prove canvas visuals, animations or interactive UI behavior; browser acceptance is separate.

## 2026-12-23 — iteration 2 (actual backend)

**Verdict:** bootstrapping, revisioned employee context, and manual durable lease queue pass real HTTP integration and restart tests. V1→V2 migration passed on a copy of the previous disposable test DB. The former SDK blocker is resolved (portable SDK + offline feed); visual/browser interaction and real AI providers remain unverified / unimplemented.

| Actual execution | Result | Evidence |
|---|---|---|
| V1 pre-existing compiled API, started with SDK `10.0.405`, fresh isolated DB | PASS | `qa/.runs/bootstrap-v1-6d080d37ebb042928cccee6e65ea2299/`: 9 initial API checks, 4 after forced process stop/restart; task/status/message/events and identities preserved. |
| `qa/run-isolated.ps1` on fresh V2 DB | PASS | `qa/.runs/20261223-124101-498339f9/`: offline restore and independent build 0 warnings, 0 errors; 9 bootstrap, 6 context, 6 queue, 3 capture, 4 bootstrap restart, 2 context restart, 3 queue restart checks (33 grouped PASS checks). |
| `qa/run-isolated.ps1 -Port 15188 -MigrationSource <V1 QA DB> -MigrationWitness <V1 witness>` | PASS | `qa/.runs/20261223-124134-c15bb621/`: made a SQLite backup copy; all 4 original migration assertions passed before writing to migrated DB. Subsequent 9 bootstrap, 6 context, 7 queue (including no automatic board status changes), 3 capture, 4/2/3 restart checks passed — 38 grouped PASS checks in total. Offline restore/build 0 warnings and 0 errors. |
| `node qa/static-check.mjs` (current frontend and all QA JS) | PASS | 21 unique DOM IDs, local asset paths, expected roster, literal element references, JavaScript syntax. |
| `qa/run-isolated.ps1 -Port 15189` (fresh V2 DB, latest suite and HTTP assets) | PASS | `qa/.runs/20261223-124234-bc790487/`: independent offline restore + build 0 warnings, 0 errors. All 34 grouped API and restart checks passed (9 bootstrap, 6 context, 7 queue, 3 capture, 4/2/3 restart). Six further HTTP asset checks passed (three before and three after restart): GET `/` (5285 bytes), `/app.css` (16544 bytes), `/app.js` (44163 bytes), all HTTP 200 and content types correct; exact bytes match the frontend files. Thus 40 grouped checks total. |

QA artifacts are in ignored `qa/.runs/` subdirectories. Each run started only its own local process with unique DB and test port, and stopped that process. No user office database or real AI provider was accessed.

### Verified behavior

- Context: distinct stable context IDs; exact Unicode note and task link; explicit `manual` origin and `scripted-demo` checkpoint; independently persisted revisions; invalid/missing fields and unknown agent/task rejection; 409 stale revision; exactly one of two concurrent same-revision appends succeeds; both test employee contexts match captured JSON after restart.
- Work queue: idempotent enqueue and assignment; concurrent claim only one winner; one active lease per employee, distinct employees can run leases in parallel; invalid/stale operations leave state unchanged; block note/blocked state, retry with advanced fence and successful completion; old/expired lease completion rejected; work-item completion does NOT auto-complete a board task or bypass review; completed board task rejected for new queue work.
- Recovery: expired lease returns to pending with advanced fence; interrupted running lease recovers after restart with a new fence; old claim/complete rejected; new lease can safely claim and complete; completed/pending items unchanged after restart. V1 tasks/messages/event IDs/agent-provider-context bindings preserved on migration.

### Remaining acceptance limits

HTTP delivery and static syntax checks do not verify rendering, animation, click paths, interaction with the newly added context/queue controls or viewport layout. The earlier headless Chrome/Edge blocker remains; no new visual/browser test pass is claimed. Queue leases are explicitly **manual**; there is no real model task executor, external provider integration, autonomous scheduler or validated complete quality-gate workflow. No general load/performance, security, backup/restore-of-user-data, provider-quota, or production acceptance claim is made.

## Historical 2026-12-22 — original scaffold checks

**Verdict:** source/static checks passed. Real backend integration and visual browser checks remain unverified in the current execution environment; the starter should not be presented as a fully tested MVP.

| Executed check | Result | Evidence |
|---|---|---|
| `node qa/static-check.mjs` | PASS | 20 unique DOM IDs, local asset references, literal element ID references, eight named roster strings, JS syntax checks. No browser involved. |
| PowerShell `Parser.ParseFile(...qa/run-isolated.ps1...)` | PASS | No script parse errors. |
| `node qa/smoke.mjs --help` | PASS | Prints expected flags and disposable-data warning. |
| `node qa/smoke.mjs` | BLOCKED | `ECONNREFUSED 127.0.0.1:5187`; no backend listening. 0 API checks passed. |
| `pwsh -NoProfile -File qa/run-isolated.ps1` (equivalent script invocation) | BLOCKED | `.NET 10 SDK is required. No application tests have been executed.` Correct preflight abort. |
| `dotnet --list-sdks` | BLOCKED / prerequisite missing | Empty SDK list. `dotnet --list-runtimes` reports only Microsoft.NETCore.App 6.0.16 and 8.0.21; no .NET 10 / ASP.NET Core runtime listed. |
| `node --version` | PASS / tooling | v26.13.0. |
| `node qa/browser-smoke.mjs` (Chrome) | PARTIAL / BLOCKED | Local static preview HTTP served, `/api/office` correctly refused with HTTP 404; first harness check passed. Chrome headless process exited with code 4294930433 before DevTools. No UI checks or screenshots completed. |
| `$env:OFFICE_TEST_BROWSER='C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe'; node qa/browser-smoke.mjs` | PARTIAL / BLOCKED | Preview HTTP and explicit unavailable backend passed. Edge generated a DevToolsActivePort marker then its process exited with code 0; direct local DevTools `/json/list` timed out. No UI checks or screenshots completed. |

The browser bootstrap tests were attempted before the final expansion of the test flow. Subsequent script syntax was rechecked; expanded browser tests were not executed successfully. Both preview processes created for testing were terminated. Browser UI behavior awaits a working client browser or separate CUA verification by the Bootstrap Lead.

## Open issues and risk

- **Blocker:** install/enable .NET 10 SDK and restore dependencies, then run `qa/run-isolated.ps1`; until then no build, migration, API, transactional negative case or restart claim is verified.
- **Blocker for visual acceptance:** this environment did not permit a usable isolated browser CDP session; run manual checklist or browser harness on host. Canvas rendering, pixel layout, physical board click and real animations are unverified by QA.
- **Implementation limit:** mock/demo-only runtime and browser storage are explicitly not actual persistent model context, real model adapters or genuine autonomous agents. Frontend lacks the planned framework stack; eventual replacement/port needs tests.
- **Test harness limit:** smoke tests exercise a single-user, isolated seed database; contention, crash timing, provider quotas, authentication, authorization, and scheduler/handoff need additional dedicated tests when implemented.

## Employee dossier UX regression (2026-12-25)

- PASS: static-check, profile-logic (DOM stand-in), context-logic, runtime-logic and claude-logic. No provider calls.
- PASS: CUA read-only verification on running user office. Steve's existing succeeded result rendered in document format, 16 px text, 519.6 CSS px width in narrow viewport; formatted headings, list, code and table observed. Selected run and scrollTop (1778.67 px) were unchanged across live polling and context-tab round trip. No user DB writes or Claude executions.
- Browser smoke adjusted for modal open/close and dialogues tab; full isolated CDP suite not rerun in this iteration. Founder visual acceptance pending.


## V5 consultation slice (2026-12-25)

- PASS native fake CLI/API regression: 12 existing groups + 5 consultation groups; proposal vs actual message, approval idempotency, exact recipient, actual successful DEMO response and provenance, context, decline and restart. No model calls.
- PASS V4→V5 migration on disposable database: 129 existing rows preserved (schema value updated), integrity/FK checks. HTTP static Cache-Control no-cache verified. Working DB untouched; online backup integrity/FK PASS.
- PASS runtime-adapter contract (22 HTTP mock groups and 22 Claude parser/config tests); clean compile. Static JS checks PASS.
- Isolated browser port was inaccessible from embedded browser; V5 visual acceptance pending. No claim of real-to-real execution.



## V6 (2026-12-25)

- Full isolated fake CLI regression PASS, qa/.runs/claude-v4-20261225-205307-ae3d357f: 12 Claude groups, 5 consultation groups, 2 Codex cross-runtime/resume groups. Permanent Anna binding, exact recipient, separate session, private context guard, real-route provenance, explicit continuation through prior Claude session, blocked quota, no fallback. All provider outputs synthetic; no model calls.
- PASS 22 HTTP mock + 22 Claude + 10 Codex parser/config contract groups; 0 build warnings/errors. Static and profile/context/runtime/Claude/Codex JS mock tests PASS.
- PASS V5→V6 disposable migration: 162 original rows preserved (including 2 consultations), integrity and FK valid. Working DB read-only backup made before V6; no working data uploaded. V6 visual and real provider acceptance pending.


### V6.0.1 — совместимость Windows PowerShell 5.1 (2026-12-25)

В пользовательском запуске обнаружены две ошибки bootstrap: .NET Framework не содержит IsPathFullyQualified; переменная $home конфликтует с автоматической $HOME. Исправлены проверка абсолютного Windows-пути и имена переменных. На реальном Windows PowerShell 5.1.26100.9444 найден установленный Codex CLI 0.180.0 (npm). Скрипт Start-Office.ps1 -ClaudeCode -Codex успешно собрал и запустил backend на изолированном порту 15231 с отдельной SQLite, модели не вызывались; процесс остановлен. HTTP-проверка из отдельного инструментального процесса истекла по тайм-ауту. Проверка login status из ограниченного окружения не прошла из-за Access is denied при канонизации CODEX_HOME; отдельный auth.json пока не обнаружен. Требуется повторить Login-Anna-Codex.cmd в пользовательской консоли, затем Start-Virtual-Office-Agents.cmd. Рабочая БД не менялась.


## V7 (2026-12-25)

- PASS full fixture-based integration: qa/.runs/claude-v4-20261225-215324-fdb074af. Existing 12 Claude, 5 consultation, 2 Codex groups and 2 owner-chat groups. Both fixed adapters, exactly one call per message, duplicate rejected/reused correctly, own context, invisible internal work, restart history and continuation. Synthetic CLI only, zero real model requests.
- PASS isolated V6→V7 migration: 250 original rows preserved, SQLite integrity_check=ok, no FK violations, empty new owner_chat_turns.
- PASS API and CLI fixture build 0 warnings/errors; frontend static checks and existing five logic tests. No full visual test of V7 yet.
- Working SQLite online read-only backup verified, no writes/migration to production DB and no server restart.


## V7.1 managed launcher (2026-12-26)

- PASS staged .NET 10 build (0 errors/warnings), isolated apphost port 15239, unique health identity, verified SQLite online backup, graceful managed shutdown via marker. Evidence: qa/.runs/managed-host-94e0ad1e41b54501a59e0401c2bddf32.
- PASS production takeover via project launcher in Windows user session: old V6 backend replaced, same port 5187, /api/health V7.1 / managedInstance aa7ba10cb48f406bb838a6ab331b86c4, verified backup, same fixed Steve/Anna bindings, both adapters available. Browser reload: Steve profile opens Chat, input enables Send, clearing disables it. No real provider requests.
- Follow-up regression planned: managed-to-managed restart during an in-flight fixture provider call; previous old-to-managed takeover was idle.
