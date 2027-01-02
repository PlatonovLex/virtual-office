// V8.1 isolated workspace acceptance. Only disposable sources/DBs in qa/.runs.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const [baseArg, mode, fixtureArg, dbArg, gitExe, pidArg, baseCommit] = process.argv.slice(2);
const base = new URL(baseArg);
assert.equal(base.protocol, 'http:');
assert.equal(base.hostname, '127.0.0.1');
assert(base.port && base.port !== '5187' && base.pathname === '/' && !base.username && !base.password && !base.search && !base.hash);
const modes = ['disabled', 'bind-hidden-fixture', 'bind-hidden-guard', 'enabled', 'negative-seed', 'seed-interruption', 'restart', 'negative-restart', 'drift', 'mismatch', 'unsafe-config', 'junction', 'migration-seed', 'migration-v7', 'migration-check'];
assert(modes.includes(mode));
const offline = ['bind-hidden-fixture', 'seed-interruption', 'migration-v7'].includes(mode);
const runs = fs.realpathSync(path.join(path.dirname(fileURLToPath(import.meta.url)), '.runs'));
function disposable(p) {
  const real = fs.realpathSync(p), relative = path.relative(runs, real);
  assert(relative && relative !== '..' && !relative.startsWith(`..${path.sep}`) && !path.isAbsolute(relative), 'QA data must be inside qa/.runs');
  return real;
}
const fixture = disposable(fixtureArg), dbPath = disposable(dbArg), data = path.dirname(dbPath);
assert.equal(path.basename(dbPath), 'office.db', 'Only named disposable test DBs');
assert.equal(path.basename(fixture), 'synthetic-repo');
const workspaceRoot = path.join(data, 'engineering-workspaces');
const stateFile = path.join(data, 'qa-state.json');
const marker = 'WORKSPACE_QA_SECRET_NOT_FOR_RESPONSE';
const idPattern = /^[a-f0-9]{32}$/;
const projectId = 'qa-project';
const engineering = '/api/engineering/tasks';
const knownRemote = 'git@github.com:qa-fixture-owner/synthetic-repo.git';
const foreign = { Origin: 'https://example.invalid', 'Sec-Fetch-Site': 'cross-site' };

function treeWitness(root) {
  if (!fs.existsSync(root)) return null;
  const entries = [];
  function visit(p) {
    const s = fs.lstatSync(p), rel = path.relative(root, p);
    assert(!s.isSymbolicLink(), 'Symlink/junction encountered in ordinary tree witness');
    if (s.isDirectory()) {
      entries.push([rel, 'dir', s.mtimeMs]);
      for (const name of fs.readdirSync(p).sort()) visit(path.join(p, name));
    } else {
      assert(s.isFile());
      entries.push([rel, 'file', s.mtimeMs, s.size, crypto.createHash('sha256').update(fs.readFileSync(p)).digest('hex')]);
    }
  }
  visit(root);
  return entries;
}

function writeState(state) { fs.writeFileSync(stateFile, JSON.stringify(state)); }
function readState() { return JSON.parse(fs.readFileSync(stateFile, 'utf8')); }

