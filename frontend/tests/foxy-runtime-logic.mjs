import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';

const source=await readFile(new URL('../app.js',import.meta.url),'utf8');
const html=await readFile(new URL('../index.html',import.meta.url),'utf8');
const usage=await readFile(new URL('../usage.js',import.meta.url),'utf8');
for(const suffix of ['status','notice','bind-panel','bind-consent','bind','step-form','work','step-consent','step','result'])
  assert.equal(html.split('id="foxy-claude-'+suffix+'"').length,2,'DOM foxy-claude-'+suffix);
assert.match(html,/Автоматическое взаимное GitHub-ревью подключается отдельно/);
assert.match(usage,/'claude-code-foxy-sonnet-v1': 'Claude Code'/);

const runtimeId='claude-code-foxy-sonnet-v1';
const profile={id:'foxy',runtimeId:'demo-script-v1',contextId:'foxy-private-context',provider:'Demo'};
const snapshot={enabled:false,mode:'demo',runs:[],providers:[{id:'demo-script-v1',provider:'Demo',available:true,isSimulation:true},{id:'codex-cli-v1',provider:'Codex Anna',available:true,isSimulation:false}]};
const queue=[
  {id:'foxy-work',taskId:'foxy-task',assigneeId:'foxy',status:'pending',fence:3},
  {id:'project-work',taskId:'project-task',assigneeId:'foxy',status:'pending',fence:2},
  {id:'anna-work',taskId:'anna-task',assigneeId:'anna',status:'pending',fence:1}
];
const elements=new Map(),calls=[],notices=[];
let badIdentity=false, deferred=null;
const reply=data=>({ok:true,status:200,json:async()=>structuredClone(data)});
const sandbox=vm.createContext({console,AbortSignal,Date,Math,URLSearchParams,setTimeout,clearTimeout,notices,profile,
 crypto:{randomUUID:()=> 'ee000000-0000-4000-8000-000000000001'},
 document:{getElementById(id){if(!elements.has(id))elements.set(id,{getContext:()=>({}),addEventListener(){}});return elements.get(id);},querySelectorAll:()=>[]},
 fetch:async(path,options={})=>{
  const body=options.body?JSON.parse(options.body):null;
  calls.push({path,method:options.method||'GET',body});
  if(path==='/api/runtime')return reply(snapshot);
  if(path==='/api/work-items')return reply(queue);
  if(path==='/api/runtime/foxy-claude/bind'){
    assert.deepEqual(body,{agentId:'foxy'});profile.runtimeId=runtimeId;profile.provider='Claude Foxy';return reply(profile);
  }
  if(path==='/api/runtime/foxy-claude/step'){
    assert.deepEqual(body,{workItemId:'foxy-work'});if(deferred)await deferred;
    return reply({run:{agentId:'foxy',runtimeId:badIdentity?'codex-cli-v1':runtimeId,workItemId:body.workItemId,status:'succeeded'}});
  }
  if(path==='/api/chat/foxy')return reply({id:body.clientTurnId.replaceAll('-',''),agentId:'foxy',status:'succeeded',reply:'Text only'});
  throw Error('Unexpected '+path);
 }
});
const boot='requestAnimationFrame(drawFrame);connect();';
assert.ok(source.includes(boot));
vm.runInContext(source.replace(boot,''),sandbox);
const run=code=>vm.runInContext('(async()=>{'+code+'})()',sandbox);
const posts=()=>calls.filter(c=>c.method==='POST');
await run("renderRuntime=()=>{};renderAgentRuns=()=>{};renderQueue=()=>{};renderOwnerChat=()=>{};notify=(text,error)=>notices.push({text,error});mode='live';state=seedDemo();state.demoMode=true;state.ownerChatTurns=[];state.tasks.push({id:'foxy-task',title:'Text planning',status:'backlog',assigneeId:'foxy'},{id:'project-task',title:'Edit code',status:'backlog',assigneeId:'foxy',projectId:'virtual-office'},{id:'anna-task',title:'Architect',status:'backlog',assigneeId:'anna'});poll=async()=>Object.assign(getAgent('foxy'),profile);await poll();await refreshRuntime({force:true});await refreshQueue();");
assert.equal(await run("return liveSlots[5].runtimeId"),runtimeId);
assert.equal(await run("foxyState.bindConsent=true;return bindSlot(liveSlots[5])"),false,'Anna availability is not Foxy availability');
snapshot.providers.push({id:runtimeId,provider:'Claude Foxy',available:false,isSimulation:false});
await run('await refreshRuntime({force:true});');
assert.equal(await run("return bindSlot(liveSlots[5])"),false,'Separate login unavailable');
assert.match(await run("return slotNotice(liveSlots[5])"),/Login-Foxy-Claude\.cmd/);
snapshot.providers.at(-1).available=true;
await run('await refreshRuntime({force:true});foxyState.bindConsent=false;');
assert.equal(await run("return bindSlot(liveSlots[5])"),false,'Explicit consent');
assert.equal(posts().length,0);
assert.equal(await run("foxyState.bindConsent=true;return bindSlot(liveSlots[5])"),true);
assert.equal(await run("return slotBound(liveSlots[5])&&getAgent('foxy').contextId==='foxy-private-context'&&!annaBound()"),true);
assert.equal(await run("return canRuntimeAction('scenario')"),false,'Scripted scenario would use Foxy identity');
assert.equal(await run("return ownerChatReady('foxy')&&!ownerChatReady('anna')"),true);
assert.equal(await run("foxyState.bindConsent=true;return bindSlot(liveSlots[5])"),false,'No rebind');
assert.equal(await run("foxyState.workItemId='project-work';foxyState.fence=2;foxyState.stepConsent=true;return stepSlot(liveSlots[5])"),false,'Never execute an engineering task through text slot');
assert.equal(await run("foxyState.workItemId='anna-work';foxyState.fence=1;return stepSlot(liveSlots[5])"),false,'No other employee task');
assert.equal(await run("foxyState.workItemId='foxy-work';foxyState.fence=1;return stepSlot(liveSlots[5])"),false,'Fence required');
await run('foxyState.fence=3;');
let release;deferred=new Promise(r=>release=r);const pending=run('return stepSlot(liveSlots[5])');
await new Promise(r=>setImmediate(r));
assert.equal(await run("return ownerChatReady('foxy')"),false,'No concurrent call');
assert.equal(await run('return stepSlot(liveSlots[5])'),false,'No duplicate request');
release();deferred=null;assert.equal(await pending,true);
assert.equal(await run('return foxyState.stepConsent'),false,'Consent consumed');
badIdentity=true;
await run("foxyState.workItemId='foxy-work';foxyState.fence=3;foxyState.stepConsent=true;");
assert.equal(await run('return stepSlot(liveSlots[5])'),false,'Reject cross-slot runtime result');
assert.equal(await run('return stepSlot(liveSlots[5])'),false,'No automatic retry');
assert.equal(await run("ownerChatDrafts.set('foxy','Оцени ограничения');return sendOwnerChat('foxy')"),true);
assert.deepEqual(posts().map(x=>x.path),['/api/runtime/foxy-claude/bind','/api/runtime/foxy-claude/step','/api/runtime/foxy-claude/step','/api/chat/foxy']);
snapshot.providers.at(-1).available=false;
await run('await refreshRuntime({force:true});');
assert.equal(await run("return ownerChatReady('foxy')"),false,'No fallback if Foxy disabled');
assert.equal(await run("return getAgent('foxy').runtimeId"),runtimeId,'Fixed binding persists');
console.log('PASS Foxy fixed Claude slot: independent readiness/context, explicit consent, no cross-employee/engineering task/duplicate/fallback, direct chat, usage label and scenario guard. Mock HTTP only.');
