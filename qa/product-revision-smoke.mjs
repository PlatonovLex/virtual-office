// Isolated V8.26: product revision, V11-V22 migration and PM recovery, no actual providers.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { DatabaseSync } from 'node:sqlite';
const [baseArg, phase, runArg, claudeLog, codexLog, pid] = process.argv.slice(2);
const base = new URL(baseArg);
assert.equal(base.protocol, 'http:'); assert.equal(base.hostname, '127.0.0.1'); assert(base.port && base.port !== '5187');
const run = fs.realpathSync(runArg), runs = fs.realpathSync(path.join(path.dirname(fileURLToPath(import.meta.url)), '.runs'));
const inside = p => { const r=path.relative(runs, path.resolve(p)); assert(r && !path.isAbsolute(r) && !r.startsWith('..')); };
inside(run); inside(claudeLog); inside(codexLog);
const statePath = path.join(run, 'revision-state.json'), dbPath = path.join(run, 'office.db');
const kittyRuntime = 'codex-cli-kitty-v1', samRuntime = 'claude-code-sam-sonnet-v1';
const kittyNote = 'QA-KITTY-OWN-PRIVATE-829', samNote = 'QA-SAM-OWN-PRIVATE-829';
const lines = p => fs.existsSync(p) ? fs.readFileSync(p, 'utf8').trim().split('\n').filter(Boolean).map(JSON.parse) : [];
const counts = () => [lines(claudeLog).length,lines(codexLog).length];
const roles = () => [lines(codexLog).filter(l=>l.kitty).length, lines(claudeLog).filter(l=>l.sam).length];
async function request(route, payload, expected=200, extraHeaders={}) {
  const response = await fetch(new URL(route,base), {
    method:payload===undefined?'GET':'POST', redirect:'error', signal:AbortSignal.timeout(120000),
    headers:{ Origin:base.origin, 'Sec-Fetch-Site':'same-origin', ...(payload===undefined?{}:{'Content-Type':'application/json'}), ...extraHeaders },
    ...(payload===undefined?{}:{body:JSON.stringify(payload)})
  });
  const raw=await response.text(); let value; try { value=JSON.parse(raw); } catch { value=raw; }
  if(Array.isArray(expected)) assert(expected.includes(response.status),route+': '+response.status+' '+raw.slice(0,350));
  else assert.equal(response.status,expected,route+': '+raw.slice(0,350)); return value;
}
const get=(r,s=200)=>request(r,undefined,s), post=(r,b,s=200,h)=>request(r,b,s,h);
const product=id=>'/api/team-work/'+id+'/product-review';
const office=()=>get('/api/office'), runtime=()=>get('/api/runtime');
const capability=()=>get('/api/team-work/revision-capabilities');
const bind=(route,agent,s=200)=>post('/api/runtime/'+route+'/bind',{agentId:agent},s);
const availability=(r,id)=>r.providers.find(p=>p.id===id)?.available;
async function note(agent,text) { const c=await get('/api/agents/'+agent+'/context'); await post('/api/agents/'+agent+'/context',{expectedRevision:c.revision,kind:'note',text}); }
async function chat(agent,text) { return post('/api/chat/'+agent,{clientTurnId:randomUUID(),text}); }

