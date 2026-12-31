// V8.28 integration: run only against the identity-verified isolated API and
// freshly compiled fake native CLI. This never proves live AI acceptance.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';

const [baseArg, phase, claudeLogArg, codexLogArg, dbArg, witnessArg, pidArg] = process.argv.slice(2);
const base = new URL(baseArg);
assert(base.protocol === 'http:' && base.hostname === '127.0.0.1' && base.port && base.port !== '5187');
assert(base.pathname === '/' && !base.username && !base.password && !base.search && !base.hash);
const runs = fs.realpathSync(path.join(path.dirname(fileURLToPath(import.meta.url)), '.runs'));
function inRuns(p, exists = true) {
  let resolved = exists ? fs.realpathSync(p) : path.join(fs.realpathSync(path.dirname(p)), path.basename(p));
  const relative = path.relative(runs, resolved);
  assert(relative && !path.isAbsolute(relative) && relative !== '..' && !relative.startsWith('..' + path.sep), 'Test data must be disposable');
  return resolved;
}
const db = inRuns(dbArg), witness = inRuns(witnessArg, false);
const claudeLog = inRuns(claudeLogArg, false), codexLog = inRuns(codexLogArg, false);
assert.equal(path.basename(db), 'office.db');
const stateFile = path.join(path.dirname(db), 'team-work-state.json');
const save = state => fs.writeFileSync(stateFile, JSON.stringify(state));
const load = () => JSON.parse(fs.readFileSync(stateFile, 'utf8'));
const lines = p => fs.existsSync(p) ? fs.readFileSync(p, 'utf8').trim().split('\n').filter(Boolean).map(JSON.parse) : [];
const counts = () => [lines(claudeLog).length, lines(codexLog).length];
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const endpoint = '/api/team-work';
const foreign = { Origin: 'https://qa.example.invalid', 'Sec-Fetch-Site': 'cross-site' };
const steve = 'claude-code-sonnet-v1', anna = 'codex-cli-v1';
const stevePrivate = 'STEVE-QA-PRIVATE-CONTEXT-91725', annaPrivate = 'ANNA-QA-PRIVATE';
const plan = 'STEVE-TEAM-QA-PLAN: synthetic technical plan; no AI contacted.';
const review = 'ANNA-TEAM-QA-REVIEW: synthetic design critique; no AI contacted.';
const final = 'STEVE-TEAM-QA-FINAL: synthetic revised technical plan; no AI contacted.';
const body = marker => ({ clientId: randomUUID(), title: marker + ' Synthetic technical planning',
  description: marker + ' TEAM-QA-USER-BRIEF: disposable planning fixture, not engineering or actual AI.' });
const id = request => request.clientId.replaceAll('-', '');