async function req(route, { method = 'GET', body, headers = {} } = {}) {
  const response = await fetch(new URL(route, base), {
    method, redirect: 'error', signal: AbortSignal.timeout(100000),
    headers: { Origin: base.origin, 'Sec-Fetch-Site': 'same-origin',
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' }), ...headers },
    ...(body === undefined ? {} : { body: JSON.stringify(body) })
  });
  const text = await response.text();
  assert(!text.includes(marker), 'Raw Git/config/body sentinel leaked to HTTP');
  let value = null;
  try { value = JSON.parse(text); } catch { /* Framework 4xx may be plain text. */ }
  return { status: response.status, value, cache: response.headers.get('cache-control') };
}
function expect(result, code, label) {
  assert.equal(result.status, code, `${label}: ${JSON.stringify(result.value)}`);
  return result.value;
}
async function post(route, body, expected = 200, headers = {}) {
  return expect(await req(route, { method: 'POST', body, headers }), expected, route);
}
async function get(route, expected = 200) {
  const result = await req(route);
  if (route.startsWith('/api/engineering') && expected === 200) assert.match(result.cache ?? '', /\bno-store\b/i);
  return expect(result, expected, route);
}
function taskBody(assignee = 'victor', project = projectId) {
  return { title: `QA synthetic task ${crypto.randomUUID()}`, description: 'Disposable QA only', assigneeId: assignee,
    priority: 'medium', ...(project === null ? {} : { projectId: project }) };
}
async function newTask(assignee = 'victor', project = projectId) {
  const task = await post('/api/tasks', taskBody(assignee, project), 201);
  assert.equal(task.assigneeId, assignee);
  assert.equal(task.projectId, project);
  assert.equal(task.workspaceState, project === null ? null : 'not_prepared');
  assert.equal(task.status, 'backlog');
  return task;
}
function assertTask(view, task, state) {
  assert.equal(view.taskId, task.id);
  assert.equal(view.projectId, task.projectId);
  assert.equal(view.assigneeId, task.assigneeId);
  assert.equal(view.workspaceState, state, `Unexpected workspace state: ${JSON.stringify(view)}`);
  assert.equal(view.taskStatus, task.status);
  assert(!Object.hasOwn(view, 'workspacePath'), 'API must not expose local workspace paths');
}
function assertEmptyWorkspace(view) {
  assert.equal(view.workspaceId, null);
  assert.equal(view.workspaceAssigneeId, null);
  assert.equal(view.branch, null);
  assert.equal(view.baseCommit, null);
}
async function denyLegacy(task) {
  await post('/api/work-items', { taskId: task.id }, 409);
  await post(`/api/tasks/${task.id}/status`, { status: 'done' }, 409);
  assert(!(await get('/api/work-items')).some(row => row.taskId === task.id));
}
async function prep(task, body = {}, expected = 200) { return post(`${engineering}/${task.id}/workspace`, body, expected); }
function bindBody(task, extra = {}) {
  return { projectId, expectedUpdatedAt: task.updatedAt, title: 'GitHub branch protection QA',
    amendment: 'Use GitHub rulesets and ordinary local workspaces; no Docker or server hooks.', ...extra };
}
async function bind(task, body = bindBody(task), expected = 200, headers = {}) {
  return post(`${engineering}/${task.id}/bind`, body, expected, headers);
}
async function bindExistingTests() {
  const developer = await newTask('victor', null), lead = await newTask('steve', null);
  const pm = await newTask('sam', null), moved = await newTask('victor', null), queued = await newTask('victor', null);
  const moving = await post(`/api/tasks/${moved.id}/status`, { status: 'in_progress' });
  const queuedWork = await post('/api/work-items', { taskId: queued.id });
  assert.equal(queuedWork.taskId, queued.id);
  const request = bindBody(developer), boardBefore = await get('/api/office'), runsBefore = (await get('/api/runtime')).runs;
  const queueBefore = await get('/api/work-items');
  await bind(developer, { ...request, expectedUpdatedAt: '2000-01-01T00:00:00.000Z' }, 409);
  await bind(developer, { ...request, projectId: 'not-authorized' }, 404);
  await bind({ id: crypto.randomUUID().replaceAll('-', '') }, request, 404);
  await bind({ id: 'bootstrap-demo' }, request, 400);
  await bind(developer, { ...request, repositoryPath: marker }, 400);
  await bind(developer, { projectId, title: request.title, expectedUpdatedAt: developer.updatedAt }, 400);
  await bind(developer, { ...request, amendment: 'x'.repeat(1501) }, 400);
  await bind(developer, request, 403, foreign);
  await bind(developer, request, 415, { 'Content-Type': 'text/plain' });
  await bind(pm, bindBody(pm), 409);
  await bind(moving, bindBody(moving), 409);
  const stillQueued = (await get('/api/office')).tasks.find(x => x.id === queued.id);
  assert.equal(stillQueued.status, 'backlog');
  await bind(stillQueued, bindBody(stillQueued), 409);
  assert.deepEqual((await get('/api/office')).tasks.find(x => x.id === developer.id), developer, 'negative bind mutated task');
  const dup = await Promise.all([bind(developer, request), bind(developer, request)]);
  const attached = dup[0];
  assert.deepEqual(dup[1], attached);
  assert.equal(attached.id, developer.id);
  assert.equal(attached.assigneeId, developer.assigneeId);
  assert.equal(attached.status, 'backlog');
  assert.equal(attached.title, request.title);
  assert.equal(attached.description, developer.description + '\n\nУточнение владельца:\n' + request.amendment);
  assert.equal(attached.projectId, projectId);
  assert.equal(attached.workspaceState, 'not_prepared');
  assert.equal(attached.createdAt, developer.createdAt);
  const view = await get(`${engineering}/${attached.id}`);
  assertTask(view, attached, 'not_prepared');
  assertEmptyWorkspace(view);
  assert.deepEqual(await bind(developer, request), attached, 'same intent retry with original timestamp must not change task');
  await bind(developer, { ...request, title: 'Different title' }, 409);
  await bind(developer, { ...request, amendment: 'Conflicting amendment' }, 409);
  const leadAttached = await bind(lead, bindBody(lead));
  assert.equal(leadAttached.id, lead.id);
  assert.equal(leadAttached.workspaceState, 'not_prepared');
  const after = await get('/api/office');
  assert.equal(after.tasks.length, boardBefore.tasks.length, 'bind must not create task');
  assert.deepEqual(after.tasks.find(x => x.id === developer.id), attached);
  assert.equal(after.events.filter(x => x.taskId === developer.id && x.type === 'engineering.task.clarified').length, 1);
  assert.equal(after.events.filter(x => x.taskId === developer.id && x.type === 'engineering.task.bound').length, 1);
  assert.deepEqual((await get('/api/runtime')).runs, runsBefore);
  assert.deepEqual(await get('/api/work-items'), queueBefore);
  assert(!fs.existsSync(workspaceRoot));
  console.log('PASS existing Developer/Tech Lead backlog attach, original description and task ID, same-intent concurrent replay, stale/conflicting/role/status/queue/project/HTTP guards; no extra card, workspace, or AI');
  // Prepare a hidden-owner-chat shape in a stopped disposable DB next phase.
  const hidden = await newTask('victor', null), hiddenWork = await post('/api/work-items', { taskId: hidden.id });
  writeState({ hidden, hiddenWork, attached });
}
function git(repository, ...args) {
  // Only read-only commands on the disposable verified repo. No remote calls.
  disposable(repository);
  return execFileSync(gitExe, ['-C', repository, ...args], { encoding: 'utf8', timeout: 10000, windowsHide: true }).trim();
}
function inspectReady(task, view) {
  assertTask(view, task, 'ready');
  assert.match(view.workspaceId, idPattern);
  assert.equal(view.workspaceAssigneeId, task.assigneeId);
  assert.equal(view.baseCommit, baseCommit);
  assert.equal(view.error, null);
  assert.equal(view.branch, `vo/task-${task.id}`, 'Expected office-owned branch');
  const target = path.join(workspaceRoot, view.workspaceId);
  assert(!fs.lstatSync(target).isSymbolicLink());
  assert.equal(path.relative(workspaceRoot, disposable(target)), view.workspaceId);
  assert(fs.statSync(path.join(target, '.git')).isDirectory(), 'Independent Git repository required');
  assert.equal(git(target, 'rev-parse', 'HEAD'), baseCommit);
  assert.equal(git(target, 'symbolic-ref', '--short', 'HEAD'), view.branch);
  assert.equal(git(target, 'status', '--porcelain=v1', '--ignore-submodules=all'), '');
  // Local clone must retain only the registered origin, never a local source path.
  assert.equal(git(target, 'remote'), 'origin');
  assert.equal(git(target, 'remote', 'get-url', '--all', 'origin'), knownRemote);
  assert.equal(git(target, 'remote', 'get-url', '--push', '--all', 'origin'), knownRemote);
  assert.equal(fs.readFileSync(path.join(target, 'README.txt'), 'utf8').trim(), 'Synthetic committed content');
  assert(!fs.existsSync(path.join(target, 'untracked.txt')));
  assert(!fs.existsSync(path.join(target, 'other-branch-only.txt')));
  assert(!fs.existsSync(path.join(target, '.git', 'objects', 'info', 'alternates')));
  assert(!fs.existsSync(path.join(target, '.git', 'objects', 'info', 'http-alternates')));
  const checkObjects = p => {
    for (const name of fs.readdirSync(p)) {
      const file = path.join(p, name), item = fs.lstatSync(file);
      assert(!item.isSymbolicLink());
      if (item.isDirectory()) checkObjects(file);
      else assert.equal(item.nlink, 1, 'Git object hardlink shares source storage');
    }
  };
  checkObjects(path.join(target, '.git', 'objects'));
  return target;
}
function assertBlocked(view, task) {
  assertTask(view, task, 'blocked');
  assert.match(view.workspaceId, idPattern);
  assert.equal(view.workspaceAssigneeId, task.assigneeId);
  assert(typeof view.error === 'string' && view.error.length > 0);
  assert(!view.error.includes(fixture) && !view.error.includes(marker));
}

if (offline) {
  // The runner has stopped the isolated process. No mutation of any real DB.
  const { DatabaseSync } = await import('node:sqlite');
  const db = new DatabaseSync(dbPath);
  try {
    const targetVersion = db.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value;
    assert(['8','9','10','11','12','13','14','15','16','17','18','19','20','21','22','23','24','27','28','29','30','31','32','33','34','35','36'].includes(targetVersion),'Expected an additive V8 through V36 engineering-compatible schema');
    if (mode === 'bind-hidden-fixture') {
      const { hidden, hiddenWork } = readState();
      assert.equal(db.prepare('SELECT status FROM tasks WHERE id=?').get(hidden.id).status, 'backlog');
      db.prepare('INSERT INTO owner_chat_turns(id,agent_id,text,created_at,task_id,work_item_id) VALUES(?,?,?,?,?,?)')
        .run(crypto.randomUUID().replaceAll('-', ''), hidden.assigneeId, 'Synthetic hidden chat only', hidden.createdAt, hidden.id, hiddenWork.id);
      assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(), []);
      console.log('PASS synthetic hidden owner chat fixture in stopped disposable DB');
    } else if (mode === 'seed-interruption') {
      const state = readState(), interruptedId = crypto.randomUUID().replaceAll('-', '');
      const changes = db.prepare("UPDATE engineering_tasks SET state='preparing', workspace_id=?, workspace_assignee_id=? WHERE task_id=? AND state='not_prepared'")
        .run(interruptedId, state.interrupted.assigneeId, state.interrupted.id).changes;
      assert.equal(Number(changes), 1);
      const residual = path.join(workspaceRoot, interruptedId);
      fs.mkdirSync(workspaceRoot, { recursive: true });
      fs.mkdirSync(residual);
      fs.writeFileSync(path.join(residual, 'interruption-marker.txt'), 'synthetic partially created workspace');
      writeState({ ...state, interruptedId, residual: treeWitness(residual) });
      console.log('PASS injected preparing state and partial directory in stopped disposable DB only');
    } else {
      if (Number(targetVersion) >= 20) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_document_revisions').get().n,0);
        if(Number(targetVersion)>=22) db.exec('DROP TABLE engineering_revision_author_retries');
        db.exec('DROP TABLE engineering_document_revisions');
        if(Number(targetVersion)>=21) db.exec('DROP TABLE engineering_revision_campaigns');
      }
      if (Number(targetVersion) >= 19) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_pr_review_retries').get().n,0);
        db.exec('DROP TABLE engineering_pr_review_retries');
      }
      if (Number(targetVersion) >= 18) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_pr_reviews').get().n,0);
        db.exec('DROP TABLE engineering_pr_reviews');
      }
      if (Number(targetVersion) >= 17) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_document_publications').get().n,0);
        db.exec('DROP TABLE engineering_document_publications');
      }
      if (Number(targetVersion) >= 16) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_document_reviews').get().n,0);
        db.exec('DROP TABLE engineering_document_reviews');
      }
      if (Number(targetVersion) >= 15) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_document_runs').get().n,0);
        db.exec('DROP TABLE engineering_document_runs');
      }
      if (Number(targetVersion) >= 14) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM agent_run_product_outputs').get().n,0);
        db.exec('DROP TABLE agent_run_product_outputs');
      }
      if (Number(targetVersion) >= 13) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM agent_run_failure_kinds').get().n,0);
        db.exec('DROP TABLE agent_run_failure_kinds');
      }
      if (Number(targetVersion) >= 12) {
        for (const table of ['product_revision_tasks','product_revision_steps','product_revision_rounds']) {
          assert.equal(db.prepare(`SELECT COUNT(*) AS n FROM ${table}`).get().n,0);
          db.exec(`DROP TABLE ${table}`);
        }
      }
      if (Number(targetVersion) >= 11) {
        for (const table of ['product_workflow_tasks','product_workflow_steps','product_workflows']) {
          assert.equal(db.prepare(`SELECT COUNT(*) AS n FROM ${table}`).get().n,0);
          db.exec(`DROP TABLE ${table}`);
        }
      }
      if (Number(targetVersion) >= 10) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM agent_run_usage').get().n,0);
        db.exec('DROP TABLE agent_run_usage');
      }
      if (Number(targetVersion) >= 9) {
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM team_workflows').get().n,0);
        assert.equal(db.prepare('SELECT COUNT(*) AS n FROM team_workflow_steps').get().n,0);
        db.exec('DROP TABLE team_workflow_steps; DROP TABLE team_workflows');
      }
      db.exec('DROP TABLE engineering_tasks; UPDATE settings SET value=\'7\' WHERE key=\'schema_version\'');
      const snapshot = snapshotTables(db);
      writeState({ ...readState(), migrationSnapshot: snapshot, targetVersion });
      console.log('PASS synthetic V7 schema fixture reconstructed from additive V'+targetVersion+' without mutating original project');
    }
  } finally { db.close(); }
  process.exit(0);
}

