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
CREATE INDEX IF NOT EXISTS ix_agent_runs_session ON agent_runs(agent_id,runtime_id,session_ref);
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

-- V23: New explicitly selected peer workflows pin two distinct employees and
-- their fixed native runtimes. No row denotes the legacy Victor/Steve lineage.
CREATE TABLE IF NOT EXISTS engineering_peer_assignments (
    task_id TEXT PRIMARY KEY REFERENCES engineering_tasks(task_id),
    author_id TEXT NOT NULL REFERENCES agents(id),
    author_runtime_id TEXT NOT NULL,
    reviewer_id TEXT NOT NULL REFERENCES agents(id),
    reviewer_runtime_id TEXT NOT NULL,
    created_at TEXT NOT NULL,
    CHECK((author_id='victor' AND author_runtime_id='codex-cli-victor-v1'
      AND reviewer_id='foxy' AND reviewer_runtime_id='claude-code-foxy-sonnet-v1') OR
      (author_id='foxy' AND author_runtime_id='claude-code-foxy-sonnet-v1'
      AND reviewer_id='victor' AND reviewer_runtime_id='codex-cli-victor-v1'))
);
CREATE TRIGGER IF NOT EXISTS engineering_peer_assignments_insert
    BEFORE INSERT ON engineering_peer_assignments WHEN EXISTS (
      SELECT 1 FROM engineering_document_runs WHERE task_id=NEW.task_id
    ) OR NOT EXISTS (
      SELECT 1 FROM engineering_tasks e JOIN tasks t ON t.id=e.task_id
      JOIN agents a ON a.id=NEW.author_id JOIN agents r ON r.id=NEW.reviewer_id
      WHERE e.task_id=NEW.task_id AND e.project_id='virtual-office'
        AND t.assignee_id=NEW.author_id AND e.workspace_assignee_id=NEW.author_id
        AND e.state='ready' AND t.status IN ('backlog','in_progress')
        AND a.role='Developer' AND r.role='Developer'
        AND a.runtime_id=NEW.author_runtime_id AND r.runtime_id=NEW.reviewer_runtime_id
    ) BEGIN SELECT RAISE(ABORT, 'Peer pair cannot be reserved'); END;
CREATE TRIGGER IF NOT EXISTS engineering_peer_assignments_immutable
    BEFORE UPDATE ON engineering_peer_assignments BEGIN SELECT RAISE(ABORT, 'Immutable peer pair'); END;
CREATE TRIGGER IF NOT EXISTS engineering_peer_assignments_no_delete
    BEFORE DELETE ON engineering_peer_assignments BEGIN SELECT RAISE(ABORT, 'Immutable peer pair'); END;

-- V24: Scoped source proposals remain separate from the document/PR lineage. An
-- applied row only confirms writes in an independent task workspace, never QA or review.
CREATE TABLE IF NOT EXISTS engineering_code_runs (
    task_id TEXT PRIMARY KEY REFERENCES engineering_peer_assignments(task_id),
    client_id TEXT NOT NULL UNIQUE CHECK(length(client_id)=32 AND client_id NOT GLOB '*[^0-9a-f]*'),
    workspace_id TEXT NOT NULL UNIQUE REFERENCES engineering_tasks(workspace_id),
    project_fingerprint TEXT NOT NULL CHECK(length(project_fingerprint)=64 AND project_fingerprint NOT GLOB '*[^0-9a-f]*'),
    branch TEXT NOT NULL CHECK(branch=('vo/task-' || task_id)),
    base_commit TEXT NOT NULL CHECK(length(base_commit) IN (40,64) AND base_commit NOT GLOB '*[^0-9a-f]*'),
    work_item_id TEXT NOT NULL UNIQUE REFERENCES work_items(id),
    run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    status TEXT NOT NULL CHECK(status IN ('proposing','proposal_ready','applying','applied','blocked')),
    baselines_json TEXT NOT NULL CHECK(length(baselines_json) BETWEEN 1 AND 80000),
    changes_json TEXT CHECK(changes_json IS NULL OR length(changes_json) BETWEEN 1 AND 80000),
    proposal_sha256 TEXT CHECK(proposal_sha256 IS NULL OR (length(proposal_sha256)=64 AND proposal_sha256 NOT GLOB '*[^0-9a-f]*')),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    applied_at TEXT,
    CHECK((changes_json IS NULL) = (proposal_sha256 IS NULL)),
    CHECK(status<>'proposing' OR changes_json IS NULL),
    CHECK(status NOT IN ('proposal_ready','applying','applied') OR changes_json IS NOT NULL),
    CHECK((status='blocked') = (error IS NOT NULL)),
    CHECK((status='applied') = (applied_at IS NOT NULL))
);
CREATE TRIGGER IF NOT EXISTS engineering_code_runs_insert
    BEFORE INSERT ON engineering_code_runs WHEN NEW.status<>'proposing' OR EXISTS (
      SELECT 1 FROM engineering_document_runs d WHERE d.task_id=NEW.task_id OR d.client_id=NEW.client_id
    ) OR NOT EXISTS (
      SELECT 1 FROM engineering_tasks e JOIN tasks t ON e.task_id=t.id
      JOIN engineering_peer_assignments p ON p.task_id=t.id
      JOIN work_items w ON w.id=NEW.work_item_id
      JOIN agent_runs r ON r.id=NEW.run_id
      WHERE e.task_id=NEW.task_id AND e.project_id='virtual-office' AND e.state='ready'
        AND e.workspace_id=NEW.workspace_id AND e.project_fingerprint=NEW.project_fingerprint
        AND e.branch=NEW.branch AND e.base_commit=NEW.base_commit
        AND t.status='in_progress' AND t.assignee_id=p.author_id AND e.workspace_assignee_id=p.author_id
        AND w.task_id=t.id AND w.assignee_id=p.author_id AND w.status='running' AND w.fence=1
        AND r.task_id=t.id AND r.work_item_id=w.id AND r.agent_id=p.author_id AND r.runtime_id=p.author_runtime_id
        AND r.status='running' AND r.fence=1 AND r.attempt=1
    ) BEGIN SELECT RAISE(ABORT, 'Scoped code run cannot be reserved'); END;
CREATE TRIGGER IF NOT EXISTS engineering_document_runs_exclusive_code
    BEFORE INSERT ON engineering_document_runs WHEN EXISTS (
      SELECT 1 FROM engineering_code_runs c WHERE c.task_id=NEW.task_id OR c.client_id=NEW.client_id
    ) BEGIN SELECT RAISE(ABORT, 'Task or client reserved for scoped code'); END;
CREATE TRIGGER IF NOT EXISTS engineering_code_runs_immutable
    BEFORE UPDATE ON engineering_code_runs WHEN
        NEW.task_id IS NOT OLD.task_id OR NEW.client_id IS NOT OLD.client_id OR NEW.workspace_id IS NOT OLD.workspace_id
        OR NEW.project_fingerprint IS NOT OLD.project_fingerprint OR NEW.branch IS NOT OLD.branch OR NEW.base_commit IS NOT OLD.base_commit
        OR NEW.work_item_id IS NOT OLD.work_item_id OR NEW.run_id IS NOT OLD.run_id OR NEW.baselines_json IS NOT OLD.baselines_json
        OR NEW.created_at IS NOT OLD.created_at
        OR (OLD.changes_json IS NOT NULL AND (NEW.changes_json IS NOT OLD.changes_json OR NEW.proposal_sha256 IS NOT OLD.proposal_sha256))
        OR NOT ((OLD.status='proposing' AND NEW.status IN ('proposal_ready','blocked')) OR
            (OLD.status='proposal_ready' AND NEW.status='applying') OR
            (OLD.status='applying' AND NEW.status IN ('applied','blocked')))
    BEGIN SELECT RAISE(ABORT, 'Immutable scoped code lineage'); END;
CREATE TRIGGER IF NOT EXISTS engineering_code_runs_no_delete
    BEFORE DELETE ON engineering_code_runs BEGIN SELECT RAISE(ABORT, 'Immutable scoped code run'); END;


-- V25: A recovered reply is a separate, one-shot proposal. Original failure,
-- timestamps, native run and token counters remain immutable.
CREATE TABLE IF NOT EXISTS engineering_code_recoveries (
    task_id TEXT PRIMARY KEY REFERENCES engineering_code_runs(task_id),
    run_id TEXT NOT NULL UNIQUE REFERENCES engineering_code_runs(run_id),
    status TEXT NOT NULL CHECK(status IN ('proposal_ready','applying','applied','blocked')),
    changes_json TEXT NOT NULL CHECK(length(changes_json) BETWEEN 1 AND 80000),
    proposal_sha256 TEXT NOT NULL CHECK(length(proposal_sha256)=64 AND proposal_sha256 NOT GLOB '*[^0-9a-f]*'),
    error TEXT,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    applied_at TEXT,
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((status='applied')=(applied_at IS NOT NULL))
);
CREATE TRIGGER IF NOT EXISTS code_recovery_insert BEFORE INSERT ON engineering_code_recoveries
WHEN NEW.status<>'proposal_ready' OR NOT EXISTS (
    SELECT 1 FROM engineering_code_runs c JOIN agent_runs r ON r.id=c.run_id
    JOIN work_items w ON w.id=c.work_item_id
    WHERE c.task_id=NEW.task_id AND c.run_id=NEW.run_id AND r.agent_id='foxy' AND r.status='failed'
      AND w.status='blocked' AND c.status='blocked' AND c.changes_json IS NULL AND c.applied_at IS NULL
) BEGIN SELECT RAISE(ABORT,'No eligible failed proposal'); END;
CREATE TRIGGER IF NOT EXISTS code_recovery_update BEFORE UPDATE ON engineering_code_recoveries
WHEN NEW.task_id<>OLD.task_id OR NEW.run_id<>OLD.run_id OR NEW.changes_json<>OLD.changes_json
 OR NEW.proposal_sha256<>OLD.proposal_sha256 OR NEW.created_at<>OLD.created_at
 OR NOT ((OLD.status='proposal_ready' AND NEW.status='applying') OR
         (OLD.status='applying' AND NEW.status IN ('applied','blocked')))
