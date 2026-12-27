#!/usr/bin/env node
// Iteration 3: real loopback HTTP checks, deterministic DEMO adapter only.
// Never run the mutating suite against the user office / default application port.
import assert from 'node:assert/strict';
import { readFile, writeFile } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import { setTimeout as sleep } from 'node:timers/promises';

const args = new Map();
for (let i=2;i<process.argv.length;i++) {
  const flag=process.argv[i];
  if (['--base','--capture','--verify-restart'].includes(flag)) {
    assert(process.argv[i+1]&&!process.argv[i+1].startsWith('--'),`Missing value for ${flag}`);
    args.set(flag,process.argv[++i]);
  } else if (flag==='--write') args.set(flag,true);
  else throw new Error(`Unknown option ${flag}`);
}
assert(Boolean(args.has('--write'))===Boolean(args.has('--capture')),'--write and --capture must be paired');
assert(!(args.has('--write')&&args.has('--verify-restart')),'Choose one phase');
assert(args.has('--base'),'Explicit disposable test --base is required');
const base = new URL(args.get('--base'));
assert.equal(base.protocol,'http:','Only loopback HTTP supported');
assert(['localhost','127.0.0.1','[::1]'].includes(base.hostname),'Local disposable API only');
assert(base.port && base.port!=='5187','Never run runtime tests on the user office default port');

let passed=0;
const check=label=>{++passed;console.log(`PASS ${label}`);};
const nonempty=(x,label)=>assert(typeof x==='string'&&x.trim(),`${label} must be nonempty`);
const timestamp=(x,label)=>{nonempty(x,label);assert(Number.isFinite(Date.parse(x)),`${label} invalid timestamp`);};
const terminal = new Set(['succeeded','failed','quota','timeout','unavailable','interrupted']);
const path='/api/runtime';
const workPath='/api/work-items';
const agentCtx=id=>`/api/agents/${encodeURIComponent(id)}/context`;
const itemAction=(item,action)=>`${workPath}/${encodeURIComponent(item.id)}/${action}`;

async function raw(method,url,body){
  const res=await fetch(new URL(url,base),{method,signal:AbortSignal.timeout(15_000),...(body===undefined?{}:{headers:{'Content-Type':'application/json'},body:JSON.stringify(body)})});
  const text=await res.text();let data;
  try{data=JSON.parse(text);}catch{data=text;}
  return {status:res.status,data};
}
async function request(method,url,body,expected=200){
  const result=await raw(method,url,body);
  assert.equal(result.status,expected,`${method} ${url}: ${JSON.stringify(result.data)}`);
  return result.data;
}
function validateRun(run){
  for(const key of ['id','workItemId','taskId','agentId','runtimeId'])nonempty(run[key],`run.${key}`);
  assert(Number.isSafeInteger(run.fence)&&run.fence>0,'run fence must identify claimed lease');
  assert(Number.isSafeInteger(run.attempt)&&run.attempt>0,'run attempt must be positive');
  timestamp(run.createdAt,'run.createdAt');
  assert(run.status==='running'||terminal.has(run.status),`Unknown run status ${run.status}`);
  if(terminal.has(run.status))timestamp(run.finishedAt,'run.finishedAt');
  else assert(run.finishedAt===null||run.finishedAt===undefined,'Running run already finished');
  if(run.status==='succeeded'){nonempty(run.output,'run.output');nonempty(run.sessionRef,'run.sessionRef');}
  return run;
}
async function runtime(){
  const r=await request('GET',path);
  assert.equal(typeof r.enabled,'boolean');
  assert.equal(r.mode,'demo','Test instance must remain in demo mode');
  assert(Array.isArray(r.runs),'Missing persisted run list');
  assert.equal(new Set(r.runs.map(x=>x.id)).size,r.runs.length,'Duplicate run IDs');
  r.runs.forEach(validateRun);
  assert(Array.isArray(r.providers),'Missing provider registry');
  assert(r.providers.some(p=>p.isSimulation===true&&p.available===true),'Missing available deterministic demo adapter');
  assert(!r.providers.some(p=>p.isSimulation===false&&p.available===true),'External provider must not be available in disposable QA mode');
  return r;
}
const office=()=>request('GET','/api/office');
const context=id=>request('GET',agentCtx(id));
const queue=()=>request('GET',workPath);
const getItem=async id=>{const item=(await queue()).find(x=>x.id===id);assert(item,`Missing work item ${id}`);return item;};
const getTask=async id=>{const task=(await office()).tasks.find(t=>t.id===id);assert(task,`Missing task ${id}`);return task;};
const runsFor=async item=>(await runtime()).runs.filter(x=>x.workItemId===item.id);
const binding=o=>Object.fromEntries(o.agents.map(a=>[a.id,{name:a.name,provider:a.provider,runtimeId:a.runtimeId,contextId:a.contextId}]));
const assertBinding=async prior=>assert.deepEqual(binding(await office()),prior,'Runtime silently changed a stable employee provider/context binding');
const checkpointEntries=(ctx,taskId)=>ctx.entries.filter(e=>e.taskId===taskId&&e.kind==='checkpoint'&&e.origin==='scripted-demo');
const taskEvents=(o,taskId)=>o.events.filter(e=>e.taskId===taskId);

