// Isolated V8.31: four fixed roles, product review, bounded decomposition, no actual providers.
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
const statePath = path.join(run, 'product-state.json'), dbPath = path.join(run, 'office.db');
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
  assert.equal(response.status,expected,route+': '+raw.slice(0,350)); return value;
}
const get=(r,s=200)=>request(r,undefined,s), post=(r,b,s=200,h)=>request(r,b,s,h);
const product=id=>'/api/team-work/'+id+'/product-review';
const office=()=>get('/api/office'), runtime=()=>get('/api/runtime');
const capability=()=>get('/api/team-work/product-capabilities');
const bind=(route,agent,s=200)=>post('/api/runtime/'+route+'/bind',{agentId:agent},s);
const availability=(r,id)=>r.providers.find(p=>p.id===id)?.available;
async function note(agent,text) { const c=await get('/api/agents/'+agent+'/context'); await post('/api/agents/'+agent+'/context',{expectedRevision:c.revision,kind:'note',text}); }
async function chat(agent,text) { return post('/api/chat/'+agent,{clientTurnId:randomUUID(),text}); }
const health=await get('/api/health'); assert.equal(health.build,'V8.31'); assert.equal(health.pid,Number(pid));
assert.equal(availability(await runtime(),'codex-cli-victor-v1'),false,'Victor remains explicitly unavailable in the four-role fixture');