const revision=id=>'/api/team-work/'+id+'/product-revision';
const recoverPm=id=>'/api/team-work/'+id+'/recover-pm';
const load=()=>JSON.parse(fs.readFileSync(statePath,'utf8'));
const save=s=>fs.writeFileSync(statePath,JSON.stringify(s));
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
const cardIds=async()=> (await office()).tasks.map(t=>t.id).sort();
const json=rows=>JSON.parse(JSON.stringify(rows));
const snapInitial=(db,id)=>json({
  stages:db.prepare('SELECT * FROM team_workflow_steps WHERE workflow_id=? ORDER BY stage').all(id),
  review:db.prepare('SELECT * FROM product_workflow_steps WHERE workflow_id=? ORDER BY stage').all(id),
  runs:db.prepare('SELECT r.* FROM agent_runs r JOIN (SELECT run_id FROM team_workflow_steps WHERE workflow_id=? UNION SELECT run_id FROM product_workflow_steps WHERE workflow_id=?) s ON s.run_id=r.id ORDER BY r.id').all(id,id)
});
function dbCheck(db) {
  assert.equal(db.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value,'31');
  assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok');
  assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(),[]);
}
function snapBlocked(db, e, rev) {
  return json({
    round:db.prepare('SELECT * FROM product_revision_rounds WHERE id=?').get(rev.revisionId),
    stages:db.prepare('SELECT * FROM product_revision_steps WHERE revision_id=? ORDER BY stage').all(rev.revisionId),
    run:db.prepare('SELECT * FROM agent_runs WHERE id=?').get(rev.revisionRunId),
    usage:db.prepare('SELECT * FROM agent_run_usage WHERE run_id=?').get(rev.revisionRunId)??null,
    kind:db.prepare('SELECT * FROM agent_run_failure_kinds WHERE run_id=?').get(rev.revisionRunId)??null,
    tasks:db.prepare('SELECT * FROM product_revision_tasks WHERE revision_id=?').all(rev.revisionId),
    initial:snapInitial(db,e.id)
  });
}
const handoffs=(db,taskId)=>db.prepare("SELECT * FROM messages WHERE task_id=? AND from_agent_id='kitty' AND to_agent_id='steve' ORDER BY id").all(taskId);
const migrated=(db,taskId)=>db.prepare("SELECT * FROM events WHERE task_id=? AND type='product_work.returned_for_revision' AND origin='manual' AND to_agent_id='steve' ORDER BY id").all(taskId);
const verifyInitial=(e,review)=> {
  assert.equal(review.revisionRound,0);
  assert.equal(review.reviewHistory?.length,1);
  assert.equal(review.status,'changes_requested');
  assert.equal(review.reviewHistory[0].round,0);
  assert.equal(review.reviewHistory[0].poRunId,e.poRunId);
  assert.equal(review.reviewHistory[0].poOutput,e.poOutput);
};
async function assertHistory(e,result,round) {
  assert.equal(result.revisionRound,round);
  assert.equal(result.reviewHistory.length,round+1);
  assert.equal(result.reviewHistory[0].round,0);
  assert.equal(result.reviewHistory[0].poRunId,e.poRunId);
  assert.equal(result.reviewHistory[0].poOutput,e.poOutput);
  assert.equal(result.reviewHistory[0].status,'changes_requested');
  assert.equal(result.reviewHistory[0].pmRunId,null);
  const db=new DatabaseSync(dbPath,{readOnly:true});
  try { dbCheck(db); assert.deepEqual(snapInitial(db,e.id),e.initial); } finally { db.close(); }
}
const newRejection=async(marker)=>{
  const before=counts();
  const work=await post('/api/team-work',{clientId:randomUUID(),title:`[qa-team-success] [qa-product-revise] ${marker} Revised plan test`,description:`[qa-team-success] [qa-product-revise] ${marker} TEAM-QA-USER-BRIEF: disposable test`});
  assert.equal(work.status,'completed'); assert.equal(work.productReview.status,'awaiting_po');
  const beforeTasks=await cardIds();
  const rejected=await post(product(work.id),{});
  assert.equal(rejected.status,'changes_requested',JSON.stringify(rejected));
  assert.equal(rejected.revisionRound,0);
  assert.equal(rejected.poRunId!==null,true);
  assert.equal(rejected.pmRunId,null);
  assert.equal(JSON.parse(rejected.poOutput).decision,'revise');
  assert.equal(JSON.parse(rejected.poOutput).reason,'Synthetic request to clarify scope.');
  assert.deepEqual(counts(),[before[0]+2,before[1]+2],'Initial technical route + Kitty; Sam must not run.');
  assert.deepEqual(await cardIds(),beforeTasks);
  const card=(await office()).tasks.find(t=>t.id===work.taskId);
  assert.equal(card.assigneeId,'steve'); assert.equal(card.status,'review');
  const db=new DatabaseSync(dbPath,{readOnly:true});
  let initial, messages;
  try {
    dbCheck(db); initial=snapInitial(db,work.id); messages=handoffs(db,work.taskId);
    assert.equal(messages.length,1,'Exactly one Kitty→Steve feedback handoff.');
    assert.match(messages[0].text,/Synthetic request to clarify scope/);
  } finally { db.close(); }
  const e={id:work.id,taskId:work.taskId,poRunId:rejected.poRunId,poOutput:rejected.poOutput,initial,marker};
  verifyInitial(e,rejected);
  return e;
};
const blockRound=async(e,round,kind)=>{
  const before=counts(), beforeTasks=await cardIds();
  const previous=await get(product(e.id));
  const input={clientId:randomUUID(),expectedRound:round-1};
  const result=await post(revision(e.id),input);
  assert.equal(result.status,'blocked',JSON.stringify(result));
  assert.equal(result.retryAvailable,true,'Only recoverable first-stage budget/quota permits an explicit next round.');
  assert.equal(result.revisionRound,round);
  assert(result.revisionRunId);
  assert.equal(result.revisionOutput,null);
  assert.equal(result.poRunId,null);assert.equal(result.pmRunId,null);assert.deepEqual(result.createdTaskIds,[]);
  assert.deepEqual(counts(),[before[0]+1,before[1]]);
  assert.deepEqual(await cardIds(),beforeTasks);
  await assertHistory(e,result,round);
  if(round>1) assert.deepEqual(result.reviewHistory.slice(0,-1),previous.reviewHistory);
  const run=(await runtime()).runs.find(x=>x.id===result.revisionRunId);
  assert.equal(run.status,kind,JSON.stringify(run));assert.equal(run.agentId,'steve');assert.equal(run.runtimeId,'claude-code-sonnet-v1');
  assert.equal(run.output,null);
  const card=(await office()).tasks.find(x=>x.id===e.taskId);
  assert.equal(card.assigneeId,'steve');assert.equal(card.status,'review');
  await post('/api/work-items/'+run.workItemId+'/retry',{expectedFence:run.fence},409);
  await post('/api/work-items/'+run.workItemId+'/handoff',{expectedFence:run.fence,assigneeId:'anna',reason:'not allowed'},409);
  await post(revision(e.id),{clientId:randomUUID(),expectedRound:round-1},409);
  assert.deepEqual(await post(revision(e.id),input),result);
  await post(product(e.id),{});
  assert.deepEqual(counts(),[before[0]+1,before[1]],'Failure, GET, replay and stale request must not re-dispatch.');
  const sql=new DatabaseSync(dbPath,{readOnly:true});
  let snapshot;
  try {
    snapshot=snapBlocked(sql,e,result);
    assert.equal(snapshot.run.status,kind==='budget'?'failed':'quota');
    assert.equal(snapshot.kind?.kind??null,kind==='budget'?'budget':null);
    assert.equal(snapshot.stages[0].status,'blocked');
    assert(snapshot.stages.slice(1).every(s=>s.status==='not_started'&&s.run_id===null));
    assert.equal(snapshot.tasks.length,0);
    if(kind==='budget') assert.equal(snapshot.usage.total_tokens,22084);
  } finally { sql.close(); }
  console.log(`PASS explicit ${kind} stops at Steve, round ${round}; no PO/PM, no extra cards, immutable failure proof.`);
  return {input,result,snapshot};
};
const verifyBlockedArchive=async(e,blocked)=>{
  const db=new DatabaseSync(dbPath,{readOnly:true});
  try { assert.deepEqual(snapBlocked(db,e,blocked.result),blocked.snapshot); }
  finally { db.close(); }
  const count=counts();
  const replay=await post(revision(e.id),blocked.input);
  assert.equal(replay.status,'blocked');assert.equal(replay.retryAvailable,false,'Old blocked UUID never authorizes retry.');
  assert.deepEqual(replay.reviewHistory,blocked.result.reviewHistory);
  assert.equal(replay.revisionRunId,blocked.result.revisionRunId);
  assert.deepEqual(counts(),count);
};
const pmRecord=(db,id)=>db.prepare('SELECT * FROM agent_run_product_outputs WHERE run_id=?').get(id);
const pmRun=(db,id)=>json(db.prepare('SELECT * FROM agent_runs WHERE id=?').get(id));
const sixTasks=output=>{
  assert(output.length>4000&&output.length<7000,'Fixture must exceed the old 4k boundary');
  assert(output.startsWith('```json\n')&&output.endsWith('\n```'));
  const tasks=JSON.parse(output.slice(8,-4)).tasks;
  assert.equal(tasks.length,6);
  tasks.forEach((t,i)=>assert.equal(t.description.slice(-12),`EXACT-TAIL-${i+1}`));
  return tasks;
};
async function runPmFixture(marker,expected){
  // This extended regression intentionally exceeds the bounded context-history window.
  // Refresh synthetic role-private sentinel notes, not employee sessions or provider state.
  await note('kitty',kittyNote); await note('sam',samNote);
  await note('steve','STEVE-QA-PRIVATE-CONTEXT-91725'); await note('anna','ANNA-QA-PRIVATE');
  const e=await newRejection(marker), before=counts(), prior=await cardIds();
  const input={clientId:randomUUID(),expectedRound:0};
  const review=await post(revision(e.id),input);
  assert.equal(review.status,expected,JSON.stringify(review).slice(0,450));
  assert.equal(review.revisionRound,1);
  assert(review.pmRunId&&review.poRunId&&review.revisionRunId);
  assert.deepEqual(counts(),[before[0]+2,before[1]+1]);
  await assertHistory(e,review,1);
  assert.equal(review.retryAvailable,false);
  const replay=await post(revision(e.id),input);
  assert.deepEqual(replay,review);
  assert.deepEqual(counts(),[before[0]+2,before[1]+1]);
  const cards=(await office()).tasks.filter(t=>!prior.includes(t.id));
  assert.equal(cards.length,expected==='planned'?6:0);
  assert.deepEqual(cards.map(t=>t.id).sort(),[...(review.createdTaskIds??[])].sort());
  return {e,review,cards,prior,input};
}
async function verifySixCards(review,cards){
  const expected=sixTasks(review.pmOutput);
  assert.equal(review.reviewHistory.at(-1).pmOutput,review.pmOutput);
  for(const t of expected){
    const card=cards.find(x=>x.title===t.title); assert(card,t.title);
    for(const key of ['description','assigneeId','priority']) assert.equal(card[key],t[key]);
  }
}
if(phase==='downgrade') {
  // This offline mutation is permitted only for an explicitly named disposable qa/.runs database.
  const saved=load(), e=saved.legacy;
  const db=new DatabaseSync(dbPath);
  try {
    dbCheck(db);
    for(const table of ['agent_run_product_outputs','agent_run_failure_kinds','product_revision_tasks','product_revision_steps','product_revision_rounds']) {
      assert.equal(db.prepare('SELECT count(*) AS n FROM '+table).get().n,0);
    }
    db.exec('BEGIN');
    db.prepare("UPDATE tasks SET assignee_id='kitty' WHERE id=? AND assignee_id='steve'").run(e.taskId);
    db.prepare("DELETE FROM messages WHERE task_id=? AND from_agent_id='kitty' AND to_agent_id='steve'").run(e.taskId);
    db.prepare("DELETE FROM events WHERE task_id=? AND from_agent_id='kitty' AND to_agent_id='steve'").run(e.taskId);
    db.exec("DROP TABLE engineering_revision_author_retries; DROP TABLE engineering_document_revisions; DROP TABLE engineering_revision_campaigns; DROP TABLE engineering_pr_review_retries; DROP TABLE engineering_pr_reviews; DROP TABLE engineering_document_publications; DROP TABLE engineering_document_reviews; DROP TABLE engineering_document_runs; DROP TABLE agent_run_product_outputs; DROP TABLE agent_run_failure_kinds; DROP TABLE product_revision_tasks; DROP TABLE product_revision_steps; DROP TABLE product_revision_rounds; UPDATE settings SET value='11' WHERE key='schema_version'; COMMIT;");
    assert.deepEqual(snapInitial(db,e.id),e.initial);
    assert.equal(db.prepare('SELECT assignee_id FROM tasks WHERE id=?').get(e.taskId).assignee_id,'kitty');
    assert.equal(handoffs(db,e.taskId).length,0);
    console.log('PASS prepared V11 legacy rejected card, no new tables, initial evidence unchanged.');
  } finally { db.close(); }
} else if(phase==='downgrade-v12') {
  const saved=load(), e=saved.legacyQuota.e, blocked=saved.legacyQuota.blocked;
  const db=new DatabaseSync(dbPath);
  try {
    dbCheck(db);
    assert.deepEqual(snapBlocked(db,e,blocked.result),blocked.snapshot);
    assert.equal(db.prepare('SELECT COUNT(*) AS n FROM agent_run_failure_kinds').get().n,0);
    db.exec("DROP TABLE engineering_revision_author_retries; DROP TABLE engineering_document_revisions; DROP TABLE engineering_revision_campaigns; DROP TABLE engineering_pr_review_retries; DROP TABLE engineering_pr_reviews; DROP TABLE engineering_document_publications; DROP TABLE engineering_document_reviews; DROP TABLE engineering_document_runs; DROP TABLE agent_run_product_outputs; DROP TABLE agent_run_failure_kinds; UPDATE settings SET value='12' WHERE key='schema_version'");
    assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok');
    assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(),[]);
  } finally {db.close();}
  console.log('PASS prepared authentic V12 legacy quota round with unchanged run, work and review history.');
} else if(phase==='pm-downgrade-v13') {
  assert.equal(pid,'0');
  const saved=load(), w=saved.pmLegacy;
  const db=new DatabaseSync(dbPath);
  try {
    dbCheck(db);
    assert.deepEqual(snapBlocked(db,w.e,w.review),w.snapshot);
    assert.deepEqual(json(db.prepare('SELECT * FROM agent_runs WHERE id=?').get(w.review.pmRunId)),w.pmRun);
    db.exec("DROP TABLE engineering_revision_author_retries; DROP TABLE engineering_document_revisions; DROP TABLE engineering_revision_campaigns; DROP TABLE engineering_pr_review_retries; DROP TABLE engineering_pr_reviews; DROP TABLE engineering_document_publications; DROP TABLE engineering_document_reviews; DROP TABLE engineering_document_runs; DROP TABLE agent_run_product_outputs; UPDATE settings SET value='13' WHERE key='schema_version'");
    assert.deepEqual(snapBlocked(db,w.e,w.review),w.snapshot);
    assert.deepEqual(json(db.prepare('SELECT * FROM agent_runs WHERE id=?').get(w.review.pmRunId)),w.pmRun);
    assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok');
    assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(),[]);
  } finally {db.close();}
  console.log('PASS prepared V13 legacy clipped Sam response; old rows and run preserved.');
} else {
const health=await get('/api/health'); assert.equal(health.build,'V8.26'); assert.equal(health.pid,Number(pid));
assert.equal(availability(await runtime(),'codex-cli-victor-v1'),false,'Victor remains explicitly unavailable in the four-role fixture');
if (phase==='seed') {
  const r=await runtime(); assert.equal(availability(r,kittyRuntime),true); assert.equal(availability(r,samRuntime),true);
  await bind('claude','steve'); await bind('codex','anna'); await bind('kitty-codex','kitty'); await bind('sam-claude','sam');
  await note('kitty',kittyNote); await note('sam',samNote);
  await note('steve','STEVE-QA-PRIVATE-CONTEXT-91725'); await note('anna','ANNA-QA-PRIVATE');
  assert.equal((await capability()).available,true);
  const legacy=await newRejection('[qa-revision-approve]');
  save({legacy,counts:counts()});
  console.log('PASS initial PO rejection records real (synthetic provider) reason, hands back to Steve, leaves PM and board unchanged.');
} else if (phase==='migration') {
  const saved=load(),e=saved.legacy;
  const review=await get(product(e.id)); verifyInitial(e,review);
  assert.equal((await office()).tasks.find(t=>t.id===e.taskId).assigneeId,'steve');
  assert.deepEqual(counts(),saved.counts);
  const db=new DatabaseSync(dbPath,{readOnly:true});
  try {
    dbCheck(db); assert.deepEqual(snapInitial(db,e.id),e.initial);
    assert.equal(handoffs(db,e.taskId).length,0,'Migration must not fabricate a colleague message.');
    const m=migrated(db,e.taskId); assert.equal(m.length,1);
    saved.migratedEvent=m[0].id;
  } finally { db.close(); }
  save(saved);
  console.log('PASS V11→V15 migrates old rejection to Steve exactly once, retains original runs, no provider calls.');
} else if (phase==='legacy-quota-seed') {
  const saved=load();
  const e=await newRejection('[qa-revision-quota]');
  const blocked=await blockRound(e,1,'quota');
  saved.legacyQuota={e,blocked}; saved.counts=counts(); save(saved);
} else if (phase==='configured') {
  const saved=load(), legacy=saved.legacy;
  const db=new DatabaseSync(dbPath,{readOnly:true});
  try {
    assert.deepEqual(snapInitial(db,legacy.id),legacy.initial);
    assert.deepEqual(migrated(db,legacy.taskId).map(x=>x.id),[saved.migratedEvent]);
  } finally { db.close(); }
  assert.deepEqual(counts(),saved.counts);
  const legacyQuota=saved.legacyQuota;
  const sql=new DatabaseSync(dbPath,{readOnly:true});
  try { dbCheck(sql); assert.deepEqual(snapBlocked(sql,legacyQuota.e,legacyQuota.blocked.result),legacyQuota.blocked.snapshot); }
  finally { sql.close(); }
  assert.deepEqual(await get(product(legacyQuota.e.id)),legacyQuota.blocked.result);
  console.log('PASS V12→V15 legacy quota migration has no automatic dispatch or history rewrite.');
  assert.equal((await capability()).available,true);
  const badReqs=[{}, {clientId:randomUUID(),expectedRound:0,override:true}, {clientId:'not-a-uuid',expectedRound:0}, {clientId:randomUUID(),expectedRound:-1}, {clientId:randomUUID(),expectedRound:0.5}];
  for(const v of badReqs) await post(revision(legacy.id),v,400);
  await post(revision(legacy.id),{clientId:randomUUID(),expectedRound:1},409);
  await post(revision(legacy.id),{clientId:randomUUID(),expectedRound:0},403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
  await post(product(legacy.id),{});
  assert.deepEqual(counts(),saved.counts,'No invalid, stale, cross-site, or legacy replay may dispatch.');
  const runRound=async(e, round, expected, numSam)=>{
    const before=counts(), previous=await get(product(e.id)), beforeTasks=await cardIds();
    const input={clientId:randomUUID(),expectedRound:round-1};
    const pending=post(revision(e.id),input).then(value=>({value}),error=>({error}));
    const deadline=Date.now()+30000;
    while(counts()[0]===before[0]) { assert(Date.now()<deadline,'Synthetic revision Steve did not start'); await sleep(25); }
    await post(revision(e.id),{clientId:randomUUID(),expectedRound:round-1},409);
    await post(revision(e.id),input,[200,409]);
    const outcome=await pending;
    if(outcome.error) throw outcome.error;
    const result=outcome.value;
    assert.equal(result.status,expected,JSON.stringify(result));
    assert.equal(result.retryAvailable,false);
    assert.equal(result.revisionRound,round);
    assert(result.revisionRunId && result.poRunId);
    assert.match(result.revisionOutput,/QA-STEVE-REVISION-/);
    assert.equal(Boolean(result.pmRunId),Boolean(numSam));
    assert.deepEqual(counts(),[before[0]+1+numSam,before[1]+1]);
    await assertHistory(e,result,round);
    assert.equal(result.reviewHistory.at(-1).revisionRunId,result.revisionRunId);
    assert.equal(result.reviewHistory.at(-1).poRunId,result.poRunId);
    assert.equal(result.reviewHistory.at(-1).pmRunId,result.pmRunId);
    assert.equal(result.reviewHistory.at(-1).status,expected);
    if(round>1) assert.deepEqual(result.reviewHistory.slice(0,-1),previous.reviewHistory);
    const tasks=(await office()).tasks;
    const newCards=tasks.filter(t=>!beforeTasks.includes(t.id));
    assert.equal(newCards.length,expected==='planned'?2:0);
    assert.deepEqual(newCards.map(t=>t.id).sort(),[...(result.createdTaskIds??[])].sort());
    const card=tasks.find(t=>t.id===e.taskId);
    assert.equal(card.assigneeId,expected==='changes_requested'?'steve':'sam');
    assert.equal(card.status,'review');
    const rr=(await runtime()).runs.filter(r=>[result.revisionRunId,result.poRunId,result.pmRunId].includes(r.id));
    assert.equal(rr.length,2+numSam);
    assert.deepEqual(rr.map(r=>r.agentId).sort(),numSam?['kitty','sam','steve']:['kitty','steve']);
    for(const run of rr) {
      assert.equal(run.sessionRef,null); assert.equal(run.status,'succeeded');
      assert(!tasks.some(t=>t.id===run.taskId),'Revision stage is internal, not a public backlog card');
      const prefix='/api/work-items/'+run.workItemId;
      await post(prefix+'/retry',{expectedFence:run.fence},409);
      await post(prefix+'/handoff',{expectedFence:run.fence,assigneeId:'victor',reason:'Not allowed'},409);
      await post('/api/tasks/'+run.taskId+'/status',{status:'done'},409);
    }
    const finalCount=counts();
    const replay=await post(revision(e.id),input);
    assert.equal(replay.status,expected); assert.equal(replay.revisionRunId,result.revisionRunId);
    await post(revision(e.id),{clientId:randomUUID(),expectedRound:round-1},409);
    if(expected!=='changes_requested') await post(revision(e.id),{clientId:randomUUID(),expectedRound:round},409);
    assert.deepEqual(counts(),finalCount,'Duplicate/invalid round does not invoke providers.');
    await post(product(e.id),{});
    assert.deepEqual(counts(),finalCount);
    console.log(`PASS round ${round} ${e.marker}: ${expected}; Steve→Kitty${numSam?'→Sam':''}, immutable initial proof, hidden run cards, exact count and replay guards.`);
    return {id:e.id, round, status:expected, revisionRunId:result.revisionRunId, poRunId:result.poRunId, pmRunId:result.pmRunId, ids:result.createdTaskIds??[], initial:e.initial};
  };
  const completed=[];
  completed.push(await runRound(legacy,1,'planned',1));
  const repeats=await newRejection('[qa-revision-repeat]');
  await runRound(repeats,1,'changes_requested',0);
  completed.push(await runRound(repeats,2,'planned',1));
  completed.push(await runRound(await newRejection('[qa-revision-invalid-pm]'),1,'blocked',1));
  completed.push(await runRound(legacyQuota.e,2,'planned',1));
  await verifyBlockedArchive(legacyQuota.e,legacyQuota.blocked);
  const budget=await newRejection('[qa-revision-budget]');
  const blockedBudget=await blockRound(budget,1,'budget');
  completed.push(await runRound(budget,2,'planned',1));
  await verifyBlockedArchive(budget,blockedBudget);
  const later=await newRejection('[qa-revision-recover-later]');
  await runRound(later,1,'changes_requested',0);
  const laterBlock=await blockRound(later,2,'budget');
  completed.push(await runRound(later,3,'planned',1));
  await verifyBlockedArchive(later,laterBlock);
  console.log('PASS recoveries after explicit new authorization use latest rejected PO feedback, preserve failed rounds, and create backlog only after fresh Kitty approval.');
  const steve=lines(claudeLog).filter(x=>!x.sam), sam=lines(claudeLog).filter(x=>x.sam);
  const kitty=lines(codexLog).filter(x=>x.kitty), anna=lines(codexLog).filter(x=>!x.kitty);
  assert(steve.every(x=>x.safeFlags&&x.ownsMarker&&!x.teamOther&&!x.otherMarker));
  assert(kitty.every(x=>x.safe&&x.kittyOwn&&!x.kittyOther));
  assert(sam.every(x=>x.safeFlags&&x.samOwn&&!x.samOther));
  assert([...steve,...sam].every(x=>x.budgetArgument==='1.00'),'Both permanent Claude slots default to $1.00 per call.');
  assert.equal(new Set(steve.map(x=>x.session)).size,1); assert.equal(new Set(sam.map(x=>x.session)).size,1);
  assert.equal(new Set(kitty.map(x=>x.thread)).size,1); assert.equal(new Set(anna.map(x=>x.thread)).size,1);
  assert.notEqual(steve[0].session,sam[0].session); assert.notEqual(kitty[0].thread,anna[0].thread);
  assert(steve.slice(1).every(x=>x.resume)); assert(kitty.slice(1).every(x=>x.resume)); assert(sam.slice(1).every(x=>x.resume));
  assert.equal(steve.filter(x=>x.revisionStage).length,11);
  assert(steve.filter(x=>x.revisionStage).every(x=>x.revisionFeedback||x.revisionNextFeedback));
  assert(steve.some(x=>x.revisionStage&&x.revisionNextFeedback));
  assert(kitty.filter(x=>x.revisionStage).every(x=>x.revisionPlan));
  assert(sam.every(x=>x.revisionReviewStage&&x.poApproved&&x.revisionPlan));
  saved.completed=completed; save(saved);
  console.log('PASS fixed role sessions and private context, exact previous feedback and revised plan reach only the intended colleagues.');
} else if(phase==='pm-legacy-seed') {
  const saved=load(), w=await runPmFixture('[qa-pm-legacy]','blocked');
  assert.equal(w.review.pmOutput.length,4000);
  assert(w.review.pmOutput.endsWith('\u2026 [\u0441\u043e\u043a\u0440\u0430\u0449\u0435\u043d\u043e]'));
  const db=new DatabaseSync(dbPath,{readOnly:true});
  try {
    w.pmRun=pmRun(db,w.review.pmRunId);
    assert.equal(w.pmRun.status,'succeeded'); assert.equal(w.pmRun.output,w.review.pmOutput);
    w.snapshot=snapBlocked(db,w.e,w.review);
    w.poAndSteve=[pmRun(db,w.review.poRunId),pmRun(db,w.review.revisionRunId)];
  } finally {db.close();}
  const cwd=path.join(run,'sam-cwd');
  w.transcript=path.join(run,'sam-config','projects',cwd.replace(/[^A-Za-z0-9]/g,'-'),`${w.pmRun.session_ref}.jsonl`);
  inside(w.transcript); assert(fs.existsSync(w.transcript));
  w.complete=lines(w.transcript)[0].message.content[0].text;
  sixTasks(w.complete);
  w.counts=counts(); saved.pmLegacy=w; save(saved);
  console.log('PASS reproduced old successfully-completed-but-clipped Sam result; six complete tasks remain in synthetic transcript.');
} else if(phase==='pm-recover') {
  const saved=load(), w=saved.pmLegacy;
  assert.deepEqual(counts(),w.counts,'Migration must not invoke providers');
  const blocked=await get(product(w.e.id));
  assert.equal(blocked.status,'blocked'); assert.equal(blocked.pmRecoveryAvailable,true);
  assert.equal(blocked.pmOutput,w.pmRun.output); assert.deepEqual(await cardIds(),w.prior);
  const db=new DatabaseSync(dbPath,{readOnly:true});
  try { dbCheck(db); assert.deepEqual(snapBlocked(db,w.e,w.review),w.snapshot); assert.deepEqual(pmRun(db,w.review.pmRunId),w.pmRun); }
  finally {db.close();}
  const route=recoverPm(w.e.id), input={expectedRound:1};
  for(const invalid of [{},{expectedRound:0},{expectedRound:-1},{expectedRound:1.5},{expectedRound:1,override:true}]) await post(route,invalid,400);
  await post(route,{expectedRound:2},409);
  await post(route,input,403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
  inside(w.transcript);
  const original=fs.readFileSync(w.transcript,'utf8'), parsed=JSON.parse(original.trim());
  const variants=[
    ['wrong session',r=>{r.sessionId=randomUUID();return r;}],
    ['wrong cwd',r=>{r.cwd=run;return r;}],
    ['outside time window',r=>{r.timestamp='2000-01-01T00:00:00.000Z';return r;}],
    ['wrong model',r=>{r.message.model='wrong';return r;}],
    ['partial stop',r=>{r.message.stop_reason='max_tokens';return r;}],
    ['tampered output prefix',r=>{r.message.content[0].text=r.message.content[0].text.replace('Structured task 1','Tampered task 1');return r;}],
    ['tool content',r=>{r.message.content.push({type:'tool_use',id:'unauthorized'});return r;}],
  ];
  try {
    fs.renameSync(w.transcript,w.transcript+'.missing');
    try { await post(route,input,409); } finally { fs.renameSync(w.transcript+'.missing',w.transcript); }
    for(const [label,mutate] of variants){
      fs.writeFileSync(w.transcript,JSON.stringify(mutate(structuredClone(parsed)))+'\n');
      await post(route,input,409);
      assert.equal((await get(product(w.e.id))).status,'blocked',label);
      assert.deepEqual(await cardIds(),w.prior,label); assert.deepEqual(counts(),w.counts,label);
    }
    const second=structuredClone(parsed); second.uuid=randomUUID(); second.message.id='msg_QA456';
    fs.writeFileSync(w.transcript,original+JSON.stringify(second)+'\n');
    await post(route,input,409);
  } finally { fs.writeFileSync(w.transcript,original); }
  const still=new DatabaseSync(dbPath,{readOnly:true});
  try { assert.deepEqual(snapBlocked(still,w.e,w.review),w.snapshot); assert.equal(pmRecord(still,w.pmRun.id),undefined); } finally {still.close();}
  const simultaneous=await Promise.all([post(route,input,[200,409]),post(route,input,[200,409])]);
  const first=simultaneous.find(x=>x.status==='planned'); assert(first);
  const replay=await post(route,input);
  assert.equal(first.status,'planned'); assert.equal(first.pmRecoveryAvailable,false);
  assert.equal(first.pmRunId,w.pmRun.id); assert.equal(first.pmOutput,w.complete);
  assert.deepEqual(replay,first);
  for(const duplicate of simultaneous.filter(x=>x.status==='planned')) assert.deepEqual(duplicate,first);
  await post(route,{expectedRound:2},409);
  assert.deepEqual(counts(),w.counts,'Recovery must not invoke any provider');
  const cards=(await office()).tasks.filter(t=>!w.prior.includes(t.id));
  assert.equal(cards.length,6); await verifySixCards(first,cards);
  const after=new DatabaseSync(dbPath,{readOnly:true});
  try {
    dbCheck(after); assert.deepEqual(pmRun(after,w.pmRun.id),w.pmRun);
    assert.deepEqual([pmRun(after,w.review.poRunId),pmRun(after,w.review.revisionRunId)],w.poAndSteve);
    assert.equal(pmRecord(after,w.pmRun.id).source,'native-recovered');
    assert.equal(pmRecord(after,w.pmRun.id).output,w.complete);
  } finally {after.close();}
  saved.pmRecovered={id:w.e.id,review:first}; save(saved);
  console.log('PASS V13->V15 legacy recovery: exact native transcript, all 6 full cards, rejected missing/tampered/ambiguous evidence, concurrent replay/stale guard, zero CLI invocations.');
  const long=await runPmFixture('[qa-pm-long]','planned');
  await verifySixCards(long.review,long.cards);
  const good=new DatabaseSync(dbPath,{readOnly:true});
  try {
    const record=pmRecord(good,long.review.pmRunId);
    assert.equal(record.source,'terminal'); assert.equal(record.output,long.review.pmOutput);
    const r=pmRun(good,long.review.pmRunId); assert.equal(r.status,'succeeded');
    assert(r.output.length<=4000 && r.output!==record.output);
  } finally {good.close();}
  saved.pmLong={id:long.e.id,review:long.review}; save(saved);
  console.log('PASS long fenced Sam JSON persisted separately; all six complete task titles/descriptions/assignees/priorities present; checkpoint remains bounded.');
  for(const fixture of ['malformed','prose','duplicate','invalid-task','oversize']){
    const bad=await runPmFixture(`[qa-pm-${fixture}]`,'blocked');
    assert.equal(bad.review.pmRecoveryAvailable,false);
    const n=counts(); await post(recoverPm(bad.e.id),input,409); assert.deepEqual(counts(),n);
    console.log(`PASS ${fixture} PM answer creates no cards and cannot use recovery.`);
  }
} else if(phase==='overrides') {
  const initial=counts(), providers=(await runtime()).providers;
  assert.equal(providers.find(p=>p.id==='claude-code-sonnet-v1').maxBudgetUsd,1.25);
  assert.equal(providers.find(p=>p.id===samRuntime).maxBudgetUsd,2.5);
  await note('kitty',kittyNote); await note('sam',samNote);
  await note('steve','STEVE-QA-PRIVATE-CONTEXT-91725'); await note('anna','ANNA-QA-PRIVATE');
  assert.equal((await chat('steve','[qa-claude-success] Synthetic independent budget override')).status,'succeeded');
  assert.equal((await chat('sam','Synthetic independent budget override')).status,'succeeded');
  const last=lines(claudeLog).slice(-2);
  assert.equal(last[0].budgetArgument,'1.25');assert.equal(last[0].sam,false);assert(last[0].safeFlags);
  assert.equal(last[1].budgetArgument,'2.50');assert.equal(last[1].sam,true);assert(last[1].safeFlags);
  assert.deepEqual(counts(),[initial[0]+2,initial[1]]);
  console.log('PASS independent configured Steve/Sam budgets reach actual fake CLI flags; identities unchanged.');
} else if(phase==='invalid-budget') {
  const initial=counts(), providers=(await runtime()).providers;
  assert.equal(providers.find(p=>p.id==='claude-code-sonnet-v1').available,false);
  assert.equal(providers.find(p=>p.id===samRuntime).available,true);
  assert.equal((await capability()).available,false);
  assert.deepEqual(counts(),initial);
  console.log('PASS invalid configured Steve budget disables only Steve slot, without provider dispatch.');
} else if(phase==='crash') {
  const e=await newRejection('[qa-revision-crash]');
  const input={clientId:randomUUID(),expectedRound:0};
  const beforeTasks=await cardIds();
  const ongoing=post(revision(e.id),input).then(value=>({value}),error=>({error}));
  const deadline=Date.now()+30000;
  while (!lines(claudeLog).some(x=>x.sam&&x.pmStage&&x.revisionFixture===e.marker)) {
    assert(Date.now()<deadline,'Synthetic Sam did not start'); await sleep(50);
  }
  const current=await get(product(e.id)); assert.equal(current.status,'running_pm');
  assert(current.revisionRunId&&current.poRunId&&current.pmRunId);
  fs.writeFileSync(path.join(run,'product-crash-witness.json'),JSON.stringify({e,input,revisionRunId:current.revisionRunId,poRunId:current.poRunId,pmRunId:current.pmRunId,beforeTasks,counts:counts()}));
  const outcome=await ongoing;
  assert(outcome.error,'Crash must disconnect in-flight revision request');
  fs.writeFileSync(path.join(run,'revision-crash-disconnected'),'verified');
  console.log('PASS in-flight Sam observed, then isolated API disconnected.');
} else if(phase==='restart') {
  const saved=load(), crash=JSON.parse(fs.readFileSync(path.join(run,'product-crash-witness.json'),'utf8'));
  assert.deepEqual(counts(),crash.counts);
  for(const e of saved.completed) {
    const result=await get(product(e.id)); assert.equal(result.status,e.status); assert.deepEqual(result.createdTaskIds??[],e.ids);
    assert.equal(result.revisionRunId,e.revisionRunId); assert.equal(result.poRunId,e.poRunId); assert.equal(result.pmRunId,e.pmRunId);
    const db=new DatabaseSync(dbPath,{readOnly:true}); try { assert.deepEqual(snapInitial(db,e.id),e.initial); } finally { db.close(); }
  }
  for(const e of [saved.pmRecovered,saved.pmLong]) {
    const review=await get(product(e.id));
    assert.deepEqual(review,e.review);
    await verifySixCards(review,(await office()).tasks.filter(t=>review.createdTaskIds.includes(t.id)));
  }
  const blocked=await get(product(crash.e.id)); assert.equal(blocked.status,'blocked');
  assert.equal(blocked.retryAvailable,false,'Interrupted PM cannot use first-stage recovery.');
  assert.equal(blocked.revisionRunId,crash.revisionRunId); assert.equal(blocked.poRunId,crash.poRunId); assert.equal(blocked.pmRunId,crash.pmRunId); assert.deepEqual(blocked.createdTaskIds??[],[]);
  await assertHistory(crash.e,blocked,1);
  const rr=(await runtime()).runs;
  assert.equal(rr.find(r=>r.id===crash.revisionRunId).status,'succeeded');
  assert.equal(rr.find(r=>r.id===crash.poRunId).status,'succeeded');
  assert.equal(rr.find(r=>r.id===crash.pmRunId).status,'interrupted');
  await post(revision(crash.e.id),crash.input);
  await post(revision(crash.e.id),{clientId:randomUUID(),expectedRound:1},409);
  await post(product(crash.e.id),{});
  assert.deepEqual(counts(),crash.counts);
  assert.deepEqual(await cardIds(),crash.beforeTasks,'Crash did not create partial PM cards');
  const db=new DatabaseSync(dbPath,{readOnly:true});
  try { dbCheck(db); } finally { db.close(); }
  console.log('PASS revision evidence and approved backlog durable; interrupted Sam is blocked without replay or new cards; integrity/FK clean.');
} else assert.fail('Unknown test phase '+phase);
}
