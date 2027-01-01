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
const state = path.join(run, 'foxy-state.json');
const foxy = 'claude-code-foxy-sonnet-v1';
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

const prior=['claude-code-sonnet-v1','codex-cli-v1','claude-code-sam-sonnet-v1','codex-cli-kitty-v1','codex-cli-victor-v1'];
const employee=async id=>(await get('/api/office')).agents.find(a=>a.id===id);
if(phase==='legacy-role') {
  const db=new DatabaseSync(dbPath); try {
    db.prepare("UPDATE agents SET role='Reviewer',skills_json='[]',instructions='Legacy reviewer' WHERE id='foxy'").run();
  } finally {db.close();}
  console.log('PASS seeded legacy role in disposable DB only');
  process.exit(0);
}
const health=await get('/api/health'); assert.equal(health.build,'V8.31'); assert.equal(health.pid,Number(pid));
if (phase==='missing-auth') {
  const r=await runtime();
  assert(prior.every(id=>availability(r,id)===true)); assert.equal(availability(r,foxy),false);
  await bind('foxy-claude','foxy',409);
  await chat('foxy',chatBody('Synthetic unavailable attempt'),409);
  assert.equal(observations().length,0);
  await note('foxy','FOXY-QA-OWN-829');
  await note('sam','SAM-QA-PRIVATE-FOXY-TEST'); await note('steve','STEVE-QA-PRIVATE-FOXY-TEST');
  const old=await employee('foxy'); assert.equal(old.role,'Developer');
  fs.writeFileSync(state,JSON.stringify({contextId:old.contextId}));
  console.log('PASS no auth/no invocation; all five previous slots available');
} else if(phase==='overlap') {
  const r=await runtime();
  assert(prior.every(id=>availability(r,id)===true)); assert.equal(availability(r,foxy),false);
  console.log('PASS Foxy overlapping Sam config fails closed; earlier runtimes stay available');
} else if(phase==='configured') {
  const stored=JSON.parse(fs.readFileSync(state,'utf8'));
  const r=await runtime(); assert(prior.every(id=>availability(r,id)===true)); assert.equal(availability(r,foxy),true);
  await bind('foxy-claude','steve',400); await bind('foxy-claude','sam',400);
  await bind('foxy-claude','foxy',403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
  await chat('foxy',chatBody('Explicit binding required'),409);
  const previous=await employee('foxy'); assert.equal(previous.runtimeId,'demo-script-v1'); assert.equal(previous.role,'Developer'); assert.equal(previous.contextId,stored.contextId);
  assert((await get('/api/agents/foxy/context')).entries.some(e=>e.text==='FOXY-QA-OWN-829'));
  assert((await get('/api/office')).events.filter(e=>e.type==='agent.role.changed'&&e.toAgentId==='foxy').length===1);
  const activated=await bind('foxy-claude','foxy'); assert.equal(activated.runtimeId,foxy); assert.equal(activated.contextId,stored.contextId);
  await bind('foxy-claude','foxy',409);
  await bind('victor-codex','victor'); await note('victor','VICTOR-QA-PRIVATE-829');
  const firstRequest=chatBody('Synthetic peer developer hello');
  const answer=await chat('foxy',firstRequest); assert.equal(answer.status,'succeeded'); assert.match(answer.reply,/FOXY-QA-ANSWER/);
  const replay=await chat('foxy',firstRequest); assert.equal(replay.runId,answer.runId); assert.equal(observations().length,1);
  const task=await post('/api/tasks',{title:'Synthetic peer developer task',description:'Text analysis; no source edits',assigneeId:'foxy',priority:'medium'},201);
  const work=await post('/api/work-items',{taskId:task.id});
  await step('sam-claude',work.id,409); await step('victor-codex',work.id,409);
  await step('foxy-claude',work.id,403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
  const done=await step('foxy-claude',work.id);
  assert.equal(done.run.status,'succeeded'); assert.equal(done.run.runtimeId,foxy); assert.equal(done.run.agentId,'foxy'); assert.equal(done.run.sessionRef,null);
  await step('foxy-claude',work.id,409);
  const proposal=await post('/api/consultations',{sourceRunId:done.run.id,toAgentId:'victor',question:'Synthetic request for peer advice'});
  const accepted=await post('/api/consultations/'+proposal.id+'/approve',{});
  const reply=await step('victor-codex',accepted.replyWorkItemId); assert.equal(reply.run.status,'succeeded');
  const victorTask=await post('/api/tasks',{title:'Synthetic Victor peer task',description:'Request Foxy review advice',assigneeId:'victor',priority:'medium'},201);
  const victorWork=await post('/api/work-items',{taskId:victorTask.id});
  const victorDone=await step('victor-codex',victorWork.id); assert.equal(victorDone.run.status,'succeeded');
  const consult=await post('/api/consultations',{sourceRunId:victorDone.run.id,toAgentId:'foxy',question:'Synthetic reciprocal peer advice'});
  const request=await post('/api/consultations/'+consult.id+'/approve',{});
  const foxyReply=await step('foxy-claude',request.replyWorkItemId); assert.equal(foxyReply.run.status,'succeeded');
  const office=await get('/api/office');
  for(const id of [consult.id,proposal.id]) assert.equal(office.consultations.find(c=>c.id===id).status,'answered');
  assert(office.messages.some(m=>m.fromAgentId==='victor'&&m.toAgentId==='foxy'&&m.origin==='codex-cli'));
  assert(office.messages.some(m=>m.fromAgentId==='foxy'&&m.toAgentId==='victor'&&m.origin==='claude-code'));
  assert.equal(office.tasks.find(t=>t.id===task.id).status,'backlog');
  const rows=observations(); assert.equal(rows.length,3); assert(rows.every(x=>x.foxy&&x.safeFlags&&x.foxyOwn&&!x.foxyOther&&x.foxyPrompt));
  assert.equal(rows[0].resume,false); assert(rows.slice(1).every(x=>x.resume&&x.session===rows[0].session));
  const usage=(await get('/api/usage?period=month')).rows.find(x=>x.agentId==='foxy');
  assert.equal(usage.runtimeId,foxy); assert.equal(usage.runCount,3); assert.equal(usage.totalTokens,51);
  fs.writeFileSync(state,JSON.stringify({...stored,firstRequest,firstRun:answer.runId,session:rows[0].session,taskId:task.id}));
  console.log('PASS legacy role migration, fixed binding, context, chat replay, work, reciprocal textual consultations and usage');
} else if(phase==='restart') {
  const stored=JSON.parse(fs.readFileSync(state,'utf8'));
  const a=await employee('foxy'); assert.equal(a.contextId,stored.contextId); assert.equal(a.runtimeId,foxy); assert.equal(a.role,'Developer');
  await bind('foxy-claude','foxy',409);
  const replay=await chat('foxy',stored.firstRequest); assert.equal(replay.runId,stored.firstRun); assert.equal(observations().length,3);
  const response=await chat('foxy',chatBody('Synthetic after restart')); assert.equal(response.status,'succeeded');
  const obs=observations(); assert.equal(obs.length,4); assert.equal(obs[3].session,stored.session); assert(obs[3].resume);
  const usage=(await get('/api/usage?period=month')).rows.find(x=>x.agentId==='foxy');
  assert.equal(usage.runCount,4); assert.equal(usage.totalTokens,68);
  const db=new DatabaseSync(dbPath,{readOnly:true}); try {
    const sessions=db.prepare('SELECT agent_id,runtime_id,session_ref FROM agent_runtime_sessions WHERE runtime_id<>?').all('demo-script-v1');
    assert.equal(sessions.find(x=>x.agent_id==='foxy').session_ref,stored.session);
    assert.equal(new Set(sessions.map(x=>x.session_ref)).size,sessions.length);
    assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok'); assert.equal(db.prepare('PRAGMA foreign_key_check').all().length,0);
  } finally { db.close(); }
  assert.equal((await get('/api/office')).events.filter(e=>e.type==='agent.role.changed'&&e.toAgentId==='foxy').length,1);
  console.log('PASS persistent role/binding/private native session, usage and SQLite integrity');
} else throw new Error('Unknown phase '+phase);