async function waitFor(label,predicate,ms=12_000){
  const deadline=Date.now()+ms;
  while(Date.now()<deadline){const x=await predicate();if(x)return x;await sleep(50);}
  throw new Error(`Timed out: ${label}`);
}
async function createWork(assignee,caption){
  const task=await request('POST','/api/tasks',{title:`${caption} — ${randomUUID()}`,description:'Disposable scripted runtime QA. Не является реальной работой.',assigneeId:assignee,priority:'medium'},201);
  assert.equal(task.status,'backlog');
  const item=await request('POST',workPath,{taskId:task.id});
  assert.equal(item.status,'pending');assert.equal(item.assigneeId,assignee);assert.equal(item.taskId,task.id);
  return {task,item};
}
async function step(item,expectedStatus='succeeded'){
  const result=await request('POST',`${path}/step`,{workItemId:item.id});
  const run=validateRun(result.run);
  assert.equal(run.workItemId,item.id);assert.equal(run.taskId,item.taskId);assert.equal(run.agentId,item.assigneeId);
  assert.equal(run.status,expectedStatus);
  assert.deepEqual((await runsFor(item)).find(x=>x.id===run.id),run,'Run result not persisted exactly');
  assert.equal((await getTask(item.taskId)).status,'backlog','Runtime bypassed task board quality gates');
  return run;
}
async function assertSuccess(item,run,before){
  assert.equal((await getItem(item.id)).status,'completed');
  const ctx=await context(item.assigneeId);
  const entries=checkpointEntries(ctx,item.taskId);
  assert.equal(entries.length,1,'Expected exactly one scripted checkpoint for successful task');
  assert(ctx.revision>before.revision,'Successful runtime produced no durable context revision');
  for(const entry of before.entries)assert.deepEqual(ctx.entries.find(e=>e.id===entry.id),entry,'Existing context entry overwritten');
  assert.equal((await getTask(item.taskId)).status,'backlog','Successful run must not auto-close task');
  assert(taskEvents(await office(),item.taskId).some(e=>e.origin==='scripted-demo'),'No visible scripted event for run');
  assert.equal((await runsFor(item)).filter(x=>x.status==='succeeded').length,1,'Duplicate successful run');
  return ctx;
}

