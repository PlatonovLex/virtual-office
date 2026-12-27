# Virtual Office — local API (bootstrap)

Backend bootstrap, iteration 3. It uses ASP.NET Core (.NET 10) and Microsoft.Data.Sqlite 10.0.16; no Docker, PostgreSQL, or external database process. The opt-in runtime executes a deterministic demo adapter only. Real AI providers are **not connected**. The returned runtime label and scripted interactions are intentionally marked Demo.

## Start

Install the .NET 10 SDK if missing. From the root:

```powershell
dotnet restore backend/VirtualOffice.Api.csproj
dotnet run --project backend/VirtualOffice.Api.csproj
```

Open `http://127.0.0.1:5187/`. If the sibling frontend directory exists, it is served at the same origin. Health check: `GET /api/health`.

- Set `VirtualOffice__DbPath` to override the path (default `backend/data/virtual-office.db` when started by dotnet run).
- Set `VirtualOffice__FrontendPath` to override the frontend location.
- Set `ASPNETCORE_URLS` to override the bind address; keep localhost for the single-user bootstrap.

## API

| Method | Endpoint | Result |
|---|---|---|
| GET | /api/office | Persistent snapshot: agents, tasks, messages, events |
| POST | /api/tasks | title, description, assigneeId, priority; 201 |
| POST | /api/tasks/{id}/status | status; 200, restricted transition |
| POST | /api/messages | fromAgentId, toAgentId, text, optional taskId; 201 |
| GET | /api/agents/{id}/context | Agent's independent context ID, revision and chronological entries |
| POST | /api/agents/{id}/context | kind, text, optional taskId, required expectedRevision; updated context; 200 |
| GET | /api/work-items | Administrative queue, including expired-lease recovery |
| POST | /api/work-items | taskId; stable idempotent work item; 200 |
| POST | /api/work-items/{id}/claim | expectedFence, leaseSeconds (1–3600, default 30); 200 |
| POST | /api/work-items/{id}/complete | fence, optional note; 200 |
| POST | /api/work-items/{id}/block | fence, required note; 200 |
| POST | /api/work-items/{id}/retry | expectedFence; blocked → pending; 200 |
| POST | /api/work-items/{id}/handoff | expectedFence, assigneeId, reason; new assignee and advanced fence; 200 |
| GET | /api/runtime | enabled, mode, persisted runs, adapter availability |
| POST | /api/runtime/start | Explicitly enable automatic demo dispatch; runtime snapshot |
| POST | /api/runtime/stop | Disable new automatic claims, allow current run to finish; runtime snapshot |
| POST | /api/runtime/step | `{ "workItemId": "…" }` for a specific pending item or `{}` for the next eligible item; `{run}` |
| POST | /api/runtime/demo-scenario | Create a dedicated demo task and queue item; WorkItemView |
| POST | /api/demo/step | Legacy v1/v2 scripted interaction (separate cursor); snapshot |
| SignalR | /hubs/office | office.changed notification; reload snapshot |

Priorities: low, medium, high. Task workflow: backlog → in_progress → review → done; review → in_progress for rework. Repeating a status is idempotent. Invalid requests are rejected before committing. Messages and events carry an explicit `origin` of `manual` or `scripted-demo`; manual operations must not be attributed to an AI employee. Manual task/status changes therefore have a null `fromAgentId` (Founder/UI origin).

### Context and queue semantics

Context revisions begin at 0 and increase atomically per employee. Kinds: `note`, `checkpoint`, `decision`; manual entries may link an existing task. Stale `expectedRevision` returns HTTP 409, unknown agent/task returns 404. Existing demo steps and completed runtime runs append a `scripted-demo` checkpoint for the author. The shared event history contains only revision/kind for context saves, not private context text. Message history is separate. Demo runtime output is visible in the run log; its session references (`demo-session:<agent ID>`) are synthetic labels, not external secrets. The local single-user APIs do not yet enforce multi-user authorization; do not expose them externally. There is no external model session or live context reconstruction yet.

The queue is explicit; putting a task in it or manually claiming it never invokes a model or tools. Each task has at most one persistent queue item in this slice, and each employee may hold at most one active lease. A claim advances the monotonically increasing `fence`; finishing requires the current fence and unexpired lease. Manual completion/block is rejected while the orchestrator owns a run lease. Blocked items can be retried explicitly. Expired or previously running leases recover to pending and invalidate old fences; conflicts return 409. Queue completion **does not advance or close the board task**, prove a QA/review gate, or imply real execution. Manual handoff moves task and item assignment to a different employee and records the reason, while preserving their fixed independent runtime IDs and contexts. Running items and completed board tasks cannot be handed off. A manual handoff cancels the designated demo workflow if present.

### Runtime semantics

