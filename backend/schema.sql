CREATE TABLE IF NOT EXISTS agents (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    role TEXT NOT NULL,
    provider TEXT NOT NULL,
    skills_json TEXT NOT NULL,
    instructions TEXT NOT NULL,
    context_id TEXT NOT NULL UNIQUE,
    runtime_id TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS tasks (
    id TEXT PRIMARY KEY,
    title TEXT NOT NULL CHECK(length(title) BETWEEN 1 AND 200),
    description TEXT NOT NULL,
    status TEXT NOT NULL CHECK(status IN ('backlog','in_progress','review','done')),
    assignee_id TEXT NOT NULL REFERENCES agents(id),
    priority TEXT NOT NULL CHECK(priority IN ('low','medium','high')),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);

-- V8: additive engineering-task binding. An ordinary task has no row here.
-- A workspace reservation is durable before filesystem work begins; only a
-- validated result can become ready. Never delete/recreate interrupted IDs.
CREATE TABLE IF NOT EXISTS engineering_tasks (
    task_id TEXT PRIMARY KEY REFERENCES tasks(id),
    project_id TEXT NOT NULL CHECK(length(project_id) BETWEEN 1 AND 64),
    project_fingerprint TEXT NOT NULL CHECK(length(project_fingerprint)=64 AND project_fingerprint NOT GLOB '*[^0-9a-f]*'),
    state TEXT NOT NULL CHECK(state IN ('not_prepared','preparing','ready','blocked')),
    workspace_id TEXT UNIQUE CHECK(workspace_id IS NULL OR (length(workspace_id)=32 AND workspace_id NOT GLOB '*[^0-9a-f]*')),
    workspace_assignee_id TEXT REFERENCES agents(id),
    branch TEXT,
    base_commit TEXT CHECK(base_commit IS NULL OR (length(base_commit) IN (40,64) AND base_commit NOT GLOB '*[^0-9a-f]*')),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    CHECK(
        (state='not_prepared' AND workspace_id IS NULL AND workspace_assignee_id IS NULL AND branch IS NULL AND base_commit IS NULL AND error IS NULL)
        OR (state='preparing' AND workspace_id IS NOT NULL AND workspace_assignee_id IS NOT NULL AND branch IS NULL AND base_commit IS NULL AND error IS NULL)
        OR (state='ready' AND workspace_id IS NOT NULL AND workspace_assignee_id IS NOT NULL AND branch IS NOT NULL AND branch=('vo/task-' || task_id) AND base_commit IS NOT NULL AND error IS NULL)
        OR (state='blocked' AND workspace_id IS NOT NULL AND workspace_assignee_id IS NOT NULL AND branch IS NULL AND base_commit IS NULL AND error IS NOT NULL)
    )
);

CREATE TABLE IF NOT EXISTS messages (
    id TEXT PRIMARY KEY,
    from_agent_id TEXT NOT NULL REFERENCES agents(id),
    to_agent_id TEXT NOT NULL REFERENCES agents(id),
    text TEXT NOT NULL CHECK(length(text) BETWEEN 1 AND 4000),
    task_id TEXT REFERENCES tasks(id),
    created_at TEXT NOT NULL,
    origin TEXT NOT NULL CHECK(origin IN ('manual','scripted-demo','claude-code','codex-cli')),
    CHECK(from_agent_id <> to_agent_id)
);

CREATE TABLE IF NOT EXISTS events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    type TEXT NOT NULL,
    from_agent_id TEXT REFERENCES agents(id),
    to_agent_id TEXT REFERENCES agents(id),
    task_id TEXT REFERENCES tasks(id),
    created_at TEXT NOT NULL,
    text TEXT NOT NULL,
    origin TEXT NOT NULL CHECK(origin IN ('manual','scripted-demo','claude-code','codex-cli'))
);

