// Dependency-free tests of the actual context/queue JS logic with mocked rendering and HTTP.
// These checks do not exercise browser DOM, Canvas, or server persistence.
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';

const text=await readFile(new URL('../app.js',import.meta.url),'utf8');
const boot='requestAnimationFrame(drawFrame);connect();';
assert.ok(text.includes(boot),'Expected application boot marker');
const elements=new Map();
const storage=new Map();
const calls=[];
const sandbox=vm.createContext({
  console,AbortSignal,Date,Math,URLSearchParams,setTimeout,clearTimeout,
  document:{getElementById(id){if(!elements.has(id))elements.set(id,{getContext:()=>({}),addEventListener(){}});return elements.get(id);},querySelectorAll:()=>[]},
  localStorage:{getItem:k=>storage.get(k),setItem:(k,v)=>storage.set(k,v)},
  calls,fetch:async()=>{throw new Error('Unexpected HTTP');}
});
vm.runInContext(text.replace(boot,''),sandbox);
const run=s=>vm.runInContext(`(async()=>{${s}})()`,sandbox);
await run(`renderContext=()=>{};renderQueue=()=>{};notify=()=>{};mode='demo';state=seedDemo();
 await refreshContext('steve');await refreshContext('sam');const d=contextState('steve').draft;d.text='Local checkpoint';d.kind='checkpoint';d.taskId='VO-001';await saveContext('steve');`);
assert.equal(await run("return contextState('steve').snapshot.revision"),1);
assert.equal(await run("return contextState('sam').snapshot.revision"),0);
assert.equal(JSON.parse(storage.get('virtual-office-demo-v1')).contexts.steve.entries[0].taskId,'VO-001');
assert.equal(await run("return contextState('steve').draft.text"),'');

const makeSnapshot=revision=>({agentId:'steve',contextId:'ctx-steve',revision,entries:[]});
let snapshot=makeSnapshot(0);let conflict=false;
sandbox.fetch=async(path,options={})=>{
  calls.push({path,method:options.method||'GET',body:options.body?JSON.parse(options.body):null});
  if(options.method==='POST'){
    if(conflict){snapshot=makeSnapshot(2);return {status:409,ok:false};}
    snapshot=makeSnapshot(snapshot.revision+1);
  }
  return {status:200,ok:true,json:async()=>snapshot};
};
await run("mode='live';contextStates.clear();await refreshContext('steve');contextState('steve').draft.text='Server note';await saveContext('steve');");
assert.equal(calls[1].path,'/api/agents/steve/context');
assert.equal(calls[1].body.expectedRevision,0);
assert.equal(await run("return contextState('steve').snapshot.revision"),1);
conflict=true;
await run("contextState('steve').draft.text='Draft during conflict';await saveContext('steve');");
assert.equal(await run("return contextState('steve').snapshot.revision"),2);
assert.equal(await run("return contextState('steve').draft.text"),'Draft during conflict');
assert.equal(await run("return contextState('steve').draft.expectedRevision"),1);
assert.equal(await run("return contextState('steve').conflict"),true);
const requestCount=calls.length;
await run("await saveContext('steve')");
assert.equal(calls.length,requestCount,'Conflict must block blind save');
conflict=false;
await run("const c=contextState('steve');c.draft.expectedRevision=c.snapshot.revision;c.conflict=false;await saveContext('steve');");
assert.equal(calls.at(-1).body.expectedRevision,2);
assert.equal(await run("return contextState('steve').snapshot.revision"),3);
await run("mode='offline';contextState('steve').draft.text='Offline draft';await saveContext('steve');");
assert.equal(await run("return contextState('steve').draft.text"),'Offline draft');
assert.equal(calls.length,requestCount+1,'Offline save must not send HTTP');

let queue=[];sandbox.fetch=async(path,options={})=>{
  assert.equal(path,'/api/work-items');
  if(options.method==='POST'){
    assert.equal(JSON.parse(options.body).taskId,'VO-001');
    queue=[{id:'work1',taskId:'VO-001',status:'pending'}];
  }
  return {status:200,ok:true,json:async()=>queue};
};
await run("mode='live';await refreshQueue();queueState.taskId='VO-001';await enqueueTask();");
assert.equal(await run("return queueState.items[0].status"),'pending');
assert.equal(await run("return queueState.taskId"),'');
console.log('PASS frontend context/queue logic: isolated demo contexts, revision conflict and explicit rebase, offline rejection, manual queued item. Mock HTTP; no DOM or server claims.');