The background loop starts disabled on every application launch. `/runtime/start` explicitly opts into automatic demo processing for the pending queue (not only the dedicated scenario); `/runtime/stop` stops new automatic claims, not a current run. `/runtime/step` is a single dispatch even if automatic processing is disabled. The step waits for the run result; 409 is returned if another dispatch or the requested item's employee is busy, 404 for an unknown item, and `{run:null}` if no eligible item exists in an untargeted step. Only one runtime dispatch is active at a time, and no SQLite transaction is held across adapter execution. Office `working` means an active, unexpired runtime lease; otherwise the employee is idle even when a board card is assigned to them.

`IAgentExecutionAdapter` is text-only and asynchronous. A request contains the run ID, attempt, employee/runtime binding, task, only that employee's context snapshot and its own opaque session reference. Normalized results contain outcome, output, optional session ref and optional directed message, not a tool call or an arbitrary action. The active registry contains only `demo-script-v1`; non-simulation adapters cannot dispatch in this release. An unavailable binding records an unavailable outcome and blocks the queue item instead of silently swapping providers. The OpenAI-compatible adapter class is intentionally unregistered; configuration/authorization, secret handling, private external session storage, and live protocol integration are future work.

Runs have permanent IDs, monotonic work-item attempt numbers and fences. They begin `running` and finish `succeeded`, `failed`, `quota`, `timeout`, `unavailable` or `interrupted`. The adapter timeout is five seconds and the lease is fifteen seconds. A successful result saves the run, per-employee checkpoint/session, directed message and queue state in one transaction. An invalid, late or superseded result cannot commit its checkpoint/message. Failure blocks the item without mutating either employee's binding; the single-user administrator must explicitly retry or hand off. On restart/lease expiry, an uncommitted interrupted demonstration is recorded and recovered to pending with an advanced fence; the worker remains disabled until explicitly started. A canceled step request similarly records an interruption and returns the item to pending. This guarantees no duplicate committed demo results, not exactly-once execution at an external service.

The dedicated scenario is Kitty (PO) → Sam (PM) → Victor (developer) → Foxy (reviewer). Successful scripted stages save individually attributed messages/checkpoints and hand off the same work item. The final step completes the *queue*, not the board task; no actual code work or independent review is claimed. For deterministic QA, first-attempt faults can be exercised by a task title prefix `[demo:quota]`, `[demo:timeout]`, `[demo:unavailable]`, `[demo:failure]`; `[demo:slow]` holds a run for three seconds so restart handling can be verified.

Example:

```powershell
Invoke-RestMethod http://127.0.0.1:5187/api/office
$scenario = Invoke-RestMethod http://127.0.0.1:5187/api/runtime/demo-scenario -Method Post -ContentType application/json -Body '{}'
Invoke-RestMethod http://127.0.0.1:5187/api/runtime/step -Method Post -ContentType application/json -Body (@{workItemId=$scenario.id} | ConvertTo-Json)
Invoke-RestMethod http://127.0.0.1:5187/api/runtime
```

## Persistence and limitations

SQLite tables store stable agent IDs, separate context IDs and revisioned entries, fixed runtime IDs, skills and instructions, tasks, conversations (messages indexed by task), append-only events, administrative work items, scenario cursor, durable demo runs, per-employee runtime-session references and dedicated demo workflow stages. The local database is authoritative; events are written in the same transactions as relevant state changes, and SignalR notifications are best-effort after commit. WAL, foreign keys, short serialized writes and an exclusive database lock handle are enabled. Schema V3 is an additive, transactional migration of V1/V2; existing agent/task/message/event/context/queue rows are retained, interrupted leases are recovered. There is no real work execution, external context checkpoint reconstruction, access control, role delegation enforcement, parallel or full scheduler, live provider quota recovery, backlog ceremonies, or release workflow yet. These belong to subsequent delivery tasks and must not be marked done merely because this scaffold exists.

The current host can reuse the portable .NET SDK 10.0.405 and offline package feed found in TODO Planner using the project startup helper (`scripts/Initialize-LocalSdk.ps1`). The V3 backend offline build passed with zero warnings/errors. The SQL schema can also be checked independently with sqlite3 or the optional standard-library-only check `python backend/tests/check_schema.py`. This exercises schema constraints and rollback, not the C# API implementation; integration evidence is tracked separately by QA.


## V5 consultations

Additive SQLite schema 5. POST /api/consultations creates a manual proposal from a successful source run; POST /api/consultations/{id}/approve and /decline require explicit local user action. Approval is idempotent and creates one assigned consultation task and work item. Only a successful recipient execution may answer the consultation. Reply provenance, actual messages, event movement and requester context are persisted. No automatic paid execution, no nested consultation, no automatic source-task resumption. Static assets use Cache-Control: no-cache.



## V6 Codex CLI

The standalone native Codex adapter is available only through explicit configuration and permanent Anna binding. Dedicated CODEX_HOME and workspace, pinned gpt-6.2-sol, JSONL terminal result and exact native resume. No provider calls on binding or consultation approval. POST /api/runtime/codex/bind and /step are loopback same-origin JSON operations. POST /api/consultations/{id}/continue idempotently queues the unchanged source work item after a real reply; no automatic external invocation. Schema 6 adds codex-cli provenance and continued_at, preserves V5 history. Actual CLI login/live calls require user-side acceptance.



