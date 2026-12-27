"""Optional schema-only verification; the application itself does not depend on Python."""
import sqlite3
from pathlib import Path

schema = Path(__file__).resolve().parents[1] / "schema.sql"
connection = sqlite3.connect(":memory:")
connection.execute("PRAGMA foreign_keys=ON")
connection.executescript(schema.read_text(encoding="utf-8"))
connection.executescript(schema.read_text(encoding="utf-8"))

for agent in ("sam", "victor"):
    connection.execute(
        "INSERT INTO agents VALUES(?,?,?,?,?,?,?,?)",
        (agent, agent, "role", "demo", "[]", "instructions", "context:" + agent, "demo-script-v1"),
    )
connection.execute(
    "INSERT INTO tasks VALUES(?,?,?,?,?,?,?,?)",
    ("task", "test", "description", "backlog", "victor", "medium", "now", "now"),
)
connection.commit()


def rejects(sql):
    try:
        connection.execute(sql)
    except sqlite3.IntegrityError:
        connection.rollback()
        return
    raise AssertionError("Unexpectedly accepted invalid mutation: " + sql)


rejects("UPDATE tasks SET status='invalid' WHERE id='task'")
rejects("UPDATE tasks SET priority='invalid' WHERE id='task'")
rejects("UPDATE tasks SET assignee_id='absent' WHERE id='task'")
rejects("INSERT INTO messages VALUES('m','sam','sam','text','task','now','manual')")
rejects("INSERT INTO messages VALUES('m','sam','victor','text','absent','now','manual')")
rejects(
    "INSERT INTO events(type,from_agent_id,to_agent_id,task_id,created_at,text,origin) "
    "VALUES('test','sam','victor','task','now','text','real')"
)
with connection:
    connection.execute("INSERT INTO messages VALUES('m','sam','victor','text','task','now','manual')")
    connection.execute(
        "INSERT INTO events(type,from_agent_id,to_agent_id,task_id,created_at,text,origin) "
        "VALUES('message.sent','sam','victor','task','now','text','manual')"
    )
assert connection.execute("SELECT count(*) FROM messages").fetchone() == (1,)
try:
    with connection:
        connection.execute("UPDATE tasks SET status='in_progress' WHERE id='task'")
        connection.execute(
            "INSERT INTO events(type,from_agent_id,to_agent_id,task_id,created_at,text,origin) "
            "VALUES('task.status.changed',NULL,'victor','task','now','text','invalid')"
        )
except sqlite3.IntegrityError:
    pass
assert connection.execute("SELECT status FROM tasks WHERE id='task'").fetchone() == ("backlog",)

with connection:
    connection.execute("INSERT INTO context_entries VALUES('entry','victor',1,'note','text','task','now','manual')")
    connection.execute("INSERT INTO context_entries VALUES('sam-entry','sam',1,'decision','text',NULL,'now','scripted-demo')")
    connection.execute("INSERT INTO tasks VALUES('task2','test2','desc','backlog','victor','medium','now','now')")
    connection.execute("INSERT INTO work_items VALUES('work','task','victor','running',1,'later',NULL,'now','now')")
    connection.execute("INSERT INTO work_items VALUES('work2','task2','victor','pending',0,NULL,NULL,'now','now')")

rejects("INSERT INTO context_entries VALUES('duplicate','victor',1,'note','new','task','now','manual')")
rejects("INSERT INTO context_entries VALUES('no-agent','absent',1,'note','new','task','now','manual')")
rejects("INSERT INTO context_entries VALUES('bad-origin','victor',2,'note','new','task','now','real')")
rejects("INSERT INTO context_entries VALUES('bad-kind','victor',2,'bad','new','task','now','manual')")
rejects("INSERT INTO work_items VALUES('duplicate-work','task','victor','pending',0,NULL,NULL,'now','now')")
rejects("UPDATE work_items SET status='running',lease_expires_at='later' WHERE id='work2'")
rejects("UPDATE work_items SET lease_expires_at=NULL WHERE id='work'")
rejects("UPDATE work_items SET fence=-1 WHERE id='work'")
assert connection.execute("SELECT revision FROM context_entries WHERE agent_id='sam'").fetchall() == [(1,)]
assert connection.execute("SELECT status FROM work_items WHERE id='work2'").fetchone() == ("pending",)

