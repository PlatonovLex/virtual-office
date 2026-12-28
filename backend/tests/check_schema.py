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

# V16 keeps the independent review linked to the applied document and a distinct
# internal task/run, while the original author task and proposal remain unchanged.
review_seed = (engineering_task, workspace, "doc-run", content_hash)
with connection:
    connection.execute("INSERT OR IGNORE INTO agents VALUES('steve','Steve','Tech Lead','Claude Code','[]','instructions','context:steve','claude-code-sonnet-v1')")
    connection.execute("INSERT INTO tasks VALUES('review-task','review','desc','in_progress','steve','medium','now','now')")
    connection.execute("INSERT INTO work_items VALUES('review-work','review-task','steve','running',1,'later',NULL,'now','now')")
    connection.execute("INSERT INTO agent_runs VALUES('review-run','review-work','review-task','steve','claude-code-sonnet-v1',1,1,'running','now',NULL,NULL,NULL,NULL)")
    connection.execute("""INSERT INTO engineering_document_reviews VALUES(?,?,?,?,'review-task','review-work','review-run','running',NULL,NULL,NULL,NULL,'now','now')""", review_seed)
rejects("UPDATE engineering_document_reviews SET document_sha256='invalid'")
rejects("UPDATE engineering_document_reviews SET document_run_id='absent'")
rejects("UPDATE engineering_document_reviews SET workspace_id='absent'")
rejects("UPDATE engineering_document_reviews SET review_task_id=NULL")
rejects("UPDATE engineering_document_reviews SET status='blocked'")
rejects("UPDATE engineering_document_reviews SET status='approved',decision='approve',summary='done',findings_json='[\"issue\"]'")
rejects("UPDATE engineering_document_reviews SET status='changes_requested',decision='changes_requested',summary='review',findings_json='[]'")
rejects("UPDATE engineering_document_reviews SET status='changes_requested',decision='changes_requested',summary='review',findings_json='not JSON'")
rejects("UPDATE engineering_document_reviews SET status='approved',decision='approve',summary='',findings_json='[]'")
with connection:
    connection.execute("UPDATE engineering_document_reviews SET status='changes_requested',decision='changes_requested',summary='review',findings_json='[\"issue\"]'")
assert connection.execute("SELECT status,decision,findings_json,document_sha256 FROM engineering_document_reviews").fetchone() == ("changes_requested", "changes_requested", '["issue"]', content_hash)
assert connection.execute("SELECT length(proposal_content),status,applied_at FROM engineering_document_runs").fetchone() == (10000, "applied", "now")
assert connection.execute("SELECT assignee_id FROM tasks WHERE id=?", (engineering_task,)).fetchone() == ("victor",)

# V17 publication reserves the exact document and requires separately confirmed
# commit/push milestones and a real PR number/URL pair. A blocked attempt keeps
# the known milestones, but does not pretend the remote side effect succeeded.
with connection:
    connection.execute("""INSERT INTO engineering_document_publications
        (task_id,workspace_id,document_run_id,document_sha256,status,created_at,updated_at)
        VALUES(?,?,?,?,'committing','now','now')""", review_seed)
rejects("INSERT INTO engineering_document_publications SELECT * FROM engineering_document_publications")
rejects("UPDATE engineering_document_publications SET document_sha256='invalid'")
rejects("UPDATE engineering_document_publications SET document_run_id='absent'")
rejects("UPDATE engineering_document_publications SET workspace_id='absent'")
rejects("UPDATE engineering_document_publications SET status='committed'")
rejects("UPDATE engineering_document_publications SET status='pushed'")
rejects("UPDATE engineering_document_publications SET status='blocked'")
rejects("UPDATE engineering_document_publications SET error='unknown without block'")
rejects("UPDATE engineering_document_publications SET status='merged'")
commit = "9" * 40
rejects(f"UPDATE engineering_document_publications SET commit_sha='{commit}'")
rejects(f"UPDATE engineering_document_publications SET status='committed',commit_sha='{'g' * 40}',committed_at='then'")
with connection:
    connection.execute("UPDATE engineering_document_publications SET status='committed',commit_sha=?,committed_at='then'", (commit,))
    connection.execute("UPDATE engineering_document_publications SET status='pushing'")
rejects("UPDATE engineering_document_publications SET status='creating_pr'")
rejects("UPDATE engineering_document_publications SET status='pushed'")
with connection:
    connection.execute("UPDATE engineering_document_publications SET status='pushed',pushed_at='later'")
    connection.execute("UPDATE engineering_document_publications SET status='creating_pr'")
