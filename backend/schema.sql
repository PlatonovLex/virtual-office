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
