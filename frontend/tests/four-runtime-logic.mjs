import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';
const source=await readFile(new URL('../app.js',import.meta.url),'utf8'),html=await readFile(new URL('../index.html',import.meta.url),'utf8');
for(const id of ['kitty-codex','sam-claude'])for(const suffix of ['status','notice','bind-panel','bind-consent','bind','step-form','work','step-consent','step','result'])assert.equal(html.split('id="'+id+'-'+suffix+'"').length,2,'DOM '+id+'-'+suffix);
const boot='requestAnimationFrame(drawFrame);connect();';
assert.ok(source.includes(boot));
const slots=[{path:'kitty-codex',id:'kitty',runtimeId:'codex-cli-kitty-v1'},{path:'sam-claude',id:'sam',runtimeId:'claude-code-sam-sonnet-v1'}];
const agents=Object.fromEntries(slots.map(s=>[s.id,{id:s.id,runtimeId:'demo-script-v1',provider:'Demo'}]));
const snapshot={enabled:false,mode:'demo',runs:[],providers:[{id:'demo-script-v1',provider:'Demo',available:true,isSimulation:true}]};
const queue=slots.map((s,i)=>({id:s.id+'-work',taskId:s.id+'-task',assigneeId:s.id,status:'pending',fence:i+1}));
const elements=new Map(),calls=[],notices=[];
let deferStep=null,badIdentity=false;
const reply=data=>({ok:true,status:200,json:async()=>structuredClone(data)});
const sandbox=vm.createContext({console,AbortSignal,Date,Math,URLSearchParams,setTimeout,clearTimeout,notices,agents,
 crypto:{randomUUID:()=> 'ee000000-0000-4000-8000-000000000001'},
 document:{getElementById(id){if(!elements.has(id))elements.set(id,{getContext:()=>({}),addEventListener(){}});return elements.get(id);},querySelectorAll:()=>[]},
 fetch:async(path,options={})=>{
  const body=options.body?JSON.parse(options.body):null;
  calls.push({path,method:options.method||'GET',body});
  if(path==='/api/runtime')return reply(snapshot);
  if(path==='/api/work-items')return reply(queue);
  for(const slot of slots){
   if(path==='/api/runtime/'+slot.path+'/bind'){
    assert.equal(body.agentId,slot.id);agents[slot.id].runtimeId=slot.runtimeId;agents[slot.id].provider=slot.path;return reply(agents[slot.id]);
   }
   if(path==='/api/runtime/'+slot.path+'/step'){
    assert.equal(body.workItemId,slot.id+'-work');if(deferStep)await deferStep;
    return reply({run:{agentId:slot.id,runtimeId:badIdentity?'codex-cli-v1':slot.runtimeId,workItemId:body.workItemId,status:'succeeded'}});
   }
   if(path==='/api/chat/'+slot.id)return reply({id:body.clientTurnId.replaceAll('-',''),agentId:slot.id,status:'succeeded',reply:'Fixture'});
  }
  throw Error('Unexpected '+path);
 }
});
vm.runInContext(source.replace(boot,''),sandbox);
const run=code=>vm.runInContext('(async()=>{'+code+'})()',sandbox);
const posts=()=>calls.filter(c=>c.method==='POST');
await run("renderRuntime=()=>{};renderAgentRuns=()=>{};renderQueue=()=>{};renderOwnerChat=()=>{};notify=(text,error)=>notices.push({text,error});mode='live';state=seedDemo();state.demoMode=true;state.ownerChatTurns=[];state.tasks.push({id:'kitty-task',title:'Review',status:'backlog',assigneeId:'kitty'},{id:'sam-task',title:'Plan',status:'backlog',assigneeId:'sam'});poll=async()=>{for(const id of ['kitty','sam'])Object.assign(getAgent(id),agents[id]);};await poll();await refreshRuntime({force:true});await refreshQueue();");
for(const index of [2,3])assert.equal(await run("liveSlots["+index+"].state.bindConsent=true;return bindSlot(liveSlots["+index+"])"),false,'No provider on older server');
for(const s of slots)snapshot.providers.push({id:s.runtimeId,provider:s.path,available:false,isSimulation:false});
await run("await refreshRuntime({force:true});");
assert.equal(await run("return bindSlot(liveSlots[2])"),false,'No auth/config');
snapshot.providers.slice(1).forEach(p=>p.available=true);
await run("await refreshRuntime({force:true});kittyState.bindConsent=false;samState.bindConsent=false;");
assert.equal(await run("return bindSlot(liveSlots[2])"),false,'Consent required');
for(const index of [2,3])assert.equal(await run("liveSlots["+index+"].state.bindConsent=true;return bindSlot(liveSlots["+index+"])"),true);
assert.deepEqual(posts().map(({path,body})=>({path,body})),slots.map(s=>({path:'/api/runtime/'+s.path+'/bind',body:{agentId:s.id}})));
assert.equal(await run("return slotBound(liveSlots[2])&&slotBound(liveSlots[3])&&!steveBound()&&!annaBound()"),true);
assert.equal(await run("return canRuntimeAction('scenario')"),false,'Do not create fake Kitty/Sam route after binding');
assert.equal(await run("return ownerChatReady('kitty')&&ownerChatReady('sam')&&!ownerChatReady('anna')"),true);
assert.equal(await run("kittyState.bindConsent=true;return bindSlot(liveSlots[2])"),false,'Permanent binding');
assert.equal(await run("kittyState.workItemId='sam-work';kittyState.fence=2;kittyState.stepConsent=true;return stepSlot(liveSlots[2])"),false,'Wrong employee');
assert.equal(await run("kittyState.workItemId='kitty-work';kittyState.fence=0;return stepSlot(liveSlots[2])"),false,'Wrong fence');
await run("kittyState.fence=1;samState.workItemId='sam-work';samState.fence=2;samState.stepConsent=true;");
let release;deferStep=new Promise(r=>release=r);const pending=run("return stepSlot(liveSlots[2])");await new Promise(r=>setImmediate(r));
assert.equal(await run("return stepSlot(liveSlots[3])"),false,'Separate providers cannot race');
assert.equal(await run("return ownerChatReady('sam')"),false,'No parallel chat while live run');
assert.equal(posts().length,3);
release();deferStep=null;assert.equal(await pending,true);
assert.equal(await run("return kittyState.stepConsent"),false);
assert.equal(await run("return stepSlot(liveSlots[3])"),true);
assert.deepEqual(posts().slice(2,4).map(({path,body})=>({path,body})),slots.map(s=>({path:'/api/runtime/'+s.path+'/step',body:{workItemId:s.id+'-work'}})));
badIdentity=true;await run("kittyState.workItemId='kitty-work';kittyState.fence=1;kittyState.stepConsent=true;");
assert.equal(await run("return stepSlot(liveSlots[2])"),false,'Cannot accept Anna runtime identity in Kitty slot');
assert.equal(await run("return stepSlot(liveSlots[2])"),false,'No automatic retry');
assert.equal(await run("ownerChatDrafts.set('sam','Проверь план');return sendOwnerChat('sam')"),true);
assert.equal(posts().at(-1).path,'/api/chat/sam');
snapshot.providers.find(p=>p.id===slots[0].runtimeId).available=false;
await run("await refreshRuntime({force:true});");
assert.equal(await run("return ownerChatReady('kitty')"),false,'Bound but unavailable adapter cannot accept chat');
console.log('PASS four fixed runtime UI slots: isolated Kitty/Sam IDs and endpoints, readiness, explicit consent, cross-role/fence and concurrent guards, no response identity substitution, real-owner chat, no retry. Mock HTTP only.');
