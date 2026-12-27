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
assert connection.execute("PRAGMA integrity_check").fetchone() == ("ok",)
assert connection.execute("PRAGMA foreign_key_check").fetchall() == []
print("PASS: repeatable schema, foreign keys, origin/status/priority checks, self-message rejection, atomic rollback, isolated context revisions, work-item uniqueness and lease constraints, integrity")
connection.close()