if (phase==='missing-auth') {
  const r=await runtime();
  assert.equal(availability(r,'claude-code-sonnet-v1'),true); assert.equal(availability(r,'codex-cli-v1'),true);
  assert.equal(availability(r,kittyRuntime),false); assert.equal(availability(r,samRuntime),false);
  assert.equal((await capability()).available,false);
  await bind('kitty-codex','kitty',409); await bind('sam-claude','sam',409);
  await post('/api/chat/kitty',{clientTurnId:randomUUID(),text:'Synthetic'},409);
  assert.deepEqual(counts(),[0,0]);
  const demo=await post('/api/runtime/demo-scenario',{});
  // Keep a pre-binding scripted item: it must never turn into a paid Kitty run after binding.
  fs.writeFileSync(path.join(run,'demo-item.json'),JSON.stringify({id:demo.id}));
  console.log('PASS separate missing auth does not disable existing Steve/Anna or call native models.');
} else if (phase==='configured') {
  const r=await runtime(); assert.equal(availability(r,kittyRuntime),true); assert.equal(availability(r,samRuntime),true);
  assert.equal((await capability()).available,false);
  await bind('kitty-codex','anna',400); await bind('sam-claude','steve',400);
  await bind('claude','steve'); await bind('codex','anna'); await bind('kitty-codex','kitty'); await bind('sam-claude','sam');
  await bind('kitty-codex','kitty',409); await bind('sam-claude','sam',409);
  assert.equal((await capability()).available,true); assert.deepEqual(counts(),[0,0]);
  await post('/api/runtime/demo-scenario',{},409);
  const demo=JSON.parse(fs.readFileSync(path.join(run,'demo-item.json'),'utf8'));
  await post('/api/runtime/kitty-codex/step',{workItemId:demo.id},409);
  assert.deepEqual(counts(),[0,0],'Scripted route cannot turn into a paid invocation after fixed role activation');
  await note('kitty',kittyNote); await note('sam',samNote);
  await note('steve','STEVE-QA-PRIVATE-CONTEXT-91725'); await note('anna','ANNA-QA-PRIVATE');
  const kittyChat=await chat('kitty','[qa-kitty-chat] hello'), samChat=await chat('sam','[qa-sam-chat] hello');
  assert.equal(kittyChat.status,'succeeded'); assert.match(kittyChat.reply,/KITTY-QA-ANSWER/);
  assert.equal(samChat.status,'succeeded'); assert.match(samChat.reply,/SAM-QA-ANSWER/);
  assert.deepEqual(roles(),[1,1]);
  const scenarios=[
    ['[qa-product-approve]','planned',2,true],
    ['[qa-product-revise]','changes_requested',1,false],
    ['[qa-product-invalid-po]','blocked',1,false],
    ['[qa-product-invalid-pm]','blocked',2,false],
    ['[qa-product-approve] [qa-pm-long]','planned',2,true]
  ];
  const state=[];
  for (const [marker,expected,steps,creates] of scenarios) {
    const before=counts();
    const work=await post('/api/team-work',{clientId:randomUUID(),title:`[qa-team-success] ${marker} Test technical plan`,description:`[qa-team-success] ${marker} TEAM-QA-USER-BRIEF: disposable synthetic test`});
    assert.equal(work.status,'completed'); assert.equal(work.productReview.status,'awaiting_po');
    assert.deepEqual(counts(),[before[0]+2,before[1]+1]);
    const beforeTasks=(await office()).tasks.map(t=>t.id), beforeProduct=roles();
    await post(product(work.id),{override:'do not allow user dispatch'},400);
    await post(product(work.id),{},403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    assert.equal((await get(product(work.id))).status,'awaiting_po');
    assert.deepEqual(roles(),beforeProduct);
    const accepted=await post(product(work.id),{});
    assert.equal(accepted.status,expected,JSON.stringify(accepted));
    assert.deepEqual(roles(),[beforeProduct[0]+1,beforeProduct[1]+steps-1]);
    const next=await office(), ids=accepted.createdTaskIds??[];
    const long=marker.includes('[qa-pm-long]');
    assert.equal(ids.length,creates?(long?6:2):0);
    const newCards=next.tasks.filter(t=>!beforeTasks.includes(t.id));
    assert.deepEqual(newCards.map(t=>t.id).sort(),[...ids].sort(),'Only genuine PM-generated backlog tasks may become visible');
    if(creates) {
      if(long) {
        assert(accepted.pmOutput.length>4000&&accepted.pmOutput.length<7000);
        const tasks=JSON.parse(accepted.pmOutput.slice(8,-4)).tasks;
        assert.equal(tasks.length,6);
        for(const task of tasks){
          const card=newCards.find(t=>t.title===task.title); assert(card);
          for(const key of ['description','assigneeId','priority']) assert.equal(card[key],task[key]);
          assert.equal(card.status,'backlog');
        }
        const sql=new DatabaseSync(dbPath,{readOnly:true});
        try {
          const output=sql.prepare('SELECT output,source FROM agent_run_product_outputs WHERE run_id=?').get(accepted.pmRunId);
          assert.equal(output.output,accepted.pmOutput); assert.equal(output.source,'terminal');
          assert(sql.prepare('SELECT output FROM agent_runs WHERE id=?').get(accepted.pmRunId).output.length<=4000);
        } finally {sql.close();}
      } else assert.deepEqual(newCards.map(t=>[t.title,t.assigneeId,t.status]).sort(),[['Synthetic backlog task A','victor','backlog'],['Synthetic backlog task B','luis','backlog']]);
      assert.equal(next.tasks.find(t=>t.id===work.taskId).assigneeId,'sam');
    }
    if(marker==='[qa-product-revise]') assert.equal(next.tasks.find(t=>t.id===work.taskId).assigneeId,'steve');
    assert.equal(next.tasks.find(t=>t.id===work.taskId).status,'review');
    const runRows=(await runtime()).runs.filter(r=>[accepted.poRunId,accepted.pmRunId].includes(r.id));
    assert.equal(runRows.length,steps); assert.equal(runRows.find(r=>r.agentId==='kitty').runtimeId,kittyRuntime);
    if (steps===2) assert.equal(runRows.find(r=>r.agentId==='sam').runtimeId,samRuntime);
    for (const row of runRows) {
      assert.equal(row.sessionRef,null);
      assert(!next.tasks.some(t=>t.id===row.taskId),'Internal product stage is hidden');
      const prefix='/api/work-items/'+row.workItemId;
      await post(prefix+'/retry',{expectedFence:row.fence},409);
      await post(prefix+'/handoff',{expectedFence:row.fence,assigneeId:'victor',reason:'Not allowed'},409);
      await post('/api/tasks/'+row.taskId+'/status',{status:'done'},409);
    }
    const finalCount=counts(); const replay=await post(product(work.id),{}); assert.equal(replay.status,expected); assert.deepEqual(replay.createdTaskIds??[],ids);
    assert.deepEqual(counts(),finalCount,'No duplicate provider invocation');
    state.push({id:work.id,status:expected,createdTaskIds:ids,poRunId:accepted.poRunId,pmRunId:accepted.pmRunId});
    console.log(`PASS ${marker}: ${expected}, ${steps} role calls, ${ids.length} actual backlog cards, guards and replay.`);
  }
  const k=lines(codexLog).filter(l=>l.kitty), a=lines(codexLog).filter(l=>!l.kitty), s=lines(claudeLog).filter(l=>l.sam), st=lines(claudeLog).filter(l=>!l.sam);
  assert(k.every(l=>l.safe&&l.kittyOwn&&!l.kittyOther)); assert(s.every(l=>l.safeFlags&&l.samOwn&&!l.samOther));
  assert.equal(new Set(k.map(l=>l.thread)).size,1); assert.equal(new Set(s.map(l=>l.session)).size,1);
  assert(!a.some(l=>l.thread===k[0].thread)); assert(!st.some(l=>l.session===s[0].session));
  assert(k.slice(1).every(l=>l.resume)); assert(s.slice(1).every(l=>l.resume));
  const usage=await get('/api/usage?period=month');
  const ku=usage.rows.find(x=>x.agentId==='kitty'), su=usage.rows.find(x=>x.agentId==='sam');
  assert.equal(ku.runtimeId,kittyRuntime); assert.equal(su.runtimeId,samRuntime);
  assert.equal(ku.totalTokens,k.length*16); assert.equal(su.totalTokens,s.length*17);
  fs.writeFileSync(statePath,JSON.stringify({state,counts:counts(),kittyChat:kittyChat.id,samChat:samChat.id}));
  console.log('PASS four distinct fixed role sessions, private context isolation, direct chat and token attribution.');
} else if(phase==='crash') {
  const marker='[qa-product-crash]';
  const work=await post('/api/team-work',{clientId:randomUUID(),title:`[qa-team-success] ${marker} Crash fixture`,description:`[qa-team-success] ${marker} TEAM-QA-USER-BRIEF: disposable crash fixture`});
  assert.equal(work.productReview.status,'awaiting_po');
  const beforeTasks=(await office()).tasks.map(t=>t.id).sort();
  const ongoing=post(product(work.id),{}).then(value=>({value}),error=>({error}));
  const deadline=Date.now()+30000;
  while (!lines(claudeLog).some(l=>l.sam&&l.pmStage&&l.productFixture===marker)) {
    assert(Date.now()<deadline,'Synthetic Sam did not start'); await new Promise(resolve=>setTimeout(resolve,50));
  }
  const current=await get(product(work.id)); assert.equal(current.status,'running_pm');
  assert(current.poRunId&&current.pmRunId);
  fs.writeFileSync(path.join(run,'product-crash-witness.json'),JSON.stringify({id:work.id,poRunId:current.poRunId,pmRunId:current.pmRunId,beforeTasks,counts:counts()}));
  const outcome=await ongoing;
  assert(outcome.error,'Crash must disconnect in-flight product request');
  console.log('PASS observed actual fixture Sam in-flight after accepted PO, then isolated disconnect.');
} else if(phase==='restart') {
  const saved=JSON.parse(fs.readFileSync(statePath,'utf8'));
  const crash=JSON.parse(fs.readFileSync(path.join(run,'product-crash-witness.json'),'utf8'));
  assert.equal((await capability()).available,true); assert.deepEqual(counts(),crash.counts);
  for(const entry of saved.state) {
    const result=await get(product(entry.id)); assert.equal(result.status,entry.status); assert.deepEqual(result.createdTaskIds??[],entry.createdTaskIds);
    assert.equal(result.poRunId,entry.poRunId); assert.equal(result.pmRunId,entry.pmRunId);
    await post(product(entry.id),{});
  }
  assert.deepEqual(counts(),crash.counts);
  const blocked=await get(product(crash.id)); assert.equal(blocked.status,'blocked');
  assert.equal(blocked.poRunId,crash.poRunId); assert.equal(blocked.pmRunId,crash.pmRunId); assert.deepEqual(blocked.createdTaskIds??[],[]);
  const crashRuns=(await runtime()).runs;
  assert.equal(crashRuns.find(r=>r.id===crash.poRunId).status,'succeeded'); assert.equal(crashRuns.find(r=>r.id===crash.pmRunId).status,'interrupted');
  await post(product(crash.id),{}); assert.deepEqual(counts(),crash.counts);
  const snapshots=await office(); assert(snapshots.ownerChatTurns.some(x=>x.id===saved.kittyChat)); assert(snapshots.ownerChatTurns.some(x=>x.id===saved.samChat));
  assert.deepEqual(snapshots.tasks.map(t=>t.id).sort(),crash.beforeTasks,'Crash cannot create PM backlog tasks');
  const db=new DatabaseSync(dbPath,{readOnly:true});
  try { assert.equal(db.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value,'35'); assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok'); assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(),[]); } finally { db.close(); }
  console.log('PASS durable product results and backlog survive restart; interrupted PM blocked, no partial cards or replay; SQLite integrity/FK clean.');
} else assert.fail('Unknown test phase: '+phase);