async function req(route, { method='GET', body, headers={}, signal }={}) {
  const response = await fetch(new URL(route, base), {
    method, redirect: 'error', signal: signal ?? AbortSignal.timeout(100000),
    headers: { Origin: base.origin, 'Sec-Fetch-Site': 'same-origin',
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' }), ...headers },
    ...(body === undefined ? {} : { body: JSON.stringify(body) })
  });
  const raw = await response.text();
  let value = null;
  try { value = JSON.parse(raw); } catch { /* Some framework errors are not JSON. */ }
  return { status: response.status, value, cache: response.headers.get('cache-control') };
}
function expect(response, status, label) {
  assert.equal(response.status, status, label + ': ' + JSON.stringify(response.value));
  return response.value;
}
async function get(route, expected=200) {
  const result = await req(route);
  if (route.startsWith(endpoint) && expected === 200) assert.match(result.cache ?? '', /\bno-store\b/i);
  return expect(result, expected, route);
}
async function post(route, payload, expected=200, headers={}) {
  return expect(await req(route, { method:'POST', body:payload, headers }), expected, route);
}
const office = () => get('/api/office'), runtime = () => get('/api/runtime'), queue = () => get('/api/work-items');
const team = workflowId => get(endpoint + '/' + workflowId);
const context = agent => get('/api/agents/' + agent + '/context');
async function note(agent, text) {
  const current = await context(agent);
  return post('/api/agents/' + agent + '/context', { expectedRevision:current.revision, kind:'note', text });
}
async function until(predicate, label, maxMs=24000) {
  const deadline = Date.now() + maxMs;
  do {
    const value = await predicate();
    if (value) return value;
    await delay(60);
  } while (Date.now() < deadline);
  assert.fail('Timed out: ' + label);
}
function shape(workflow, request, status, stage, steps) {
  assert.equal(workflow.id, id(request));
  assert.equal(workflow.title, request.title.trim());
  assert.equal(workflow.description, request.description.trim());
  assert.equal(workflow.status, status, JSON.stringify(workflow));
  assert.equal(workflow.stage, stage);
  assert.match(workflow.taskId, /^[a-f0-9]{32}$/);
  assert.deepEqual(workflow.steps.map(x => [x.stage,x.agentId,x.runtimeId,x.status]), [
    [1,'steve',steve,steps[0]], [2,'anna',anna,steps[1]], [3,'steve',steve,steps[2]]
  ]);
  assert(!JSON.stringify(workflow).includes('sessionRef'));
  if (status === 'completed') {
    assert.equal(workflow.productReview.status, 'awaiting_po');
    assert.equal(workflow.productReview.assigneeId, 'kitty');
    assert.equal(workflow.productReview.nextAssigneeId, 'sam');
    assert.equal(workflow.productReview.teamWorkId, workflow.id);
    assert.equal(workflow.productReview.taskId, workflow.taskId);
    assert.deepEqual(workflow.productReview.createdTaskIds, []);
    assert.equal(workflow.productReview.poRunId, null);
    assert.equal(workflow.productReview.pmRunId, null);
  } else assert.equal(workflow.productReview, null);
  if (status === 'blocked') assert(typeof workflow.error === 'string' && workflow.error.length);
  else assert.equal(workflow.error, null);
}
async function checkBoard(work, status) {
  const snap = await office();
  const cards = snap.tasks.filter(t => t.teamWorkId === work.id);
  assert.equal(cards.length, 1, 'Only the root task must be visible on the board');
  const root = cards[0];
  assert.equal(root.id, work.taskId);
  assert.equal(root.assigneeId, work.status === 'completed' ? 'kitty' : 'steve');
  assert.equal(root.title, work.title);
  assert.equal(root.status, status);
  assert.equal(root.teamWorkStatus, work.status);
  assert.equal(root.projectId, null);
  const runs = (await runtime()).runs.filter(r => work.steps.some(s => s.runId === r.id));
  assert.equal(runs.length, work.steps.filter(s => s.runId !== null).length);
  const ids = new Set([root.id, ...runs.map(r => r.taskId)]);
  for (const r of runs) assert.equal(r.sessionRef, null);
  assert(!snap.tasks.some(t => ids.has(t.id) && t.id !== root.id), 'Internal steps must not appear on board');
  assert(!(await queue()).some(w => ids.has(w.taskId)), 'Controlled work must not appear in the legacy queue');
  const routed = snap.events.filter(e => e.taskId === work.taskId && e.type === 'team_work.awaiting_po');
  if (work.status === 'completed') {
    assert.equal(routed.length, 1, 'Exactly one durable product review routing event');
    assert.equal(routed[0].fromAgentId, null, 'Routing is a system action, not an agent answer');
    assert.equal(routed[0].toAgentId, 'kitty');
    assert.equal(routed[0].origin, 'manual');
    assert.equal(snap.agents.find(a => a.id === 'kitty').status, 'idle', 'Waiting review does not imply execution');
    assert.equal(runs.find(r => r.taskId === root.id).agentId, 'steve', 'Historical technical run retains Steve identity');
  } else assert.deepEqual(routed, [], 'Incomplete planning may not be routed to PO');
  return { root, snap, runs };
}
async function denyLegacy(work, runs) {
  await post('/api/work-items', { taskId:work.taskId }, 409);
  await post('/api/tasks/' + work.taskId + '/status', { status:'done' }, 409);
  for (const run of runs) {
    await post('/api/work-items', { taskId:run.taskId }, 409);
    const prefix = '/api/work-items/' + run.workItemId;
    await post(prefix + '/claim', { expectedFence:run.fence }, 409);
    await post(prefix + '/complete', { fence:run.fence, note:'Fake completion' }, 409);
    await post(prefix + '/block', { fence:run.fence, note:'Fake block' }, 409);
    await post(prefix + '/retry', { expectedFence:run.fence }, 409);
    await post(prefix + '/handoff', { expectedFence:run.fence, assigneeId:'victor', reason:'Fake handoff' }, 409);
    const route = run.agentId === 'steve' ? 'claude' : 'codex';
    await post('/api/runtime/' + route + '/step', { workItemId:run.workItemId }, 409);
    if (run.status === 'succeeded') {
      await post('/api/consultations', { sourceRunId:run.id, toAgentId:'kitty', question:'Do not dispatch more stages.' }, 409);
    }
  }
}
function handoffs(snap, work) {
  const directed = snap.messages.filter(m => m.taskId === work.taskId);
  const moves = snap.events.filter(e => e.taskId === work.taskId && e.type === 'team_work.handoff');
  const extract = rows => rows.map(r => [r.fromAgentId,r.toAgentId,r.origin,r.text]);
  assert.deepEqual(extract(moves), extract(directed), 'Every directed handoff has a matching actual-origin scene event');
  return extract(directed);
}

function oldTables(sql) {
  const snapshot = {};
  for (const { name } of sql.prepare("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('engineering_document_publications','engineering_document_reviews','engineering_document_runs','team_workflows','team_workflow_steps','agent_run_usage','agent_run_failure_kinds','agent_run_product_outputs','product_workflows','product_workflow_steps','product_workflow_tasks','product_revision_rounds','product_revision_steps','product_revision_tasks') ORDER BY name").all()) {
    assert.match(name, /^[a-z_]+$/);
    snapshot[name] = sql.prepare('SELECT * FROM ' + name).all()
      .filter(r => !(name === 'settings' && r.key === 'schema_version')).map(r => JSON.stringify(r)).sort();
  }
  return snapshot;
}
function assertSqlClean(sql) {
  assert.equal(sql.prepare('PRAGMA integrity_check').get().integrity_check, 'ok');
  assert.deepEqual(sql.prepare('PRAGMA foreign_key_check').all(), []);
}
function reviewWitness(sql, workflowId) {
  const whereStep = 'SELECT task_id FROM team_workflow_steps WHERE workflow_id=?';
  const queries = {
    workflow:'SELECT * FROM team_workflows WHERE id=?',
    // Only these two root-task columns are expected to change: assignee_id, updated_at.
    tasks:`SELECT id,title,description,status,priority,created_at FROM tasks WHERE id IN (${whereStep}) ORDER BY id`,
    steps:'SELECT * FROM team_workflow_steps WHERE workflow_id=? ORDER BY stage',
    work:'SELECT * FROM work_items WHERE id IN (SELECT work_item_id FROM team_workflow_steps WHERE workflow_id=?) ORDER BY id',
    runs:'SELECT * FROM agent_runs WHERE id IN (SELECT run_id FROM team_workflow_steps WHERE workflow_id=?) ORDER BY id',
    messages:`SELECT * FROM messages WHERE task_id IN (${whereStep}) ORDER BY rowid`,
    events:`SELECT * FROM events WHERE task_id IN (${whereStep}) AND type<>'team_work.awaiting_po' ORDER BY id`,
    context:`SELECT * FROM context_entries WHERE task_id IN (${whereStep}) ORDER BY rowid`
  };
  return Object.fromEntries(Object.entries(queries).map(([key,query]) =>
    [key,sql.prepare(query).all(workflowId).map(r=>JSON.stringify(r))]));
}

if (phase === 'migration-v8' || phase === 'migration-product-review-v9') {
  // Test-only downgrade on a disposable DB. Does not create or change a Git
  // repository or any user data. The token usage table did not exist in V8/V9.
  assert.equal(pidArg, 'offline');
  const { DatabaseSync } = await import('node:sqlite');
  const sql = new DatabaseSync(db);
  try {
    assert.equal(sql.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value, '33');
    for (const table of ['engineering_document_publications','engineering_document_reviews','engineering_document_runs','agent_run_product_outputs','agent_run_failure_kinds','product_revision_tasks','product_revision_steps','product_revision_rounds','product_workflow_tasks','product_workflow_steps','product_workflows']) {
      assert.equal(sql.prepare(`SELECT COUNT(*) AS n FROM ${table}`).get().n,0);
      sql.exec(`DROP TABLE ${table}`);
    }
    if (phase === 'migration-v8') {
      assert.equal(sql.prepare('SELECT COUNT(*) AS n FROM team_workflows').get().n, 0);
      assert.equal(sql.prepare('SELECT COUNT(*) AS n FROM team_workflow_steps').get().n, 0);
      assert.equal(sql.prepare('SELECT COUNT(*) AS n FROM agent_run_usage').get().n, 0);
      sql.exec("DROP TABLE agent_run_usage; DROP TABLE team_workflow_steps; DROP TABLE team_workflows; UPDATE settings SET value='8' WHERE key='schema_version'");
      assertSqlClean(sql);
      save({ ...load(), v8Snapshot:oldTables(sql) });
      console.log('PASS reconstructed disposable additive schema V8; preserved pre-team tables and seeded rows');
    } else {
      const previous = load(), taskId = previous.success.taskId;
      // Reconstruct an authentic pre-handoff V9 shape on the stopped disposable DB.
      // The exact result/run/step/work-item/message history must survive startup unchanged.
      const w = sql.prepare('SELECT * FROM team_workflows WHERE id=?').get(previous.success.id);
      assert.equal(w.status, 'completed');
      assert.equal(Number(sql.prepare("UPDATE tasks SET assignee_id='steve' WHERE id=? AND status='review' AND assignee_id='kitty'").run(taskId).changes),1);
      assert.equal(Number(sql.prepare("DELETE FROM events WHERE task_id=? AND type='team_work.awaiting_po'").run(taskId).changes),1);
      sql.exec("DROP TABLE agent_run_usage; UPDATE settings SET value='9' WHERE key='schema_version'");
      assertSqlClean(sql);
      save({...previous, v9ReviewWitness: reviewWitness(sql, previous.success.id)});
      console.log('PASS reconstructed completed review from old V9, preserved historical run/step/work/message evidence');
    }
  } finally { sql.close(); }
  process.exit(0);
}

const health = await get('/api/health');
assert.equal(health.pid, Number(pidArg), 'Do not test an unidentified API');
assert.equal(health.status, 'ok');
assert.equal(health.build, 'V8.28');
assert.equal((await runtime()).providers.find(p=>p.id==='codex-cli-victor-v1')?.available,false,'Victor is unavailable in the two-provider fixture');

if (phase === 'disabled') {
  const before = await office();
  const beforeCounts = counts();
  assert.deepEqual(await get(endpoint), []);
  assert.equal((await get(endpoint + '/capabilities')).available, false);
  await get(endpoint + '/' + randomUUID().replaceAll('-', ''), 404);
  await post(endpoint, body('[qa-team-success]'), 409);
  expect(await req(endpoint, { headers:foreign }), 403, 'foreign team list');
  expect(await req(endpoint + '/capabilities', { headers:foreign }), 403, 'foreign capabilities');
  await post(endpoint, body('[qa-team-success]'), 403, foreign);
  await post(endpoint, body('[qa-team-success]'), 415, { 'Content-Type':'text/plain' });
  assert.deepEqual(await office(), before);
  assert.deepEqual(counts(), beforeCounts);
  console.log('PASS disabled providers, read-only GET, local same-origin + JSON gates, no workflow/no CLI calls');
} else if (phase === 'enabled') {
  const before = await office(), beforeCounts = counts();
  assert.equal((await get(endpoint + '/capabilities')).available, false);
  await post(endpoint, body('[qa-team-success]'), 409);
  await post('/api/runtime/claude/bind', { agentId:'anna' }, 400);
  await post('/api/runtime/codex/bind', { agentId:'steve' }, 400);
  const s = await post('/api/runtime/claude/bind', { agentId:'steve' });
  assert.equal(s.runtimeId, steve);
  assert.equal(s.contextId, before.agents.find(a => a.id === 'steve').contextId);
  await post(endpoint, body('[qa-team-success]'), 409);
  const a = await post('/api/runtime/codex/bind', { agentId:'anna' });
  assert.equal(a.runtimeId, anna);
  assert.equal(a.contextId, before.agents.find(x => x.id === 'anna').contextId);
  assert.equal((await get(endpoint + '/capabilities')).available, true);
  await note('steve', stevePrivate); await note('anna', annaPrivate);
  await note('kitty', 'KITTY-QA-PRIVATE-CONTEXT-91725');
  const privateBefore = [await context('steve'),await context('anna'),await context('kitty')];
  await post(endpoint, { ...body('[qa-team-success]'), clientId:'bad' }, 400);
  await post(endpoint, { ...body('[qa-team-success]'), title:' '.repeat(3) }, 400);
  await post(endpoint, { ...body('[qa-team-success]'), title:'x'.repeat(151) }, 400);
  await post(endpoint, { ...body('[qa-team-success]'), description:'x'.repeat(3001) }, 400);
  await post(endpoint, { ...body('[qa-team-success]'), description:'' }, 400);
  assert.deepEqual(await get(endpoint), []);
  assert.deepEqual(counts(), beforeCounts, 'Bind/validation/GET cannot run providers');
  console.log('PASS immutable employee bindings and strict input validation without CLI calls');

  const ordinaryWork = [];
  for (const assigneeId of ['steve','anna']) {
    const ordinary = await post('/api/tasks',{ title:'Unrelated pending work of '+assigneeId,
      description:'Must not obtain manual lease during team workflow', assigneeId, priority:'medium' },201);
    ordinaryWork.push(await post('/api/work-items',{taskId:ordinary.id}));
  }
  const successReq = body('[qa-team-success]');
  const active = post(endpoint, successReq);
  active.catch(() => {}); // Keep rejected test request observable without unhandled rejection.
  await until(async () => lines(claudeLog).some(x => x.team === '[qa-team-success]'), 'first native fixture invocation');
  const running = await post(endpoint, successReq);
  assert.equal(running.status, 'running', 'Duplicate while executing must not add a dispatch or fail busy');
  assert.equal(running.stage, 1);
  assert.equal((await get(endpoint + '/capabilities')).busy, true);
  const runningOffice = await office();
  assert.equal(runningOffice.agents.find(x => x.id === 'steve').status, 'working');
  await post(endpoint, { ...successReq, description:'Changed payload' }, 409);
  await post(endpoint, body('[qa-team-success]'), 409);
  await post('/api/agents/steve/context', { expectedRevision:(await context('steve')).revision, kind:'note',text:'Must not alter a running workflow' }, 409);
  await post('/api/work-items', { taskId:running.taskId }, 409);
  for (const item of ordinaryWork) {
    await post('/api/work-items/'+item.id+'/claim',{expectedFence:item.fence},409);
  }
  const success = await active;
  shape(success, successReq, 'completed', 3, ['succeeded','succeeded','succeeded']);
  assert.deepEqual(success.steps.map(x => x.output), [plan,review,final]);
  assert.equal(new Set(success.steps.map(x => x.runId)).size, 3);
  assert.deepEqual(await team(success.id), success);
  assert.deepEqual(await post(endpoint, successReq), success);
  const completed = await checkBoard(success, 'review');
  assert.equal(completed.runs.length, 3);
  assert(completed.runs.every(r => r.status === 'succeeded' && r.attempt === 1));
  assert.deepEqual(handoffs(completed.snap, success), [['steve','anna','claude-code',plan],['anna','steve','codex-cli',review]]);
  assert(completed.snap.events.some(e => e.taskId === success.taskId && e.type === 'team_work.completed'));
  assert.deepEqual(completed.snap.consultations, before.consultations, 'Team stages may not initiate more consultations');
  await denyLegacy(success, completed.runs);
  assert.deepEqual(counts(), beforeCounts.map((n,i) => n + [2,1][i]), 'Exactly three fixture calls including duplicate/read/guard probes');
  const c = lines(claudeLog).filter(x => x.team === '[qa-team-success]');
  const d = lines(codexLog).filter(x => x.team === '[qa-team-success]');
  assert.deepEqual(c.map(x => [x.first,x.resume,x.safeFlags,x.ownsMarker,x.otherMarker,x.teamOther,x.teamReview,x.userBrief]),
    [[true,false,true,true,false,false,false,true],[false,true,true,true,false,false,true,true]]);
  assert.equal(c[0].session, c[1].session);
  assert.deepEqual(d.map(x => [x.resume,x.safe,x.own,x.other,x.consultation,x.teamPlan,x.userBrief]),[[false,true,true,false,true,true,true]]);
  assert.notEqual(c[0].session,d[0].thread);
  const privateAfter = [await context('steve'),await context('anna'),await context('kitty')];
  for (let n=0;n<3;n++) for (const entry of privateBefore[n].entries)
    assert.deepEqual(privateAfter[n].entries.find(e=>e.id===entry.id),entry);
  assert(!privateAfter[0].entries.some(e=>e.text.includes(annaPrivate)));
  assert(!privateAfter[1].entries.some(e=>e.text.includes(stevePrivate)));
  assert.deepEqual(privateAfter[2],privateBefore[2]);
  assert.equal(completed.snap.tasks.length,before.tasks.length+ordinaryWork.length+1);
  const afterQueue = await queue();
  for (const ordinary of ordinaryWork)
    assert.deepEqual(afterQueue.find(w=>w.id===ordinary.id),ordinary,'Unrelated employee manual work remained pending and unchanged');
  console.log('PASS explicit three-call Steve→Anna→Steve, own session/context, shared current brief + results, genuine-origin handoffs, root review, no legacy bypass or duplicate call');
  console.log('PASS manual lease for unrelated Steve/Anna work refused during active workflow; pending work unchanged');

  const quotaReq = body('[qa-team-quota]'), quotaCount = counts();
  const quota = await post(endpoint,quotaReq);
  shape(quota,quotaReq,'blocked',2,['succeeded','blocked','not_started']);
  assert(quota.steps[0].output === plan && quota.steps[1].output === null && quota.steps[2].runId === null);
  const blocked = await checkBoard(quota,'in_progress');
  assert.deepEqual(blocked.runs.map(r=>r.status), ['succeeded','quota']);
  assert.deepEqual(handoffs(blocked.snap,quota), [['steve','anna','claude-code',plan]]);
  await denyLegacy(quota, blocked.runs);
  assert.deepEqual(await post(endpoint,quotaReq),quota);
  assert.deepEqual(counts(),quotaCount.map((n,i)=>n+[1,1][i]));
  assert.equal(lines(claudeLog).at(-1).session,c[0].session);
  assert.equal(lines(codexLog).at(-1).thread,d[0].thread);
  save({ successReq,success,quotaReq,quota,claudeSession:c[0].session,codexThread:d[0].thread,counts:counts() });
  console.log('PASS intermediate Anna quota: first genuine output preserved, no final-stage call/fallback/retry, no false Done');
} else if (phase === 'crash') {
  const previous = load(), crashReq = body('[qa-team-crash]');
  const countBefore = counts();
  // Attach the rejection observer immediately. No browser/client retry.
  const open = req(endpoint,{method:'POST',body:crashReq}).then(() => false,()=>true);
  const second = await until(async () => {
    if (!lines(codexLog).some(x=>x.team==='[qa-team-crash]')) return null;
    const work = await team(id(crashReq));
    return work.status==='running' && work.stage===2 && work.steps[1].status==='running' ? work : null;
  },'Anna is executing second synthetic CLI invocation');
  shape(second,crashReq,'running',2,['succeeded','running','not_started']);
  assert.equal(second.steps[0].output,plan);
  assert.deepEqual(counts(),countBefore.map((n,i)=>n+[1,1][i]));
  const during = await office();
  assert.equal(during.agents.find(x=>x.id==='anna').status,'working');
  assert.deepEqual(handoffs(during,second),[['steve','anna','claude-code',plan]]);
  save({...previous, crashReq, crashInFlight:second, crashCounts:counts()});
  fs.writeFileSync(witness,JSON.stringify({ id:second.id, runId:second.steps[1].runId, fixturePid:lines(codexLog).at(-1).pid }));
  assert(await open,'Expected disconnect from forced isolated API termination');
  console.log('PASS forced crash while Anna fixture in-flight; client disconnected, first stage already persisted');
} else if (phase === 'restart' || phase === 'restart-enabled') {
  const previous = load(), afterCount = counts();
  assert.deepEqual(afterCount,previous.crashCounts,'Restart cannot call providers');
  const capability = await get(endpoint+'/capabilities');
  assert.equal(capability.available,phase==='restart-enabled');
  assert.deepEqual(await team(previous.success.id),previous.success);
  assert.deepEqual(await team(previous.quota.id),previous.quota);
  assert.deepEqual(await post(endpoint,previous.successReq),previous.success);
  assert.deepEqual(await post(endpoint,previous.quotaReq),previous.quota);
  const crash = await team(previous.crashInFlight.id);
  shape(crash,previous.crashReq,'blocked',2,['succeeded','blocked','not_started']);
  assert.equal(crash.steps[0].runId,previous.crashInFlight.steps[0].runId);
  assert.equal(crash.steps[0].output,plan);
  assert.equal(crash.steps[1].runId,previous.crashInFlight.steps[1].runId);
  assert.equal(crash.steps[1].output,null);
  assert.equal(crash.steps[2].runId,null);
  const recovered = await checkBoard(crash,'in_progress');
  assert.deepEqual(recovered.runs.map(r=>r.status),['succeeded','interrupted']);
  assert.deepEqual(handoffs(recovered.snap,crash),[['steve','anna','claude-code',plan]]);
  await denyLegacy(crash,recovered.runs);
  assert.deepEqual(await post(endpoint,previous.crashReq),crash);
  const completed = await checkBoard(previous.success,'review');
  await denyLegacy(previous.success,completed.runs);
  if (previous.v9ReviewWitness) {
    const { DatabaseSync } = await import('node:sqlite');
    const sql = new DatabaseSync(db,{readOnly:true});
    try {
      assertSqlClean(sql);
      assert.deepEqual(reviewWitness(sql,previous.success.id),previous.v9ReviewWitness,
        'Historical run/step/work/message evidence changed on product review migration');
      assert.equal(sql.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value,'33');
    } finally { sql.close(); }
  }
  assert.equal((await get(endpoint)).length,3);
  assert.deepEqual(counts(),afterCount);
  console.log('PASS restart ('+phase+'): persisted completed/quota workflows, interrupted Anna blocked, prior output preserved; V9 review routed to Kitty once, no replay or fake PO/PM run');
} else if (phase === 'migration-seed') {
  assert.deepEqual(await get(endpoint),[]);
  const task = await post('/api/tasks',{ title:'V8 migration fixture', description:'Ordinary task preserved', assigneeId:'victor', priority:'medium' },201);
  const work = await post('/api/work-items',{taskId:task.id});
  await note('anna','Seeded pre-team context migration witness');
  save({task,work,counts:counts()});
} else if (phase === 'migration-check') {
  const before = load();
  assert.deepEqual(await get(endpoint),[]);
  assert.equal((await get(endpoint+'/capabilities')).available,false);
  assert.deepEqual((await office()).tasks.find(t=>t.id===before.task.id),before.task);
  assert.deepEqual((await queue()).find(w=>w.id===before.work.id),before.work);
  assert.deepEqual(counts(),before.counts);
  const {DatabaseSync} = await import('node:sqlite');
  const sql = new DatabaseSync(db,{readOnly:true});
  try {
    assert.equal(sql.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value,'33');
    assertSqlClean(sql);
    assert.deepEqual(oldTables(sql),before.v8Snapshot,'Existing V8 rows changed on additive migration');
    assert.equal(sql.prepare('SELECT COUNT(*) AS n FROM team_workflows').get().n,0);
    assert.equal(sql.prepare('SELECT COUNT(*) AS n FROM team_workflow_steps').get().n,0);
    assert.equal(sql.prepare('SELECT COUNT(*) AS n FROM agent_run_usage').get().n,0);
  } finally {sql.close();}
  console.log('PASS synthetic V8→V15 additive migration, exact prior-table row preservation, integrity and FK checks');
} else assert.fail('Unknown phase ' + phase);