CREATE TABLE IF NOT EXISTS settings (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_tasks_assignee ON tasks(assignee_id, status, updated_at);
CREATE INDEX IF NOT EXISTS ix_messages_task ON messages(task_id, created_at);
CREATE INDEX IF NOT EXISTS ix_events_task ON events(task_id, id);

CREATE TABLE IF NOT EXISTS context_entries (
    id TEXT PRIMARY KEY,
    agent_id TEXT NOT NULL REFERENCES agents(id),
    revision INTEGER NOT NULL CHECK(revision > 0),
    kind TEXT NOT NULL CHECK(kind IN ('note','checkpoint','decision')),
    text TEXT NOT NULL CHECK(length(trim(text)) BETWEEN 1 AND 4000),
    task_id TEXT REFERENCES tasks(id),
    created_at TEXT NOT NULL,
    origin TEXT NOT NULL CHECK(origin IN ('manual','scripted-demo','claude-code','codex-cli')),
    UNIQUE(agent_id, revision)
);

CREATE TABLE IF NOT EXISTS work_items (
    id TEXT PRIMARY KEY,
    task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    assignee_id TEXT NOT NULL REFERENCES agents(id),
    status TEXT NOT NULL CHECK(status IN ('pending','running','completed','blocked')),
    fence INTEGER NOT NULL DEFAULT 0 CHECK(fence >= 0),
    lease_expires_at TEXT,
    note TEXT,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    CHECK((status='running') = (lease_expires_at IS NOT NULL)),
    CHECK(note IS NULL OR length(note) <= 4000)
);

CREATE INDEX IF NOT EXISTS ix_work_items_status_lease ON work_items(status, lease_expires_at);
CREATE UNIQUE INDEX IF NOT EXISTS ux_work_items_running_agent ON work_items(assignee_id) WHERE status='running';

CREATE TABLE IF NOT EXISTS agent_runs (
    id TEXT PRIMARY KEY,
    work_item_id TEXT NOT NULL REFERENCES work_items(id),
    task_id TEXT NOT NULL REFERENCES tasks(id),
    agent_id TEXT NOT NULL REFERENCES agents(id),
    runtime_id TEXT NOT NULL,
    fence INTEGER NOT NULL CHECK(fence >= 1),
    attempt INTEGER NOT NULL CHECK(attempt >= 1),
    status TEXT NOT NULL CHECK(status IN ('running','succeeded','failed','quota','timeout','unavailable','interrupted')),
    created_at TEXT NOT NULL,
    finished_at TEXT,
    error TEXT,
    output TEXT,
    session_ref TEXT,
    UNIQUE(work_item_id, fence),
    UNIQUE(work_item_id, attempt),
    CHECK((status='running') = (finished_at IS NULL)),
    CHECK(error IS NULL OR length(error) <= 4000),
    CHECK(output IS NULL OR length(output) <= 4000),
    CHECK(session_ref IS NULL OR length(session_ref) <= 500)
);
CREATE INDEX IF NOT EXISTS ix_agent_runs_agent ON agent_runs(agent_id, created_at);
CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_runs_running_work ON agent_runs(work_item_id) WHERE status='running';

-- V13: local per-invocation budget is not a provider quota. Keep the legacy
-- agent_runs status CHECK and all its FK relationships intact; normalize the
-- typed failure marker together with the committed failed run.
CREATE TABLE IF NOT EXISTS agent_run_failure_kinds (
    run_id TEXT PRIMARY KEY REFERENCES agent_runs(id),
    kind TEXT NOT NULL CHECK(kind='budget')
);

-- V10: one provider-reported token record per real execution attempt. Historical
-- runs without usage remain unknown; neither DEMO nor estimates are inserted.
CREATE TABLE IF NOT EXISTS agent_run_usage (
    run_id TEXT PRIMARY KEY REFERENCES agent_runs(id),
    input_tokens INTEGER CHECK(input_tokens IS NULL OR input_tokens>=0),
    output_tokens INTEGER CHECK(output_tokens IS NULL OR output_tokens>=0),
    cache_read_input_tokens INTEGER CHECK(cache_read_input_tokens IS NULL OR cache_read_input_tokens>=0),
    cache_write_input_tokens INTEGER CHECK(cache_write_input_tokens IS NULL OR cache_write_input_tokens>=0),
    reasoning_output_tokens INTEGER CHECK(reasoning_output_tokens IS NULL OR reasoning_output_tokens>=0),
    total_tokens INTEGER CHECK(total_tokens IS NULL OR total_tokens>=0),
    recorded_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS agent_runtime_sessions (
    agent_id TEXT NOT NULL REFERENCES agents(id),
    runtime_id TEXT NOT NULL,
    session_ref TEXT NOT NULL CHECK(length(session_ref) BETWEEN 1 AND 500),
    updated_at TEXT NOT NULL,
    PRIMARY KEY(agent_id, runtime_id)
);

CREATE TABLE IF NOT EXISTS runtime_workflows (
    work_item_id TEXT PRIMARY KEY REFERENCES work_items(id),
    stage INTEGER NOT NULL CHECK(stage BETWEEN 0 AND 3),
    status TEXT NOT NULL CHECK(status IN ('active','completed','cancelled'))
);

-- One bounded consultation per successful source run. Only approval starts a reply work item.
CREATE TABLE IF NOT EXISTS consultations (
    id TEXT PRIMARY KEY,
    source_run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    source_task_id TEXT NOT NULL REFERENCES tasks(id),
    from_agent_id TEXT NOT NULL REFERENCES agents(id),
    to_agent_id TEXT NOT NULL REFERENCES agents(id),
    question TEXT NOT NULL CHECK(length(trim(question)) BETWEEN 1 AND 1000),
    origin TEXT NOT NULL CHECK(origin IN ('manual','claude-code','codex-cli')),
    status TEXT NOT NULL CHECK(status IN ('proposed','awaiting_reply','answered','declined')),
    created_at TEXT NOT NULL,
    reply_task_id TEXT UNIQUE REFERENCES tasks(id),
    reply_work_item_id TEXT UNIQUE REFERENCES work_items(id),
    reply_run_id TEXT UNIQUE REFERENCES agent_runs(id),
    continued_at TEXT,
    CHECK(from_agent_id <> to_agent_id),
    CHECK((status IN ('awaiting_reply','answered')) = (reply_task_id IS NOT NULL AND reply_work_item_id IS NOT NULL)),
    CHECK((status='answered') = (reply_run_id IS NOT NULL))
);

-- Owner messages use the same durable execution/session machinery but are not board cards.
CREATE TABLE IF NOT EXISTS owner_chat_turns (
    id TEXT PRIMARY KEY,
    agent_id TEXT NOT NULL REFERENCES agents(id),
    text TEXT NOT NULL CHECK(length(trim(text)) BETWEEN 1 AND 3000),
    created_at TEXT NOT NULL,
    task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    work_item_id TEXT NOT NULL UNIQUE REFERENCES work_items(id)
);
CREATE INDEX IF NOT EXISTS ix_owner_chat_agent ON owner_chat_turns(agent_id, created_at);

-- V9: explicitly authorized, fixed three-stage technical collaboration.
-- This route has its own durable control state; generic queue mutations are denied.
CREATE TABLE IF NOT EXISTS team_workflows (
    id TEXT PRIMARY KEY CHECK(length(id)=32 AND id NOT GLOB '*[^0-9a-f]*'),
    task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    status TEXT NOT NULL CHECK(status IN ('running','completed','blocked')),
    stage INTEGER NOT NULL CHECK(stage BETWEEN 1 AND 3),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    CHECK((status='blocked') = (error IS NOT NULL)),
    CHECK(status<>'completed' OR stage=3)
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_team_workflows_running ON team_workflows(status) WHERE status='running';

CREATE TABLE IF NOT EXISTS team_workflow_steps (
    workflow_id TEXT NOT NULL REFERENCES team_workflows(id),
    stage INTEGER NOT NULL CHECK(stage BETWEEN 1 AND 3),
    agent_id TEXT NOT NULL REFERENCES agents(id),
    runtime_id TEXT NOT NULL,
    status TEXT NOT NULL CHECK(status IN ('not_started','pending','running','succeeded','blocked')),
    task_id TEXT UNIQUE REFERENCES tasks(id),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    run_id TEXT UNIQUE REFERENCES agent_runs(id),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    PRIMARY KEY(workflow_id,stage),
    CHECK((stage=2 AND agent_id='anna' AND runtime_id='codex-cli-v1')
        OR (stage IN (1,3) AND agent_id='steve' AND runtime_id='claude-code-sonnet-v1')),
    CHECK(
        (status='not_started' AND task_id IS NULL AND work_item_id IS NULL AND run_id IS NULL AND error IS NULL)
        OR (status='pending' AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND run_id IS NULL AND error IS NULL)
        OR (status IN ('running','succeeded') AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND run_id IS NOT NULL AND error IS NULL)
        OR (status='blocked' AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND error IS NOT NULL)
    )
);

-- V11: one explicit PO/PM continuation of an actually completed technical plan.
-- Stage cards are internal; the only public child cards are the validated PM backlog.
CREATE TABLE IF NOT EXISTS product_workflows (
    workflow_id TEXT PRIMARY KEY REFERENCES team_workflows(id),
    status TEXT NOT NULL CHECK(status IN ('running_po','running_pm','changes_requested','planned','blocked')),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    CHECK((status='blocked') = (error IS NOT NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_product_workflows_running ON product_workflows((1))
    WHERE status IN ('running_po','running_pm');
CREATE TABLE IF NOT EXISTS product_workflow_steps (
    workflow_id TEXT NOT NULL REFERENCES product_workflows(workflow_id),
    stage INTEGER NOT NULL CHECK(stage IN (1,2)),
    agent_id TEXT NOT NULL REFERENCES agents(id),
    runtime_id TEXT NOT NULL,
    status TEXT NOT NULL CHECK(status IN ('not_started','pending','running','succeeded','blocked')),
    task_id TEXT UNIQUE REFERENCES tasks(id),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    run_id TEXT UNIQUE REFERENCES agent_runs(id),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    PRIMARY KEY(workflow_id,stage),
    CHECK((stage=1 AND agent_id='kitty' AND runtime_id='codex-cli-kitty-v1')
        OR (stage=2 AND agent_id='sam' AND runtime_id='claude-code-sam-sonnet-v1')),
    CHECK(
        (status='not_started' AND task_id IS NULL AND work_item_id IS NULL AND run_id IS NULL AND error IS NULL)
        OR (status='pending' AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND run_id IS NULL AND error IS NULL)
        OR (status IN ('running','succeeded') AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND run_id IS NOT NULL AND error IS NULL)
        OR (status='blocked' AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND error IS NOT NULL)
    )
);
CREATE TABLE IF NOT EXISTS product_workflow_tasks (
    workflow_id TEXT NOT NULL REFERENCES product_workflows(workflow_id),
    position INTEGER NOT NULL CHECK(position BETWEEN 1 AND 6),
    task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    PRIMARY KEY(workflow_id,position)
);

-- V12: immutable terminal product review rounds. The original V11 review is round zero.
-- A new round is authorized explicitly, never by a model or automatic retry.
CREATE TABLE IF NOT EXISTS product_revision_rounds (
    id TEXT PRIMARY KEY CHECK(length(id)=32 AND id NOT GLOB '*[^0-9a-f]*'),
    workflow_id TEXT NOT NULL REFERENCES product_workflows(workflow_id),
    round INTEGER NOT NULL CHECK(round>0),
    status TEXT NOT NULL CHECK(status IN ('running_revision','running_po','running_pm','changes_requested','planned','blocked')),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    UNIQUE(workflow_id,round),
    CHECK((status='blocked') = (error IS NOT NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_product_revision_running ON product_revision_rounds((1))
    WHERE status IN ('running_revision','running_po','running_pm');
CREATE TABLE IF NOT EXISTS product_revision_steps (
    revision_id TEXT NOT NULL REFERENCES product_revision_rounds(id),
    stage INTEGER NOT NULL CHECK(stage BETWEEN 1 AND 3),
    agent_id TEXT NOT NULL REFERENCES agents(id),
    runtime_id TEXT NOT NULL,
    status TEXT NOT NULL CHECK(status IN ('not_started','pending','running','succeeded','blocked')),
    task_id TEXT UNIQUE REFERENCES tasks(id),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    run_id TEXT UNIQUE REFERENCES agent_runs(id),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    PRIMARY KEY(revision_id,stage),
    CHECK((stage=1 AND agent_id='steve' AND runtime_id='claude-code-sonnet-v1')
        OR (stage=2 AND agent_id='kitty' AND runtime_id='codex-cli-kitty-v1')
        OR (stage=3 AND agent_id='sam' AND runtime_id='claude-code-sam-sonnet-v1')),
    CHECK(
        (status='not_started' AND task_id IS NULL AND work_item_id IS NULL AND run_id IS NULL AND error IS NULL)
        OR (status='pending' AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND run_id IS NULL AND error IS NULL)
        OR (status IN ('running','succeeded') AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND run_id IS NOT NULL AND error IS NULL)
        OR (status='blocked' AND task_id IS NOT NULL AND work_item_id IS NOT NULL AND error IS NOT NULL)
    )
);
CREATE TABLE IF NOT EXISTS product_revision_tasks (
    revision_id TEXT NOT NULL REFERENCES product_revision_rounds(id),
    position INTEGER NOT NULL CHECK(position BETWEEN 1 AND 6),
    task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    PRIMARY KEY(revision_id,position)
);

-- V14: complete structured PM output, separate from the immutable 4000-character run checkpoint.
CREATE TABLE IF NOT EXISTS agent_run_product_outputs (
    run_id TEXT PRIMARY KEY REFERENCES agent_runs(id),
    output TEXT NOT NULL CHECK(length(output) BETWEEN 1 AND 12000),
    source TEXT NOT NULL CHECK(source IN ('terminal','native-recovered')),
    created_at TEXT NOT NULL
);

-- V15: one add-only documentation attempt per engineering task/workspace. Native execution
-- and file effects have separate durable states; interrupted effects never automatically retry.
CREATE TABLE IF NOT EXISTS engineering_document_runs (
    task_id TEXT PRIMARY KEY REFERENCES engineering_tasks(task_id),
    client_id TEXT NOT NULL UNIQUE CHECK(length(client_id)=32 AND client_id NOT GLOB '*[^0-9a-f]*'),
    workspace_id TEXT NOT NULL UNIQUE REFERENCES engineering_tasks(workspace_id),
    project_fingerprint TEXT NOT NULL CHECK(length(project_fingerprint)=64 AND project_fingerprint NOT GLOB '*[^0-9a-f]*'),
    branch TEXT NOT NULL CHECK(branch=('vo/task-' || task_id)),
    base_commit TEXT NOT NULL CHECK(length(base_commit) IN (40,64) AND base_commit NOT GLOB '*[^0-9a-f]*'),
    work_item_id TEXT NOT NULL UNIQUE REFERENCES work_items(id),
    run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    status TEXT NOT NULL CHECK(status IN ('proposing','proposal_ready','applying','applied','blocked')),
    path TEXT NOT NULL CHECK(path='docs/github-publishing-policy.md'),
    proposal_content TEXT CHECK(proposal_content IS NULL OR length(proposal_content) BETWEEN 1 AND 10000),
    proposal_sha256 TEXT CHECK(proposal_sha256 IS NULL OR (length(proposal_sha256)=64 AND proposal_sha256 NOT GLOB '*[^0-9a-f]*')),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    applied_at TEXT,
    CHECK((proposal_content IS NULL) = (proposal_sha256 IS NULL)),
    CHECK(status<>'proposing' OR proposal_content IS NULL),
    CHECK(status NOT IN ('proposal_ready','applying','applied') OR proposal_content IS NOT NULL),
    CHECK((status='blocked') = (error IS NOT NULL)),
    CHECK((status='applied') = (applied_at IS NOT NULL))
);