# The real team route has fixed employee/runtime stages, one active workflow and
# durable reservations. Test state/identity invariants without any provider or SDK.
workflow = "1" * 32
with connection:
    for agent, runtime in (("steve", "claude-code-sonnet-v1"), ("anna", "codex-cli-v1")):
        connection.execute(
            "INSERT INTO agents VALUES(?,?,?,?,?,?,?,?)",
            (agent, agent, "role", runtime, "[]", "instructions", "context:" + agent, runtime),
        )
    connection.execute("INSERT INTO tasks VALUES('team-root','plan','desc','in_progress','steve','medium','now','now')")
    connection.execute("INSERT INTO tasks VALUES('team-other','other','desc','backlog','steve','medium','now','now')")
    connection.execute("INSERT INTO team_workflows VALUES(?, 'team-root', 'running', 1, NULL, 'now', 'now')", (workflow,))
    connection.execute("INSERT INTO work_items VALUES('team-work','team-root','steve','pending',0,NULL,NULL,'now','now')")
    connection.execute(
        "INSERT INTO team_workflow_steps VALUES(?,1,'steve','claude-code-sonnet-v1','pending','team-root','team-work',NULL,NULL)",
        (workflow,),
    )
    connection.execute(
        "INSERT INTO team_workflow_steps VALUES(?,2,'anna','codex-cli-v1','not_started',NULL,NULL,NULL,NULL)",
        (workflow,),
    )
    connection.execute(
        "INSERT INTO team_workflow_steps VALUES(?,3,'steve','claude-code-sonnet-v1','not_started',NULL,NULL,NULL,NULL)",
        (workflow,),
    )
rejects("INSERT INTO team_workflows VALUES('" + "2" * 32 + "','team-other','running',1,NULL,'now','now')")
rejects("UPDATE team_workflow_steps SET agent_id='anna' WHERE stage=1")
rejects("UPDATE team_workflow_steps SET runtime_id='demo-script-v1' WHERE stage=2")
rejects("UPDATE team_workflow_steps SET status='running' WHERE stage=1")
rejects("UPDATE team_workflows SET status='completed' WHERE stage=1")
rejects("UPDATE team_workflows SET status='blocked' WHERE stage=1")
rejects("UPDATE team_workflow_steps SET status='blocked' WHERE stage=1")
with connection:
    connection.execute("UPDATE team_workflow_steps SET status='blocked',error='interrupted' WHERE stage=1")
    connection.execute("UPDATE team_workflows SET status='blocked',error='interrupted' WHERE stage=1")
assert connection.execute("SELECT status FROM team_workflow_steps ORDER BY stage").fetchall() == [
    ("blocked",), ("not_started",), ("not_started",)
]
# V14 adds a bounded, one-per-run PM payload without expanding the normal checkpoint.
with connection:
    connection.execute("UPDATE work_items SET status='completed',lease_expires_at=NULL WHERE id='work'")
    connection.execute(
        "INSERT INTO agent_runs VALUES('test-run','work','task','victor','demo-script-v1',1,1,'succeeded','now','now',NULL,'short',NULL)"
    )
rejects("INSERT INTO agent_run_product_outputs VALUES('missing-run','full','terminal','now')")
rejects("INSERT INTO agent_run_product_outputs VALUES('test-run','','terminal','now')")
rejects("INSERT INTO agent_run_product_outputs VALUES('test-run','full','unknown','now')")
rejects("INSERT INTO agent_run_product_outputs VALUES('test-run',printf('%012001d',0),'terminal','now')")
rejects("UPDATE agent_runs SET output=printf('%04001d',0) WHERE id='test-run'")
with connection:
    connection.execute("INSERT INTO agent_run_product_outputs VALUES('test-run',printf('%012000d',0),'native-recovered','now')")
