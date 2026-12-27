import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';

const source=await readFile(new URL('../team-work.js',import.meta.url),'utf8');
const html=await readFile(new URL('../index.html',import.meta.url),'utf8');
const ids=[...source.matchAll(/byId\('([^']+)'\)/g)].map(m=>m[1]);
for(const id of ids)assert.equal(html.split('id="'+id+'"').length,2,id);
assert.match(html,/до трёх реальных запросов/);
class Element {
 constructor(){this.children=[];this.events={};this.checked=false;this.disabled=false;this.hidden=false;this.open=false;this.value='';this._text='';}
 set textContent(value){this._text=String(value);this.children=[];}
 get textContent(){return this._text+this.children.map(child=>child.textContent).join(' ');}
 append(...children){this.children.push(...children);}
 replaceChildren(...children){this._text='';this.children=children;}
 addEventListener(name,fn){this.events[name]=fn;}
 showModal(){this.open=true;}
 close(){this.open=false;this.trigger('close');}
 trigger(name){return this.events[name]?.({preventDefault(){}});}
}
const elements=new Map(ids.map(id=>[id,new Element()]));
const get=id=>elements.get(id);
const workId='00000000000040008000000000000011', taskId='task-1';
const idsForRequests=['00000000-0000-4000-8000-000000000101','00000000-0000-4000-8000-000000000102','00000000-0000-4000-8000-000000000103'];
const normalized=id=>id.replace(/-/g,'');
const steps=[1,2,3].map(stage=>({stage,agentId:stage===2?'anna':'steve',runtimeId:stage===2?'codex-cli-v1':'claude-code-sonnet-v1',status:'succeeded',output:'Технический этап '+stage,runId:'tech-'+stage,error:null}));
const base={id:workId,taskId,title:'Проверить продукт',description:'Спроектировать план',stage:3,status:'completed',steps,error:null};
const round=(n,status,overrides={})=>({round:n,revisionId:n>0?normalized(idsForRequests[n-1]):null,status,
 revisionRunId:null,revisionOutput:null,poRunId:null,poOutput:null,pmRunId:null,pmOutput:null,error:null,createdTaskIds:[],updatedAt:'2026-12-27T00:00:00Z',...overrides});
const reviseReason=reason=>JSON.stringify({decision:'revise',reason});
const initial=round(0,'changes_requested',{poRunId:'po-0',poOutput:reviseReason('Первоначальные замечания <literal>')});
const review=(history,assigneeId,nextAssigneeId)=>{
 const {round:revisionRound,...latest}=history.at(-1);
 return {...latest,revisionRound,teamWorkId:workId,taskId,assigneeId,nextAssigneeId,reviewHistory:history};
};
const modern=review([initial],'steve','steve');
const legacy={status:'changes_requested',assigneeId:'kitty',nextAssigneeId:'sam',teamWorkId:workId,taskId,
 poOutput:initial.poOutput,poRunId:initial.poRunId,pmRunId:null,pmOutput:null,error:null,createdTaskIds:[]};
let current=legacy,revCap=null,pmCap=null,requestId=0,gate=null,networkFailure=false,result=null,pmGate=null,pmResult=null;
const ready={available:true,busy:false,reason:null}, requests=[];
const response=value=>({ok:true,status:200,json:async()=>structuredClone(value)});
const sandbox=vm.createContext({
 console,mode:'live',document:{getElementById:get,createElement:()=>new Element()},AbortSignal:{timeout:ms=>({ms})},
 state:{tasks:[{id:'card-1',title:'Задача из согласованного плана',assigneeId:'victor'}]},nameOf:id=>id,poll:async()=>{},
 crypto:{randomUUID:()=>idsForRequests[requestId++]},
 fetch:async(path,opts={})=>{
  requests.push({path,method:opts.method||'GET',body:opts.body});
  if(path==='/api/team-work')return response([{...base,productReview:current}]);
  if(path==='/api/team-work/capabilities'||path==='/api/team-work/product-capabilities')return response(ready);
  if(path==='/api/team-work/revision-capabilities')return revCap?response(revCap):{ok:false,status:404};
  if(path==='/api/team-work/pm-recovery-capabilities')return pmCap?response(pmCap):{ok:false,status:404};
  if(path.endsWith('/recover-pm')){if(pmGate)await pmGate;return response(pmResult);}
  if(path.endsWith('/product-revision')){
   if(gate)await gate;
   if(networkFailure)throw Error('unknown transport outcome');
   return response(result);
  }
  throw Error('Unexpected fetch '+path);
 }
});
const tick=()=>new Promise(resolve=>setImmediate(resolve));
const consent=get('product-revision-consent'),submit=get('product-revision-submit'),notice=get('product-revision-notice');
const summary=get('team-work-summary-status'),route=get('team-work-route'),results=get('team-work-results');
const posts=()=>requests.filter(r=>r.method==='POST');
const confirm=()=>{consent.checked=true;consent.trigger('change');};
const click=async()=>{submit.trigger('click');await tick();};
vm.runInContext(source,sandbox);await tick();
sandbox.openTeamWorkDetail(workId);await tick();
assert.match(summary.textContent,/Китти запросила доработку/);
assert.match(route.children.at(-1).textContent,/Сэм.*Не запущен · план требует доработки/);
assert.doesNotMatch(route.children.at(-1).textContent,/Ожидает/);
assert.match(results.textContent,/Первоначальные замечания <literal>/);
assert.doesNotMatch(results.textContent,/План возвращён Стиву/,'Legacy backend has not assigned Steve');
assert.match(get('product-revision-reason').textContent,/Первоначальные замечания/);
assert.match(notice.textContent,/недоступна/);
confirm();await click();assert.equal(posts().length,0,'V8.4 remains read-only');

current=modern;await sandbox.refreshTeamWork();
assert.match(results.textContent,/План возвращён Стиву/);
assert.match(route.textContent,/Стив.*Следующая доработка.*Назначена · не запущена/);
assert.equal(submit.disabled,true);
revCap={available:false,busy:false,reason:'Сессия Стива не готова'};await sandbox.refreshTeamWork();
assert.match(notice.textContent,/Сессия Стива/);confirm();await click();assert.equal(posts().length,0);
revCap={...ready,busy:true};await sandbox.refreshTeamWork();confirm();await click();assert.equal(posts().length,0);
revCap={...ready};await sandbox.refreshTeamWork();confirm();assert.equal(submit.disabled,false);
get('team-work-results-dialog').close();assert.equal(consent.checked,false);
sandbox.openTeamWorkDetail(workId);await tick();assert.equal(submit.disabled,true);
confirm();sandbox.mode='offline';await sandbox.refreshTeamWork();assert.equal(consent.checked,false);await click();assert.equal(posts().length,0);
sandbox.mode='live';await sandbox.refreshTeamWork();confirm();assert.equal(submit.disabled,false);

let release;gate=new Promise(resolve=>release=resolve);
await click();
assert.deepEqual({...posts()[0],body:JSON.parse(posts()[0].body)},
 {path:'/api/team-work/'+workId+'/product-revision',method:'POST',body:{clientId:idsForRequests[0],expectedRound:0}});
await click();assert.equal(posts().length,1,'Duplicate click cannot start a second round');
assert.equal(sandbox.teamWorkBusy(),true);
assert.equal(get('team-work-submit').disabled,true);
const running=round(1,'running_revision',{revisionRunId:'rev-1'});
current=review([initial,running],'steve','kitty');await sandbox.refreshTeamWork();
assert.match(summary.textContent,/Стив дорабатывает/);
assert.match(route.textContent,/Сэм.*Не запущен · план требует доработки/);
assert.match(results.textContent,/Доработка · раунд 1/);
assert.match(results.textContent,/Первоначальные замечания/);
current=modern;await sandbox.refreshTeamWork();
assert.match(summary.textContent,/Стив дорабатывает/,'Stale GET from round 0 cannot regress round 1');
const stopped=round(1,'blocked',{revisionRunId:'rev-1',error:'Бюджет запуска исчерпан'});
current=result=review([initial,stopped],'steve','steve');
release();gate=null;await tick();await tick();
assert.equal(get('product-revision-panel').hidden,true,'Old/unsupported blocked round cannot dispatch');
current={...review([initial,stopped],'steve','steve'),retryAvailable:true};await sandbox.refreshTeamWork();
assert.match(get('product-revision-heading').textContent,/Повтор доработки · раунд 2/);
assert.match(get('product-revision-reason').textContent,/Первоначальные замечания/);
assert.match(results.textContent,/Бюджет запуска исчерпан/);
assert.equal(submit.disabled,true,'No implicit retry after a budget failure');
assert.equal(posts().length,1);
confirm();assert.equal(submit.disabled,false);
const second=round(2,'changes_requested',{revisionRunId:'rev-2',revisionOutput:'Новый план <literal>',poRunId:'po-2',poOutput:reviseReason('Ещё нужны критерии')});
current=result=review([initial,stopped,second],'steve','steve');await click();await tick();
assert.deepEqual(JSON.parse(posts()[1].body),{clientId:idsForRequests[1],expectedRound:1});
assert.match(summary.textContent,/Китти запросила доработку/);
assert.match(results.textContent,/Первоначальные замечания/);
assert.match(results.textContent,/Новый план <literal>/);
assert.match(results.textContent,/Ещё нужны критерии/);
assert.match(get('product-revision-heading').textContent,/раунд 3/);
assert.match(get('product-revision-reason').textContent,/Ещё нужны критерии/);
assert.equal(consent.checked,false,'A new round must be separately authorized');
assert.equal(submit.disabled,true);
assert.equal(posts().length,2,'No automatic revision after second rejection');
confirm();assert.equal(submit.disabled,false);
networkFailure=true;await click();await tick();
assert.deepEqual(JSON.parse(posts()[2].body),{clientId:idsForRequests[2],expectedRound:2});
assert.match(notice.textContent,/Исход запроса не подтверждён/);
confirm();await click();assert.equal(posts().length,3,'Ambiguous POST cannot be replayed');
assert.equal(consent.disabled,true);
const third=round(3,'running_pm',{revisionRunId:'rev-3',revisionOutput:'Окончательная доработка',poRunId:'po-3',poOutput:JSON.stringify({decision:'approve',reason:'Одобрено после изменений'}),pmRunId:'pm-3'});
current=review([initial,stopped,second,third],'sam','sam');await sandbox.refreshTeamWork();
assert.match(summary.textContent,/Сэм декомпозирует/);
assert.match(route.children.at(-1).textContent,/Сэм.*Работает/);
assert.equal(get('product-revision-panel').hidden,true);
const blockedPm={...third,status:'blocked',error:'Ответ обрезан',pmOutput:'{"tasks":... [сокращено]'};
current=review([initial,stopped,second,blockedPm],'sam','sam');await sandbox.refreshTeamWork();
const pmButton=get('pm-recovery-submit');
assert.equal(get('pm-recovery-panel').hidden,true,'Old server blocked PM is not recoverable');
current={...current,pmRecoveryAvailable:true};await sandbox.refreshTeamWork();
assert.equal(get('pm-recovery-panel').hidden,false);
assert.equal(pmButton.disabled,true,'Missing recovery capability fails closed');
pmCap={...ready,busy:true};await sandbox.refreshTeamWork();pmButton.trigger('click');await tick();assert.equal(posts().length,3);
pmCap=ready;await sandbox.refreshTeamWork();assert.equal(pmButton.disabled,false);
sandbox.mode='offline';await sandbox.refreshTeamWork();pmButton.trigger('click');await tick();assert.equal(posts().length,3);
sandbox.mode='live';await sandbox.refreshTeamWork();
let releasePm;pmGate=new Promise(resolve=>releasePm=resolve);
pmButton.trigger('click');await tick();
assert.deepEqual({...posts()[3],body:JSON.parse(posts()[3].body)},{path:'/api/team-work/'+workId+'/recover-pm',method:'POST',body:{expectedRound:3}});
pmButton.trigger('click');await tick();assert.equal(posts().length,4);
assert.equal(sandbox.teamWorkBusy(),true);
const planned={...third,status:'planned',createdTaskIds:['card-1'],pmOutput:'{"tasks":[...]}'};
pmResult=review([initial,stopped,second,planned],'sam','sam');releasePm();pmGate=null;await tick();await tick();
// Stale GET of the same blocked round after a successful recovery must not remove cards.
assert.match(summary.textContent,/задачи в бэклоге/);
assert.match(results.textContent,/Окончательная доработка/);
assert.match(results.textContent,/Одобрено после изменений/);
assert.match(results.textContent,/Задача из согласованного плана/);
current=review([initial,stopped,second],'steve','steve');await sandbox.refreshTeamWork();
assert.match(summary.textContent,/задачи в бэклоге/);
assert.equal(get('product-revision-panel').hidden,true);
assert.equal(get('pm-recovery-panel').hidden,true);
assert.equal(posts().length,4);
console.log('PASS product revision UI: legacy truthful PM state, new Steve assignment, capability/consent/offline guards, explicit retry after proven failure, bounded round with expectedRound/clientId, immutable outputs, stale GET/unknown outcome safety, explicit same-round PM recovery without provider calls. Mock HTTP only.');
