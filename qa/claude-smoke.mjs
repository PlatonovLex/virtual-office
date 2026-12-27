#!/usr/bin/env node
// V4 integration against real office HTTP API and a deliberately fake native Claude executable.
// A disposable runner supplies paths, explicit test port and one phase; no real vendor processes.
import assert from 'node:assert/strict';
import { readFile, writeFile } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';

const flags = new Map();
for (let i=2;i<process.argv.length;i+=2) {
  assert(['--base','--phase','--log','--witness','--scratch'].includes(process.argv[i])&&process.argv[i+1],`Invalid argument ${process.argv[i]}`);
  flags.set(process.argv[i],process.argv[i+1]);
}
for (const key of ['--base','--phase','--log','--witness','--scratch'])assert(flags.has(key),`Missing ${key}`);
const base = new URL(flags.get('--base'));
assert(base.protocol==='http:'&&base.hostname==='127.0.0.1'&&base.port&&base.port!=='5187','Disposable, explicit loopback port only');
const phase = flags.get('--phase');
assert(['disabled','enabled-crash','restart-disabled','restart-enabled'].includes(phase),`Unknown phase ${phase}`);
const runtimeId='claude-code-sonnet-v1';const demoId='demo-script-v1';
const api='/api/runtime';const claude=`${api}/claude`;const work='/api/work-items';
const ownMarker='STEVE-QA-PRIVATE-CONTEXT-91725';const otherMarker='KITTY-QA-PRIVATE-CONTEXT-91725';
let checks=0;const pass=label=>{checks++;console.log(`PASS ${label}`);};
const nonempty=(value,label)=>assert(typeof value==='string'&&value.trim(),`${label} is empty`);

