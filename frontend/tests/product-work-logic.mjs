import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';
const source=await readFile(new URL('../team-work.js',import.meta.url),'utf8');
const html=await readFile(new URL('../index.html',import.meta.url),'utf8');
const ids=[...source.matchAll(/byId\('([^']+)'\)/g)].map(m=>m[1]);
for(const id of ids)assert.equal(html.split('id="'+id+'"').length,2,id);
class Element{
 constructor(){this.children=[];this.events={};this.value='';this.checked=false;this.open=false;this.hidden=false;this.disabled=false;this._text='';}
 set textContent(v){this._text=String(v);this.children=[];}
 get textContent(){return this._text+this.children.map(e=>e.textContent).join(' ');}
 append(...items){this.children.push(...items);}
 replaceChildren(...items){this.children=items;this._text='';}
 addEventListener(name,cb){this.events[name]=cb;}
 showModal(){this.open=true;}
 close(){this.open=false;}
 trigger(name){return this.events[name]?.({preventDefault(){}});}
}
const elems=new Map(ids.map(id=>[id,new Element()])),get=id=>elems.get(id);
const requests=[],ready={available:true,busy:false,reason:null};
let cap={available:false,busy:false,reason:'Подключите отдельные сессии'},modern=false,newAwaitingShape=false,reviewStatus='awaiting_po',failure=false,replyGate=null;
const taskId='t1',workId='00000000000040008000000000000011';
const steps=[1,2,3].map(stage=>({stage,status:'succeeded',agentId:stage===2?'anna':'steve',runtimeId:stage===2?'codex-cli-v1':'claude-code-sonnet-v1',runId:'tech-'+stage,output:'Технический результат '+stage,error:null}));
const review=(status,id=workId,task=taskId)=>({status,teamWorkId:id,taskId:task,assigneeId:['running_pm','planned'].includes(status)?'sam':'kitty',nextAssigneeId:'sam',createdTaskIds:status==='planned'?['card-1']:[],poRunId:status==='awaiting_po'?null:'po1',pmRunId:['running_pm','planned'].includes(status)?'pm1':null,poOutput:['running_pm','planned'].includes(status)?'{"decision":"approve","reason":"Ценность подтверждена"}':status==='changes_requested'?'{"decision":"revise","reason":"Не хватает критериев"}':null,pmOutput:status==='planned'?'{"tasks":[{"title":"Задача"}]}':null,error:null});
let currentWork={id:workId,taskId,status:'completed',stage:3,title:'Проверить идею',description:'План продукта',steps,error:null};
let view=()=>({...currentWork,productReview:modern?{
 ...review(reviewStatus,currentWork.id,currentWork.taskId),
 ...(newAwaitingShape&&reviewStatus==='awaiting_po'?{revisionRound:0,reviewHistory:null}:{})
}:{status:'awaiting_po',assigneeId:'kitty',nextAssigneeId:'sam'}});
const respond=data=>({ok:true,status:200,json:async()=>structuredClone(data)});
const sandbox=vm.createContext({console,mode:'live',state:{tasks:[{id:'card-1',title:'Задача из плана <literal>',description:'Критерии',assigneeId:'victor'}]},AbortSignal:{timeout:ms=>({ms})},document:{getElementById:get,createElement:()=>new Element()},poll:async()=>{},nameOf:id=>id,
 fetch:async(path,opts={})=>{
  requests.push({path,method:opts.method||'GET',body:opts.body});
  if(path==='/api/team-work')return respond([view()]);
  if(path==='/api/team-work/capabilities')return respond(ready);
  if(path==='/api/team-work/product-capabilities')return respond(cap);
  if(path.endsWith('/product-review')){
   if(replyGate)await replyGate;
   if(failure)throw Error('unknown');
   return respond(review(reviewStatus,currentWork.id,currentWork.taskId));
  }
  throw Error('Unexpected fetch '+path);
 }
});
const tick=()=>new Promise(r=>setImmediate(r));
const posts=()=>requests.filter(r=>r.method==='POST');
vm.runInContext(source,sandbox);await tick();
sandbox.openTeamWorkDetail(workId);await tick();
const consent=get('product-review-consent'),submit=get('product-review-submit'),notice=get('product-review-notice');
assert.equal(submit.disabled,true);assert.match(notice.textContent,/недоступна/);
consent.checked=true;consent.trigger('change');submit.trigger('click');await tick();assert.equal(posts().length,0,'Old server is read-only');
modern=true;await sandbox.refreshTeamWork();assert.match(notice.textContent,/Подключите/);
consent.checked=true;consent.trigger('change');submit.trigger('click');await tick();assert.equal(posts().length,0,'No readiness, no request');
cap={...ready};await sandbox.refreshTeamWork();assert.equal(submit.disabled,true,'Consent must be fresh after unavailable');
sandbox.mode='offline';await sandbox.refreshTeamWork();consent.checked=true;consent.trigger('change');submit.trigger('click');await tick();assert.equal(posts().length,0);
sandbox.mode='live';await sandbox.refreshTeamWork();assert.equal(submit.disabled,true);
consent.checked=true;consent.trigger('change');assert.equal(submit.disabled,false);
let release;replyGate=new Promise(r=>release=r);submit.trigger('click');await tick();
assert.deepEqual(posts().at(-1),{path:'/api/team-work/'+workId+'/product-review',method:'POST',body:'{}'});
submit.trigger('click');await tick();assert.equal(posts().length,1,'No duplicate launch');
assert.equal(sandbox.teamWorkBusy(),true);
reviewStatus='running_pm';await sandbox.refreshTeamWork();
assert.match(get('team-work-summary-status').textContent,/Сэм декомпозирует/);
assert.match(get('team-work-results').textContent,/Ценность подтверждена/);
reviewStatus='planned';release();replyGate=null;await tick();await tick();
assert.match(get('team-work-summary-status').textContent,/задачи в бэклоге/);
assert.match(get('team-work-results').textContent,/Задача из плана <literal>/);
assert.equal(get('product-review-panel').hidden,true);
reviewStatus='awaiting_po';await sandbox.refreshTeamWork();
assert.equal(get('product-review-panel').hidden,true,'Stale GET cannot regress accepted/terminal review');
assert.equal(posts().length,1);
currentWork={...currentWork,id:'00000000000040008000000000000012',taskId:'t2'};
newAwaitingShape=true; // V8.5 has a default round number but no stored PO round before first launch.
await sandbox.refreshTeamWork();sandbox.openTeamWorkDetail(currentWork.id);await tick();
consent.checked=true;consent.trigger('change');assert.equal(submit.disabled,false);
failure=true;submit.trigger('click');await tick();await tick();
assert.equal(posts().length,2);
assert.match(notice.textContent,/Исход запроса не подтверждён/);
consent.checked=true;consent.trigger('change');submit.trigger('click');await tick();
assert.equal(posts().length,2,'Unknown outcome cannot be replayed from same page');
currentWork={...currentWork,id:'00000000000040008000000000000013',taskId:'t3'};
failure=false;reviewStatus='awaiting_po';await sandbox.refreshTeamWork();sandbox.openTeamWorkDetail(currentWork.id);await tick();
consent.checked=true;consent.trigger('change');
replyGate=new Promise(r=>release=r);submit.trigger('click');await tick();
reviewStatus='changes_requested';release();replyGate=null;await tick();await tick();
assert.match(get('team-work-summary-status').textContent,/доработку/);
assert.match(get('team-work-results').textContent,/Не хватает критериев/);
assert.match(get('team-work-results').textContent,/Сэм не запускался; задачи не созданы/);
assert.equal(get('product-review-panel').hidden,true);
assert.equal(posts().length,3);
console.log('PASS PO/PM UI: V8.3 read-only, unavailable/consent guards, exact bounded POST, progress and linked task, stale polling, unknown outcome and no replay. Mock HTTP only.');
