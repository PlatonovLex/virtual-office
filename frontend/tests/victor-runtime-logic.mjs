import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';

const source=await readFile(new URL('../app.js',import.meta.url),'utf8');
const html=await readFile(new URL('../index.html',import.meta.url),'utf8');
const usage=await readFile(new URL('../usage.js',import.meta.url),'utf8');
for(const suffix of ['status','notice','bind-panel','bind-consent','bind','step-form','work','step-consent','step','result'])
  assert.equal(html.split('id="victor-codex-'+suffix+'"').length,2,'DOM victor-codex-'+suffix);
assert.match(html,/Изменение файлов, запуск проектных тестов и Git-публикация пока не подключены/);
assert.match(usage,/'codex-cli-victor-v1': 'OpenAI Codex'/);

const runtimeId='codex-cli-victor-v1';
const profile={id:'victor',runtimeId:'demo-script-v1',contextId:'victor-private-context',provider:'Demo'};
const snapshot={enabled:false,mode:'demo',runs:[],providers:[{id:'demo-script-v1',provider:'Demo',available:true,isSimulation:true},{id:'codex-cli-v1',provider:'Codex Anna',available:true,isSimulation:false}]};
const queue=[
  {id:'victor-work',taskId:'victor-task',assigneeId:'victor',status:'pending',fence:3},
  {id:'project-work',taskId:'project-task',assigneeId:'victor',status:'pending',fence:2},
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
  if(path==='/api/runtime/victor-codex/bind'){
    assert.deepEqual(body,{agentId:'victor'});profile.runtimeId=runtimeId;profile.provider='Codex Victor';return reply(profile);
  }
  if(path==='/api/runtime/victor-codex/step'){
    assert.deepEqual(body,{workItemId:'victor-work'});if(deferred)await deferred;
    return reply({run:{agentId:'victor',runtimeId:badIdentity?'codex-cli-v1':runtimeId,workItemId:body.workItemId,status:'succeeded'}});
  }
  if(path==='/api/chat/victor')return reply({id:body.clientTurnId.replaceAll('-',''),agentId:'victor',status:'succeeded',reply:'Text only'});
  throw Error('Unexpected '+path);
 }
});
const boot='requestAnimationFrame(drawFrame);connect();';
assert.ok(source.includes(boot));
vm.runInContext(source.replace(boot,''),sandbox);
const run=code=>vm.runInContext('(async()=>{'+code+'})()',sandbox);
const posts=()=>calls.filter(c=>c.method==='POST');
await run("renderRuntime=()=>{};renderAgentRuns=()=>{};renderQueue=()=>{};renderOwnerChat=()=>{};notify=(text,error)=>notices.push({text,error});mode='live';state=seedDemo();state.demoMode=true;state.ownerChatTurns=[];state.tasks.push({id:'victor-task',title:'Text planning',status:'backlog',assigneeId:'victor'},{id:'project-task',title:'Edit code',status:'backlog',assigneeId:'victor',projectId:'virtual-office'},{id:'anna-task',title:'Architect',status:'backlog',assigneeId:'anna'});poll=async()=>Object.assign(getAgent('victor'),profile);await poll();await refreshRuntime({force:true});await refreshQueue();");
assert.equal(await run("return liveSlots[4].runtimeId"),runtimeId);
assert.equal(await run("victorState.bindConsent=true;return bindSlot(liveSlots[4])"),false,'Anna availability is not Victor availability');
snapshot.providers.push({id:runtimeId,provider:'Codex Victor',available:false,isSimulation:false});
await run('await refreshRuntime({force:true});');
assert.equal(await run("return bindSlot(liveSlots[4])"),false,'Separate login unavailable');
assert.match(await run("return slotNotice(liveSlots[4])"),/Setup-Victor-Codex\.cmd/);
snapshot.providers.at(-1).available=true;
await run('await refreshRuntime({force:true});victorState.bindConsent=false;');
assert.equal(await run("return bindSlot(liveSlots[4])"),false,'Explicit consent');
assert.equal(posts().length,0);
assert.equal(await run("victorState.bindConsent=true;return bindSlot(liveSlots[4])"),true);
assert.equal(await run("return slotBound(liveSlots[4])&&getAgent('victor').contextId==='victor-private-context'&&!annaBound()"),true);
assert.equal(await run("return canRuntimeAction('scenario')"),false,'Scripted scenario would use Victor identity');
assert.equal(await run("return ownerChatReady('victor')&&!ownerChatReady('anna')"),true);
assert.equal(await run("victorState.bindConsent=true;return bindSlot(liveSlots[4])"),false,'No rebind');
assert.equal(await run("victorState.workItemId='project-work';victorState.fence=2;victorState.stepConsent=true;return stepSlot(liveSlots[4])"),false,'Never execute an engineering task through text slot');
assert.equal(await run("victorState.workItemId='anna-work';victorState.fence=1;return stepSlot(liveSlots[4])"),false,'No other employee task');
assert.equal(await run("victorState.workItemId='victor-work';victorState.fence=1;return stepSlot(liveSlots[4])"),false,'Fence required');
await run('victorState.fence=3;');
let release;deferred=new Promise(r=>release=r);const pending=run('return stepSlot(liveSlots[4])');
await new Promise(r=>setImmediate(r));
assert.equal(await run("return ownerChatReady('victor')"),false,'No concurrent call');
assert.equal(await run('return stepSlot(liveSlots[4])'),false,'No duplicate request');
release();deferred=null;assert.equal(await pending,true);
assert.equal(await run('return victorState.stepConsent'),false,'Consent consumed');
badIdentity=true;
await run("victorState.workItemId='victor-work';victorState.fence=3;victorState.stepConsent=true;");
assert.equal(await run('return stepSlot(liveSlots[4])'),false,'Reject cross-slot runtime result');
assert.equal(await run('return stepSlot(liveSlots[4])'),false,'No automatic retry');
assert.equal(await run("ownerChatDrafts.set('victor','Оцени ограничения');return sendOwnerChat('victor')"),true);
assert.deepEqual(posts().map(x=>x.path),['/api/runtime/victor-codex/bind','/api/runtime/victor-codex/step','/api/runtime/victor-codex/step','/api/chat/victor']);
snapshot.providers.at(-1).available=false;
await run('await refreshRuntime({force:true});');
assert.equal(await run("return ownerChatReady('victor')"),false,'No fallback if Victor disabled');
assert.equal(await run("return getAgent('victor').runtimeId"),runtimeId,'Fixed binding persists');
console.log('PASS Victor fixed Codex slot: independent readiness/context, explicit consent, no cross-employee/engineering task/duplicate/fallback, direct chat, usage label and scenario guard. Mock HTTP only.');
