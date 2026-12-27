// Actual frontend runtime guards and payload logic, with mocked HTTP and rendering.
// This is not a browser, backend, or persistence test.
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';

const text=await readFile(new URL('../app.js',import.meta.url),'utf8');
const boot='requestAnimationFrame(drawFrame);connect();';
assert.ok(text.includes(boot));
const elements=new Map(),calls=[],notices=[];
const sandbox=vm.createContext({
  console,AbortSignal,Date,Math,URLSearchParams,setTimeout,clearTimeout,
  document:{getElementById(id){if(!elements.has(id))elements.set(id,{getContext:()=>({}),addEventListener(){}});return elements.get(id);},querySelectorAll:()=>[]},
  notices,fetch:async()=>{throw new Error('Unexpected HTTP');}
});
vm.runInContext(text.replace(boot,''),sandbox);
const run=s=>vm.runInContext(`(async()=>{${s}})()`,sandbox);
await run("renderRuntime=()=>{};renderAgentRuns=()=>{};renderQueue=()=>{};renderHandoff=()=>{};notify=(text,error)=>notices.push({text,error});poll=async()=>{};state=seedDemo();state.demoMode=true;mode='demo';");

const snapshot={enabled:false,mode:'demo',providers:[{id:'scripted-v1',provider:'Scripted',isSimulation:true,available:true},{id:'external-v1',provider:'External',isSimulation:false,available:false}],runs:[]};
let httpStatus=404,queue=[],handoffConflict=false;
const reply=(status,data)=>({status,ok:status>=200&&status<300,json:async()=>structuredClone(data)});
sandbox.fetch=async(path,options={})=>{
 const method=options.method||'GET',body=options.body?JSON.parse(options.body):null;
 calls.push({path,method,body});
 if(path==='/api/runtime')return reply(httpStatus,snapshot);
 if(path==='/api/work-items')return reply(200,queue);
 if(path==='/api/runtime/start'){snapshot.enabled=true;return reply(200,snapshot);}
 if(path==='/api/runtime/stop'){snapshot.enabled=false;return reply(200,snapshot);}
 if(path==='/api/runtime/step')return reply(200,{run:null});
 if(path==='/api/runtime/demo-scenario')return reply(200,{id:'work1'});
 if(path==='/api/work-items/work1/handoff'){
  if(handoffConflict){queue[0].fence++;return reply(409,{});}
  queue[0]={...queue[0],assigneeId:body.assigneeId,fence:queue[0].fence+1,status:'pending'};return reply(200,queue[0]);
 }
 throw Error('Unexpected '+path);
};
const posts=()=>calls.filter(c=>c.method==='POST');
assert.equal(await run("return performRuntimeAction('start')"),false,'Browser demo cannot send a runtime command');
await run("await refreshRuntime({force:true});mode='offline';await refreshRuntime({force:true});");
assert.equal(calls.length,0);
await run("mode='live';await refreshRuntime({force:true});");
assert.equal(await run("return runtimeState.supported"),false);
assert.equal(await run("return performRuntimeAction('start')"),false,'Old backend must not receive runtime commands');
assert.equal(posts().length,0);

httpStatus=200;
await run("await refreshRuntime({force:true});");
assert.equal(await run("return canRuntimeAction('start')"),true);
assert.equal(await run("return canRuntimeAction('stop')"),false);
assert.equal(await run("return performRuntimeAction('start')"),true);
assert.deepEqual(posts().at(-1),{path:'/api/runtime/start',method:'POST',body:{}});
assert.equal(await run("return canRuntimeAction('start')"),false);
assert.equal(await run("return performRuntimeAction('step')"),false,'Manual step disabled while automatic worker running');
assert.equal(await run("return performRuntimeAction('scenario')"),true);
assert.equal(posts().at(-1).path,'/api/runtime/demo-scenario');
assert.equal(await run("return performRuntimeAction('stop')"),true);
assert.equal(posts().at(-1).path,'/api/runtime/stop');
assert.equal(await run("return performRuntimeAction('step')"),true);
assert.equal(posts().at(-1).path,'/api/runtime/step');
assert.ok(notices.some(n=>n.text.includes('Нет доступной работы')));

const postCount=posts().length;
await run("mode='offline';await performRuntimeAction('start');mode='live';state.demoMode=false;await performRuntimeAction('start');state.demoMode=true;");
snapshot.mode='external';
await run("await refreshRuntime({force:true});await performRuntimeAction('start');");
snapshot.mode='demo';
snapshot.providers[0].available=false;
await run("await refreshRuntime({force:true});await performRuntimeAction('start');");
httpStatus=500;
await run("await refreshRuntime({force:true});await performRuntimeAction('start');");
assert.equal(posts().length,postCount,'No real, stale, offline or unavailable adapter commands');
snapshot.providers[0].available=true;
httpStatus=200;
await run("await refreshRuntime({force:true});");

queue=[{id:'work1',taskId:'VO-001',assigneeId:'steve',status:'blocked',fence:3}];
await run("state.tasks.find(t=>t.id==='VO-001').status='in_progress';await refreshQueue();runtimeState.handoff={workItemId:'work1',expectedFence:2,assigneeId:'victor',reason:'Quota exhausted',conflict:false};");
assert.equal(await run("return submitHandoff()"),false,'Stale fence must not be submitted');
assert.equal(posts().length,postCount);
await run("runtimeState.handoff.expectedFence=3;runtimeState.handoff.assigneeId='steve';");
assert.equal(await run("return submitHandoff()"),false,'Cannot transfer to the same employee');
await run("runtimeState.handoff.assigneeId='victor';");
handoffConflict=true;
assert.equal(await run("return submitHandoff()"),false);
assert.equal(await run("return runtimeState.handoff.conflict"),true);
assert.equal(await run("return runtimeState.handoff.reason"),'Quota exhausted');
assert.equal(await run("return submitHandoff()"),false,'Conflict needs explicit selection, no blind retry');
handoffConflict=false;
await run("runtimeState.handoff.expectedFence=4;runtimeState.handoff.conflict=false;");
assert.equal(await run("return submitHandoff()"),true);
assert.deepEqual(posts().at(-1),{path:'/api/work-items/work1/handoff',method:'POST',body:{expectedFence:4,assigneeId:'victor',reason:'Quota exhausted'}});
assert.equal(await run("return runtimeState.handoff.reason"),'');
assert.equal(await run("return state.tasks.find(t=>t.id==='VO-001').status"),'in_progress','Runtime must not change board status in client');
await run("queueState.items[0].status='running';runtimeState.handoff={workItemId:'work1',expectedFence:5,assigneeId:'foxy',reason:'Do not transfer running work',conflict:false};");
assert.equal(await run("return submitHandoff()"),false);
console.log('PASS frontend runtime guards: explicit demo commands, older/offline/stale/non-demo API rejection, exact handoff payload, conflict preservation, and independent board state. Mock HTTP only; not DOM or backend.');