async function raw(method,path,body,override={}) {
  const res=await fetch(new URL(path,base),{method,signal:AbortSignal.timeout(40_000),headers:{Origin:base.origin,'Sec-Fetch-Site':'same-origin',...(body===undefined?{}:{'Content-Type':'application/json'}),...override},...(body===undefined?{}:{body:JSON.stringify(body)})});
  const txt=await res.text();let data;try{data=JSON.parse(txt);}catch{data=txt;}
  return {status:res.status,data};
}
async function request(method,path,body,expected=200,headers={}) {
  const r=await raw(method,path,body,headers);assert.equal(r.status,expected,`${method} ${path}: ${JSON.stringify(r.data)}`);return r.data;
}
const office=()=>request('GET','/api/office');const queue=()=>request('GET',work);const runtime=()=>request('GET',api);
const ctx=id=>request('GET',`/api/agents/${id}/context`);
const runList=async item=>(await runtime()).runs.filter(r=>r.workItemId===item.id);
const itemById=async id=>{const item=(await queue()).find(w=>w.id===id);assert(item,`Missing queue item ${id}`);return item;};
const agent=async id=>{const a=(await office()).agents.find(x=>x.id===id);assert(a,`Missing ${id}`);return a;};
const bind=(agentId,expected=200,headers={})=>request('POST',`${claude}/bind`,{agentId},expected,headers);
const action=(item,name,body,expected=200)=>request('POST',`${work}/${item.id}/${name}`,body,expected);
const liveStep=(item,expected=200,headers={})=>request('POST',`${claude}/step`,{workItemId:item.id},expected,headers);
const demoStep=(item,expected=200)=>request('POST',`${api}/step`,{workItemId:item.id},expected);
const identity=o=>Object.fromEntries(o.agents.map(a=>[a.id,{runtimeId:a.runtimeId,provider:a.provider,contextId:a.contextId,instructions:a.instructions,skills:a.skills}]));
const eventsFor=(o,taskId)=>o.events.filter(e=>e.taskId===taskId);
const taskFor=(o,item)=>{const t=o.tasks.find(t=>t.id===item.taskId);assert(t);return t;};
const liveCheckpoints=(context,taskId)=>context.entries.filter(e=>e.taskId===taskId&&e.kind==='checkpoint'&&e.origin==='claude-code');
async function logRows(){if(!existsSync(flags.get('--log')))return [];return (await readFile(flags.get('--log'),'utf8')).trim().split(/\r?\n/).filter(Boolean).map(line=>JSON.parse(line));}
async function waitFor(label,fn,ms=10_000) {
  const until=Date.now()+ms;while(Date.now()<until){const value=await fn();if(value)return value;await sleep(60);}throw new Error(`Timed out: ${label}`);
}
async function createItem(assignee,title){
  const t=await request('POST','/api/tasks',{title,description:'QA disposable fixture only; no actual AI network request.',assigneeId:assignee,priority:'medium'},201);
  const item=await request('POST',work,{taskId:t.id});assert.equal(item.status,'pending');assert.equal(item.assigneeId,assignee);return item;
}
function verifyBinding(before,now){
  for(const id of Object.keys(before)){
    if(id!=='steve')assert.deepEqual(now[id],before[id],`Other employee runtime/context changed: ${id}`);
    else {assert.equal(now[id].runtimeId,runtimeId);assert(now[id].provider.includes('Claude'));assert.equal(now[id].contextId,before[id].contextId);assert.deepEqual(now[id].skills,before[id].skills);assert.equal(now[id].instructions,before[id].instructions);}
  }
}
function verifyLiveRun(run,item,status){
  assert(run);nonempty(run.id,'run.id');assert.equal(run.runtimeId,runtimeId);assert.equal(run.agentId,'steve');assert.equal(run.taskId,item.taskId);assert.equal(run.workItemId,item.id);assert.equal(run.status,status);assert.equal(run.sessionRef,null,'Real provider session reference must not be exposed to API');
  assert(Number.isInteger(run.attempt)&&run.attempt>0);assert(Number.isInteger(run.fence)&&run.fence>0);assert(Number.isFinite(Date.parse(run.createdAt)));
  if(status==='running')assert.equal(run.finishedAt,null);else assert(Number.isFinite(Date.parse(run.finishedAt)));
  return run;
}
async function verifyNoLeak(session,additional=[]){
  const publicData=[await runtime(),await office(),await ctx('steve'),await ctx('kitty'),await queue(),...additional];
  assert(!JSON.stringify(publicData).toLowerCase().includes(session.toLowerCase()),'Provider session UUID leaked via public API');
}
async function assertLiveSuccess(item,run,before){
  assert.equal((await itemById(item.id)).status,'completed');
  assert.equal(taskFor(await office(),item).status,'backlog','Runtime bypassed board status gates');
  nonempty(run.output,'run.output');
  assert.deepEqual((await runList(item)).find(r=>r.id===run.id),run,'Live result was not persisted exactly');
  const current=await ctx('steve');assert.equal(liveCheckpoints(current,item.taskId).length,1);assert.equal(liveCheckpoints(current,item.taskId)[0].text,run.output);
  assert.equal(current.revision,before.revision+1);for(const e of before.entries)assert.deepEqual(current.entries.find(x=>x.id===e.id),e,'Pre-existing context changed');
  assert(eventsFor(await office(),item.taskId).some(e=>e.origin==='claude-code'&&e.type==='runtime.succeeded'),'Missing attributed live run event');
}
function verifyObservation(row,expected,first,session){
  assert(row);assert.equal(row.fixture,expected);assert.equal(row.first,first);assert.equal(row.resume,!first);assert.equal(row.safeFlags,true,'CLI permissions, model, stdout protocol, budget or tools settings missing');
  assert.equal(row.ownsMarker,true,'Steve manual context marker missing from CLI prompt');assert.equal(row.otherMarker,false,'Other employee context leaked into CLI prompt');assert.equal(row.cwd.toLowerCase(),flags.get('--scratch').toLowerCase());
  if(session)assert.equal(row.session,session,'Session did not resume fixed Steve session');
  else assert(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(row.session),'Initial session ID is not a GUID');
}
async function verifyAvailability(expected) {
  const r=await runtime();assert.equal(r.enabled,false,'Automatic DEMO worker must start disabled');const provider=r.providers.find(p=>p.id===runtimeId);assert(provider,'Claude provider descriptor missing');assert.equal(provider.available,expected);assert.equal(provider.isSimulation,false);return r;
}