BEGIN SELECT RAISE(ABORT,'Immutable recovered proposal'); END;
CREATE TRIGGER IF NOT EXISTS code_recovery_no_delete BEFORE DELETE ON engineering_code_recoveries
BEGIN SELECT RAISE(ABORT,'Immutable recovered proposal'); END;
CREATE VIEW IF NOT EXISTS engineering_code_current AS
SELECT c.task_id,c.client_id,c.workspace_id,c.run_id,c.project_fingerprint,c.branch,c.base_commit,c.work_item_id,
    c.baselines_json,c.created_at,COALESCE(r.status,c.status) AS status,COALESCE(r.changes_json,c.changes_json) AS changes_json,
    COALESCE(r.proposal_sha256,c.proposal_sha256) AS proposal_sha256,COALESCE(r.updated_at,c.updated_at) AS updated_at,
    CASE WHEN r.run_id IS NULL THEN c.error ELSE r.error END AS error, COALESCE(r.applied_at,c.applied_at) AS applied_at,
    r.run_id IS NOT NULL AS recovered
FROM engineering_code_runs c LEFT JOIN engineering_code_recoveries r ON c.task_id=r.task_id AND c.run_id=r.run_id;

CREATE TABLE IF NOT EXISTS engineering_code_publications (
    task_id TEXT PRIMARY KEY REFERENCES engineering_code_runs(task_id),
    run_id TEXT NOT NULL UNIQUE REFERENCES engineering_code_runs(run_id),
    proposal_sha256 TEXT NOT NULL CHECK(length(proposal_sha256)=64 AND proposal_sha256 NOT GLOB '*[^0-9a-f]*'),
    status TEXT NOT NULL CHECK(status IN ('publishing','published','blocked')),
    commit_sha TEXT CHECK(commit_sha IS NULL OR (length(commit_sha)=40 AND commit_sha NOT GLOB '*[^0-9a-f]*')),
    pr_number INTEGER UNIQUE CHECK(pr_number IS NULL OR pr_number>0),
    error TEXT,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((status='published')=(pr_number IS NOT NULL)),
    CHECK(pr_number IS NULL OR commit_sha IS NOT NULL)
);
CREATE TRIGGER IF NOT EXISTS code_publication_insert BEFORE INSERT ON engineering_code_publications
WHEN NEW.status<>'publishing' OR NEW.commit_sha IS NOT NULL OR NOT EXISTS (
    SELECT 1 FROM engineering_code_current c WHERE c.task_id=NEW.task_id AND c.run_id=NEW.run_id
      AND c.proposal_sha256=NEW.proposal_sha256 AND c.status='applied'
) BEGIN SELECT RAISE(ABORT,'No matching applied proposal'); END;
CREATE TRIGGER IF NOT EXISTS code_publication_update BEFORE UPDATE ON engineering_code_publications
WHEN NEW.task_id<>OLD.task_id OR NEW.run_id<>OLD.run_id OR NEW.proposal_sha256<>OLD.proposal_sha256
 OR NEW.created_at<>OLD.created_at OR OLD.status<>'publishing'
 OR (OLD.commit_sha IS NOT NULL AND NEW.commit_sha IS NOT OLD.commit_sha)
 OR (NEW.status='published' AND OLD.commit_sha IS NULL)
BEGIN SELECT RAISE(ABORT,'Immutable code publication'); END;
CREATE TRIGGER IF NOT EXISTS code_publication_no_delete BEFORE DELETE ON engineering_code_publications
BEGIN SELECT RAISE(ABORT,'Immutable code publication'); END;

-- V16: one independent Steve review of the exact, already applied V15 document.
-- A preflight block has no provider run. Once claimed, the hidden task, work
-- item and run are all referenced; never reuse a review for another hash.
CREATE TABLE IF NOT EXISTS engineering_document_reviews (
    task_id TEXT PRIMARY KEY REFERENCES engineering_document_runs(task_id),
    workspace_id TEXT NOT NULL UNIQUE REFERENCES engineering_tasks(workspace_id),
    document_run_id TEXT NOT NULL UNIQUE REFERENCES engineering_document_runs(run_id),
    document_sha256 TEXT NOT NULL CHECK(length(document_sha256)=64 AND document_sha256 NOT GLOB '*[^0-9a-f]*'),
    review_task_id TEXT UNIQUE REFERENCES tasks(id),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    run_id TEXT UNIQUE REFERENCES agent_runs(id),
    status TEXT NOT NULL CHECK(status IN ('running','approved','changes_requested','blocked')),
    decision TEXT CHECK(decision IS NULL OR decision IN ('approve','changes_requested')),
    summary TEXT CHECK(summary IS NULL OR length(trim(summary)) BETWEEN 1 AND 1200),
    findings_json TEXT CHECK(findings_json IS NULL OR length(findings_json) BETWEEN 2 AND 3500),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    CHECK((review_task_id IS NULL)=(work_item_id IS NULL) AND (work_item_id IS NULL)=(run_id IS NULL)),
    CHECK(status='blocked' OR run_id IS NOT NULL),
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((decision IS NULL)=(summary IS NULL) AND (summary IS NULL)=(findings_json IS NULL)),
    CHECK((status IN ('approved','changes_requested'))=(decision IS NOT NULL)),
    CHECK(status<>'approved' OR decision='approve'),
    CHECK(status<>'changes_requested' OR decision='changes_requested'),
    CHECK(findings_json IS NULL OR CASE WHEN json_valid(findings_json) THEN
        json_type(findings_json)='array' AND json_array_length(findings_json) BETWEEN 0 AND 8 AND
        ((decision='approve')=(json_array_length(findings_json)=0)) ELSE 0 END)
);

