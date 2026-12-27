#!/usr/bin/env node
// Durable manual work queue checks; these do not execute an AI provider.
import assert from 'node:assert/strict';
import { readFile,writeFile } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import { setTimeout as sleep } from 'node:timers/promises';

const args=new Map();
for(let i=2;i<process.argv.length;i++){
  const flag=process.argv[i];
  if(['--base','--capture','--verify-restart'].includes(flag)){
    assert(process.argv[i+1]&&!process.argv[i+1].startsWith('--'),`Missing value for ${flag}`);
    args.set(flag,process.argv[++i]);
  }else if(flag==='--write')args.set(flag,true);
  else throw new Error(`Unknown option ${flag}`);
}
assert.equal(Boolean(args.has('--write')),Boolean(args.has('--capture')),'--write and --capture must be given together');
assert(!(args.has('--write')&&args.has('--verify-restart')),'Use one mode at a time');
const base=new URL(args.get('--base')??'http://127.0.0.1:5187');
assert(['localhost','127.0.0.1','[::1]'].includes(base.hostname),'Local disposable API only');
let passed=0;
const check=label=>{passed++;console.log(`PASS ${label}`);};

async function rawRequest(method,path,body){
  const r=await fetch(new URL(path,base),{method,signal:AbortSignal.timeout(10_000),...(body===undefined?{}:{headers:{'Content-Type':'application/json'},body:JSON.stringify(body)})});
  const raw=await r.text();let data;try{data=JSON.parse(raw);}catch{data=raw;}
  return {status:r.status,data};
}
async function request(method,path,body,expected=200){
  const {status,data}=await rawRequest(method,path,body);
  assert.equal(status,expected,`${method} ${path}: ${JSON.stringify(data)}`);
  return data;
}
const path='/api/work-items';
const itemUrl=(id,action)=>`${path}/${encodeURIComponent(id)}/${action}`;
const action=(item,type,body,expected=200)=>request('POST',itemUrl(item.id,type),body,expected);
const itemById=(items,id)=>items.find(x=>x.id===id);
function validate(item){
  assert(item&&typeof item.id==='string'&&item.id.length>0,'Missing work item ID');
  assert(typeof item.taskId==='string'&&item.taskId.length>0,'Missing task ID');
  assert(typeof item.assigneeId==='string'&&item.assigneeId.length>0,'Missing assignee ID');
  assert(['pending','running','completed','blocked'].includes(item.status),`Unknown queue status ${item.status}`);
  assert(Number.isSafeInteger(item.fence)&&item.fence>=0,'Invalid lease fence');
  assert(!Number.isNaN(Date.parse(item.createdAt))&&!Number.isNaN(Date.parse(item.updatedAt)),'Invalid work timestamps');
  if(item.status==='running')assert(!Number.isNaN(Date.parse(item.leaseExpiresAt)),'Running item needs a lease expiration');
  else assert(item.leaseExpiresAt==null,'Non-running item must have no active lease');
  return item;
}
async function list(){
  const items=await request('GET',path);
  assert(Array.isArray(items),'GET /api/work-items must return array');
  items.forEach(validate);assert.equal(new Set(items.map(x=>x.id)).size,items.length,'Duplicate queue IDs');
  assert.equal(new Set(items.map(x=>x.taskId)).size,items.length,'Duplicate queue tasks');
  return items;
}
async function createQueuedTask(assignee,token,suffix){
  const task=await request('POST','/api/tasks',{title:`QA queue ${suffix} — ${token}`,description:'Temporary disposable QA work item',assigneeId:assignee,priority:'medium'},201);
  const queued=validate(await request('POST',path,{taskId:task.id}));
  assert.equal(queued.assigneeId,assignee);assert.equal(queued.taskId,task.id);assert.equal(queued.status,'pending');assert.equal(queued.fence,0);
  return {task,queued};
}
function assertState(item,status,fence){validate(item);assert.equal(item.status,status);assert.equal(item.fence,fence);return item;}