## V7 Owner chat

POST /api/chat/{agentId} receives clientTurnId (UUID) and text. Same-origin loopback JSON, fixed provider identity, one explicit dispatch; SQLite schema 7 adds owner_chat_turns, hides its internal task/work items from board and queue. The conversation returns persisted reply, error, status and provenance. Duplicate IDs never relaunch; shutdown/crash recovery blocks interrupted runs. No real provider is called by polling or startup.

## V8.0 Engineering project diagnostics

The **Projects** view uses `GET /api/engineering/projects` and an explicitly clicked `POST /api/engineering/projects/{id}/preflight` with JSON `{}`. Both require loopback/local Host and reject foreign Origins. No repository writes, model calls, remote connections, task execution or raw Git command endpoints are implemented. The diagnostic checks an ordinary standalone repo's root, effective fetch/push origin, branch/HEAD and dirty status (ignores submodule internals). It cannot establish write access or authentication.

Configuration is a startup snapshot. Set `VirtualOffice:Engineering:Projects` via normal .NET configuration; optionally specify the absolute installed `VirtualOffice:Engineering:GitExecutable`. If no engineering startup section is supplied, the service looks for `engineering-projects.json` next to its SQLite database (ignored local data, not committed). It reads only engineering settings from that file. Explicit `VirtualOffice:Engineering:Enabled=false` disables the whole module even if the local file exists. Missing configuration yields an empty list; malformed or invalid configurations fail closed without shutting down the office. Example, with illustrative paths/remote:

```json
{
  "VirtualOffice": {
    "Engineering": {
      "GitExecutable": "C:\\Program Files\\Git\\cmd\\git.exe",
      "Projects": [
        {
          "Id": "example-project",
          "Name": "Example Project",
          "RepositoryPath": "C:\\Projects\\example-project",
          "RemoteUrl": "git@github.com:example-owner/example-project.git",
          "BaseBranch": "main"
        }
      ]
    }
  }
}
```

The local config is operator-owned and must remain in its protected local directory. Only explicitly configured local non-reparse repositories and GitHub URLs without credentials are supported. The app does not modify Windows or sandbox permissions.

### V8.1 task binding and local workspaces

- `POST /api/tasks` optionally accepts `projectId` from the engineering allowlist. Project association is immutable. `GET /api/office` exposes projectId/workspaceState on these cards.
- `GET /api/engineering/capabilities` reports whether local preparation is enabled. By default it is disabled; the operator may explicitly set `VirtualOffice:Engineering:AllowWorkspaceCreation=true` in the same scoped startup configuration.
- `GET /api/engineering/tasks/{id}` returns the persisted workspace state, assignee, and verified branch/base hash. `POST /api/engineering/tasks/{id}/workspace` with JSON `{}` explicitly prepares one reserved, unique independent local clone, for Developer/Tech Lead in backlog or in_progress. No arbitrary path, command, branch, remote or executable is accepted from the API. The clone is stored next to the SQLite database under `engineering-workspaces/<workspaceId>`, using committed local base branch only; the task branch is `vo/task-<taskId>`. The source repository is not modified. When nested under source the workspace root must already be ignored and untracked.
- Reservation and completion are durable; duplicate requests do not clone again. On interruption or error the reservation becomes blocked without auto-retry or reuse. Existing/partial directories are never overwritten or deleted by the app. A ready record describes the last verification, not live disk integrity.
- The strict MVP rejects unsafe/unusual local Git metadata and unsupported checkout trees (including links, submodules and ambiguous Windows names). All provisioning is local; no fetch, push, provider requests or model workspace access. Legacy text queue and manual Done are prohibited for engineering tasks. Actual runtime editing, testing, remote authentication, commit/push, audit and PR gates remain planned.

### V8.2 bounded technical team work

- `GET /api/team-work/capabilities` checks the configured native adapters / exact permanent employee bindings and dispatcher busy status. It never makes a provider call or guarantees valid auth/quota.
- `GET /api/team-work` and `GET /api/team-work/{id}` return persisted workflows, latest first, with three steps (fixed Steve/Anna/Steve, result/error state and public run IDs). No calls or dispatch on GET.
- `POST /api/team-work` accepts strict local/same-origin JSON `{clientId,title,description}` (UUID, title ≤150, text ≤3000), initiated explicitly by the operator. Browser shows a consent for up to three calls and shares task text plus bounded preceding answers with the two named colleagues. One durable UUID is idempotent; changed content conflicts. The server holds its existing exclusive dispatch for the full sequence; each live call uses the same existing 90s deadline, separate employee context/session, and lease/fence. Browser disconnect after acceptance does not cancel the run. No retries or continuation on restart; error/quota blocks subsequent stages and preserves proven prior results.
- One root task appears on the board; intermediate tasks/work items are not exposed through ordinary queue manipulation. Two actual directed handoffs trigger office movement. Success stores the technical plan and moves the card to Review, not Done. The feature is planning only; no repository files or tools are accessed, no tests/Git/push. The text itself is not a proof of code quality.