function snapshotTables(db) {
  const snapshot = {};
  for (const { name } of db.prepare("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('engineering_revision_author_retries','engineering_revision_campaigns','engineering_document_revisions','engineering_pr_review_retries','engineering_pr_reviews','engineering_document_publications','engineering_document_reviews','engineering_document_runs','engineering_tasks','team_workflows','team_workflow_steps','agent_run_usage','agent_run_failure_kinds','agent_run_product_outputs','product_workflows','product_workflow_steps','product_workflow_tasks','product_revision_rounds','product_revision_steps','product_revision_tasks') ORDER BY name").all()) {
    assert.match(name, /^[a-z_]+$/);
    const rows = db.prepare(`SELECT * FROM ${name}`).all();
    snapshot[name] = rows.filter(row => !(name === 'settings' && row.key === 'schema_version')).map(row => JSON.stringify(row)).sort();
  }
  return snapshot;
}

const health = await get('/api/health');
assert.equal(health.pid, Number(pidArg), 'Disposable server process identity required');
assert.equal(health.status, 'ok');
const before = treeWitness(fixture);
try {
if (mode === 'disabled') {
  assert.equal((await get('/api/engineering/capabilities')).workspaceCreationEnabled, false);
  const ordinary = await newTask('victor', null);
  await get(`${engineering}/${ordinary.id}`, 404);
  await post(`/api/tasks/${ordinary.id}/status`, { status: 'in_progress' });
  const queued = await post('/api/work-items', { taskId: ordinary.id });
  assert.equal(queued.taskId, ordinary.id);
  await post('/api/tasks', taskBody('victor', 'not-authorized'), 404);
  await post('/api/tasks', taskBody('victor', ''), 400);
  await post('/api/tasks', taskBody(), 403, foreign);
  const task = await newTask();
  const view = await get(`${engineering}/${task.id}`);
  assertTask(view, task, 'not_prepared');
  assertEmptyWorkspace(view);
  assert.deepEqual((await get('/api/office')).tasks.find(x => x.id === task.id), task);
  await denyLegacy(task);
  await prep(task, {}, 403);
  expect(await req(`${engineering}/${task.id}`, { headers: foreign }), 403, 'foreign engineering GET');
  await post(`${engineering}/${task.id}/workspace`, {}, 403, foreign);
  await post(`${engineering}/${task.id}/workspace`, {}, 415, { 'Content-Type': 'text/plain' });
  assertEmptyWorkspace(await get(`${engineering}/${task.id}`));
  assert(!fs.existsSync(workspaceRoot));
  console.log('PASS default opt-out, ordinary task compatibility, project allowlist, legacy execution/done guards, origin/JSON gates');
  assert.equal(health.build, 'V8.32', 'Engineering binding regression requires V8.32');
  await bindExistingTests();
} else if (mode === 'bind-hidden-guard') {
  const { hidden, attached } = readState();
  const board = await get('/api/office');
  assert(!board.tasks.some(x => x.id === hidden.id));
  await bind(hidden, bindBody(hidden), 409);
  await get(`${engineering}/${hidden.id}`, 404);
  assert.deepEqual(board.tasks.find(x => x.id === attached.id), attached);
  assert(!fs.existsSync(workspaceRoot));
  console.log('PASS hidden chat attachment denied and existing engineering card survives restart');
} else if (mode === 'enabled') {
  assert.equal((await get('/api/engineering/capabilities')).workspaceCreationEnabled, true);
  assert.equal(git(fixture, 'symbolic-ref', '--short', 'HEAD'), 'other');
  assert.notEqual(git(fixture, 'rev-parse', 'HEAD'), baseCommit);
  assert.equal(git(fixture, 'rev-parse', 'refs/heads/main'), baseCommit);
  const missing = { id: 'not-a-task' };
  await get(`${engineering}/${missing.id}`, 404);
  await prep(missing, {}, 404);
  const pm = await newTask('sam');
  await prep(pm, {}, 409);
  assertEmptyWorkspace(await get(`${engineering}/${pm.id}`));
  const developer = await newTask();
  await denyLegacy(developer);
  // All payload-supplied paths/args are ignored or rejected. Marker paths are never actual external paths.
  const overrideTask = await newTask();
  const override = await req(`${engineering}/${overrideTask.id}/workspace`, { method: 'POST', body: {
    repositoryPath: marker, workspacePath: path.join(data, 'must-not-create'), remoteUrl: marker, gitArguments: [marker]
  }});
  assert([200, 400].includes(override.status));
  assert(!fs.existsSync(path.join(data, 'must-not-create')));
  if (override.status === 200) inspectReady(overrideTask, override.value);
  else assertEmptyWorkspace(await get(`${engineering}/${overrideTask.id}`));
  const double = await Promise.all([prep(developer), prep(developer)]);
  assert(double.every(x => ['preparing', 'ready'].includes(x.workspaceState)));
  assert.equal(double[0].workspaceId, double[1].workspaceId);
  const devView = await get(`${engineering}/${developer.id}`), devTarget = inspectReady(developer, devView);
  const boardTask = (await get('/api/office')).tasks.find(x => x.id === developer.id);
  assert.equal(boardTask.workspaceState, 'ready');
  assert.equal(boardTask.projectId, projectId);
  assert.equal(boardTask.assigneeId, developer.assigneeId);
  const lead = await newTask('steve');
  const leadView = await prep(lead), leadTarget = inspectReady(lead, leadView);
  assert.notEqual(devView.workspaceId, leadView.workspaceId);
  assert.notEqual(devView.branch, leadView.branch);
  const expectedWorkspaces = [devView.workspaceId, leadView.workspaceId];
  if (override.status === 200) expectedWorkspaces.push(override.value.workspaceId);
  assert.deepEqual(fs.readdirSync(workspaceRoot).sort(), expectedWorkspaces.sort(), 'Unexpected/shared workspace directories');
  const leadBefore = treeWitness(leadTarget);
  fs.writeFileSync(path.join(devTarget, 'dev-only-marker.txt'), 'isolated to synthetic developer workspace');
  assert.deepEqual(treeWitness(leadTarget), leadBefore, 'Different assignees share workspace files');
  const againBefore = treeWitness(devTarget);
  assert.deepEqual(await prep(developer), devView);
  assert.deepEqual(treeWitness(devTarget), againBefore, 'Duplicate provision tried to rewrite prior workspace');
  await denyLegacy(developer);
  const interrupted = await newTask(), future = await newTask();
  writeState({ developer, devView, lead, leadView, interrupted, future, devWitness: againBefore, leadWitness: leadBefore });
  console.log('PASS two separate workspaces (Developer/Tech Lead); pinned base branch vs dirty source HEAD; no shared objects, no source/remote writes; duplicate safe');
} else if (mode === 'negative-seed') {
  // For environments where native Git subprocess creation is denied: exercise only
  // authorization/recovery paths; never report a successful clone.
  assert.equal((await get('/api/engineering/capabilities')).workspaceCreationEnabled, true);
  const missing = { id: 'not-a-task' };
  await get(`${engineering}/${missing.id}`, 404);
  await prep(missing, {}, 404);
  const pm = await newTask('sam');
  await prep(pm, {}, 409);
  assertEmptyWorkspace(await get(`${engineering}/${pm.id}`));
  const interrupted = await newTask(), future = await newTask('steve');
  await denyLegacy(interrupted);
  await denyLegacy(future);
  writeState({ interrupted, future });
  assert(!fs.existsSync(workspaceRoot));
  console.log('PASS enabled permission/role/legacy guards without native clone');
} else if (mode === 'restart' || mode === 'negative-restart') {
  const state = readState();
  if (mode === 'restart') {
    for (const [task, view, expected] of [[state.developer, state.devView, state.devWitness], [state.lead, state.leadView, state.leadWitness]]) {
      assert.deepEqual(await get(`${engineering}/${task.id}`), view);
      assert.deepEqual(await prep(task), view);
      assert.deepEqual(treeWitness(path.join(workspaceRoot, view.workspaceId)), expected);
    }
  }
  const aborted = await get(`${engineering}/${state.interrupted.id}`);
  assertBlocked(aborted, state.interrupted);
  assert.equal(aborted.workspaceId, state.interruptedId);
  assert.deepEqual(await prep(state.interrupted), aborted);
  assert.deepEqual(treeWitness(path.join(workspaceRoot, state.interruptedId)), state.residual);
  if (mode === 'restart') {
    // Tear down only the pristine synthetic clone. Preserve the dirty sibling,
    // interrupted directory and original object store, including their contents.
    const target = inspectReady(state.lead, state.leadView);
    assert.equal(disposable(target), path.join(data, 'engineering-workspaces', state.leadView.workspaceId));
    assert.equal(path.dirname(data), path.dirname(fixture));
    assert.equal(path.basename(data), 'enabled');
    assert.deepEqual(treeWitness(target), state.leadWitness);
    fs.rmSync(target, { recursive: true });
    assert(!fs.existsSync(target));
    assert.deepEqual(treeWitness(path.join(workspaceRoot, state.devView.workspaceId)), state.devWitness);
    assert.deepEqual(treeWitness(path.join(workspaceRoot, state.interruptedId)), state.residual);
    assert.deepEqual(treeWitness(fixture), before);
    console.log('PASS native workspace: independent clones, recovery and scoped cleanup');
  }
  console.log(`PASS ${mode}: preparing recovers to blocked, never retries or overwrites partial directory`);
} else if (mode === 'drift') {
  const state = readState();
  const paths = treeWitness(workspaceRoot);
  if (state.developer) {
    const old = await get(`${engineering}/${state.developer.id}`);
    assert.equal(old.workspaceId, state.devView.workspaceId);
    await prep(state.developer, {}, 409);
  }
  await prep(state.future, {}, 409);
  assert.deepEqual(treeWitness(workspaceRoot), paths);
  assert.equal((await get(`${engineering}/${state.future.id}`)).workspaceState, 'not_prepared');
  console.log(`PASS registry configuration drift rejected for ${state.developer ? 'ready and unprepared' : 'unprepared'} tasks`);
} else if (mode === 'mismatch' || mode === 'unsafe-config' || mode === 'junction') {
  const task = await newTask();
  const outside = path.join(data, 'junction-target');
  let outsideWitness;
  if (mode === 'junction') {
    fs.mkdirSync(outside);
    fs.writeFileSync(path.join(outside, 'keep.txt'), 'never modify beyond permitted workspace root');
    outsideWitness = treeWitness(outside);
    try { fs.symlinkSync(outside, workspaceRoot, process.platform === 'win32' ? 'junction' : 'dir'); }
    catch (error) {
      if (!['EPERM', 'EACCES', 'ENOSYS'].includes(error.code)) throw error;
      console.warn(`SKIP junction rejection fixture unavailable: ${error.code}`);
      process.exit(3);
    }
  }
  const blocked = await prep(task);
  assertBlocked(blocked, task);
  assert.deepEqual(await prep(task), blocked);
  if (mode === 'junction') assert.deepEqual(treeWitness(outside), outsideWitness);
  else assert(!fs.existsSync(workspaceRoot), 'Source preflight failure should occur before destination creation');
  console.log(`PASS ${mode} blocks without retry or mutation of source/outside target`);
} else if (mode === 'migration-seed') {
  const ordinary = await newTask('victor', null);
  writeState({ ordinary });
} else if (mode === 'migration-check') {
  const { DatabaseSync } = await import('node:sqlite');
  const db = new DatabaseSync(dbPath, { readOnly: true }), state = readState();
  try {
    assert.equal(db.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value, state.targetVersion);
    if (Number(state.targetVersion) >= 22) assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_revision_author_retries').get().n,0);
    if (Number(state.targetVersion) >= 21) assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_revision_campaigns').get().n,0);
    if (Number(state.targetVersion) >= 20) assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_document_revisions').get().n,0);
    if (Number(state.targetVersion) >= 19) assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_pr_review_retries').get().n,0);
    if (Number(state.targetVersion) >= 18) assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_pr_reviews').get().n,0);
    assert.equal(db.prepare('SELECT COUNT(*) AS n FROM engineering_tasks').get().n, 0);
    if (Number(state.targetVersion) >= 10) assert.equal(db.prepare('SELECT COUNT(*) AS n FROM agent_run_usage').get().n,0);
    if (Number(state.targetVersion) >= 9) {
      assert.equal(db.prepare('SELECT COUNT(*) AS n FROM team_workflows').get().n,0);
      assert.equal(db.prepare('SELECT COUNT(*) AS n FROM team_workflow_steps').get().n,0);
    }
    if (Number(state.targetVersion) >= 11) for (const table of ['product_workflows','product_workflow_steps','product_workflow_tasks'])
      assert.equal(db.prepare(`SELECT COUNT(*) AS n FROM ${table}`).get().n,0);
    if (Number(state.targetVersion) >= 12) for (const table of ['product_revision_rounds','product_revision_steps','product_revision_tasks'])
      assert.equal(db.prepare(`SELECT COUNT(*) AS n FROM ${table}`).get().n,0);
    if (Number(state.targetVersion) >= 13) assert.equal(db.prepare('SELECT COUNT(*) AS n FROM agent_run_failure_kinds').get().n,0);
    if (Number(state.targetVersion) >= 14) assert.equal(db.prepare('SELECT COUNT(*) AS n FROM agent_run_product_outputs').get().n,0);
    assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check, 'ok');
    assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(), []);
    assert.deepEqual(snapshotTables(db), state.migrationSnapshot);
  } finally { db.close(); }
  const board = await get('/api/office'), ordinary = board.tasks.find(t => t.id === state.ordinary.id);
  assert.deepEqual(ordinary, state.ordinary);
  assert.equal(ordinary.workspaceState, null);
  assert.equal(ordinary.projectId, null);
  await newTask();
  console.log('PASS synthetic V7 → V'+state.targetVersion+' additive migration, exact prior-table row preservation, integrity/FKs, ordinary task unaffected');
}
} finally {
  // Assert source immutability even when another acceptance assertion fails.
  assert.deepEqual(treeWitness(fixture), before, 'Source repository files or .git bytes/mtime changed');
  console.log('PASS source repository full-tree content and mtime unchanged');
}