try{
  let items=await list();
  check('Work queue returns valid stable work-item IDs, independent status, fence and lease metadata');
  if(args.has('--verify-restart')){
    const w=JSON.parse(await readFile(args.get('--verify-restart'),'utf8'));
    for(const [key,expected] of Object.entries(w.stable))assert.deepEqual(itemById(items,expected.id),expected,`${key} queue item changed across restart`);
    const prior=w.running;
    let recovered=assertState(itemById(items,prior.id),'pending',prior.fence+1);
    assert.equal(recovered.taskId,prior.taskId);assert.equal(recovered.assigneeId,prior.assigneeId);
    check('Restart preserves completed and pending items and requeues abandoned running lease with advanced fence');
    await action(prior,'complete',{fence:prior.fence,note:'unauthorized stale completion'},409);
    await action(prior,'claim',{expectedFence:prior.fence,leaseSeconds:30},409);
    assert.deepEqual(itemById(await list(),prior.id),recovered,'Stale post-restart command mutated recovered item');
    const claimed=assertState(await action(recovered,'claim',{expectedFence:recovered.fence,leaseSeconds:30}),'running',recovered.fence+1);
    const completed=assertState(await action(claimed,'complete',{fence:claimed.fence,note:'Completed by new lease after recovery'}),'completed',claimed.fence);
    assert.equal(completed.note,'Completed by new lease after recovery');
    check('Old lease is fenced after restart; new lease can safely process recovered item');
  }else if(args.has('--write')){
    const token=randomUUID();
    const {task:task1,queued:q1}=await createQueuedTask('victor',token,'review flow');
    const {queued:q2}=await createQueuedTask('victor',token,'lease expiration');
    const {queued:q3}=await createQueuedTask('foxy',token,'independent assignee');
    const {queued:q4}=await createQueuedTask('kitty',token,'pending across restart');
    const duplicate=await request('POST',path,{taskId:task1.id});
    assert.deepEqual(duplicate,q1,'Duplicate enqueue changed work item');
    assert.equal((await list()).filter(x=>x.taskId===q1.taskId).length,1);
    await request('POST',path,{taskId:randomUUID()},404);
    check('Manual enqueue is durable, task-linked and idempotent; unknown task rejected');

    await action(q1,'claim',{expectedFence:99,leaseSeconds:30},409);
    await action(q1,'complete',{fence:q1.fence,note:'not claimed'},409);
    await action(q1,'claim',{expectedFence:q1.fence,leaseSeconds:0},400);
    assert.deepEqual(itemById(await list(),q1.id),q1,'Rejected work item command mutated queue');
    const parallel=await Promise.all([0,1].map(()=>rawRequest('POST',itemUrl(q1.id,'claim'),{expectedFence:q1.fence,leaseSeconds:120})));
    assert.deepEqual(parallel.map(x=>x.status).sort(),[200,409],'Exactly one concurrent claim must win');
    const running1=assertState(itemById(await list(),q1.id),'running',q1.fence+1);
    assert(Date.parse(running1.leaseExpiresAt)>Date.now(),'Claimed lease is already expired');
    await action(q2,'claim',{expectedFence:q2.fence,leaseSeconds:30},409);
    assert.deepEqual(itemById(await list(),q2.id),q2,'Second active claim for same employee mutated queue');
    const running3=assertState(await action(q3,'claim',{expectedFence:q3.fence,leaseSeconds:120}),'running',q3.fence+1);
    check('Concurrent claim admits one lease, enforces one active lease per assignee and allows parallel independent employees');

    await action(running1,'complete',{fence:q1.fence,note:'stale claim'},409);
    await action(running1,'block',{fence:running1.fence,note:'   '},400);
    assert.deepEqual(itemById(await list(),running1.id),running1,'Invalid completion/block changed active lease');
    const blocked=assertState(await action(running1,'block',{fence:running1.fence,note:'Временная блокировка QA'}),'blocked',running1.fence);
    assert.equal(blocked.note,'Временная блокировка QA');
    await action(blocked,'retry',{expectedFence:blocked.fence-1},409);
    const retried=assertState(await action(blocked,'retry',{expectedFence:blocked.fence}),'pending',blocked.fence+1);
    const runningAgain=assertState(await action(retried,'claim',{expectedFence:retried.fence,leaseSeconds:120}),'running',retried.fence+1);
    await action(runningAgain,'complete',{fence:running1.fence,note:'obsolete lease'},409);
    const done1=assertState(await action(runningAgain,'complete',{fence:runningAgain.fence,note:'QA retry successful'}),'completed',runningAgain.fence);
    assert.equal(done1.note,'QA retry successful');
    const done3=assertState(await action(running3,'complete',{fence:running3.fence}),'completed',running3.fence);
    await action(done3,'retry',{expectedFence:done3.fence},409);
    check('Block, retry, lease advancement, stale fencing, completion and terminal state verified');

    const short=assertState(await action(q2,'claim',{expectedFence:q2.fence,leaseSeconds:1}),'running',q2.fence+1);
    await sleep(Math.max(0,Date.parse(short.leaseExpiresAt)-Date.now())+200);
    const expired=assertState(itemById(await list(),q2.id),'pending',short.fence+1);
    await action(short,'complete',{fence:short.fence,note:'expired completion'},409);
    const keepRunning=assertState(await action(expired,'claim',{expectedFence:expired.fence,leaseSeconds:3600}),'running',expired.fence+1);
    const latest=await list();
    assert.deepEqual(itemById(latest,q4.id),q4,'Unrelated pending work changed');
    check('Expired lease is requeued with incremented fence; old completion rejected; fresh lease granted');

    const office=await request('GET','/api/office');
    assert.equal(office.tasks.find(t=>t.id===done1.taskId)?.status,'backlog','Manual work completion must not bypass board quality gates');
    assert.equal(office.tasks.find(t=>t.id===done3.taskId)?.status,'backlog','Manual work completion must not auto-mark the board task done');
    check('Completed manual queue leases do not automatically change board task status or bypass review');
    const doneTask=office.tasks.find(t=>t.status==='done'&&![done1.taskId,done3.taskId].includes(t.id));
    assert(doneTask,'Bootstrap smoke must create a completed task');
    await request('POST',path,{taskId:doneTask.id},409);
    check('Finished board task cannot be enqueued for new work');
    await writeFile(args.get('--capture'),JSON.stringify({stable:{done1,done3,pending:q4},running:keepRunning},null,2)+'\n',{flag:'wx'});
    console.log(`Captured restart witness of running lease: ${args.get('--capture')}`);
  }else console.log('Read-only mode; queue mutation/restart checks not executed.');
  console.log(`Result: ${passed} queue checks passed.`);
}catch(error){console.error(`FAIL after ${passed} queue checks: ${error.message}`);if(error.cause)console.error(error.cause.message);process.exitCode=1;}