try{
  if(phase==='disabled'){
    await verifyAvailability(false);
    assert.equal((await agent('steve')).runtimeId,demoId);
    const item=await createItem('steve','[qa-claude-success] disposable initial task');const before=await office(),beforeQueue=await queue();
    await bind('steve',409);await liveStep(item,409);
    assert.deepEqual(await office(),before);assert.deepEqual(await queue(),beforeQueue);assert.equal((await runList(item)).length,0);assert.deepEqual(await logRows(),[]);
    pass('Disabled Claude provider refuses binding and execution without any mutation or process launch');
  }else if(phase==='enabled-crash'){
    await verifyAvailability(true);assert.deepEqual(await logRows(),[]);
    const before=await office(),beforeIdentity=identity(before);assert.equal(beforeIdentity.steve.runtimeId,demoId);
    await bind('kitty',400);
    await bind('steve',403,{Origin:'http://foreign.invalid','Sec-Fetch-Site':'cross-site'});
    await bind('steve',403,{Origin:'http://127.0.0.1:1'});
    await bind('steve',415,{'Content-Type':'text/plain'});
    assert.deepEqual(identity(await office()),beforeIdentity);
    const initialItem=(await queue()).find(x=>x.assigneeId==='steve'&&x.status==='pending');assert(initialItem,'Disabled phase pending item missing');
    const claimed=await action(initialItem,'claim',{expectedFence:initialItem.fence,leaseSeconds:30});
    await bind('steve',409);
    assert.deepEqual(identity(await office()),beforeIdentity);
    const completed=await action(claimed,'complete',{fence:claimed.fence,note:'Disposable manual claim test completed'});assert.equal(completed.status,'completed');
    for(const [id,text] of [['steve',ownMarker],['kitty',otherMarker]]){
      const c=await ctx(id);await request('POST',`/api/agents/${id}/context`,{kind:'note',text,expectedRevision:c.revision});
    }
    const steveBefore=await ctx('steve'),kittyBefore=await ctx('kitty');
    const bound=await bind('steve');assert.equal(bound.id,'steve');assert.equal(bound.runtimeId,runtimeId);
    verifyBinding(beforeIdentity,identity(await office()));assert.deepEqual(await ctx('steve'),steveBefore);assert.deepEqual(await ctx('kitty'),kittyBefore);
    await bind('steve',409);
    assert((await office()).events.some(e=>e.origin==='manual'&&JSON.stringify(e).includes('steve')),'Missing manual binding history');
    pass('Explicit one-way bind is Steve-only, same-origin, rejects active lease and repeats; employee context, skills and all other bindings preserved');

    const first=await createItem('steve','[qa-claude-success] explicit first live-style QA');
    const demo=await createItem('luis','QA DEMO employee continues independently');
    await demoStep(first,409);await liveStep(demo,409);
    await liveStep(first,403,{Origin:'http://foreign.invalid','Sec-Fetch-Site':'cross-site'});
    await liveStep(first,403,{Origin:'http://127.0.0.1:1'});
    await liveStep(first,415,{'Content-Type':'text/plain'});
    await request('POST',`${claude}/step`,{},400);
    await request('POST','/api/demo/step',{},409);
    await request('POST',`${api}/start`,{});
    await waitFor('DEMO worker processed Luis',async()=> (await runList(demo)).some(r=>r.status==='succeeded'));
    await request('POST',`${api}/stop`,{});await sleep(600);
    assert.equal((await itemById(first.id)).status,'pending');assert.equal((await runList(first)).length,0);assert.deepEqual(await logRows(),[]);
    pass('Automatic DEMO and targeted DEMO cannot impersonate Claude-bound Steve; Luis DEMO executes; wrong/foreign/missing live targets rejected');

    const firstCtx=await ctx('steve');const raced=await Promise.all([raw('POST',`${claude}/step`,{workItemId:first.id}),raw('POST',`${claude}/step`,{workItemId:first.id})]);
    assert.deepEqual(raced.map(r=>r.status).sort(),[200,409]);
    const firstRun=verifyLiveRun(raced.find(r=>r.status===200).data.run,first,'succeeded');
    await assertLiveSuccess(first,firstRun,firstCtx);let log=await logRows();assert.equal(log.length,1);verifyObservation(log[0],'[qa-claude-success]',true);
    const session=log[0].session;assert.equal(log[0].priorRealCheckpoint,false);await verifyNoLeak(session,[firstRun]);
    assert.deepEqual(await ctx('kitty'),kittyBefore);pass('One explicit Steve run executes native fake CLI once, with safe flags and private context only; checkpoint/result are Claude-attributed and session UUID is hidden');

    const second=await createItem('steve','[qa-claude-second] resume same Steve session');const secondCtx=await ctx('steve');
    const secondRun=verifyLiveRun((await liveStep(second)).run,second,'succeeded');await assertLiveSuccess(second,secondRun,secondCtx);
    log=await logRows();assert.equal(log.length,2);verifyObservation(log[1],'[qa-claude-second]',false,session);assert.equal(log[1].priorRealCheckpoint,true);
    const echo=await createItem('steve','[qa-claude-echo-session] malicious model output');const echoCtx=await ctx('steve');
    const echoRun=verifyLiveRun((await liveStep(echo)).run,echo,'succeeded');await assertLiveSuccess(echo,echoRun,echoCtx);
    assert(echoRun.output.includes('[session]'),'Returned session UUID was not masked');await verifyNoLeak(session,[echoRun]);
    log=await logRows();assert.equal(log.length,3);verifyObservation(log[2],'[qa-claude-echo-session]',false,session);
    pass('Subsequent explicit execution resumes identical persisted native session; prior real checkpoint included; echoed session identifier masked in all public surfaces');

    const failed=[];
    for(const [fixture,status] of [['[qa-claude-quota]','quota'],['[qa-claude-error]','failed']]){
      const item=await createItem('steve',`${fixture} deterministic failure`);const old=await ctx('steve');
      const r=verifyLiveRun((await liveStep(item)).run,item,status);nonempty(r.error,'run.error');assert.equal(r.output,null);
      assert(!r.error.includes('QA fake unexpected failure'),'Raw CLI stderr leaked');
      const blocked=await itemById(item.id);assert.equal(blocked.status,'blocked');assert.deepEqual(await ctx('steve'),old);assert.equal(taskFor(await office(),item).assigneeId,'steve');
      await liveStep(blocked,409);failed.push(blocked);await verifyNoLeak(session,[r]);
    }
    log=await logRows();assert.equal(log.length,5);verifyObservation(log[3],'[qa-claude-quota]',false,session);verifyObservation(log[4],'[qa-claude-error]',false,session);
    await request('POST',`${api}/start`,{});await sleep(600);await request('POST',`${api}/stop`,{});assert.equal((await logRows()).length,5);
    pass('Quota and process failure persist as blocked work without checkpoint, silent reassignment, retry, raw stderr or auto live replay');

    const oldSteve=await ctx('steve'),oldAnna=await ctx('anna');
    const handed=await action(failed[0],'handoff',{expectedFence:failed[0].fence,assigneeId:'anna',reason:'QA explicit handoff after Claude quota'});
    assert.equal(handed.assigneeId,'anna');assert.equal(handed.status,'pending');assert(handed.fence>failed[0].fence);assert.equal(taskFor(await office(),handed).assigneeId,'anna');
    const demoRun=(await demoStep(handed)).run;assert.equal(demoRun.agentId,'anna');assert.equal(demoRun.runtimeId,demoId);assert.equal(demoRun.status,'succeeded');assert.equal((await itemById(handed.id)).status,'completed');
    assert.deepEqual(await ctx('steve'),oldSteve);const aNow=await ctx('anna');assert(aNow.revision>oldAnna.revision);assert.equal(liveCheckpoints(aNow,handed.taskId).length,0);assert.equal((await logRows()).length,5);
    verifyBinding(beforeIdentity,identity(await office()));pass('Explicit task handoff after quota permits different employee runtime, without transferring Steve identity, private context, native session or provider');

    const slow=await createItem('steve','[qa-claude-slow] deliberately interrupted native fake');const beforeSlow=await ctx('steve');const known=(await runtime()).runs;
    const call=raw('POST',`${claude}/step`,{workItemId:slow.id}).then(result=>({result}),error=>({error}));
    const active=await waitFor('live run persisted and fake process entered',async()=>{const r=(await runList(slow)).find(r=>r.status==='running');let rows;try{rows=await logRows();}catch{return false;}return r&&rows.length===6?r:false;});
    verifyLiveRun(active,slow,'running');log=await logRows();verifyObservation(log[5],'[qa-claude-slow]',false,session);
    const running=await itemById(slow.id);assert.equal(running.status,'running');assert.equal(running.fence,active.fence);
    await action(running,'handoff',{expectedFence:running.fence,assigneeId:'anna',reason:'QA running transfer prohibited'},409);
    await action(running,'complete',{fence:running.fence,note:'manual override'},409);
    await action(running,'block',{fence:running.fence,note:'manual override'},409);
    const durable={known,slow,active,running,session,beforeSlow,identity:identity(await office()),messages:(await office()).messages.map(m=>m.id),fakePid:log[5].pid,logCount:log.length};
    await writeFile(flags.get('--witness'),JSON.stringify(durable,null,2)+'\n',{flag:'wx'});
    pass('Captured durable in-flight Claude run with protected runtime lease while HTTP request remains active for forced API crash');
    const interrupted=await call;assert(interrupted.error,'API returned before harness could force crash');
    console.log('Expected HTTP disconnect from isolated forced API stop.');
  }else{
    const w=JSON.parse(await readFile(flags.get('--witness'),'utf8'));
    const snapshot=await verifyAvailability(phase==='restart-enabled');
    assert.deepEqual(identity(await office()),w.identity,'Binding changed after restart/config change');
    for(const r of w.known)assert.deepEqual(snapshot.runs.find(x=>x.id===r.id),r,'Prior live or demo terminal run mutated');
    const old=verifyLiveRun(snapshot.runs.find(r=>r.id===w.active.id),w.slow,'interrupted');assert.equal(old.output,null);
    const blocked=await itemById(w.slow.id);assert.equal(blocked.status,'blocked');assert(blocked.fence>w.running.fence);assert.equal(blocked.assigneeId,'steve');
    assert.deepEqual(await ctx('steve'),w.beforeSlow);assert.deepEqual((await office()).messages.map(m=>m.id),w.messages);
    assert.equal((await logRows()).length,w.logCount,'Restart re-invoked native CLI automatically');await verifyNoLeak(w.session,[old]);
    await action(blocked,'complete',{fence:w.running.fence,note:'stale process'},409);
    pass('Crash recovery persisted old terminal records, stable binding, interrupted run blocked with advanced fence; no replay, result, message, checkpoint or session leak');
    if(phase==='restart-disabled'){
      await liveStep(blocked,409);await bind('steve',409);await request('POST',`${api}/start`,{});await sleep(700);await request('POST',`${api}/stop`,{});assert.equal((await logRows()).length,w.logCount);
      const pending=await createItem('steve','[qa-claude-second] provider disabled after crash');await liveStep(pending,409);await demoStep(pending,409);
      assert.equal((await itemById(pending.id)).status,'pending');assert.equal((await runList(pending)).length,0);assert.equal((await agent('steve')).runtimeId,runtimeId);
      pass('Unavailable configured provider cannot trigger fallback to DEMO after binding or on startup; pending Claude work is not run');
    }else{
      const pending=(await queue()).find(x=>x.assigneeId==='steve'&&x.status==='pending');assert(pending,'Missing pending test task from disabled restart');
      const prior=await ctx('steve');const r=verifyLiveRun((await liveStep(pending)).run,pending,'succeeded');await assertLiveSuccess(pending,r,prior);
      const log=await logRows();assert.equal(log.length,w.logCount+1);verifyObservation(log.at(-1),'[qa-claude-second]',false,w.session);await verifyNoLeak(w.session,[r]);
      assert.equal((await itemById(blocked.id)).status,'blocked','A new explicit task implicitly retried interrupted old task');
      pass('After enabling provider on restart, only a newly requested live step runs, resuming the previously persisted Steve session; abandoned old item remains blocked');
    }
  }
  console.log(`Result: ${checks} V4 Claude integration checks passed (${phase}).`);
}catch(error){console.error(`FAIL after ${checks} V4 Claude integration checks (${phase}): ${error.stack||error.message}`);process.exitCode=1;}