rejects("UPDATE engineering_document_publications SET status='pr_created'")
rejects("UPDATE engineering_document_publications SET status='pr_created',pr_number=1")
rejects("UPDATE engineering_document_publications SET status='pr_created',pr_number=1,pr_url='https://github.com/other/repo/pull/1'")
rejects("UPDATE engineering_document_publications SET status='pr_created',pr_number=1,pr_url='https://github.com/PlatonovLex/virtual-office/pull/2'")
rejects("UPDATE engineering_document_publications SET status='pr_created',pr_number=0,pr_url='https://github.com/PlatonovLex/virtual-office/pull/0'")
connection.execute("SAVEPOINT successful_publication")
connection.execute("UPDATE engineering_document_publications SET status='pr_created',pr_number=12,pr_url='https://github.com/PlatonovLex/virtual-office/pull/12'")
assert connection.execute("SELECT status,commit_sha,pr_number,pr_url,committed_at,pushed_at FROM engineering_document_publications").fetchone() == ("pr_created", commit, 12, "https://github.com/PlatonovLex/virtual-office/pull/12", "then", "later")
# V18 PR review exists on the immutable publication, not in the old local
# review table. A COMMENT requires the separately reserved structured verdict;
# it records the exact canonical review URL and never a GitHub approval.
def rejects_pr(sql):
    connection.execute("SAVEPOINT reject_pr")
    try:
        connection.execute(sql)
    except sqlite3.IntegrityError:
        connection.execute("ROLLBACK TO reject_pr")
        connection.execute("RELEASE reject_pr")
        return
    raise AssertionError("Unexpected PR review mutation: " + sql)

connection.execute("UPDATE work_items SET status='completed',lease_expires_at=NULL WHERE id='review-work'")
connection.execute("UPDATE agent_runs SET status='succeeded',finished_at='now' WHERE id='review-run'")
connection.execute("INSERT INTO tasks VALUES('pr-review-task','PR review','desc','in_progress','steve','medium','now','now')")
connection.execute("INSERT INTO work_items VALUES('pr-review-work','pr-review-task','steve','running',1,'later',NULL,'now','now')")
connection.execute("INSERT INTO agent_runs VALUES('pr-review-run','pr-review-work','pr-review-task','steve','claude-code-sonnet-v1',1,1,'running','now',NULL,NULL,NULL,NULL)")
connection.execute("""INSERT INTO engineering_pr_reviews(task_id,workspace_id,document_run_id,document_sha256,commit_sha,pr_number,pr_url,
    review_task_id,work_item_id,run_id,status,created_at,updated_at)
    VALUES(?,?,?,?,?,12,'https://github.com/PlatonovLex/virtual-office/pull/12',
    'pr-review-task','pr-review-work','pr-review-run','running','now','now')""", (*review_seed, commit))
rejects_pr("UPDATE engineering_pr_reviews SET status='commented'")
rejects_pr("UPDATE engineering_pr_reviews SET status='verdict_ready'")
rejects_pr("UPDATE engineering_pr_reviews SET status='approved'")
rejects_pr("UPDATE engineering_pr_reviews SET status='blocked'")
rejects_pr("UPDATE engineering_pr_reviews SET status='verdict_ready',decision='changes_requested',summary='issue',findings_json='[]'")
rejects_pr("UPDATE engineering_pr_reviews SET pr_url='https://github.com/other/repo/pull/12'")
rejects_pr("UPDATE engineering_pr_reviews SET status='running',decision='approve',summary='ok',findings_json='[]'")
# V19 additive audit retains the prior timed-out claim and one new claim per PR.
connection.execute("SAVEPOINT explicit_retry")
connection.execute("UPDATE engineering_pr_reviews SET status='blocked',error='Timed out'")
connection.execute("UPDATE agent_runs SET status='timeout',finished_at='now',error='Timed out' WHERE id='pr-review-run'")
connection.execute("UPDATE work_items SET status='blocked',lease_expires_at=NULL WHERE id='pr-review-work'")
connection.execute("INSERT INTO tasks VALUES('pr-retry-task','PR retry','desc','in_progress','steve','medium','now','now')")
connection.execute("INSERT INTO work_items VALUES('pr-retry-work','pr-retry-task','steve','running',1,'later',NULL,'now','now')")
connection.execute("INSERT INTO agent_runs VALUES('pr-retry-run','pr-retry-work','pr-retry-task','steve','claude-code-sonnet-v1',1,1,'running','now',NULL,NULL,NULL,NULL)")
connection.execute("""INSERT INTO engineering_pr_review_retries(task_id,workspace_id,document_run_id,document_sha256,commit_sha,pr_number,
    prior_run_id,prior_work_item_id,prior_review_task_id,prior_status,prior_error,prior_created_at,prior_updated_at,
    new_run_id,new_work_item_id,new_review_task_id,created_at)
    VALUES(?,?,?,?,?,12,'pr-review-run','pr-review-work','pr-review-task','blocked','Timed out','now','now',
    'pr-retry-run','pr-retry-work','pr-retry-task','now')""", (*review_seed, commit))
