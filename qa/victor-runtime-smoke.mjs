// Isolated native-protocol smoke: no actual authentication, repository edit, or provider request.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { DatabaseSync } from 'node:sqlite';

const [baseArg, phase, runArg, log, pid] = process.argv.slice(2);
const base = new URL(baseArg);
assert.equal(base.protocol, 'http:'); assert.equal(base.hostname, '127.0.0.1'); assert(base.port && base.port !== '5187');
const root = fs.realpathSync(path.join(path.dirname(fileURLToPath(import.meta.url)), '.runs'));
const run = fs.realpathSync(runArg);
for (const p of [run, path.resolve(log)]) { const rel = path.relative(root, p); assert(rel && !path.isAbsolute(rel) && !rel.startsWith('..')); }
const dbPath = path.join(run, 'office.db');
const state = path.join(run, 'victor-state.json');
const victor = 'codex-cli-victor-v1';
const observations = () => fs.existsSync(log) ? fs.readFileSync(log,'utf8').trim().split('\n').filter(Boolean).map(JSON.parse) : [];
async function request(route, body, expected=200, headers={}) {
  const response = await fetch(new URL(route, base), { method:body===undefined?'GET':'POST', redirect:'error',
    signal:AbortSignal.timeout(100000), headers:{ Origin:base.origin, 'Sec-Fetch-Site':'same-origin', ...(body===undefined?{}:{'Content-Type':'application/json'}), ...headers },
    ...(body===undefined?{}:{body:JSON.stringify(body)}) });
  const raw=await response.text();
  assert.equal(response.status,expected,route+': '+raw.slice(0,300));
  return JSON.parse(raw);
}
const get = (r,s=200)=>request(r,undefined,s), post=(r,b,s=200,h)=>request(r,b,s,h);
const runtime=()=>get('/api/runtime');
const bind=(slot,agent,s=200,h)=>post('/api/runtime/'+slot+'/bind',{agentId:agent},s,h);
const step=(slot,workItemId,s=200,h)=>post('/api/runtime/'+slot+'/step',{workItemId},s,h);
const chat=(agent,body,s=200)=>post('/api/chat/'+agent,body,s);
const chatBody=text=>({clientTurnId:randomUUID(),text});
async function note(agent,text) {
  const c=await get('/api/agents/'+agent+'/context');
  await post('/api/agents/'+agent+'/context',{expectedRevision:c.revision,kind:'note',text});
}
const availability=(s,id)=>s.providers.find(p=>p.id===id)?.available;
const prior=['claude-code-sonnet-v1','codex-cli-v1','claude-code-sam-sonnet-v1','codex-cli-kitty-v1'];
const health=await get('/api/health'); assert.equal(health.build,'V8.28'); assert.equal(health.pid,Number(pid));
if (phase==='missing-auth') {
  const r=await runtime();
  assert(prior.every(id=>availability(r,id)===true)); assert.equal(availability(r,victor),false);
  await bind('victor-codex','victor',409);
  await chat('victor',chatBody('Synthetic unavailable attempt'),409);
  assert.equal(observations().length,0);
  const demo=await post('/api/runtime/demo-scenario',{});
  fs.writeFileSync(state,JSON.stringify({demo:demo.id}));
  console.log('PASS no Victor login/implicit invocation; earlier four slots available independently.');
} else if(phase==='configured') {
  const r=await runtime(); assert(prior.every(id=>availability(r,id)===true)); assert.equal(availability(r,victor),true);
  await bind('victor-codex','anna',400); await bind('victor-codex','kitty',400);
  await bind('victor-codex','victor',403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
  await chat('victor',chatBody('Explicit binding required'),409);
  let previous=(await get('/api/office')).agents.find(a=>a.id==='victor');
  assert.equal(previous.runtimeId,'demo-script-v1');
  const activated=await bind('victor-codex','victor'); assert.equal(activated.runtimeId,victor);
  assert.equal(activated.contextId,previous.contextId); await bind('victor-codex','victor',409);
  await bind('codex','victor',400); await bind('kitty-codex','victor',400);
  await bind('codex','anna'); await bind('kitty-codex','kitty'); await bind('claude','steve'); await bind('sam-claude','sam');
  await post('/api/runtime/demo-scenario',{},409);
  const firstPhase=JSON.parse(fs.readFileSync(state,'utf8'));
  await step('victor-codex',firstPhase.demo,409);
  await step('victor-codex',null,400);
  assert.equal(observations().length,0,'binding, read-only requests, invalid routes, script queue did not invoke CLI');
  await note('victor','VICTOR-QA-PRIVATE-829'); await note('anna','ANNA-QA-PRIVATE');
  await note('kitty','QA-KITTY-OWN-PRIVATE-829'); await note('sam','QA-SAM-OWN-PRIVATE-829'); await note('steve','STEVE-QA-PRIVATE');
  const anna=await chat('anna',chatBody('Synthetic architecture hello')); assert.equal(anna.status,'succeeded');
  const kitty=await chat('kitty',chatBody('Synthetic product hello')); assert.equal(kitty.status,'succeeded');
  const firstRequest=chatBody('Synthetic developer hello');
  const answer=await chat('victor',firstRequest); assert.equal(answer.status,'succeeded'); assert.match(answer.reply,/VICTOR-QA-ANSWER/);
  const replay=await chat('victor',firstRequest); assert.equal(replay.runId,answer.runId); assert.equal(observations().length,3);
  await chat('anna',firstRequest,409);
  const task=await post('/api/tasks',{title:'Synthetic developer planning only',description:'Text; never modify source',assigneeId:'victor',priority:'medium'},201);
  const work=await post('/api/work-items',{taskId:task.id});
  await step('codex',work.id,409); await step('kitty-codex',work.id,409);
  await step('victor-codex',work.id,403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
  const done=await step('victor-codex',work.id);
  assert.equal(done.run.status,'succeeded'); assert.equal(done.run.runtimeId,victor); assert.equal(done.run.agentId,'victor');
  assert.equal(done.run.sessionRef,null); assert.match(done.run.output,/VICTOR-QA-ANSWER/);
  assert.equal((await get('/api/office')).tasks.find(t=>t.id===task.id).status,'backlog');
  await step('victor-codex',work.id,409);
  const rows=observations(), v=rows.filter(x=>x.victor);
  assert.equal(rows.length,4); assert.equal(v.length,2);
  assert(v.every(x=>x.safe&&x.victorOwn&&!x.victorOther&&x.victorPrompt));
  assert.equal(v[0].resume,false); assert.equal(v[1].resume,true); assert.equal(v[0].thread,v[1].thread);
  assert(!rows.filter(x=>!x.victor).some(x=>x.thread===v[0].thread));
  const usage=(await get('/api/usage?period=month')).rows.find(x=>x.agentId==='victor');
  assert.equal(usage.runtimeId,victor); assert.equal(usage.runCount,2); assert.equal(usage.totalTokens,32);
  assert((await runtime()).runs.filter(x=>x.agentId==='victor').every(x=>x.sessionRef===null));
  fs.writeFileSync(state,JSON.stringify({firstRequest,firstRun:answer.runId,thread:v[0].thread,contextId:activated.contextId,taskId:task.id}));
  console.log('PASS fixed Victor binding, separate context/session, local-only routes, chat replay, explicit text task and actual token counts; no implicit code work.');
} else if(phase==='restart') {
  const stored=JSON.parse(fs.readFileSync(state,'utf8'));
  assert.equal((await get('/api/office')).agents.find(a=>a.id==='victor').contextId,stored.contextId);
  assert.equal((await get('/api/office')).agents.find(a=>a.id==='victor').runtimeId,victor);
  await bind('victor-codex','victor',409);
  const replay=await chat('victor',stored.firstRequest); assert.equal(replay.runId,stored.firstRun); assert.equal(observations().length,4);
  const response=await chat('victor',chatBody('Synthetic post-restart developer question')); assert.equal(response.status,'succeeded');
  const obs=observations(), v=obs.filter(x=>x.victor); assert.equal(obs.length,5); assert.equal(v.length,3);
  assert.equal(v[2].thread,stored.thread); assert.equal(v[2].resume,true);
  assert(v.every(x=>x.safe&&x.victorOwn&&!x.victorOther&&x.victorPrompt));
  const usage=(await get('/api/usage?period=month')).rows.find(x=>x.agentId==='victor');
  assert.equal(usage.runCount,3); assert.equal(usage.totalTokens,48);
  assert.equal((await get('/api/office')).tasks.find(t=>t.id===stored.taskId).status,'backlog');
  const db=new DatabaseSync(dbPath,{readOnly:true}); try {
    const sessions=db.prepare('SELECT agent_id,runtime_id,session_ref FROM agent_runtime_sessions WHERE runtime_id<>?').all('demo-script-v1');
    assert.equal(sessions.filter(x=>x.agent_id==='victor').length,1);
    assert.equal(sessions.find(x=>x.agent_id==='victor').session_ref,stored.thread);
    assert.equal(new Set(sessions.map(x=>x.session_ref)).size,sessions.length);
    assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok'); assert.equal(db.prepare('PRAGMA foreign_key_check').all().length,0);
  } finally { db.close(); }
  console.log('PASS restart preserves Victor binding, own native resume and usage; one new explicit call; SQLite integrity/FK.');
} else throw new Error('Unknown phase '+phase);