rejects("INSERT INTO agent_run_product_outputs VALUES('test-run','duplicate','terminal','now')")
assert connection.execute("SELECT length(output),source FROM agent_run_product_outputs WHERE run_id='test-run'").fetchone() == (12000, "native-recovered")
assert connection.execute("SELECT output FROM agent_runs WHERE id='test-run'").fetchone() == ("short",)

# V15 makes the first engineering document proposal independent of the short run
# checkpoint, and records the exact add-only file and application reservation.
engineering_task = "3" * 32
workspace = "4" * 32
client_id = "5" * 32
content_hash = "6" * 64
with connection:
    connection.execute(
        "INSERT INTO tasks VALUES(?,'documentation','desc','in_progress','victor','medium','now','now')",
        (engineering_task,),
    )
    connection.execute(
        "INSERT INTO engineering_tasks VALUES(?,'virtual-office',?,'ready',?,'victor',?,?,NULL,'now','now')",
        (engineering_task, "7" * 64, workspace, "vo/task-" + engineering_task, "8" * 40),
    )
    connection.execute(
        "INSERT INTO work_items VALUES('doc-work',?,'victor','running',1,'later',NULL,'now','now')",
        (engineering_task,),
    )
    connection.execute(
        "INSERT INTO agent_runs VALUES('doc-run','doc-work',?,'victor','codex-cli-victor-v1',1,1,'running','now',NULL,NULL,NULL,NULL)",
        (engineering_task,),
    )
    connection.execute(
        "INSERT INTO engineering_document_runs VALUES(?,?,?,?,?,?,'doc-work','doc-run','proposing','docs/github-publishing-policy.md',NULL,NULL,NULL,'now','now',NULL)",
        (engineering_task, client_id, workspace, "7" * 64, "vo/task-" + engineering_task, "8" * 40),
    )
rejects("UPDATE engineering_document_runs SET path='docs/anything.md'")
rejects("UPDATE engineering_document_runs SET status='done'")
rejects("UPDATE engineering_document_runs SET status='proposal_ready'")
rejects("UPDATE engineering_document_runs SET status='blocked'")
rejects("UPDATE engineering_document_runs SET workspace_id='absent'")
rejects("UPDATE engineering_document_runs SET run_id='absent'")
rejects("UPDATE engineering_document_runs SET branch='main'")
rejects("UPDATE engineering_document_runs SET proposal_content='text'")
rejects("UPDATE engineering_document_runs SET client_id='client'")
rejects(f"UPDATE engineering_document_runs SET status='proposal_ready',proposal_content='text',proposal_sha256='{'g' * 64}'")
rejects(f"UPDATE engineering_document_runs SET status='proposal_ready',proposal_content=printf('%010001d',0),proposal_sha256='{content_hash}'")
with connection:
    connection.execute(
        "UPDATE engineering_document_runs SET status='proposal_ready',proposal_content=printf('%010000d',0),proposal_sha256=?",
        (content_hash,),
    )
rejects("UPDATE engineering_document_runs SET status='applied'")
rejects("UPDATE engineering_document_runs SET applied_at='now'")
with connection:
    connection.execute("UPDATE engineering_document_runs SET status='applying'")
    connection.execute("UPDATE engineering_document_runs SET status='applied',applied_at='now'")
assert connection.execute("SELECT length(proposal_content),status,applied_at FROM engineering_document_runs").fetchone() == (10000, "applied", "now")
assert connection.execute("PRAGMA integrity_check").fetchone() == ("ok",)
assert connection.execute("PRAGMA foreign_key_check").fetchall() == []
print("PASS: repeatable schema, foreign keys, origin/status/priority checks, self-message rejection, atomic rollback, isolated context revisions, work-item uniqueness and lease constraints, fixed team workflow stages, bounded separate PM payload, durable engineering document proposal/application, integrity")
connection.close()