try {
  const initial=await runtime();
  assert.equal(initial.enabled,false,'Automatic worker must be disabled on startup');
  check('Runtime status reports disabled-on-startup deterministic demo registry; external adapters are unavailable');
  if(args.has('--verify-restart')){
    const w=JSON.parse(await readFile(args.get('--verify-restart'),'utf8'));
    await assertBinding(w.agentBindings);
    for(const before of w.stableRuns)assert.deepEqual(initial.runs.find(r=>r.id===before.id),before,`Terminal run changed across restart: ${before.id}`);
    for(const [id,before] of Object.entries(w.stableContexts))assert.deepEqual(await context(id),before,`Employee context lost or changed on restart: ${id}`);
    assert.equal((await office()).messages.length,w.messageIds.length,'Restart created spurious messages');
    const newIds=new Set((await office()).messages.map(m=>m.id));for(const id of w.messageIds)assert(newIds.has(id),'Message lost on restart');
    check('Terminal run records, stable employee/provider bindings, messages and context revisions persisted after process termination');

    const interrupted=initial.runs.find(r=>r.id===w.runningRun.id);
    assert(interrupted,'Abandoned running run lost');
    assert.equal(interrupted.status,'interrupted','Abandoned run must be marked interrupted');
    assert.equal(interrupted.fence,w.runningRun.fence);assert.equal(interrupted.attempt,w.runningRun.attempt);
    const recovered=await getItem(w.runningItem.id);
    assert.equal(recovered.assigneeId,w.runningRun.agentId);assert.equal(recovered.status,'pending');
    assert(recovered.fence>w.runningRun.fence,'Recovered queue item must advance fence');
    assert.deepEqual(await context(recovered.assigneeId),w.runningCtx,'Interrupted run committed phantom checkpoint');
    await request('POST',itemAction(recovered,'complete'),{fence:w.runningRun.fence,note:'obsolete result'},409);
    await request('POST',itemAction(recovered,'claim'),{expectedFence:w.runningRun.fence,leaseSeconds:30},409);
    check('Abandoned running record is interrupted, work requeued with advanced fence, no phantom checkpoint or stale lease result');

    const rerun=await step(recovered);
    assert.equal(rerun.attempt,w.runningRun.attempt+1);assert(rerun.fence>w.runningRun.fence);assert.notEqual(rerun.id,w.runningRun.id);
    await assertSuccess(recovered,rerun,w.runningCtx);
    await request('POST',`${path}/step`,{workItemId:recovered.id},409);
    assert.equal((await runsFor(recovered)).filter(x=>x.status==='succeeded').length,1);
    const sameTaskCheckpoint=checkpointEntries(await context(recovered.assigneeId),recovered.taskId);
    assert.equal(sameTaskCheckpoint.length,1);
    check('Recovered item executes once under new lease, saves one result/checkpoint and rejects another execution');
  } else if(args.has('--write')) {
    const initialOffice=await office();const originalBinding=binding(initialOffice);
    const {item:first}=await createWork('victor','QA manual runtime');
    const firstCtx=await context('victor');
    await sleep(500);
    assert.equal((await getItem(first.id)).status,'pending');assert.equal((await runsFor(first)).length,0);
    check('Queued work remains pending without explicit DEMO start or step');

    await request('POST',`${path}/step`,{workItemId:randomUUID()},404);
    const parallel=await Promise.all([0,1].map(()=>raw('POST',`${path}/step`,{workItemId:first.id})));
    assert.deepEqual(parallel.map(r=>r.status).sort(),[200,409],'Concurrent targeted step must allow exactly one execution');
    const run=validateRun(parallel.find(r=>r.status===200).data.run);
    assert.equal(run.status,'succeeded');assert.equal(run.agentId,'victor');assert.equal(run.runtimeId,originalBinding.victor.runtimeId);
    assert.equal(run.taskId,first.taskId);assert.equal(run.attempt,1);
    await assertSuccess(first,run,firstCtx);
    await request('POST',`${path}/step`,{workItemId:first.id},409);
    assert.equal((await runsFor(first)).length,1,'Duplicate step created another persisted run');
    check('Targeted steps are fenced and idempotent under competing start; checkpoint and terminal run persist; board remains open');

    const {item:another}=await createWork('victor','QA same employee next task');
    const anotherCtx=await context('victor');const second=await step(another);await assertSuccess(another,second,anotherCtx);
    assert.equal(second.sessionRef,run.sessionRef,'Same employee changed deterministic session identity');
    const {item:other}=await createWork('anna','QA independent employee');
    const otherCtx=await context('anna');const third=await step(other);await assertSuccess(other,third,otherCtx);
    assert.notEqual(third.sessionRef,run.sessionRef,'Distinct employees shared session reference');
    await assertBinding(originalBinding);
    check('Employee adapter and context binding remains stable across runs; distinct employees have independent session references');

    const failures={};
    for(const fault of ['quota','timeout','unavailable','failure']){
      const {item}=await createWork('sam',`[demo:${fault}] QA fault`);
      const before=await context('sam');const failed=await step(item,fault==='failure'?'failed':fault);
      nonempty(failed.error,`${fault} error`);
      const blocked=await getItem(item.id);assert.equal(blocked.status,'blocked',`${fault} must leave blocked, explicit intervention required`);
      assert.equal(blocked.assigneeId,'sam');
      assert.equal(checkpointEntries(await context('sam'),item.taskId).length,0,'Fault committed a success checkpoint');
      assert.equal((await getTask(item.taskId)).assigneeId,'sam','Failed run silently reassigned task');
      failures[fault]={item:blocked,failed,before};
    }
    await assertBinding(originalBinding);
    check('Scripted quota, timeout, unavailable and failure persist distinct outcome/error, block work without silent reassignment or success checkpoint');

    const quota=failures.quota.item;
    const oldCtx=await context('sam'),newCtx=await context('kitty');
    const oldEventIds=new Set((await office()).events.map(e=>e.id));
    const reason='QA: ручное согласование передачи после исчерпания квоты';
    await request('POST',itemAction(quota,'handoff'),{expectedFence:quota.fence-1,assigneeId:'kitty',reason},409);
    await request('POST',itemAction(quota,'handoff'),{expectedFence:quota.fence,assigneeId:'kitty',reason:'  '},400);
    const reassigned=await request('POST',itemAction(quota,'handoff'),{expectedFence:quota.fence,assigneeId:'kitty',reason});
    assert.equal(reassigned.id,quota.id);assert.equal(reassigned.taskId,quota.taskId);assert.equal(reassigned.assigneeId,'kitty');
    assert.equal(reassigned.status,'pending');assert(reassigned.fence>quota.fence);
    assert.equal((await getTask(quota.taskId)).assigneeId,'kitty');
    assert.deepEqual(await context('sam'),oldCtx,'Old employee context was transferred/mutated during handoff');
    assert.deepEqual(await context('kitty'),newCtx,'New employee received another employee private context');
    assert((await office()).events.some(e=>!oldEventIds.has(e.id)&&e.taskId===quota.taskId&&e.text.includes(reason)),'Handoff reason not recorded in visible event');
    await request('POST',itemAction(quota,'handoff'),{expectedFence:quota.fence,assigneeId:'anna',reason:'obsolete assignment'},409);
    const handoffRun=await step(reassigned);
    assert.equal(handoffRun.attempt,failures.quota.failed.attempt+1);
    assert.equal(handoffRun.runtimeId,originalBinding.kitty.runtimeId);
    assert.notEqual(handoffRun.sessionRef,run.sessionRef);
    await assertSuccess(reassigned,handoffRun,newCtx);assert.deepEqual(await context('sam'),oldCtx);
    await assertBinding(originalBinding);
    check('Explicit handoff after quota advances fence, records reason and task owner, and permits new employee run without private context or binding transfer');

    const blocked=failures.failure.item;
    const retry=await request('POST',itemAction(blocked,'retry'),{expectedFence:blocked.fence});
    assert.equal(retry.status,'pending');assert(retry.fence>blocked.fence);
    const retryCtx=await context('sam');const retriedRun=await step(retry);
    assert.equal(retriedRun.attempt,failures.failure.failed.attempt+1);
    await assertSuccess(retry,retriedRun,retryCtx);
    const noWork=await request('POST',`${path}/step`,{});assert.equal(noWork.run,null,'Untargeted step should return null if only blocked or finished work remains');
    check('Explicit retry creates a later attempt after failure; no automatic repeated attempt or busy-loop when no eligible work remains');

    const scenarioResponse=await raw('POST',`${path}/demo-scenario`,{});
    assert([200,201].includes(scenarioResponse.status),`Create dedicated scripted workflow: ${JSON.stringify(scenarioResponse)}`);
    let scenario=scenarioResponse.data;
    const scenarioTaskId=scenario.taskId;
    const route=['kitty','sam','victor','foxy'];
    for(let i=0;i<route.length;i++){
      assert.equal(scenario.assigneeId,route[i]);assert.equal(scenario.status,'pending');
      const before=await context(route[i]);
      const stageRun=await step(scenario);assert.equal(stageRun.agentId,route[i]);
      const after=await context(route[i]);
      assert.equal(checkpointEntries(after,scenarioTaskId).length,1,'Stage must create one checkpoint in its own context');
      assert(after.revision>before.revision);
      const updated=await getItem(scenario.id);
      assert.equal(updated.taskId,scenarioTaskId,'Scripted workflow duplicated the task');
      if(i<route.length-1){
        assert.equal(updated.status,'pending');assert.equal(updated.assigneeId,route[i+1]);assert(updated.fence>scenario.fence);
        const projection=await office();assert(projection.messages.some(m=>m.taskId===scenarioTaskId&&m.fromAgentId===route[i]&&m.toAgentId===route[i+1]&&m.origin==='scripted-demo'),'Scripted stage did not emit explicit coworker message');
      }else assert.equal(updated.status,'completed');
      assert.notEqual((await getTask(scenarioTaskId)).status,'done','Scripted review may not bypass actual acceptance');
      scenario=updated;
    }
    const scenarioRuns=await runsFor(scenario);
    assert.equal(scenarioRuns.length,route.length);assert.deepEqual([...scenarioRuns.map(r=>r.agentId)].sort(),[...route].sort());
    assert(scenarioRuns.every(r=>r.status==='succeeded'));assert.equal(new Set(scenarioRuns.map(r=>r.sessionRef)).size,route.length);
    await assertBinding(originalBinding);
    check('Dedicated scripted PO → PM → Developer → Reviewer workflow persists four distinct employee runs, explicit coworker messages and separated checkpoints without auto Done');

    const {item:auto}=await createWork('luis','QA automatic demo worker');
    const autoCtx=await context('luis');
    await request('POST',`${path}/start`,{});
    assert.equal((await runtime()).enabled,true);
    await waitFor('automatic worker completion',async()=>{const r=(await runsFor(auto)).find(x=>x.status==='succeeded');return r||false;});
    const autoRun=(await runsFor(auto)).find(x=>x.status==='succeeded');await assertSuccess(auto,autoRun,autoCtx);
    await request('POST',`${path}/stop`,{});assert.equal((await runtime()).enabled,false);
    const {item:paused}=await createWork('luis','QA pause respects new pending work');
    await sleep(600);assert.equal((await getItem(paused.id)).status,'pending');assert.equal((await runsFor(paused)).length,0);
    const pauseCtx=await context('luis');const pausedRun=await step(paused);await assertSuccess(paused,pausedRun,pauseCtx);
    check('Explicit worker start automatically consumes pending demo work; stop prevents subsequent automatic claims, while manual step remains usable');

    // Exercise the commit-point validation against a legal manual board decision
    // made while a slow adapter is computing a result, not just stale HTTP calls.
    const {item:closed}=await createWork('anna','[demo:slow] QA owner closes board during run');
    const closedCtx=await context('anna');
    const latePromise=raw('POST',`${path}/step`,{workItemId:closed.id});
    const closingRun=await waitFor('running record before manual board closure',async()=>{const r=(await runsFor(closed)).find(x=>x.status==='running');return r||false;},6_000);
    for(const status of ['in_progress','review','done'])await request('POST',`/api/tasks/${closed.taskId}/status`,{status});
    const lateResult=await latePromise;
    assert.equal(lateResult.status,200);const discarded=validateRun(lateResult.data.run);
    assert.equal(discarded.id,closingRun.id);assert.equal(discarded.status,'interrupted');
    assert.equal(discarded.output,null,'Invalidated execution committed its late output');
    const closedItem=await getItem(closed.id);assert.equal(closedItem.status,'blocked');assert(closedItem.fence>closingRun.fence);
    assert.deepEqual(await context('anna'),closedCtx,'Invalidated execution mutated employee checkpoint');
    assert(!(await office()).messages.some(m=>m.taskId===closed.taskId&&m.origin==='scripted-demo'),'Invalidated execution emitted a misleading coworker message');
    await request('POST',itemAction(closedItem,'retry'),{expectedFence:closedItem.fence},409);
    await request('POST',itemAction(closedItem,'handoff'),{expectedFence:closedItem.fence,assigneeId:'steve',reason:'Already closed board'},409);
    check('Manual board closure during in-flight execution invalidates the adapter result atomically; no checkpoint, message or unauthorized reopened work');

    const {item:slow}=await createWork('steve','[demo:slow] QA forced process stop');
    const runningCtx=await context('steve');
    const stableRuns=(await runtime()).runs;
    const stableContexts={};for(const id of Object.keys(originalBinding))stableContexts[id]=await context(id);
    const messageIds=(await office()).messages.map(m=>m.id);
    await request('POST',`${path}/start`,{});
    const runningRun=await waitFor('worker has durable slow running record',async()=>{const r=(await runsFor(slow)).find(x=>x.status==='running');return r||false;},6_000);
    const runningItem=await getItem(slow.id);assert.equal(runningItem.status,'running');assert.equal(runningItem.fence,runningRun.fence);
    await request('POST',itemAction(slow,'handoff'),{expectedFence:runningItem.fence,assigneeId:'anna',reason:'busy transfer'},409);
    await request('POST',itemAction(slow,'complete'),{fence:runningItem.fence-1,note:'old lease'},409);
    await request('POST',itemAction(slow,'complete'),{fence:runningItem.fence,note:'manual override of runtime-owned work'},409);
    await request('POST',itemAction(slow,'block'),{fence:runningItem.fence,note:'manual override of runtime-owned work'},409);
    assert.equal((await runsFor(slow)).find(r=>r.id===runningRun.id).status,'running','Slow run ended before crash witness could be captured');
    await writeFile(args.get('--capture'),JSON.stringify({agentBindings:originalBinding,stableRuns,stableContexts,messageIds,runningRun,runningItem,runningCtx},null,2)+'\n',{flag:'wx'});
    check('Slow demo execution exposes a persisted running lease; handoff and stale result rejected; crash witness captured for abrupt restart');
  } else console.log('Read-only mode. No runtime actions executed.');
  console.log(`Result: ${passed} runtime checks passed.`);
}catch(error){
  console.error(`FAIL after ${passed} runtime checks: ${error.stack||error.message}`);
  if(error.cause)console.error(error.cause.message);
  process.exitCode=1;
}