connection.execute("UPDATE engineering_pr_reviews SET status='running',error=NULL,run_id='pr-retry-run',work_item_id='pr-retry-work',review_task_id='pr-retry-task'")
rejects_pr("INSERT INTO engineering_pr_review_retries SELECT * FROM engineering_pr_review_retries")
rejects_pr("UPDATE engineering_pr_review_retries SET prior_error='rewritten'")
rejects_pr("DELETE FROM engineering_pr_review_retries")
assert connection.execute("SELECT prior_run_id,new_run_id,prior_error FROM engineering_pr_review_retries").fetchone() == ("pr-review-run", "pr-retry-run", "Timed out")
assert connection.execute("SELECT status,error FROM agent_runs WHERE id='pr-review-run'").fetchone() == ("timeout", "Timed out")
connection.execute("ROLLBACK TO explicit_retry")
connection.execute("RELEASE explicit_retry")
connection.execute("UPDATE engineering_pr_reviews SET status='verdict_ready',decision='changes_requested',summary='needs work',findings_json='[\"fix\"]'")
connection.execute("UPDATE engineering_pr_reviews SET status='posting'")
rejects_pr("UPDATE engineering_pr_reviews SET status='commented',review_id=123")
rejects_pr("UPDATE engineering_pr_reviews SET status='commented',review_id=123,review_url='https://github.com/other/repo/pull/12#pullrequestreview-123'")
rejects_pr("UPDATE engineering_pr_reviews SET status='commented',review_id=123,review_url='https://github.com/PlatonovLex/virtual-office/pull/12#pullrequestreview-124'")
rejects_pr("UPDATE engineering_pr_reviews SET status='commented',review_id=9007199254740992,review_url='https://github.com/PlatonovLex/virtual-office/pull/12#pullrequestreview-9007199254740992'")
connection.execute("UPDATE engineering_pr_reviews SET status='commented',review_id=123,review_url='https://github.com/PlatonovLex/virtual-office/pull/12#pullrequestreview-123'")
assert connection.execute("SELECT status,decision,review_id,commit_sha FROM engineering_pr_reviews").fetchone() == ("commented", "changes_requested", 123, commit)
assert connection.execute("SELECT status,decision FROM engineering_document_reviews").fetchone() == ("changes_requested", "changes_requested")
# V20 is additive: the prior comment and original document remain rows in their
# own tables. A corrected document has its own unique author/reviewer lease.
connection.execute("UPDATE work_items SET status='completed',lease_expires_at=NULL WHERE id='pr-review-work'")
connection.execute("UPDATE agent_runs SET status='succeeded',finished_at='now' WHERE id='pr-review-run'")
connection.execute("UPDATE work_items SET status='completed',lease_expires_at=NULL WHERE assignee_id='victor' AND status='running'")
connection.execute("INSERT INTO tasks VALUES('correction-task','Correction','desc','in_progress','victor','medium','now','now')")
connection.execute("INSERT INTO work_items VALUES('correction-work','correction-task','victor','running',1,'later',NULL,'now','now')")
connection.execute("INSERT INTO agent_runs VALUES('correction-run','correction-work','correction-task','victor','codex-cli-victor-v1',1,1,'running','now',NULL,NULL,NULL,NULL)")
connection.execute("""INSERT INTO engineering_document_revisions(task_id,workspace_id,pr_number,pr_url,previous_commit,previous_review_id,
    previous_review_run_id,previous_document_sha256,status,victor_task_id,victor_work_item_id,victor_run_id,created_at,updated_at)
    VALUES(?,?,12,'https://github.com/PlatonovLex/virtual-office/pull/12',?,123,'pr-review-run',?,'revising',
    'correction-task','correction-work','correction-run','now','now')""", (engineering_task, workspace, commit, content_hash))
