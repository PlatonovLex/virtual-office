// No live calls: exercise actual V4 UI guards, consent, targeted payload and unknown outcomes.
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';

const code=await readFile(new URL('../app.js',import.meta.url),'utf8'),boot='requestAnimationFrame(drawFrame);connect();';
assert.ok(code.includes(boot));
const elements=new Map(),calls=[],notices=[],providerId='claude-code-sonnet-v1';
const serverAgent={id:'steve',runtimeId:'demo-script-v1',provider:'Demo'};
const snapshot={enabled:false,mode:'demo',runs:[],providers:[{id:'demo-script-v1',provider:'Demo',isSimulation:true,available:true}]};
const queue=[{id:'steve-work',taskId:'VO-001',assigneeId:'steve',status:'pending',fence:1},{id:'victor-work',taskId:'VO-001',assigneeId:'victor',status:'pending',fence:1}];
let success=true,stepInFlight=null;
const reply=(status,data)=>({ok:status>=200&&status<300,status,json:async()=>structuredClone(data)});
const sandbox=vm.createContext({
 console,AbortSignal,Date,Math,URLSearchParams,setTimeout,clearTimeout,notices,serverAgent,
 document:{getElementById(id){if(!elements.has(id))elements.set(id,{getContext:()=>({}),addEventListener(){}});return elements.get(id);},querySelectorAll:()=>[]},
 fetch:async(path,options={})=>{
   calls.push({path,method:options.method||'GET',body:options.body?JSON.parse(options.body):null});
   if(path==='/api/runtime')return reply(200,snapshot);
   if(path==='/api/work-items')return reply(200,queue);
   if(path==='/api/runtime/claude/bind'){
     serverAgent.runtimeId=providerId;serverAgent.provider='Claude Code · claude-sonnet-4-6';return reply(200,serverAgent);
   }
   if(path==='/api/runtime/claude/step'){
     if(stepInFlight)await stepInFlight;
     if(!success)throw Error('network timeout');
     queue[0].status='completed';
     return reply(200,{run:{agentId:'steve',runtimeId:providerId,workItemId:'steve-work',status:'succeeded',sessionRef:null}});
   }
   throw Error('Unexpected HTTP '+path);
 }
});
vm.runInContext(code.replace(boot,''),sandbox);
const run=s=>vm.runInContext(`(async()=>{${s}})()`,sandbox);
await run("renderRuntime=()=>{};renderQueue=()=>{};renderAgentRuns=()=>{};notify=(text,error)=>notices.push({text,error});mode='live';state=seedDemo();state.demoMode=true;state.tasks.find(t=>t.id==='VO-001').status='in_progress';poll=async()=>Object.assign(getAgent('steve'),serverAgent);await poll();await refreshRuntime({force:true});await refreshQueue();");
const posts=()=>calls.filter(x=>x.method==='POST');
assert.equal(await run("claudeState.bindConsent=true;return bindClaude()"),false,'Old server with no Claude capability cannot bind');
snapshot.providers.push({id:providerId,provider:'Claude Code',isSimulation:false,available:false});
await run("await refreshRuntime({force:true});");
assert.equal(await run("return bindClaude()"),false,'Unavailable provider');
snapshot.providers[1].available=true;
await run("await refreshRuntime({force:true});claudeState.bindConsent=false;");
assert.equal(await run("return bindClaude()"),false,'Consent required even on available provider');
snapshot.enabled=true;
await run("await refreshRuntime({force:true});claudeState.bindConsent=true;");
assert.equal(await run("return bindClaude()"),false,'Require stopped demo worker before binding');
snapshot.enabled=false;
queue[0].status='running';
await run("await refreshRuntime({force:true});await refreshQueue();");
assert.equal(await run("return bindClaude()"),false,'Do not bind an active employee');
queue[0].status='pending';
await run("await refreshQueue();mode='offline';");
assert.equal(await run("return bindClaude()"),false,'Offline cannot bind');
await run("mode='live';");
assert.equal(posts().length,0);
assert.equal(await run("return bindClaude()"),true);
assert.deepEqual(posts().at(-1),{path:'/api/runtime/claude/bind',method:'POST',body:{agentId:'steve'}});
assert.equal(await run("return steveBound()"),true);
assert.equal(await run("claudeState.bindConsent=true;return bindClaude()"),false,'Binding cannot be repeated');
assert.equal(await run("return originLabel('claude-code')"),'Claude Code · реальное исполнение');

await run("claudeState.workItemId='steve-work';claudeState.fence=1;");
assert.equal(await run("return stepClaude()"),false,'External task/context/quota consent required');
assert.equal(await run("claudeState.stepConsent=true;claudeState.workItemId='victor-work';return stepClaude()"),false,'Cannot dispatch another employee');
assert.equal(await run("claudeState.workItemId='steve-work';claudeState.fence=0;return stepClaude()"),false,'Reject stale selection');
assert.equal(await run("claudeState.fence=1;mode='offline';return stepClaude()"),false);
await run("mode='live';");
assert.equal(posts().length,1);

// While awaiting one real request, polling can still observe durable progress, but no other dispatch may start.
let release;stepInFlight=new Promise(resolve=>release=resolve);
const pending=run("return stepClaude()");
await new Promise(resolve=>setTimeout(resolve,0));
assert.equal(posts().length,2);
assert.deepEqual(posts().at(-1),{path:'/api/runtime/claude/step',method:'POST',body:{workItemId:'steve-work'}});
assert.equal(await run("return claudeState.busy"),'step');
assert.equal(await run("return performRuntimeAction('start')"),false);
assert.equal(await run("return stepClaude()"),false,'No duplicate dispatch');
await run("await refreshRuntime({force:true});");
assert.equal(posts().length,2,'Poll is read-only even while a Claude invocation is active');
release();stepInFlight=null;
assert.equal(await pending,true);
assert.equal(await run("return claudeState.stepConsent"),false);
assert.equal(await run("return claudeState.workItemId"),'');
assert.equal(await run("return state.tasks.find(t=>t.id==='VO-001').status"),'in_progress');

// An uncertain POST outcome never resubmits; user has to inspect the queue and reselect explicitly.
queue[0].status='pending';success=false;
await run("await refreshQueue();claudeState.workItemId='steve-work';claudeState.fence=1;claudeState.stepConsent=true;");
assert.equal(await run("return stepClaude()"),false);
assert.equal(await run("return claudeState.stepConsent"),false);
assert.equal(await run("return claudeState.workItemId"),'');
assert.equal(await run("return stepClaude()"),false);
assert.equal(posts().length,3);
assert.ok(notices.at(-1).text.includes('Не повторяйте автоматически'));
console.log('PASS Claude Code UI guards: capability and consent, permanent Steve binding, targeted pending item, no demo/duplicate dispatch during real request, read-only polling, uncertain outcome and re-consent. Mock HTTP only, no real Claude call.');