-- V17: publication has its own reservation and confirmed Git/PR milestones.
-- A blocked attempt retains whichever milestones were confirmed before the error.
-- Interrupted external writes are never retried implicitly.
CREATE TABLE IF NOT EXISTS engineering_document_publications (
    task_id TEXT PRIMARY KEY REFERENCES engineering_document_runs(task_id),
    workspace_id TEXT NOT NULL UNIQUE REFERENCES engineering_tasks(workspace_id),
    document_run_id TEXT NOT NULL UNIQUE REFERENCES engineering_document_runs(run_id),
    document_sha256 TEXT NOT NULL CHECK(length(document_sha256)=64 AND document_sha256 NOT GLOB '*[^0-9a-f]*'),
    status TEXT NOT NULL CHECK(status IN ('committing','committed','pushing','pushed','creating_pr','pr_created','blocked')),
    commit_sha TEXT CHECK(commit_sha IS NULL OR (length(commit_sha) IN (40,64) AND commit_sha NOT GLOB '*[^0-9a-f]*')),
    pr_number INTEGER UNIQUE CHECK(pr_number IS NULL OR (typeof(pr_number)='integer' AND pr_number BETWEEN 1 AND 2147483647)),
    pr_url TEXT UNIQUE,
    error TEXT CHECK(error IS NULL OR length(trim(error)) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    committed_at TEXT,
    pushed_at TEXT,
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((commit_sha IS NULL)=(committed_at IS NULL)),
    CHECK(status<>'committing' OR commit_sha IS NULL),
    CHECK(status NOT IN ('committed','pushing','pushed','creating_pr','pr_created') OR commit_sha IS NOT NULL),
    CHECK(pushed_at IS NULL OR commit_sha IS NOT NULL),
    CHECK(status NOT IN ('committing','committed','pushing') OR pushed_at IS NULL),
    CHECK(status NOT IN ('pushed','creating_pr','pr_created') OR pushed_at IS NOT NULL),
    CHECK((pr_number IS NULL)=(pr_url IS NULL)),
    CHECK((status='pr_created')=(pr_number IS NOT NULL)),
    CHECK(pr_url IS NULL OR pr_url=('https://github.com/PlatonovLex/virtual-office/pull/' || pr_number))
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_engineering_document_publication_active
    ON engineering_document_publications((1)) WHERE status NOT IN ('pr_created','blocked');

-- V18: one immutable review per published task/head in this bounded document route.
-- The independent internal verdict does not count as a remote approval. The
-- GitHub COMMENT review has its own durable reservation and confirmed evidence.
CREATE TABLE IF NOT EXISTS engineering_pr_reviews (
    task_id TEXT PRIMARY KEY REFERENCES engineering_document_publications(task_id),
    workspace_id TEXT NOT NULL UNIQUE REFERENCES engineering_tasks(workspace_id),
    document_run_id TEXT NOT NULL UNIQUE REFERENCES engineering_document_runs(run_id),
    document_sha256 TEXT NOT NULL CHECK(length(document_sha256)=64 AND document_sha256 NOT GLOB '*[^0-9a-f]*'),
    commit_sha TEXT NOT NULL CHECK(length(commit_sha)=40 AND commit_sha NOT GLOB '*[^0-9a-f]*'),
    pr_number INTEGER NOT NULL UNIQUE CHECK(typeof(pr_number)='integer' AND pr_number BETWEEN 1 AND 2147483647),
    pr_url TEXT NOT NULL UNIQUE CHECK(pr_url=('https://github.com/PlatonovLex/virtual-office/pull/' || pr_number)),
    review_task_id TEXT UNIQUE REFERENCES tasks(id),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    run_id TEXT UNIQUE REFERENCES agent_runs(id),
    status TEXT NOT NULL CHECK(status IN ('running','verdict_ready','posting','commented','blocked')),
    decision TEXT CHECK(decision IS NULL OR decision IN ('approve','changes_requested')),
    summary TEXT CHECK(summary IS NULL OR length(trim(summary)) BETWEEN 1 AND 1200),
    findings_json TEXT CHECK(findings_json IS NULL OR length(findings_json) BETWEEN 2 AND 3500),
    error TEXT CHECK(error IS NULL OR length(trim(error)) BETWEEN 1 AND 500),
    review_id INTEGER UNIQUE CHECK(review_id IS NULL OR (typeof(review_id)='integer' AND review_id BETWEEN 1 AND 9007199254740991)),
    review_url TEXT UNIQUE,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    CHECK((review_task_id IS NULL)=(work_item_id IS NULL) AND (work_item_id IS NULL)=(run_id IS NULL)),
    CHECK(status='blocked' OR run_id IS NOT NULL),
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((decision IS NULL)=(summary IS NULL) AND (summary IS NULL)=(findings_json IS NULL)),
    CHECK(decision IS NULL OR run_id IS NOT NULL),
    CHECK(status<>'running' OR decision IS NULL),
    CHECK(status NOT IN ('verdict_ready','posting','commented') OR decision IS NOT NULL),
    CHECK(findings_json IS NULL OR CASE WHEN json_valid(findings_json) THEN
        json_type(findings_json)='array' AND json_array_length(findings_json) BETWEEN 0 AND 8 AND
        ((decision='approve')=(json_array_length(findings_json)=0)) ELSE 0 END),
    CHECK((review_id IS NULL)=(review_url IS NULL)),
    CHECK((status='commented')=(review_id IS NOT NULL)),
    CHECK(review_url IS NULL OR review_url=(pr_url || '#pullrequestreview-' || review_id))
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_engineering_pr_review_active
    ON engineering_pr_reviews((1)) WHERE status IN ('running','posting');

-- V19: one explicit, immutable retry lineage for a timed-out PR review.
-- Original run, hidden work item and task remain intact; the current review
-- advances to newly reserved identities, never reuses the old lease/fence.
CREATE TABLE IF NOT EXISTS engineering_pr_review_retries (
    task_id TEXT PRIMARY KEY REFERENCES engineering_pr_reviews(task_id),
    workspace_id TEXT NOT NULL REFERENCES engineering_tasks(workspace_id),
    document_run_id TEXT NOT NULL REFERENCES engineering_document_runs(run_id),
    document_sha256 TEXT NOT NULL CHECK(length(document_sha256)=64 AND document_sha256 NOT GLOB '*[^0-9a-f]*'),
    commit_sha TEXT NOT NULL CHECK(length(commit_sha)=40 AND commit_sha NOT GLOB '*[^0-9a-f]*'),
    pr_number INTEGER NOT NULL CHECK(typeof(pr_number)='integer' AND pr_number BETWEEN 1 AND 2147483647),
    prior_run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    prior_work_item_id TEXT NOT NULL UNIQUE REFERENCES work_items(id),
    prior_review_task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    prior_status TEXT NOT NULL CHECK(prior_status='blocked'),
    prior_error TEXT NOT NULL CHECK(length(trim(prior_error)) BETWEEN 1 AND 500),
    prior_created_at TEXT NOT NULL,
    prior_updated_at TEXT NOT NULL,
    new_run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    new_work_item_id TEXT NOT NULL UNIQUE REFERENCES work_items(id),
    new_review_task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    created_at TEXT NOT NULL,
    CHECK(prior_run_id<>new_run_id AND prior_work_item_id<>new_work_item_id AND prior_review_task_id<>new_review_task_id)
);
CREATE TRIGGER IF NOT EXISTS engineering_pr_review_retries_no_update
    BEFORE UPDATE ON engineering_pr_review_retries BEGIN SELECT RAISE(ABORT, 'Immutable review retry history'); END;
CREATE TRIGGER IF NOT EXISTS engineering_pr_review_retries_no_delete
    BEFORE DELETE ON engineering_pr_review_retries BEGIN SELECT RAISE(ABORT, 'Immutable review retry history'); END;

-- V21: immutable chronological PR correction rounds and bounded campaigns.
-- Legacy V20 rows retain round 1, with no retrospective campaign authorization.
CREATE TABLE IF NOT EXISTS engineering_revision_campaigns (
    id TEXT PRIMARY KEY CHECK(length(id)=32 AND id NOT GLOB '*[^0-9a-f]*'),
    task_id TEXT NOT NULL REFERENCES engineering_pr_reviews(task_id),
    first_round INTEGER NOT NULL CHECK(typeof(first_round)='integer' AND first_round BETWEEN 1 AND 6),
    last_round INTEGER NOT NULL CHECK(typeof(last_round)='integer' AND last_round BETWEEN first_round AND 6 AND last_round-first_round<3),
    status TEXT NOT NULL CHECK(status IN ('running','approved','budget_exhausted','blocked','interrupted')),
    error TEXT CHECK(error IS NULL OR length(trim(error)) BETWEEN 1 AND 500),
    UNIQUE(task_id, first_round),
    UNIQUE(id,task_id),
    CHECK((status IN ('blocked','interrupted'))=(error IS NOT NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_engineering_revision_campaign_active
    ON engineering_revision_campaigns((1)) WHERE status='running';
CREATE TRIGGER IF NOT EXISTS engineering_revision_campaigns_no_delete
    BEFORE DELETE ON engineering_revision_campaigns BEGIN SELECT RAISE(ABORT,'Immutable revision campaign'); END;
CREATE TRIGGER IF NOT EXISTS engineering_revision_campaigns_identity
    BEFORE UPDATE ON engineering_revision_campaigns WHEN NEW.id IS NOT OLD.id OR NEW.task_id IS NOT OLD.task_id OR
    NEW.first_round IS NOT OLD.first_round OR NEW.last_round IS NOT OLD.last_round OR
    (OLD.status<>'running' AND NOT (OLD.status='blocked' AND NEW.status='running' AND NEW.error IS NULL AND EXISTS (
        SELECT 1 FROM engineering_revision_author_retries a JOIN engineering_document_revisions r
        ON r.task_id=a.task_id AND r.round_number=a.round_number
        WHERE a.campaign_id=OLD.id AND a.task_id=OLD.task_id AND a.previous_campaign_error=OLD.error
           AND r.campaign_id=OLD.id AND r.status='revising' AND r.victor_run_id=a.new_victor_run_id
           AND NOT EXISTS(SELECT 1 FROM engineering_document_revisions newer
                WHERE newer.task_id=r.task_id AND newer.round_number>r.round_number))))
    BEGIN SELECT RAISE(ABORT,'Immutable revision campaign'); END;

CREATE TABLE IF NOT EXISTS engineering_document_revisions (
    task_id TEXT NOT NULL REFERENCES engineering_pr_reviews(task_id),
    workspace_id TEXT NOT NULL REFERENCES engineering_tasks(workspace_id),
    pr_number INTEGER NOT NULL CHECK(typeof(pr_number)='integer' AND pr_number BETWEEN 1 AND 2147483647),
    pr_url TEXT NOT NULL CHECK(pr_url=('https://github.com/PlatonovLex/virtual-office/pull/' || pr_number)),
    previous_commit TEXT NOT NULL CHECK(length(previous_commit)=40 AND previous_commit NOT GLOB '*[^0-9a-f]*'),
    previous_review_id INTEGER NOT NULL UNIQUE CHECK(typeof(previous_review_id)='integer' AND previous_review_id BETWEEN 1 AND 9007199254740991),
    previous_review_run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    previous_document_sha256 TEXT NOT NULL CHECK(length(previous_document_sha256)=64 AND previous_document_sha256 NOT GLOB '*[^0-9a-f]*'),
    status TEXT NOT NULL CHECK(status IN ('revising','proposal_ready','committing','committed','pushing','pushed','reviewing','verdict_ready','posting','commented','blocked')),
    victor_task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    victor_work_item_id TEXT NOT NULL UNIQUE REFERENCES work_items(id),
    victor_run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    content TEXT CHECK(content IS NULL OR length(content) BETWEEN 1 AND 20000),
    document_sha256 TEXT CHECK(document_sha256 IS NULL OR (length(document_sha256)=64 AND document_sha256 NOT GLOB '*[^0-9a-f]*' AND document_sha256<>previous_document_sha256)),
    commit_sha TEXT UNIQUE CHECK(commit_sha IS NULL OR (length(commit_sha)=40 AND commit_sha NOT GLOB '*[^0-9a-f]*' AND commit_sha<>previous_commit)),
    steve_task_id TEXT UNIQUE REFERENCES tasks(id),
    steve_work_item_id TEXT UNIQUE REFERENCES work_items(id),
    steve_run_id TEXT UNIQUE REFERENCES agent_runs(id),
    decision TEXT CHECK(decision IS NULL OR decision IN ('approve','changes_requested')),
    summary TEXT CHECK(summary IS NULL OR length(trim(summary)) BETWEEN 1 AND 1200),
    findings_json TEXT CHECK(findings_json IS NULL OR length(findings_json) BETWEEN 2 AND 3500),
    review_id INTEGER UNIQUE CHECK(review_id IS NULL OR (typeof(review_id)='integer' AND review_id BETWEEN 1 AND 9007199254740991 AND review_id<>previous_review_id)),
    review_url TEXT UNIQUE,
    error TEXT CHECK(error IS NULL OR length(trim(error)) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    round_number INTEGER NOT NULL DEFAULT 1 CHECK(typeof(round_number)='integer' AND round_number BETWEEN 1 AND 6),
    campaign_id TEXT,
    PRIMARY KEY(task_id,round_number),
    FOREIGN KEY(campaign_id,task_id) REFERENCES engineering_revision_campaigns(id,task_id),
    CHECK(campaign_id IS NOT NULL OR round_number=1),
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((content IS NULL)=(document_sha256 IS NULL)),
    CHECK(status<>'revising' OR content IS NULL),
    CHECK(status IN ('revising','blocked') OR content IS NOT NULL),
    CHECK(commit_sha IS NULL OR content IS NOT NULL),
    CHECK(status NOT IN ('revising','proposal_ready','committing') OR commit_sha IS NULL),
    CHECK(status NOT IN ('committed','pushing','pushed','reviewing','verdict_ready','posting','commented') OR commit_sha IS NOT NULL),
    CHECK((steve_task_id IS NULL)=(steve_work_item_id IS NULL) AND (steve_work_item_id IS NULL)=(steve_run_id IS NULL)),
    CHECK(steve_run_id IS NULL OR (commit_sha IS NOT NULL AND steve_task_id<>victor_task_id AND steve_work_item_id<>victor_work_item_id AND steve_run_id<>victor_run_id AND steve_run_id<>previous_review_run_id)),
    CHECK(status NOT IN ('revising','proposal_ready','committing','committed','pushing','pushed') OR steve_run_id IS NULL),
    CHECK(status NOT IN ('reviewing','verdict_ready','posting','commented') OR steve_run_id IS NOT NULL),
    CHECK((decision IS NULL)=(summary IS NULL) AND (summary IS NULL)=(findings_json IS NULL)),
    CHECK(decision IS NULL OR steve_run_id IS NOT NULL),
    CHECK(status<>'reviewing' OR decision IS NULL),
    CHECK(status NOT IN ('verdict_ready','posting','commented') OR decision IS NOT NULL),
    CHECK(findings_json IS NULL OR CASE WHEN json_valid(findings_json) THEN
       json_type(findings_json)='array' AND json_array_length(findings_json) BETWEEN 0 AND 8 AND
       ((decision='approve')=(json_array_length(findings_json)=0)) ELSE 0 END),
    CHECK((review_id IS NULL)=(review_url IS NULL)),
    CHECK((status='commented')=(review_id IS NOT NULL)),
    CHECK(review_url IS NULL OR review_url=(pr_url || '#pullrequestreview-' || review_id))
);
-- One explicit, read-only author recovery per pre-mutation failed round. The old
-- work/run/task and campaign errors remain evidence even after the round continues.
CREATE TABLE IF NOT EXISTS engineering_revision_author_retries (
    task_id TEXT NOT NULL,
    round_number INTEGER NOT NULL,
    campaign_id TEXT NOT NULL,
    previous_victor_task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    previous_victor_work_item_id TEXT NOT NULL UNIQUE REFERENCES work_items(id),
    previous_victor_run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    previous_error TEXT NOT NULL CHECK(length(trim(previous_error)) BETWEEN 1 AND 500),
    previous_campaign_error TEXT NOT NULL CHECK(length(trim(previous_campaign_error)) BETWEEN 1 AND 500),
    previous_updated_at TEXT NOT NULL,
    new_victor_task_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    new_victor_work_item_id TEXT NOT NULL UNIQUE REFERENCES work_items(id),
    new_victor_run_id TEXT NOT NULL UNIQUE REFERENCES agent_runs(id),
    created_at TEXT NOT NULL,
    PRIMARY KEY(task_id,round_number),
    FOREIGN KEY(task_id,round_number) REFERENCES engineering_document_revisions(task_id,round_number),
    FOREIGN KEY(campaign_id,task_id) REFERENCES engineering_revision_campaigns(id,task_id),
    CHECK(previous_victor_task_id<>new_victor_task_id AND previous_victor_work_item_id<>new_victor_work_item_id
          AND previous_victor_run_id<>new_victor_run_id)
);
DROP TRIGGER IF EXISTS engineering_revision_author_retries_insert;
CREATE TRIGGER engineering_revision_author_retries_insert
    BEFORE INSERT ON engineering_revision_author_retries WHEN NOT EXISTS (
        SELECT 1 FROM engineering_document_revisions r
        JOIN engineering_revision_campaigns c ON c.id=r.campaign_id AND c.task_id=r.task_id
        JOIN agent_runs oldrun ON oldrun.id=r.victor_run_id
        JOIN work_items oldwork ON oldwork.id=r.victor_work_item_id
        JOIN tasks oldtask ON oldtask.id=r.victor_task_id
        JOIN agent_runs newrun ON newrun.id=NEW.new_victor_run_id
        JOIN work_items newwork ON newwork.id=NEW.new_victor_work_item_id
        JOIN tasks newtask ON newtask.id=NEW.new_victor_task_id
        WHERE r.task_id=NEW.task_id AND r.round_number=NEW.round_number
          AND r.campaign_id=NEW.campaign_id AND r.status='blocked' AND r.error=NEW.previous_error
          AND r.updated_at=NEW.previous_updated_at AND c.status='blocked' AND c.error=NEW.previous_campaign_error
          AND r.content IS NULL AND r.document_sha256 IS NULL AND r.commit_sha IS NULL
          AND r.steve_run_id IS NULL AND r.decision IS NULL AND r.review_id IS NULL
          AND r.victor_task_id=NEW.previous_victor_task_id AND r.victor_work_item_id=NEW.previous_victor_work_item_id
          AND r.victor_run_id=NEW.previous_victor_run_id
          AND oldrun.status='failed' AND oldrun.agent_id=COALESCE((SELECT author_id FROM engineering_peer_assignments WHERE task_id=NEW.task_id),'victor')
          AND oldrun.runtime_id=COALESCE((SELECT author_runtime_id FROM engineering_peer_assignments WHERE task_id=NEW.task_id),'codex-cli-victor-v1')
          AND oldrun.task_id=oldtask.id AND oldrun.work_item_id=oldwork.id AND oldrun.attempt=1
          AND oldrun.fence=1 AND oldrun.error=r.error AND oldrun.output IS NULL AND oldrun.finished_at IS NOT NULL
          AND oldwork.task_id=oldtask.id AND oldwork.assignee_id=oldrun.agent_id AND oldwork.status='blocked'
          AND oldwork.fence=oldrun.fence AND oldwork.lease_expires_at IS NULL
          AND oldtask.assignee_id=oldrun.agent_id AND oldtask.status='in_progress'
          AND newrun.status='running' AND newrun.agent_id=oldrun.agent_id AND newrun.runtime_id=oldrun.runtime_id
          AND newrun.task_id=newtask.id AND newrun.work_item_id=newwork.id AND newrun.attempt=1
          AND newrun.fence=1 AND newrun.session_ref=oldrun.session_ref AND newrun.created_at=NEW.created_at
          AND newwork.task_id=newtask.id AND newwork.assignee_id=newrun.agent_id AND newwork.status='running'
          AND newwork.fence=newrun.fence AND newtask.assignee_id=newrun.agent_id AND newtask.status='in_progress'
          AND NOT EXISTS(SELECT 1 FROM engineering_document_revisions newer
                          WHERE newer.task_id=r.task_id AND newer.round_number>r.round_number))
    BEGIN SELECT RAISE(ABORT,'Invalid correction author retry evidence'); END;
CREATE TRIGGER IF NOT EXISTS engineering_revision_author_retries_no_update
    BEFORE UPDATE ON engineering_revision_author_retries BEGIN SELECT RAISE(ABORT,'Immutable author retry audit'); END;
CREATE TRIGGER IF NOT EXISTS engineering_revision_author_retries_no_delete
    BEFORE DELETE ON engineering_revision_author_retries BEGIN SELECT RAISE(ABORT,'Immutable author retry audit'); END;
CREATE UNIQUE INDEX IF NOT EXISTS ux_engineering_document_revision_active
    ON engineering_document_revisions((1)) WHERE status NOT IN ('commented','blocked');
CREATE TRIGGER IF NOT EXISTS engineering_document_revisions_no_delete
    BEFORE DELETE ON engineering_document_revisions BEGIN SELECT RAISE(ABORT, 'Immutable revision lineage'); END;
CREATE TRIGGER IF NOT EXISTS engineering_document_revisions_identity
    BEFORE UPDATE ON engineering_document_revisions WHEN NEW.task_id IS NOT OLD.task_id OR NEW.round_number IS NOT OLD.round_number OR
    NEW.campaign_id IS NOT OLD.campaign_id OR NEW.workspace_id IS NOT OLD.workspace_id OR
    NEW.pr_number IS NOT OLD.pr_number OR NEW.pr_url IS NOT OLD.pr_url OR NEW.previous_commit IS NOT OLD.previous_commit OR
    NEW.previous_review_id IS NOT OLD.previous_review_id OR NEW.previous_review_run_id IS NOT OLD.previous_review_run_id OR
    NEW.previous_document_sha256 IS NOT OLD.previous_document_sha256 OR NEW.created_at IS NOT OLD.created_at OR
    (OLD.content IS NOT NULL AND (NEW.content IS NOT OLD.content OR NEW.document_sha256 IS NOT OLD.document_sha256)) OR
    (OLD.commit_sha IS NOT NULL AND NEW.commit_sha IS NOT OLD.commit_sha) OR
    (OLD.steve_run_id IS NOT NULL AND (NEW.steve_run_id IS NOT OLD.steve_run_id OR NEW.steve_task_id IS NOT OLD.steve_task_id OR NEW.steve_work_item_id IS NOT OLD.steve_work_item_id)) OR
    (OLD.decision IS NOT NULL AND (NEW.decision IS NOT OLD.decision OR NEW.summary IS NOT OLD.summary OR NEW.findings_json IS NOT OLD.findings_json)) OR
    OLD.status='commented' OR
    ((OLD.status='blocked' OR NEW.victor_task_id IS NOT OLD.victor_task_id OR NEW.victor_work_item_id IS NOT OLD.victor_work_item_id OR
      NEW.victor_run_id IS NOT OLD.victor_run_id) AND NOT (
        OLD.status='blocked' AND NEW.status='revising' AND NEW.error IS NULL
        AND OLD.content IS NULL AND NEW.content IS NULL AND OLD.commit_sha IS NULL AND NEW.commit_sha IS NULL
        AND OLD.steve_run_id IS NULL AND NEW.steve_run_id IS NULL AND OLD.decision IS NULL AND NEW.decision IS NULL
        AND EXISTS(SELECT 1 FROM engineering_revision_author_retries a
            JOIN engineering_revision_campaigns c ON c.id=a.campaign_id AND c.task_id=a.task_id
            WHERE a.task_id=OLD.task_id AND a.round_number=OLD.round_number AND a.campaign_id=OLD.campaign_id
             AND c.status='blocked' AND c.error=a.previous_campaign_error
             AND a.previous_error=OLD.error AND a.previous_updated_at=OLD.updated_at AND a.created_at=NEW.updated_at
             AND a.previous_victor_task_id=OLD.victor_task_id AND a.previous_victor_work_item_id=OLD.victor_work_item_id
             AND a.previous_victor_run_id=OLD.victor_run_id AND a.new_victor_task_id=NEW.victor_task_id
             AND a.new_victor_work_item_id=NEW.victor_work_item_id AND a.new_victor_run_id=NEW.victor_run_id)))
    BEGIN SELECT RAISE(ABORT, 'Immutable revision lineage'); END;

-- Enforce contiguous, exact lineage even when a new round is reserved outside the store.
CREATE TRIGGER IF NOT EXISTS engineering_document_revisions_exact_lineage
    BEFORE INSERT ON engineering_document_revisions WHEN
       (NEW.campaign_id IS NOT NULL AND NOT EXISTS (
           SELECT 1 FROM engineering_revision_campaigns c
           WHERE c.id=NEW.campaign_id AND c.task_id=NEW.task_id AND c.status='running'
             AND NEW.round_number BETWEEN c.first_round AND c.last_round
             AND (NEW.round_number=c.first_round OR EXISTS (
                 SELECT 1 FROM engineering_document_revisions prev
                 WHERE prev.task_id=NEW.task_id AND prev.round_number=NEW.round_number-1 AND prev.campaign_id=c.id))))
       OR NOT EXISTS (SELECT 1 FROM engineering_pr_reviews initial
            WHERE initial.task_id=NEW.task_id AND initial.workspace_id=NEW.workspace_id
              AND initial.pr_number=NEW.pr_number AND initial.pr_url=NEW.pr_url)
       OR (NEW.round_number=1 AND NOT EXISTS (
            SELECT 1 FROM engineering_pr_reviews initial WHERE initial.task_id=NEW.task_id
              AND initial.status='commented' AND initial.decision='changes_requested'
              AND initial.commit_sha=NEW.previous_commit AND initial.review_id=NEW.previous_review_id
              AND initial.run_id=NEW.previous_review_run_id AND initial.document_sha256=NEW.previous_document_sha256))
       OR (NEW.round_number>1 AND NOT EXISTS (
            SELECT 1 FROM engineering_document_revisions prev
            WHERE prev.task_id=NEW.task_id AND prev.round_number=NEW.round_number-1
              AND prev.status='commented' AND prev.decision='changes_requested'
              AND prev.commit_sha=NEW.previous_commit AND prev.review_id=NEW.previous_review_id
              AND prev.steve_run_id=NEW.previous_review_run_id AND prev.document_sha256=NEW.previous_document_sha256))
    BEGIN SELECT RAISE(ABORT,'Invalid correction predecessor or campaign'); END;

-- V26. An explicit grant is bound to one already verified source publication.
-- No startup scan of unrelated PRs, provider retries or GitHub write replays.
-- V27. Bounded source corrections. Original proposal and publication stay immutable.
CREATE TABLE IF NOT EXISTS engineering_code_rounds (
    task_id TEXT NOT NULL REFERENCES engineering_code_publications(task_id),
    number INTEGER NOT NULL CHECK(number BETWEEN 1 AND 3),
    previous_commit TEXT NOT NULL CHECK(length(previous_commit)=40 AND previous_commit NOT GLOB '*[^0-9a-f]*'),
    author_task_id TEXT UNIQUE REFERENCES tasks(id),
    status TEXT NOT NULL CHECK(status IN ('queued','authoring','proposed','committing','pushing','reviewing','commented','blocked','escalated')),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    author_run_id TEXT UNIQUE REFERENCES agent_runs(id),
    changes_json TEXT CHECK(changes_json IS NULL OR (length(changes_json)<=80000 AND json_valid(changes_json))),
    proposal_sha256 TEXT CHECK(proposal_sha256 IS NULL OR (length(proposal_sha256)=64 AND proposal_sha256 NOT GLOB '*[^0-9a-f]*')),
    commit_sha TEXT UNIQUE CHECK(commit_sha IS NULL OR (length(commit_sha)=40 AND commit_sha NOT GLOB '*[^0-9a-f]*' AND commit_sha<>previous_commit)),
    error TEXT CHECK(error IS NULL OR length(error) BETWEEN 1 AND 500),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    PRIMARY KEY(task_id,number),
    UNIQUE(task_id,previous_commit),
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((author_run_id IS NULL)=(work_item_id IS NULL) AND (work_item_id IS NULL)=(author_task_id IS NULL)),
    CHECK((changes_json IS NULL)=(proposal_sha256 IS NULL)),
    CHECK(status='blocked' OR (status='queued')=(author_run_id IS NULL)),
    CHECK(status='blocked' OR (status IN ('queued','authoring'))=(changes_json IS NULL)),
    CHECK(status='blocked' OR (status IN ('pushing','reviewing','commented','escalated'))=(commit_sha IS NOT NULL)),
    CHECK(status<>'escalated' OR number=3)
);
CREATE TRIGGER IF NOT EXISTS code_round_start BEFORE INSERT ON engineering_code_rounds
WHEN NEW.status<>'queued' OR NOT EXISTS(SELECT 1 FROM engineering_code_reviews r JOIN tasks t ON t.id=r.task_id
    WHERE r.task_id=NEW.task_id AND t.status='in_progress' AND r.round_number=NEW.number-1
    AND r.commit_sha=NEW.previous_commit AND r.status='commented' AND r.decision='changes_requested')
    OR EXISTS(SELECT 1 FROM engineering_code_rounds WHERE task_id=NEW.task_id AND number>=NEW.number)
BEGIN SELECT RAISE(ABORT,'A confirmed change request is required'); END;
CREATE TRIGGER IF NOT EXISTS code_round_fence BEFORE UPDATE ON engineering_code_rounds
WHEN OLD.task_id<>NEW.task_id OR OLD.number<>NEW.number OR OLD.previous_commit<>NEW.previous_commit OR OLD.created_at<>NEW.created_at
    OR (OLD.status<>'queued' AND (OLD.author_task_id IS NOT NEW.author_task_id OR OLD.work_item_id IS NOT NEW.work_item_id OR OLD.author_run_id IS NOT NEW.author_run_id))
    OR (OLD.status<>'authoring' AND (OLD.changes_json IS NOT NEW.changes_json OR OLD.proposal_sha256 IS NOT NEW.proposal_sha256))
    OR (OLD.status<>'committing' AND OLD.commit_sha IS NOT NEW.commit_sha)
    OR NOT ((OLD.status='queued' AND NEW.status IN ('authoring','blocked'))
        OR (OLD.status='authoring' AND NEW.status IN ('proposed','blocked'))
        OR (OLD.status='proposed' AND NEW.status IN ('committing','blocked'))
        OR (OLD.status='committing' AND NEW.status IN ('pushing','blocked'))
        OR (OLD.status='pushing' AND NEW.status IN ('reviewing','blocked'))
        OR (OLD.status='reviewing' AND NEW.status IN ('commented','escalated','blocked')))
BEGIN SELECT RAISE(ABORT,'Invalid source correction transition'); END;
CREATE TRIGGER IF NOT EXISTS code_round_keep BEFORE DELETE ON engineering_code_rounds
BEGIN SELECT RAISE(ABORT,'Source correction history is immutable'); END;

CREATE TABLE IF NOT EXISTS engineering_code_reviews (
    task_id TEXT NOT NULL REFERENCES engineering_code_publications(task_id),
    workspace_id TEXT NOT NULL REFERENCES engineering_tasks(workspace_id),
    code_run_id TEXT NOT NULL REFERENCES engineering_code_runs(run_id),
    proposal_sha256 TEXT NOT NULL CHECK(length(proposal_sha256)=64 AND proposal_sha256 NOT GLOB '*[^0-9a-f]*'),
    commit_sha TEXT NOT NULL CHECK(length(commit_sha)=40 AND commit_sha NOT GLOB '*[^0-9a-f]*'),
    pr_number INTEGER NOT NULL CHECK(pr_number BETWEEN 1 AND 2147483647),
    review_task_id TEXT UNIQUE REFERENCES tasks(id),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    run_id TEXT UNIQUE REFERENCES agent_runs(id),
    status TEXT NOT NULL CHECK(status IN ('queued','running','verdict_ready','posting','commented','blocked')),
    decision TEXT CHECK(decision IS NULL OR decision IN ('approve','changes_requested')),
    summary TEXT CHECK(summary IS NULL OR length(trim(summary)) BETWEEN 1 AND 1200),
    findings_json TEXT CHECK(findings_json IS NULL OR length(findings_json) BETWEEN 2 AND 3500),
    error TEXT CHECK(error IS NULL OR length(trim(error)) BETWEEN 1 AND 500),
    review_id INTEGER UNIQUE CHECK(review_id IS NULL OR review_id BETWEEN 1 AND 9007199254740991),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    round_number INTEGER NOT NULL DEFAULT 0 CHECK(round_number BETWEEN 0 AND 3),
    auto_correct INTEGER NOT NULL DEFAULT 0 CHECK(auto_correct IN (0,1)),
    PRIMARY KEY(task_id,round_number),
    UNIQUE(task_id,commit_sha),
    CHECK((review_task_id IS NULL)=(work_item_id IS NULL) AND (work_item_id IS NULL)=(run_id IS NULL)),
    CHECK(status='blocked' OR (status='queued')=(run_id IS NULL)),
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((decision IS NULL)=(summary IS NULL) AND (summary IS NULL)=(findings_json IS NULL)),
    CHECK(decision IS NULL OR run_id IS NOT NULL),
    CHECK(status='blocked' OR (status IN ('queued','running'))=(decision IS NULL)),
    CHECK(findings_json IS NULL OR CASE WHEN json_valid(findings_json) THEN
        json_type(findings_json)='array' AND json_array_length(findings_json) BETWEEN 0 AND 8 AND
        ((decision='approve')=(json_array_length(findings_json)=0)) ELSE 0 END),
    CHECK((status='commented')=(review_id IS NOT NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_code_review_active ON engineering_code_reviews((1)) WHERE status IN ('running','posting');
-- V36. A lost PR response never changes the original terminal publication.
-- Record one attempt and, only after a fresh remote check, one verified result.
CREATE TABLE IF NOT EXISTS backlog_pr_receipts (
    task_id TEXT PRIMARY KEY REFERENCES engineering_code_publications(task_id),
    cycle_id TEXT NOT NULL UNIQUE REFERENCES backlog_cycles(id),
    ticket TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    commit_sha TEXT NOT NULL,
    pr_number INTEGER UNIQUE CHECK(pr_number>0),
    created_at TEXT NOT NULL
);
CREATE TRIGGER IF NOT EXISTS backlog_pr_reserve BEFORE INSERT ON backlog_pr_receipts
WHEN NEW.pr_number IS NOT NULL OR NOT EXISTS (
    SELECT 1 FROM engineering_code_publications p JOIN backlog_cycles b ON b.task_id=p.task_id
    WHERE p.task_id=NEW.task_id AND p.status='blocked' AND p.commit_sha=NEW.commit_sha
        AND b.id=NEW.cycle_id AND b.active=0 AND json_extract(b.snapshot,'$.Automatic')=1
        AND json_extract(b.snapshot,'$.Phase')='blocked' AND json_extract(b.snapshot,'$.Note')=p.error
        AND p.error LIKE '% github_pull_request_creation_unconfirmed'
) BEGIN SELECT RAISE(ABORT,'Invalid PR receipt'); END;
CREATE TRIGGER IF NOT EXISTS backlog_pr_confirm BEFORE UPDATE ON backlog_pr_receipts
WHEN OLD.pr_number IS NOT NULL OR NEW.pr_number IS NULL OR NEW.task_id<>OLD.task_id
    OR NEW.cycle_id<>OLD.cycle_id OR NEW.ticket<>OLD.ticket OR NEW.commit_sha<>OLD.commit_sha
    OR NEW.created_at<>OLD.created_at OR EXISTS(SELECT 1 FROM engineering_code_publications WHERE pr_number=NEW.pr_number)
BEGIN SELECT RAISE(ABORT,'Invalid PR confirmation'); END;
CREATE TRIGGER IF NOT EXISTS backlog_pr_no_delete BEFORE DELETE ON backlog_pr_receipts
BEGIN SELECT RAISE(ABORT,'Immutable PR receipt'); END;
CREATE VIEW IF NOT EXISTS effective_code_publications AS
    SELECT p.task_id,p.run_id,p.proposal_sha256,p.commit_sha,
           CASE WHEN r.pr_number IS NULL THEN p.status ELSE 'published' END AS status,
           COALESCE(r.pr_number,p.pr_number) AS pr_number,
           CASE WHEN r.pr_number IS NULL THEN p.error END AS error
    FROM engineering_code_publications p LEFT JOIN backlog_pr_receipts r
      ON r.task_id=p.task_id AND r.commit_sha=p.commit_sha AND p.status='blocked';
CREATE TRIGGER IF NOT EXISTS engineering_code_review_grant BEFORE INSERT ON engineering_code_reviews
WHEN NEW.status<>'queued' OR EXISTS(SELECT 1 FROM engineering_code_reviews WHERE (task_id=NEW.task_id AND round_number>=NEW.round_number) OR (task_id<>NEW.task_id AND pr_number=NEW.pr_number))
    OR NOT EXISTS(SELECT 1 FROM effective_code_publications p JOIN engineering_code_current c USING(task_id)
            JOIN tasks t ON t.id=p.task_id JOIN engineering_peer_assignments a ON a.task_id=p.task_id
        WHERE p.task_id=NEW.task_id AND p.status='published' AND c.status='applied' AND t.status='review'
            AND t.assignee_id=a.author_id AND a.author_id<>a.reviewer_id AND c.workspace_id=NEW.workspace_id
            AND c.run_id=NEW.code_run_id AND p.run_id=c.run_id AND (NEW.round_number<>0 OR (p.proposal_sha256=NEW.proposal_sha256 AND p.commit_sha=NEW.commit_sha))
            AND c.proposal_sha256=p.proposal_sha256 AND p.pr_number=NEW.pr_number)
    OR (NEW.round_number>0 AND NOT EXISTS(SELECT 1 FROM engineering_code_rounds d WHERE d.task_id=NEW.task_id
            AND d.number=NEW.round_number AND d.status='reviewing' AND d.proposal_sha256=NEW.proposal_sha256 AND d.commit_sha=NEW.commit_sha))
BEGIN SELECT RAISE(ABORT,'Invalid code review publication'); END;
CREATE TRIGGER IF NOT EXISTS engineering_code_review_fence BEFORE UPDATE ON engineering_code_reviews
WHEN OLD.auto_correct<>NEW.auto_correct OR OLD.round_number<>NEW.round_number OR OLD.task_id<>NEW.task_id OR OLD.workspace_id<>NEW.workspace_id OR OLD.code_run_id<>NEW.code_run_id
    OR OLD.commit_sha<>NEW.commit_sha OR OLD.pr_number<>NEW.pr_number OR OLD.proposal_sha256<>NEW.proposal_sha256
    OR OLD.created_at<>NEW.created_at
    OR (OLD.status NOT IN ('queued','blocked') AND (OLD.review_task_id IS NOT NEW.review_task_id OR OLD.work_item_id IS NOT NEW.work_item_id OR OLD.run_id IS NOT NEW.run_id))
    OR (OLD.status<>'running' AND (OLD.decision IS NOT NEW.decision OR OLD.summary IS NOT NEW.summary OR OLD.findings_json IS NOT NEW.findings_json))
    OR NOT ((OLD.status='queued' AND NEW.status IN ('running','blocked'))
        OR (OLD.status='blocked' AND NEW.status='queued' AND OLD.decision IS NULL AND OLD.review_id IS NULL
            AND EXISTS(SELECT 1 FROM backlog_review_retries b WHERE b.task_id=OLD.task_id AND b.commit_sha=OLD.commit_sha
                AND b.run_id=OLD.run_id AND b.card_id=OLD.review_task_id AND b.work_item_id=OLD.work_item_id))
        OR (OLD.status='running' AND NEW.status IN ('verdict_ready','blocked'))
        OR (OLD.status='verdict_ready' AND NEW.status IN ('posting','blocked'))
        OR (OLD.status='posting' AND NEW.status IN ('commented','blocked')))
BEGIN SELECT RAISE(ABORT,'Invalid code review transition'); END;
CREATE TRIGGER IF NOT EXISTS engineering_code_review_keep BEFORE DELETE ON engineering_code_reviews
BEGIN SELECT RAISE(ABORT,'Code review history is immutable'); END;

CREATE TABLE IF NOT EXISTS engineering_code_qa (
    task_id TEXT NOT NULL,
    commit_sha TEXT NOT NULL,
    card_id TEXT NOT NULL UNIQUE REFERENCES tasks(id),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    run_id TEXT UNIQUE REFERENCES agent_runs(id),
    status TEXT NOT NULL CHECK(status IN ('waiting','queued','running','blocked','passed','defect','inconclusive')),
    evidence TEXT,
    report TEXT CHECK(report IS NULL OR json_valid(report)),
    error TEXT,
    changed_head TEXT,
    updated_at TEXT NOT NULL,
    PRIMARY KEY(task_id,commit_sha),
    FOREIGN KEY(task_id,commit_sha) REFERENCES engineering_code_reviews(task_id,commit_sha),
    CHECK((work_item_id IS NULL)=(run_id IS NULL)),
    CHECK((status IN ('waiting','blocked'))=(error IS NOT NULL)),
    CHECK((status IN ('passed','defect','inconclusive'))=(report IS NOT NULL)),
    CHECK(status='blocked' OR (status IN ('waiting','queued'))=(run_id IS NULL))
);
CREATE TRIGGER IF NOT EXISTS code_qa_grant BEFORE INSERT ON engineering_code_qa
WHEN NEW.status NOT IN ('waiting','queued') OR NOT EXISTS (
    SELECT 1 FROM engineering_code_reviews r JOIN tasks t ON t.id=NEW.card_id
    WHERE r.task_id=NEW.task_id AND r.commit_sha=NEW.commit_sha AND r.status='commented'
    AND r.decision='approve' AND r.review_id IS NOT NULL AND t.assignee_id='luis')
BEGIN SELECT RAISE(ABORT,'QA requires a confirmed code review'); END;
CREATE TRIGGER IF NOT EXISTS code_qa_identity BEFORE UPDATE ON engineering_code_qa
WHEN OLD.task_id<>NEW.task_id OR OLD.commit_sha<>NEW.commit_sha OR OLD.card_id<>NEW.card_id
    OR (OLD.run_id IS NOT NULL AND (OLD.run_id IS NOT NEW.run_id OR OLD.work_item_id IS NOT NEW.work_item_id OR OLD.evidence IS NOT NEW.evidence))
    OR (OLD.status IN ('passed','defect','inconclusive','blocked') AND
        (OLD.report IS NOT NEW.report OR OLD.status<>NEW.status OR OLD.error IS NOT NEW.error))
    OR (OLD.status='running' AND NEW.status NOT IN ('passed','defect','inconclusive','blocked'))
    OR OLD.changed_head IS NOT NULL
BEGIN SELECT RAISE(ABORT,'QA evidence is immutable'); END;
CREATE TRIGGER IF NOT EXISTS code_qa_keep BEFORE DELETE ON engineering_code_qa
BEGIN SELECT RAISE(ABORT,'QA history is immutable'); END;

-- Explicit linkage, never inferred from text. No replacement of failed run history.
CREATE TABLE IF NOT EXISTS engineering_code_handoffs (
    original_id TEXT PRIMARY KEY NOT NULL REFERENCES engineering_code_runs(task_id),
    successor_id TEXT NOT NULL UNIQUE,
    commit_sha TEXT NOT NULL,
    created_at TEXT NOT NULL,
    FOREIGN KEY(successor_id,commit_sha) REFERENCES engineering_code_reviews(task_id,commit_sha),
    CHECK(original_id<>successor_id)
);
CREATE TRIGGER IF NOT EXISTS handoff_guard BEFORE INSERT ON engineering_code_handoffs
WHEN NOT EXISTS(
    SELECT 1 FROM engineering_code_current a JOIN agent_runs r ON r.id=a.run_id
    JOIN engineering_code_current b ON b.task_id=NEW.successor_id
    JOIN engineering_code_reviews p ON p.task_id=b.task_id AND p.commit_sha=NEW.commit_sha
    WHERE a.task_id=NEW.original_id AND a.status='blocked' AND a.changes_json IS NULL AND a.applied_at IS NULL
    AND r.status='timeout' AND r.output IS NULL AND b.status='applied' AND a.base_commit=b.base_commit
    AND a.project_fingerprint=b.project_fingerprint AND a.baselines_json=b.baselines_json
    AND p.status='commented' AND p.decision='approve' AND p.review_id IS NOT NULL)
BEGIN SELECT RAISE(ABORT,'Invalid handoff'); END;
CREATE TRIGGER IF NOT EXISTS handoff_keep BEFORE DELETE ON engineering_code_handoffs
BEGIN SELECT RAISE(ABORT,'Immutable handoff'); END;
CREATE TRIGGER IF NOT EXISTS handoff_once BEFORE UPDATE ON engineering_code_handoffs
BEGIN SELECT RAISE(ABORT,'Immutable handoff'); END;

-- One more Luis report only after an inconclusive result with new CI evidence.
-- The original QA row, its evidence and the entire first run stay immutable.
CREATE TABLE IF NOT EXISTS engineering_qa_supplements (
    card_id TEXT PRIMARY KEY NOT NULL REFERENCES engineering_code_qa(card_id),
    previous_run_id TEXT UNIQUE NOT NULL REFERENCES engineering_code_qa(run_id),
    work_item_id TEXT UNIQUE NOT NULL REFERENCES work_items(id),
    run_id TEXT UNIQUE NOT NULL REFERENCES agent_runs(id),
    evidence TEXT NOT NULL CHECK(length(evidence) BETWEEN 1 AND 2000),
    status TEXT NOT NULL CHECK(status IN ('running','passed','defect','inconclusive','blocked')),
    report TEXT CHECK(report IS NULL OR json_valid(report)),
    error TEXT, updated_at TEXT NOT NULL,
    CHECK((status='blocked')=(error IS NOT NULL)),
    CHECK((status IN ('passed','defect','inconclusive'))=(report IS NOT NULL))
);
CREATE TRIGGER IF NOT EXISTS supplement_grant BEFORE INSERT ON engineering_qa_supplements
WHEN NEW.status<>'running' OR NOT EXISTS(
    SELECT 1 FROM engineering_code_qa q JOIN agent_runs prior ON prior.id=q.run_id
    JOIN agent_runs r ON r.id=NEW.run_id AND r.task_id=q.card_id AND r.work_item_id=NEW.work_item_id
    WHERE q.card_id=NEW.card_id AND q.status='inconclusive' AND q.changed_head IS NULL
    AND q.run_id=NEW.previous_run_id AND prior.status='succeeded' AND r.status='running'
    AND prior.agent_id='luis' AND r.agent_id='luis' AND r.runtime_id=prior.runtime_id
    AND NEW.evidence<>q.evidence AND NEW.evidence LIKE 'PASS %')
BEGIN SELECT RAISE(ABORT,'Supplement requires new evidence for inconclusive QA'); END;
CREATE TRIGGER IF NOT EXISTS supplement_once BEFORE UPDATE ON engineering_qa_supplements
WHEN OLD.status<>'running' OR NEW.status='running' OR OLD.previous_run_id<>NEW.previous_run_id
    OR OLD.card_id<>NEW.card_id OR OLD.work_item_id<>NEW.work_item_id OR OLD.run_id<>NEW.run_id
    OR OLD.evidence<>NEW.evidence
BEGIN SELECT RAISE(ABORT,'Immutable QA supplement'); END;
CREATE TRIGGER IF NOT EXISTS supplement_keep BEFORE DELETE ON engineering_qa_supplements
BEGIN SELECT RAISE(ABORT,'Immutable QA supplement'); END;

CREATE VIEW IF NOT EXISTS engineering_qa_current AS
SELECT q.task_id,q.commit_sha,q.card_id,q.changed_head,q.rowid AS ordinal,
       coalesce(s.work_item_id,q.work_item_id) AS work_item_id,coalesce(s.run_id,q.run_id) AS run_id,
       coalesce(s.evidence,q.evidence) AS evidence,coalesce(s.status,q.status) AS status,
       CASE WHEN s.card_id IS NULL THEN q.report ELSE s.report END AS report,
       CASE WHEN s.card_id IS NULL THEN q.error ELSE s.error END AS error,
       coalesce(s.updated_at,q.updated_at) AS updated_at,s.previous_run_id,
       CASE WHEN s.card_id IS NOT NULL THEN q.report END AS previous_report
FROM engineering_code_qa q LEFT JOIN engineering_qa_supplements s USING(card_id);

-- Rebuild the two existing decision guards in the schema transaction.
DROP TRIGGER IF EXISTS acceptance_order;
DROP TRIGGER IF EXISTS merge_ready;
-- The QA card uniquely identifies an immutable (source task, reviewed commit).
CREATE TABLE IF NOT EXISTS engineering_code_acceptance (
    qa_card_id TEXT NOT NULL REFERENCES engineering_code_qa(card_id),
    stage INTEGER NOT NULL CHECK(stage IN (1,2,3)),
    status TEXT NOT NULL CHECK(status IN ('queued','waiting','running','blocked','approve','changes_requested','ready','hold')),
    card_id TEXT UNIQUE REFERENCES tasks(id),
    work_item_id TEXT UNIQUE REFERENCES work_items(id),
    run_id TEXT UNIQUE REFERENCES agent_runs(id),
    summary TEXT,
    error TEXT,
    updated_at TEXT NOT NULL,
    PRIMARY KEY(qa_card_id,stage),
    CHECK((status IN ('waiting','blocked'))=(error IS NOT NULL)),
    CHECK((status IN ('approve','changes_requested','ready','hold'))=(summary IS NOT NULL)),
    CHECK(summary IS NULL OR (stage=3)=(status IN ('ready','hold'))),
    CHECK((status IN ('waiting','queued'))=(run_id IS NULL)),
    CHECK((card_id IS NULL)=(run_id IS NULL) AND (work_item_id IS NULL)=(run_id IS NULL))
);
CREATE TRIGGER IF NOT EXISTS acceptance_order BEFORE INSERT ON engineering_code_acceptance
WHEN NEW.status<>'queued' OR NOT EXISTS (
    SELECT 1 FROM engineering_qa_current q WHERE q.card_id=NEW.qa_card_id AND q.status='passed' AND q.changed_head IS NULL)
    OR (NEW.stage>1 AND NOT EXISTS (SELECT 1 FROM engineering_code_acceptance a
        WHERE a.qa_card_id=NEW.qa_card_id AND a.stage=NEW.stage-1 AND a.status='approve'))
BEGIN SELECT RAISE(ABORT,'Acceptance requires current QA and prior approval'); END;
CREATE TRIGGER IF NOT EXISTS acceptance_once BEFORE UPDATE ON engineering_code_acceptance
WHEN OLD.qa_card_id<>NEW.qa_card_id OR OLD.stage<>NEW.stage OR NOT (
    (OLD.status='queued' AND NEW.status IN ('waiting','running')) OR
    (OLD.status='waiting' AND NEW.status='queued') OR
    (OLD.status='running' AND NEW.status IN ('blocked','approve','changes_requested','ready','hold')
        AND OLD.run_id=NEW.run_id AND OLD.card_id=NEW.card_id AND OLD.work_item_id=NEW.work_item_id))
    OR (NEW.status NOT IN ('waiting','blocked') AND EXISTS (
        SELECT 1 FROM engineering_code_qa q WHERE q.card_id=NEW.qa_card_id AND q.changed_head IS NOT NULL))
BEGIN SELECT RAISE(ABORT,'Invalid acceptance transition'); END;
CREATE TRIGGER IF NOT EXISTS acceptance_keep BEFORE DELETE ON engineering_code_acceptance
BEGIN SELECT RAISE(ABORT,'Acceptance history is immutable'); END;

CREATE TABLE IF NOT EXISTS engineering_qa_ci_wait (
    card_id TEXT PRIMARY KEY NOT NULL REFERENCES engineering_code_qa(card_id),
    checked_at TEXT NOT NULL
);

-- Existing V29 decisions are observation-only. Only a new team decision can enqueue a PUT.
CREATE TABLE IF NOT EXISTS engineering_code_merges (
    qa_card_id TEXT PRIMARY KEY NOT NULL REFERENCES engineering_code_qa(card_id),
    status TEXT NOT NULL CHECK(status IN ('observe','pending','submitted','merged')),
    merge_sha TEXT,
    reason TEXT,
    updated_at TEXT NOT NULL,
    CHECK((status='merged')=(merge_sha IS NOT NULL)),
    CHECK(merge_sha IS NULL OR (length(merge_sha)=40 AND merge_sha NOT GLOB '*[^0-9a-f]*' AND reason IS NULL))
);
CREATE TRIGGER IF NOT EXISTS merge_ready BEFORE INSERT ON engineering_code_merges
WHEN NEW.status NOT IN ('observe','pending') OR NOT EXISTS (
    SELECT 1 FROM engineering_qa_current q JOIN engineering_code_acceptance a ON a.qa_card_id=q.card_id
    WHERE q.card_id=NEW.qa_card_id AND q.status='passed' AND q.changed_head IS NULL AND a.stage=3 AND a.status='ready')
BEGIN SELECT RAISE(ABORT,'Merge requires completed acceptance'); END;
CREATE TRIGGER IF NOT EXISTS merge_once BEFORE UPDATE ON engineering_code_merges
WHEN OLD.qa_card_id<>NEW.qa_card_id OR OLD.status='merged'
    OR (NEW.status<>OLD.status AND NEW.status<>'merged' AND NOT (OLD.status='pending' AND NEW.status='submitted'))
    OR EXISTS (SELECT 1 FROM engineering_code_qa WHERE card_id=OLD.qa_card_id AND changed_head IS NOT NULL)
BEGIN SELECT RAISE(ABORT,'Invalid merge transition'); END;
CREATE TRIGGER IF NOT EXISTS merge_keep BEFORE DELETE ON engineering_code_merges
BEGIN SELECT RAISE(ABORT,'Merge evidence is immutable'); END;

-- V32: one explicit, restart-safe authorization for one backlog slice.
CREATE TABLE IF NOT EXISTS backlog_cycles (
    id TEXT PRIMARY KEY,
    active INTEGER NOT NULL CHECK(active IN (0,1)),
    revision INTEGER NOT NULL,
    parent_id TEXT REFERENCES tasks(id),
    task_id TEXT REFERENCES tasks(id),
    snapshot TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS backlog_single_active ON backlog_cycles(active) WHERE active=1;
CREATE TABLE IF NOT EXISTS backlog_decisions (
    cycle_id TEXT NOT NULL REFERENCES backlog_cycles(id),
    employee TEXT NOT NULL CHECK(employee IN ('sam','squirry','steve','kitty')),
    card_id TEXT UNIQUE NOT NULL REFERENCES tasks(id),
    run_id TEXT UNIQUE NOT NULL REFERENCES agent_runs(id),
    candidates TEXT NOT NULL,
    PRIMARY KEY(cycle_id, employee)
);

-- V33: a single fresh review after a definitive pre-verdict failure in a backlog cycle.
-- The previous execution, work item, card and SHA remain attributable and immutable.
CREATE TABLE IF NOT EXISTS backlog_review_retries (
    cycle_id TEXT PRIMARY KEY REFERENCES backlog_cycles(id),
    task_id TEXT UNIQUE NOT NULL,
    commit_sha TEXT NOT NULL,
    card_id TEXT UNIQUE NOT NULL REFERENCES tasks(id),
    run_id TEXT UNIQUE NOT NULL REFERENCES agent_runs(id),
    work_item_id TEXT UNIQUE NOT NULL REFERENCES work_items(id),
    created_at TEXT NOT NULL,
    FOREIGN KEY(task_id,commit_sha) REFERENCES engineering_code_reviews(task_id,commit_sha)
);
CREATE TRIGGER IF NOT EXISTS backlog_retry_grant BEFORE INSERT ON backlog_review_retries
WHEN NOT EXISTS(
    SELECT 1 FROM backlog_cycles b JOIN engineering_code_reviews r ON r.task_id=b.task_id
    JOIN engineering_peer_assignments p ON p.task_id=r.task_id
    JOIN agent_runs a ON a.id=r.run_id AND a.task_id=r.review_task_id AND a.work_item_id=r.work_item_id
    JOIN work_items w ON w.id=r.work_item_id AND w.task_id=a.task_id AND w.assignee_id=a.agent_id
    WHERE b.id=NEW.cycle_id AND b.active=1 AND r.task_id=NEW.task_id AND r.commit_sha=NEW.commit_sha
      AND r.review_task_id=NEW.card_id AND r.run_id=NEW.run_id AND r.work_item_id=NEW.work_item_id
      AND r.round_number=0 AND r.auto_correct=1 AND r.status='blocked' AND r.decision IS NULL AND r.review_id IS NULL
      AND a.agent_id=p.reviewer_id AND a.runtime_id=p.reviewer_runtime_id
      AND a.status='failed' AND a.output IS NULL AND w.status='blocked' AND w.fence=a.fence
)
BEGIN SELECT RAISE(ABORT,'Review retry not authorized'); END;
CREATE TRIGGER IF NOT EXISTS backlog_retry_keep BEFORE DELETE ON backlog_review_retries
BEGIN SELECT RAISE(ABORT,'Retain previous review attempt'); END;
CREATE TRIGGER IF NOT EXISTS backlog_retry_immutable BEFORE UPDATE ON backlog_review_retries
BEGIN SELECT RAISE(ABORT,'Immutable previous review attempt'); END;