rejects_pr("INSERT INTO engineering_document_revisions SELECT * FROM engineering_document_revisions")
rejects_pr("DELETE FROM engineering_document_revisions")
rejects_pr("UPDATE engineering_document_revisions SET previous_review_id=125")
rejects_pr("UPDATE engineering_document_revisions SET status='committing'")
rejects_pr(f"UPDATE engineering_document_revisions SET status='proposal_ready',content='corrected',document_sha256='{content_hash}'")
connection.execute("UPDATE engineering_document_revisions SET status='proposal_ready',content='corrected',document_sha256=?", ('1'*64,))
rejects_pr("UPDATE engineering_document_revisions SET content='rewritten'")
connection.execute("UPDATE engineering_document_revisions SET status='committing'")
rejects_pr(f"UPDATE engineering_document_revisions SET status='committed',commit_sha='{commit}'")
connection.execute("UPDATE engineering_document_revisions SET status='committed',commit_sha=?", ('2'*40,))
connection.execute("UPDATE engineering_document_revisions SET status='pushing'")
connection.execute("UPDATE engineering_document_revisions SET status='pushed'")
rejects_pr("UPDATE engineering_document_revisions SET status='reviewing'")
rejects_pr("UPDATE engineering_document_revisions SET status='commented',review_id=123,review_url='https://github.com/PlatonovLex/virtual-office/pull/12#pullrequestreview-123'")
connection.execute("UPDATE engineering_document_revisions SET status='blocked',error='push result requires manual reconciliation'")
rejects_pr("UPDATE engineering_document_revisions SET status='pushed',error=NULL")
assert connection.execute("SELECT status,commit_sha,previous_review_id FROM engineering_document_revisions").fetchone() == ('blocked','2'*40,123)
assert connection.execute("SELECT status,commit_sha,review_id FROM engineering_pr_reviews").fetchone() == ('commented',commit,123)
# Campaign budgets and durable identities are constrained in SQLite itself.
campaign_id = "c" * 32
rejects_pr(f"INSERT INTO engineering_revision_campaigns VALUES('{campaign_id}','{engineering_task}',2,5,'running',NULL)")
rejects_pr(f"INSERT INTO engineering_revision_campaigns VALUES('{campaign_id}','{engineering_task}',5,7,'running',NULL)")
connection.execute("INSERT INTO engineering_revision_campaigns VALUES(?,?,2,4,'running',NULL)", (campaign_id, engineering_task))
rejects_pr(f"UPDATE engineering_revision_campaigns SET last_round=5")
rejects_pr(f"DELETE FROM engineering_revision_campaigns")
rejects_pr("UPDATE engineering_revision_campaigns SET status='interrupted'")
connection.execute("UPDATE engineering_revision_campaigns SET status='interrupted',error='restart'")
rejects_pr("UPDATE engineering_revision_campaigns SET status='running',error=NULL")
rejects_pr("UPDATE engineering_document_revisions SET round_number=2")
assert connection.execute("SELECT first_round,last_round,status FROM engineering_revision_campaigns").fetchone() == (2,4,'interrupted')
connection.execute("ROLLBACK TO successful_publication")
connection.execute("RELEASE successful_publication")
with connection:
    connection.execute("UPDATE engineering_document_publications SET status='blocked',error='PR result unknown'")
assert connection.execute("SELECT status,commit_sha,pr_number,pr_url,committed_at,pushed_at,error FROM engineering_document_publications").fetchone() == ("blocked", commit, None, None, "then", "later", "PR result unknown")
assert connection.execute("SELECT document_sha256 FROM engineering_document_publications").fetchone() == (content_hash,)
assert connection.execute("PRAGMA integrity_check").fetchone() == ("ok",)
assert connection.execute("PRAGMA foreign_key_check").fetchall() == []
print("PASS: repeatable schema, foreign keys, origin/status/priority checks, self-message rejection, atomic rollback, isolated context revisions, work-item uniqueness and lease constraints, fixed team workflow stages, bounded separate PM payload, durable engineering document proposal/application, independent review, PR publication and COMMENT milestones, immutable single PR timeout retry lineage, bounded chronological correction campaigns and terminal lineage, integrity")
connection.close()
