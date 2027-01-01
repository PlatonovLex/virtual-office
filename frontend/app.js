'use strict';
const $=id=>document.getElementById(id);
const roster=[
 ['kitty','Китти','Product Owner','#d26787','#9d5635',['Приоритизация','Roadmap','Бизнес-приёмка']],
 ['sam','Сэм','Project Manager','#5a9f8a','#604531',['Планирование','Scrum','Управление сроками']],
 ['squirry','Сквирри','System Analyst','#dd9c58','#a55b35',['Требования','Спецификации','Критерии приёмки']],
 ['anna','Анна','Solution Architect','#8b7fc4','#4a3c34',['Архитектура','ADR','Интеграции']],
 ['steve','Стив','Tech Lead','#558ac2','#5a4839',['Технические решения','Review','Качество']],
 ['victor','Виктор','Developer','#5b9d76','#573c2d',['C#','API','Frontend']],
 ['foxy','Фокси','Developer','#ca8165','#a7542e',['C#','TypeScript','Code review']],
 ['luis','Луис','QA Engineer','#d0a54a','#513e32',['Тестирование','Сценарии','Регрессия']]
];
const known=Object.fromEntries(roster.map(r=>[r[0],r]));
const statusLabels={idle:'Свободен',working:'Работает',talking:'Общается',blocked:'Блокировка'};
const taskLabels={backlog:'Бэклог',in_progress:'В работе',review:'Ревью',done:'Готово'}; const transitions={backlog:['backlog','in_progress'],in_progress:['in_progress','review'],review:['review','in_progress','done'],done:['done']};
const priorityLabels={medium:'Обычный',normal:'Обычный',high:'Высокий',low:'Низкий'};
const seats=Object.fromEntries(roster.map((r,i)=>[r[0],{x:106+(i%4)*132,y:i<4?171:359}]));
const eventId=()=>globalThis.crypto?.randomUUID?.()||Date.now()+'-'+Math.random().toString(16).slice(2);
const now=()=>new Date().toISOString();
const demoKey='virtual-office-demo-v1';
let mode='connecting',state={agents:[],tasks:[],messages:[],events:[]},selection=null,seenEvents=new Set(),animations=new Map(),toastTimer,pollBusy=false,firstSnapshot=true;
const contextStates=new Map();
const contextKinds={note:'Заметка',checkpoint:'Контрольная точка',decision:'Решение'};
const queueState={items:null,loading:false,saving:false,error:'',taskId:''};
const queueLabels={pending:'В очереди',running:'Выполняется',completed:'Завершено',blocked:'Блокировка'};
const runtimeState={snapshot:null,supported:null,fresh:false,loading:false,saving:false,error:'',retryAfter:0,handoff:{workItemId:'',expectedFence:null,assigneeId:'',reason:'',conflict:false}};
const claudeRuntimeId='claude-code-sonnet-v1';
const claudeState={busy:'',workItemId:'',fence:null,bindConsent:false,stepConsent:false,boundObserved:false,result:''};
const codexRuntimeId='codex-cli-v1';
const codexState={busy:'',workItemId:'',fence:null,bindConsent:false,stepConsent:false,boundObserved:false,result:''};
const kittyRuntimeId='codex-cli-kitty-v1',samRuntimeId='claude-code-sam-sonnet-v1',victorRuntimeId='codex-cli-victor-v1',foxyRuntimeId='claude-code-foxy-sonnet-v1';
const newLiveState=()=>({busy:'',workItemId:'',fence:null,bindConsent:false,stepConsent:false,boundObserved:false,result:''});
const kittyState=newLiveState(),samState=newLiveState(),victorState=newLiveState(),foxyState=newLiveState();
const liveSlots=[
 {key:'claude',agentId:'steve',runtimeId:claudeRuntimeId,name:'Стив',genitive:'Стива',provider:'Claude Code',state:claudeState},
 {key:'codex',agentId:'anna',runtimeId:codexRuntimeId,name:'Анна',genitive:'Анны',provider:'OpenAI Codex',state:codexState},
 {key:'kitty-codex',agentId:'kitty',runtimeId:kittyRuntimeId,name:'Китти',genitive:'Китти',provider:'OpenAI Codex',state:kittyState},
 {key:'sam-claude',agentId:'sam',runtimeId:samRuntimeId,name:'Сэм',genitive:'Сэма',provider:'Claude Code',state:samState},
 {key:'victor-codex',agentId:'victor',runtimeId:victorRuntimeId,name:'Виктор',genitive:'Виктора',provider:'OpenAI Codex',state:victorState},
 {key:'foxy-claude',agentId:'foxy',runtimeId:foxyRuntimeId,name:'Фокси',genitive:'Фокси',provider:'Claude Code',state:foxyState},
 {key:'luis-codex',agentId:'luis',runtimeId:'codex-cli-luis-v1',name:'Луис',genitive:'Луиса',provider:'OpenAI Codex',state:newLiveState()},
 {key:'squirry-codex',agentId:'squirry',runtimeId:'codex-cli-squirry-v1',name:'Сквирри',genitive:'Сквирри',provider:'OpenAI Codex',state:newLiveState()}
];
function liveSlotForAgent(agent){return liveSlots.find(slot=>slot.agentId===agent?.id&&slot.runtimeId===agent.runtimeId);}
function liveSlotForRuntime(id){return liveSlots.find(slot=>slot.runtimeId===id);}
function liveProviderLabel(id){return liveSlotForRuntime(id)?.provider;}
function teamBusy(){return typeof teamWorkBusy==='function'&&teamWorkBusy();}
function liveRequestBusy(){return liveSlots.some(slot=>slot.state.busy)||teamBusy()||Boolean(runtimeState.snapshot?.runs.some(r=>r.status==='running'&&liveSlotForRuntime(r.runtimeId)));}
function anyLiveBound(){return liveSlots.some(slot=>slotBound(slot));}
const runLabels={running:'Выполняется',succeeded:'Успешно',failed:'Ошибка',quota:'Квота',budget:'Бюджет запуска',timeout:'Тайм-аут',unavailable:'Недоступен',interrupted:'Прерван'};
const canvas=$('office'),ctx=canvas.getContext('2d');ctx.imageSmoothingEnabled=false;
let agentRects=[],hoverBoard=false;
const boardRect={x:626,y:43,w:125,h:76};
function node(tag,cls,text){const el=document.createElement(tag);if(cls)el.className=cls;if(text!==undefined)el.textContent=text;return el;}
function append(parent,...children){for(const child of children){if(child)parent.append(child);}return parent;}
function getAgent(id){return state.agents.find(a=>a.id===id);}
function nameOf(id){return getAgent(id)?.name||known[id]?.[1]||(id==='founder'?'Алексей':id)||'Офис';}
function originLabel(value){return value==='claude-code'?'Claude Code · реальное исполнение':value==='codex-cli'?'OpenAI Codex · реальное исполнение':value==='scripted-demo'?'Демо-сценарий':value==='manual'?'Ручное действие':'Не указан';}
function formatTime(value){if(!value)return '';const d=new Date(value);return Number.isNaN(d.getTime())?'':d.toLocaleTimeString('ru-RU',{hour:'2-digit',minute:'2-digit'});}
function notify(message,error=false){clearTimeout(toastTimer);const el=$('toast');el.className='toast'+(error?' error':'');el.textContent=message;el.hidden=false;toastTimer=setTimeout(()=>el.hidden=true,4200);}
function seedDemo(){const agents=roster.map(r=>({id:r[0],name:r[1],role:r[2],status:'idle',provider:'Демо-сценарий (не подключён AI)',skills:r[5],runtimeId:'demo-preview',contextId:'preview-'+r[0],instructions:'Демонстрационный профиль. Предложения по улучшению процесса передавать Сэму.'}));return {agents,tasks:[{id:'VO-001',title:'Подготовить основу офиса',description:'Локальный запуск и структура проекта.',status:'backlog',assigneeId:'steve',priority:'high'},{id:'VO-002',title:'Описать роли команды',description:'Профили, навыки и обязанности сотрудников.',status:'backlog',assigneeId:'squirry',priority:'medium'},{id:'VO-003',title:'Настроить доску задач',description:'Карточки, назначения и статусы.',status:'backlog',assigneeId:'victor',priority:'medium'}],messages:[],events:[]};}
function loadDemo(){try{const s=JSON.parse(localStorage.getItem(demoKey));if(s&&Array.isArray(s.agents)&&Array.isArray(s.events)&&Array.isArray(s.tasks)&&Array.isArray(s.messages))return s;}catch{}return seedDemo();}
function persistDemo(){try{localStorage.setItem(demoKey,JSON.stringify(state));return true;}catch{return false;}}
function addEvent(type,fromAgentId,toAgentId,text,taskId,origin='manual'){state.events.push({id:eventId(),type,fromAgentId,toAgentId,text,taskId,createdAt:now(),origin});}
function addMessage(fromAgentId,toAgentId,text,taskId,origin='manual'){state.messages.push({id:eventId(),fromAgentId,toAgentId,text,taskId,createdAt:now(),origin});addEvent('message.sent',fromAgentId,toAgentId,text,taskId,origin);}
function syncDemoStatuses(){for(const a of state.agents){const task=state.tasks.find(t=>t.assigneeId===a.id&&['in_progress','review'].includes(t.status));a.status=task?'working':'idle';a.currentTaskId=task?.id||null;}}
function demoStep(){const next=state.tasks.find(t=>t.status==='in_progress')||state.tasks.find(t=>t.status==='review')||state.tasks.find(t=>t.status==='backlog');if(!next){notify('Все демонстрационные задачи завершены');return;}
 if(next.status==='backlog'){next.status='in_progress';addMessage('sam',next.assigneeId,'Начни задачу «'+next.title+'».',next.id,'scripted-demo');}
 else if(next.status==='in_progress'){next.status='review';addMessage(next.assigneeId,'foxy','Прошу проверить результат: '+next.title,next.id,'scripted-demo');}
 else {next.status='done';addMessage('foxy',next.assigneeId,'Демонстрационная проверка завершена: '+next.title,next.id,'scripted-demo');}
 syncDemoStatuses();persistDemo();applySnapshot(state);}
function orderedEvents(){return [...state.events].sort((a,b)=>String(a.createdAt).localeCompare(String(b.createdAt)));}
function applySnapshot(snapshot){if(!snapshot||!['agents','tasks','messages','events'].every(k=>Array.isArray(snapshot[k])))throw new Error('Неверный ответ API');state=snapshot;const unseen=orderedEvents().filter(e=>e.id&&!seenEvents.has(e.id));for(const e of unseen){seenEvents.add(e.id);if(!firstSnapshot&&e.fromAgentId!==e.toAgentId&&seats[e.fromAgentId]&&seats[e.toAgentId])startWalk(e);}
 if(!firstSnapshot && mode==='live' && unseen.length && typeof observeEngineeringTaskEvents==='function') observeEngineeringTaskEvents(unseen);
 firstSnapshot=false;render();}
async function fetchOffice(){const r=await fetch('/api/office',{cache:'no-store',signal:AbortSignal.timeout(3500)});if(!r.ok)throw new Error('HTTP '+r.status);return r.json();}
function updateMode(){
 const el=$('connection'),demoApi=mode==='live'&&state.demoMode===true,bound=liveSlots.filter(slot=>slotBound(slot)),realApi=mode==='live'&&bound.length>0;
 el.className='mode'+(mode==='live'&&(!demoApi||realApi)?' live':mode==='offline'?' offline':'');
 el.textContent=realApi?'API · AI '+bound.filter(slot=>runtimeState.fresh&&slotProvider(slot)?.available===true).length+'/'+bound.length:demoApi?'API · ДЕМО без AI':mode==='live'?'Локальный API':mode==='offline'?'API недоступен':mode==='demo'?'ДЕМО · без AI':'Подключаемся…';
 el.title=mode==='demo'?'Локальная демонстрация. Сообщения и задачи сохраняются в браузере, AI не подключён.':mode==='offline'?'Связь с backend потеряна. Данные последнего снимка; операции отключены.':realApi?bound.map(slot=>slot.name+' — '+slot.provider+(runtimeState.fresh?(slotProvider(slot)?.available?' (доступен)':' (недоступен)'):' (не проверен)')).join('; ')+'. Согласованные этапы работы передаются автоматически. ДЕМО не вызывает AI.':demoApi?(state.runtimeLabel||'Сценарий API; реальный AI не подключён.'):'Состояние локального backend';
 $('step').disabled=mode==='offline'||mode==='connecting'||(mode==='live'&&!demoApi)||realApi||liveRequestBusy();
 $('step').title=realApi?'Старый сценарий отключён после привязки реального сотрудника.':'Сценарное событие; AI не вызывается.';
}
async function connect(){const demo=location.protocol==='file:'||location.port==='4177'||new URLSearchParams(location.search).get('demo')==='1';if(demo){mode='demo';applySnapshot(loadDemo());}else{try{const snapshot=await fetchOffice();mode='live';applySnapshot(snapshot);void refreshRuntime({quiet:true,force:true});}catch{mode='offline';render();}setInterval(poll,2500);}updateMode();}
async function poll(){if(pollBusy)return;pollBusy=true;try{const s=await fetchOffice(),recovered=mode!=='live';mode='live';if(JSON.stringify(s)!==JSON.stringify(state)||recovered)applySnapshot(s);if(selection)void refreshContext(selection,{quiet:true});if($('board-dialog').open||$('runtime-dialog').open)void refreshQueue({quiet:true});void refreshRuntime({quiet:true,force:recovered});}catch{mode='offline';runtimeState.fresh=false;if(selection){renderContext(selection);renderAgentRuns(selection);renderOwnerChat(selection);}if($('board-dialog').open)renderQueue();renderRuntime();}finally{pollBusy=false;updateMode();if(typeof refreshTeamWork==='function')void refreshTeamWork();}}
async function action(path,data,local){if(mode==='demo'){local();persistDemo();applySnapshot(state);return true;}if(mode!=='live'){notify('Backend недоступен. Изменения не отправлены.',true);return false;}
 try{const r=await fetch(path,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(data??{}),signal:AbortSignal.timeout(5000)});if(!r.ok){const response=await r.text();throw new Error(response||'HTTP '+r.status);}const snapshot=await fetchOffice();applySnapshot(snapshot);return true;}catch(e){notify('Не удалось подтвердить изменение: '+String(e.message).slice(0,130),true);return false;}}
function statusDot(status){return node('i','dot '+(status||'idle'));}
function miniAvatar(id){const outer=node('span','mini-person');const cv=node('canvas');cv.width=48;cv.height=48;cv.setAttribute('aria-hidden','true');outer.append(cv);drawSprite(cv.getContext('2d'),24,42,id,false,1);return outer;}
function render(){const derived=state.agents.map(a=>({...a,status:animations.has(a.id)?'talking':a.status}));$('team-count').textContent=derived.length;$('team-small').textContent=derived.length;$('working-count').textContent=derived.filter(a=>a.status==='working'||a.status==='talking').length;$('idle-count').textContent=derived.filter(a=>a.status==='idle').length;$('task-count').textContent=state.tasks.filter(t=>t.status!=='done').length;renderTeam(derived);renderProfile();renderBoard();renderActivities();if($('board-dialog').open)renderQueue();renderRuntime();}
function selectAgent(id){
 if(!getAgent(id))return;
 const previous=selection;selection=id;
 if(previous!==id){profileRunId=null;delete $('profile').dataset.agent;}
 render();const dialog=$('profile-dialog');if(!dialog.open)dialog.showModal();
 void refreshContext(id);void refreshRuntime({quiet:true});
}
function agentBlockReason(a){return a?.status==='blocked'&&typeof a.statusReason==='string'&&a.statusReason.trim()&&a.statusReason.length<=500?a.statusReason:'Требуется решение по задаче. Проверьте состояние работы.';}
function renderTeam(agents){const root=$('team-list');root.replaceChildren();for(const a of agents){const b=node('button','person-row'+(selection===a.id?' selected':''));b.type='button';b.addEventListener('click',()=>selectAgent(a.id));const text=node('span','person-name');append(text,node('strong','',a.name),node('small','',a.role));const status=node('span','person-status');append(status,statusDot(a.status),node('span','',statusLabels[a.status]||a.status));if(a.status==='blocked')status.title=agentBlockReason(a);append(b,miniAvatar(a.id),text,status);root.append(b);}}
function section(label,...kids){const el=node('div','profile-section');append(el,node('h4','',label),...kids);return el;}
function contextState(id){if(!contextStates.has(id))contextStates.set(id,{snapshot:null,loading:false,saving:false,error:'',draft:{kind:'note',text:'',taskId:'',expectedRevision:null},conflict:false});return contextStates.get(id);}
function demoContext(id){const a=getAgent(id);if(!state.contexts||typeof state.contexts!=='object'||Array.isArray(state.contexts))state.contexts={};if(!state.contexts[id])state.contexts[id]={agentId:id,contextId:'preview-'+id,revision:0,entries:[]};return state.contexts[id];}
function isContextSnapshot(v,id){return v&&v.agentId===id&&typeof v.contextId==='string'&&Number.isInteger(v.revision)&&v.revision>=0&&Array.isArray(v.entries);}
function formatMoment(value){if(!value)return '';const d=new Date(value);return Number.isNaN(d.getTime())?'':d.toLocaleString('ru-RU',{day:'2-digit',month:'short',year:'numeric',hour:'2-digit',minute:'2-digit'});}
function contextPath(id){return '/api/agents/'+encodeURIComponent(id)+'/context';}
function acceptContext(id,snapshot){if(!isContextSnapshot(snapshot,id))throw new Error('Некорректный ответ контекста');const c=contextState(id);if(c.snapshot&&snapshot.revision<c.snapshot.revision)return false;const changed=JSON.stringify(c.snapshot)!==JSON.stringify(snapshot)||Boolean(c.error);c.snapshot=snapshot;c.error='';if(!c.draft.text.trim()||c.draft.expectedRevision===null){c.draft.expectedRevision=snapshot.revision;c.conflict=false;}else if(c.draft.expectedRevision!==snapshot.revision)c.conflict=true;return changed;}
async function refreshContext(id,{quiet=false}={}){const c=contextState(id);if(mode==='demo'){// Clone so local mutations never alter a previously observed revision.
  acceptContext(id,JSON.parse(JSON.stringify(demoContext(id))));renderContext(id);return;}
 if(mode!=='live'){renderContext(id);return;}if(c.loading||c.saving)return;c.loading=true;if(!quiet||!c.snapshot)renderContext(id);let changed=false;try{const r=await fetch(contextPath(id),{cache:'no-store',signal:AbortSignal.timeout(4000)});if(!r.ok)throw new Error(r.status===404?'Контекст не найден на сервере.':'Не удалось загрузить контекст (HTTP '+r.status+').');const snapshot=await r.json();changed=acceptContext(id,snapshot);}catch(e){const error=String(e.message||e);changed=c.error!==error;c.error=error;}finally{c.loading=false;if(changed||!quiet||!c.snapshot||c.conflict)renderContext(id);}}
function contextListLabel(kind){return contextKinds[kind]||kind||'Запись';}
function renderContext(id){if(selection!==id)return;const host=$('profile').querySelector('[data-context-agent]');if(!host||host.dataset.contextAgent!==id)return;const c=contextState(id),snapshot=c.snapshot,d=c.draft,active=document.activeElement,focusName=host.contains(active)?active.name:null,start=focusName==='contextText'?active.selectionStart:null,end=focusName==='contextText'?active.selectionEnd:null,priorScroll=host.querySelector('.context-list')?.scrollTop||0;
 const renderKey=JSON.stringify([mode,c.snapshot,c.loading,c.saving,c.error,c.conflict,d.expectedRevision,state.tasks.map(t=>[t.id,t.title])]);if(host.dataset.renderKey===renderKey)return;host.dataset.renderKey=renderKey;
 const pane=host.closest('.employee-pane'),paneScroll=pane?.scrollTop??0;
 host.replaceChildren();const title=node('div','context-heading'),heading=node('h4','','Контекст сотрудника'),refresh=node('button','button text-button','Обновить');refresh.type='button';refresh.setAttribute('aria-label','Обновить контекст '+nameOf(id));refresh.disabled=c.loading||c.saving||mode==='offline'||mode==='connecting';refresh.onclick=()=>void refreshContext(id);append(title,heading,refresh);host.append(title);
 const storage=mode==='demo'?'Локальное демо · только в этом браузере':liveSlotForAgent(getAgent(id))?'SQLite · контекст '+liveSlotForAgent(getAgent(id)).provider:state.demoMode?'SQLite · демо-адаптер':'Серверное хранилище';const source=node('div','context-source');append(source,node('span','context-storage',storage),node('strong','context-revision',snapshot?'Ревизия '+snapshot.revision:'Ревизия —'));host.append(source);
 if(mode==='offline')host.append(node('p','context-warning','Сервер недоступен. Показан последний полученный контекст; запись отключена.'));else if(c.error)host.append(node('p','context-warning',c.error+' Повторите обновление.'));else if(c.loading&&!snapshot)host.append(node('p','context-muted','Загрузка контекста…'));
 if(snapshot){const list=node('div','context-list');list.setAttribute('aria-label','Записи контекста');const entries=[...snapshot.entries].sort((a,b)=>(b.revision??0)-(a.revision??0));if(!entries.length)list.append(node('p','context-muted','Контекст пока пуст. Добавьте заметку, решение или контрольную точку.'));for(const entry of entries){const item=node('article','context-entry'),top=node('div','context-entry-top');append(top,node('strong','context-kind',contextListLabel(entry.kind)),node('span','context-entry-revision','r'+(entry.revision??'—')));const text=node('p','context-entry-text',entry.text),meta=node('div','context-entry-meta');append(meta,node('span','',originLabel(entry.origin)),node('time','',formatMoment(entry.createdAt)));if(entry.taskId){const task=state.tasks.find(t=>t.id===entry.taskId);meta.append(node('span','context-task','Задача: '+(task?.title||entry.taskId)));}append(item,top,text,meta);list.append(item);}host.append(list);list.scrollTop=priorScroll;}
 const form=node('form','context-form');form.setAttribute('aria-label','Новая запись контекста');const typeLabel=node('label','','Тип записи'),kind=node('select');kind.name='contextKind';for(const [k,label] of Object.entries(contextKinds)){const opt=node('option','',label);opt.value=k;kind.append(opt);}kind.value=d.kind;typeLabel.append(kind);
 const taskLabel=node('label','','Связь с задачей'),taskSelect=node('select');taskSelect.name='contextTask';const noTask=node('option','','Без задачи');noTask.value='';taskSelect.append(noTask);for(const task of state.tasks){const opt=node('option','',task.title);opt.value=task.id;taskSelect.append(opt);}if(d.taskId&&!Array.from(taskSelect.options).some(o=>o.value===d.taskId)){const opt=node('option','','Недоступная задача');opt.value=d.taskId;taskSelect.append(opt);}taskSelect.value=d.taskId;taskLabel.append(taskSelect);
 const textLabel=node('label','','Содержание'),textarea=node('textarea');textarea.name='contextText';textarea.maxLength=4000;textarea.required=true;textarea.placeholder='Что важно сохранить для дальнейшей работы?';textarea.value=d.text;textLabel.append(textarea);const controls=node('div','context-fields');append(controls,typeLabel,taskLabel);append(form,controls,textLabel);
 const blocked=!snapshot||mode==='offline'||mode==='connecting'||Boolean(c.error)||c.saving;for(const control of [kind,taskSelect,textarea])control.disabled=blocked;
 const save=node('button','button primary',c.saving?'Запись…':'Записать в контекст');save.type='submit';save.disabled=blocked||c.conflict;form.append(save);
 if(c.conflict&&snapshot){const conflict=node('div','context-warning context-conflict');conflict.setAttribute('role','status');conflict.append(node('p','','Контекст обновился. Проверьте новые записи перед сохранением черновика.'));const accept=node('button','button secondary','Продолжить с ревизии '+snapshot.revision);accept.type='button';accept.disabled=blocked||c.loading;accept.onclick=()=>{d.expectedRevision=snapshot.revision;c.conflict=false;renderContext(id);};conflict.append(accept);host.append(conflict);}
 form.addEventListener('input',()=>{d.kind=kind.value;d.taskId=taskSelect.value;d.text=textarea.value;if(!d.text.trim()&&snapshot){d.expectedRevision=snapshot.revision;if(c.conflict){c.conflict=false;renderContext(id);}}});form.addEventListener('submit',e=>{e.preventDefault();d.kind=kind.value;d.taskId=taskSelect.value;d.text=textarea.value;void saveContext(id);});host.append(form);
 if(focusName){const restored=[kind,taskSelect,textarea].find(el=>el.name===focusName);if(restored&&!restored.disabled){restored.focus({preventScroll:true});if(restored===textarea&&start!==null)textarea.setSelectionRange(start,end);}}if(pane)pane.scrollTop=paneScroll;}
async function saveContext(id){const c=contextState(id),d=c.draft;if(c.saving||c.conflict||!c.snapshot||!d.text.trim())return;if(mode!=='live'&&mode!=='demo'){notify('Сервер недоступен. Контекст не изменён.',true);return;}const data={kind:d.kind,text:d.text.trim(),taskId:d.taskId||null,expectedRevision:d.expectedRevision??c.snapshot.revision};c.saving=true;renderContext(id);let conflict=false,localSaved=true;try{let next;if(mode==='demo'){const stored=demoContext(id);if(stored.revision!==data.expectedRevision){conflict=true;throw new Error('Контекст обновился');}const revision=stored.revision+1;stored.entries.push({id:eventId(),kind:data.kind,text:data.text,taskId:data.taskId,createdAt:now(),origin:'manual',revision});stored.revision=revision;next=JSON.parse(JSON.stringify(stored));localSaved=persistDemo();}else{const response=await fetch(contextPath(id),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(data),signal:AbortSignal.timeout(5000)});if(response.status===409){conflict=true;throw new Error('Контекст обновился');}if(!response.ok)throw new Error('HTTP '+response.status);next=await response.json();}
  if(!isContextSnapshot(next,id))throw new Error('Некорректный ответ сервера');c.draft={kind:'note',text:'',taskId:'',expectedRevision:Math.max(next.revision,c.snapshot.revision)};c.conflict=false;acceptContext(id,next);if(!localSaved)notify('Запись доступна только до закрытия страницы: хранилище браузера недоступно.',true);else notify(mode==='demo'?'Демо-запись добавлена':'Контекст сохранён');}
 catch(e){if(conflict){c.conflict=true;notify('Конфликт ревизий. Черновик сохранён, обновляем контекст.',true);}else notify('Не удалось сохранить контекст: '+String(e.message).slice(0,120),true);}
 finally{c.saving=false;if(conflict)await refreshContext(id);renderContext(id);}}
let profileRunId=null;
const profileTabScroll=new Map();
const profileTabNames=['chat','work','context','dialogues','info'];
function selectProfileTab(tab,{focus=false}={}){
 if(!profileTabNames.includes(tab))return;
 const previous=profileTabNames.find(name=>!$('profile-'+name).hidden);
 if(previous===tab&&!focus)return;
 if(previous)profileTabScroll.set(previous,$('profile-'+previous).scrollTop);
 for(const name of profileTabNames){
  const selected=name===tab,button=$('profile-tab-'+name),panel=$('profile-'+name);
  button.setAttribute('aria-selected',String(selected));button.tabIndex=selected?0:-1;panel.hidden=!selected;
 }
 $('profile-'+tab).scrollTop=profileTabScroll.get(tab)||0;
 if(focus)$('profile-tab-'+tab).focus();
}
// An unchanged region keeps its original DOM, selection, input focus and scroll.
function updateProfileRegion(host,signature,build){
 const key=JSON.stringify(signature);if(host.dataset.renderKey===key)return false;
 const pane=host.closest('.employee-pane'),scroll=pane?.scrollTop??0;
 host.replaceChildren(...build());host.dataset.renderKey=key;
 if(pane&&!pane.hidden)pane.scrollTop=scroll;
 return true;
}

const ownerChatDrafts=new Map(),ownerChatInFlight=new Map(),ownerChatNotices=new Map();
function ownerChatActive(){return (state.ownerChatTurns||[]).some(t=>['pending','running'].includes(t.status));}
function ownerChatReady(id){
 const a=getAgent(id);
 const slot=liveSlotForAgent(a);
 return mode==='live'&&Array.isArray(state.ownerChatTurns)&&Boolean(slot)&&runtimeState.fresh&&slotProvider(slot)?.available===true
  &&!ownerChatInFlight.size&&!ownerChatActive()&&!liveRequestBusy();
}
function renderOwnerChat(id){
 if(selection!==id)return;
 const a=getAgent(id),history=$('owner-chat-history'),composer=$('owner-chat-composer'),consults=$('owner-chat-consultations');
 const turns=(state.ownerChatTurns||[]).filter(t=>t.agentId===id),pending=ownerChatInFlight.get(id),notice=ownerChatNotices.get(id)||'';
 const slot=liveSlotForAgent(a),available=Boolean(slot)&&Array.isArray(state.ownerChatTurns);
 const pane=$('profile-chat'),nearBottom=pane.scrollHeight-pane.clientHeight-pane.scrollTop<100;
 const changed=updateProfileRegion(history,[id,turns,pending],()=>{
  const list=node('div','owner-chat-lines');list.setAttribute('aria-label','Переписка с '+a.name);
  if(!turns.length&&!pending)list.append(node('div','owner-chat-empty',available?(id==='kitty'?'Что стоит изменить в офисе? Обсудите с Китти, кому поможет новая функция и какой результат нужен.':'Начните разговор с '+a.name+'.'):'У сотрудника пока нет подключённого AI для разговора.'));
  function bubble(text,from,time,reply=false,status=''){
   const box=node('article','owner-chat-bubble '+(reply?'from-agent':'from-owner')),meta=node('div','owner-chat-meta');
   append(meta,node('strong','',from),node('time','',formatTime(time)));box.append(meta);
   if(reply&&text)box.append(renderResultDocument(text));else if(text)box.append(node('p','owner-chat-text',text));
   if(status)box.append(node('p','owner-chat-status',status));list.append(box);
  }
  for(const t of turns){
   bubble(t.text,'Вы',t.createdAt);
   if(t.status==='succeeded'&&t.reply)bubble(t.reply,a.name,t.finishedAt,true);
   else if(['running','pending'].includes(t.status))bubble('',a.name,null,true,'Думает…');
   else bubble('',a.name,t.finishedAt,true,t.error||'Ответ не получен. Повторите только новым сообщением.');
  }
  if(pending&&!turns.some(t=>t.id===pending.id)){bubble(pending.text,'Вы',pending.createdAt);bubble('',a.name,null,true,'Отправка…');}
  return [list];
 });
 const matching=(state.consultations||[]).filter(c=>c.fromAgentId===id&&turns.some(t=>t.runId===c.sourceRunId)&&['proposed','awaiting_reply','answered'].includes(c.status));
 updateProfileRegion(consults,[matching,id],()=>{
  if(!matching.length)return [];
  const item=matching.at(-1),block=node('div','owner-chat-consult');
  append(block,node('strong','',item.status==='answered'?'Ответ коллеги получен':item.status==='proposed'?'Нужна консультация '+nameOf(item.toAgentId):'Ожидается ответ '+nameOf(item.toAgentId)));
  block.append(node('p','',item.status==='answered'?item.replyText||'Ответ сохранён в контексте.':item.question));
  const btn=node('button','button secondary','Открыть консультацию');btn.type='button';btn.onclick=()=>selectProfileTab('dialogues',{focus:true});block.append(btn);
  return [block];
 });
 if(!composer.firstChild){
  const form=node('form','owner-chat-form'),input=node('textarea'),hint=node('p','owner-chat-hint'),send=node('button','button primary','Отправить');
  input.name='ownerMessage';input.maxLength=3000;input.rows=3;input.placeholder=id==='kitty'?'Какую функцию обсудим?':'Напишите сообщение…';input.required=true;input.setAttribute('aria-label','Сообщение сотруднику');
  send.type='submit';const controls=node('div','owner-chat-controls');append(controls,hint,send);append(form,input,controls);composer.append(form);
  input.addEventListener('input',()=>{ownerChatDrafts.set(id,input.value);send.disabled=!ownerChatReady(id)||!input.value.trim();});
  input.addEventListener('keydown',e=>{if(e.key==='Enter'&&!e.shiftKey&&!e.isComposing){e.preventDefault();if(!send.disabled)form.requestSubmit();}});
  form.addEventListener('submit',e=>{e.preventDefault();void sendOwnerChat(id);});
 }
 const input=composer.querySelector('textarea'),send=composer.querySelector('button'),hint=composer.querySelector('.owner-chat-hint'),draft=ownerChatDrafts.get(id)||'';
 if(input.value!==draft)input.value=draft;
 input.disabled=!available||mode!=='live'||Boolean(pending);
 send.disabled=!ownerChatReady(id)||!draft.trim();
 send.textContent=pending?'Ожидаем ответ…':'Отправить';
 hint.textContent=notice||(!available?(Array.isArray(state.ownerChatTurns)?'Этот сотрудник ещё не подключён к AI.':'Чат станет доступен после обновления сервера.'):!runtimeState.fresh||slotProvider(slot)?.available!==true?'Отправка недоступна: сервер не подтвердил готовность '+slot.provider+'.':'Отправка вызывает '+slot.provider+' и может расходовать лимит подписки. '+(slot.agentId==='victor'?'Пока только текстовый ответ, без изменения файлов и Git. ':'')+'Enter — отправить, Shift+Enter — новая строка.');
 if(changed&&nearBottom&&!pane.hidden)pane.scrollTop=pane.scrollHeight;
}
async function sendOwnerChat(id){
 const message=(ownerChatDrafts.get(id)||'').trim();if(!message||!ownerChatReady(id)||message.length>3000)return false;
 const clientTurnId=crypto.randomUUID(),localId=clientTurnId.replaceAll('-','');
 ownerChatInFlight.set(id,{id:localId,text:message,createdAt:new Date().toISOString()});ownerChatNotices.delete(id);ownerChatDrafts.set(id,'');
 renderOwnerChat(id);renderRuntime();
 let accepted=false,definitelyRejected=false;
 try{
  const response=await fetch('/api/chat/'+encodeURIComponent(id),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({clientTurnId,text:message}),signal:AbortSignal.timeout(100000)});
  if(!response.ok){definitelyRejected=response.status>=400&&response.status<500;const error=await response.json().catch(()=>({}));throw Error(error.error||('HTTP '+response.status));}
  const turn=await response.json();
  if(turn.id!==localId||turn.agentId!==id)throw Error('Ответ сервера не подтверждён.');
  accepted=true;
  if(Array.isArray(state.ownerChatTurns)){const pos=state.ownerChatTurns.findIndex(t=>t.id===turn.id);if(pos<0)state.ownerChatTurns.push(turn);else state.ownerChatTurns[pos]=turn;}
 }catch(error){
  if(definitelyRejected){ownerChatDrafts.set(id,message);ownerChatNotices.set(id,String(error.message));}
  else ownerChatNotices.set(id,'Не удалось подтвердить ответ. История обновится с сервера; не отправляйте сообщение повторно автоматически.');
 }finally{
  ownerChatInFlight.delete(id);try{await poll();}catch{};renderOwnerChat(id);renderRuntime();
 }
 return accepted;
}
function renderProfile(){
 const root=$('profile'),a=getAgent(selection);if(!a)return;
 const identity=$('profile-identity'),currentHost=$('profile-current'),runs=$('profile-runs'),context=$('profile-context-host'),messages=$('profile-messages'),composer=$('profile-composer'),details=$('profile-details'),consultations=$('profile-consultations');
 const newPerson=root.dataset.agent!==a.id;
 if(newPerson){
  root.dataset.agent=a.id;profileRunId=null;
  for(const host of [identity,currentHost,runs,context,messages,composer,details,consultations,$('owner-chat-history'),$('owner-chat-consultations'),$('owner-chat-composer')]){delete host.dataset.renderKey;host.replaceChildren();}
  runs.dataset.runtimeAgent=a.id;context.dataset.contextAgent=a.id;
  selectProfileTab('chat');profileTabScroll.clear();for(const tab of profileTabNames)$('profile-'+tab).scrollTop=0;
 }
 const status=animations.has(a.id)?'talking':a.status;
 updateProfileRegion(identity,[a.id,a.name,a.role,a.provider,a.model,a.runtimeId,status],()=>{
  const title=node('h2','',a.name);title.id='profile-title';
  const description=node('div','employee-meta');append(description,node('span','',a.role),node('span','employee-provider',a.provider||'AI не настроен'));
  if(a.model)description.append(node('span','',a.model));
  const main=node('div','employee-name');append(main,title,description);
  const badge=node('span','employee-status');append(badge,statusDot(status),node('span','',statusLabels[status]||status));
  return [miniAvatar(a.id),main,badge];
 });
 const current=state.tasks.find(t=>t.id===a.currentTaskId)||state.tasks.find(t=>t.assigneeId===a.id&&['in_progress','review'].includes(t.status));
 const activeTasks=state.tasks.filter(t=>t.assigneeId===a.id&&['in_progress','review'].includes(t.status));
 const blockReason=status==='blocked'?agentBlockReason(a):null;
 updateProfileRegion(currentHost,[current||null,activeTasks.length,blockReason,mode],()=>{
  if(!current)return blockReason?[node('p','employee-block-reason',blockReason)]:[node('p','employee-current-idle','Текущая задача: нет активной задачи')];
  const card=node('article','employee-current'),top=node('div','employee-current-top');
  append(top,node('span','employee-kicker','Текущая задача'),current?node('span','work-status',taskLabels[current.status]||current.status):null);card.append(top);
  card.append(node('strong','employee-task-title',current?.title||'Нет активной задачи'));
  if(blockReason){card.append(node('p','employee-block-reason',blockReason));
   if(current.projectId&&typeof openEngineeringTask==='function'){const open=node('button','button secondary','Посмотреть ход доработки');open.type='button';open.disabled=mode!=='live';open.addEventListener('click',()=>void openEngineeringTask(current.id,current.title));card.append(open);}}
  if(current?.description){const disclosure=node('details','employee-description');append(disclosure,node('summary','','Описание задачи'),node('p','',current.description));card.append(disclosure);}
  if(activeTasks.length>1)card.append(node('p','context-muted','Других активных задач: '+(activeTasks.length-1)));
  return [card];
 });
 renderAgentRuns(a.id);renderContext(a.id);renderOwnerChat(a.id);
 const history=state.messages.filter(m=>m.fromAgentId===a.id||m.toAgentId===a.id);
 updateProfileRegion(messages,history,()=>{
  const list=node('div','dialog-lines');
  if(!history.length)list.append(node('p','employee-empty','Диалогов пока нет.'));
  for(const m of history){
   const item=node('article','message');append(item,node('strong','',nameOf(m.fromAgentId)+' → '+nameOf(m.toAgentId)),node('p','',m.text),node('time','',originLabel(m.origin)+' · '+formatTime(m.createdAt)));list.append(item);
  }
  return [node('h3','employee-section-title','Диалоги с коллегами'),list];
 });
 if(newPerson||!composer.firstChild){
  const form=node('form','chat-form');append(form,node('h3','employee-section-title','Сообщение коллеге'),node('p','context-muted','Ручное сообщение от имени сотрудника. Не вызывает AI.'));
  const label=node('label','','Получатель'),select=node('select');select.name='recipient';
  for(const other of state.agents.filter(x=>x.id!==a.id)){const opt=node('option','',other.name);opt.value=other.id;select.append(opt);}
  label.append(select);const msg=node('textarea');msg.name='message';msg.required=true;msg.placeholder='Текст сообщения';const send=node('button','button primary','Отправить');send.type='submit';form.append(label,msg,send);
  form.addEventListener('submit',async e=>{e.preventDefault();const text=msg.value.trim();if(!text)return;const taskId=getAgent(a.id)?.currentTaskId||null;const data={fromAgentId:a.id,toAgentId:select.value,text,taskId};if(await action('/api/messages',data,()=>addMessage(a.id,select.value,text,taskId))){if(selection===a.id&&msg.value.trim()===text)msg.value='';notify('Сообщение отправлено');}});
  composer.append(form);
 }
 updateProfileRegion(details,[a.provider,a.model,a.runtimeId,a.contextId,a.instructions,a.skills],()=>{
  const runtime=node('div','employee-info-lines');
  for(const [label,value] of [['Провайдер',a.provider||'Не настроен'],['Модель',a.model],['Runtime',a.runtimeId],['Контекст',a.contextId]])if(value){const row=node('div','employee-info-row');append(row,node('span','',label),node('strong','',value));runtime.append(row);}
  const skills=node('div','skill-list');for(const skill of a.skills||[])skills.append(node('span','skill',typeof skill==='string'?skill:skill.name||'Навык'));
  return [section('AI / Runtime',runtime),a.instructions?section('Инструкции',node('p','employee-prose',a.instructions)):section('Инструкции',node('p','context-muted','Инструкции не указаны.')),section('Навыки',skills)];
 });
}
function renderAcceptance(card,q){
 const step=q?.acceptance?.at(-1);
 if(!step||q.changedHead||q.status!=='passed')return;
 const labels={queued:'в очереди',running:'проверяет',waiting:'ожидает запуска',blocked:'приёмка остановлена',
  changes_requested:'нужны изменения',hold:'слияние отложено',ready:'приёмка пройдена'};
 if(step.status==='ready'&&q.merge?.status==='merged'&&/^[0-9a-f]{40}$/.test(q.merge.mergeSha)){
  card.append(node('strong','task-engineering-info','В main · '+q.merge.mergeSha.slice(0,8)));
  return;
 }
 if(step.status==='ready'&&q.merge?.reason){
  card.append(node('p','context-muted',q.merge.reason));
  return;
 }
 const label=labels[step.status];
 if(label)card.append(node('p','task-engineering-info',nameOf(step.employee)+' · '+label+' · '+q.commitSha.slice(0,8)));
}
function renderQaCard(card,task){
 const q=task.codeQa;
 const labels={waiting:'Ожидает запуска',queued:'Сверка с GitHub',running:'Идёт проверка',passed:'QA пройдено',defect:'Найден дефект',inconclusive:'Недостаточно данных',blocked:'QA остановлено'};
 const summary=q.changedHead?'Новая ревизия требует ревью и QA':labels[q.status];
 card.append(node('strong','',summary+' · '+q.commitSha.slice(0,8)));
 renderAcceptance(card,q);
 if(q.error&&!q.changedHead)card.append(node('p','context-muted',q.error));
 const open=node('button','button secondary','Открыть QA · PR #'+q.prNumber);
 open.type='button';open.onclick=()=>void openEngineeringTask(q.taskId,state.tasks.find(t=>t.id===q.taskId)?.title||task.title);
 card.append(open);
}
function renderBoard(){const select=$('task-form').elements.assigneeId,selected=select.value;select.replaceChildren();for(const a of state.agents){const opt=node('option','',a.name);opt.value=a.id;select.append(opt);}if(selected&&Array.from(select.options).some(o=>o.value===selected))select.value=selected;const root=$('board-columns');root.replaceChildren();for(const [status,label] of Object.entries(taskLabels)){const items=state.tasks.filter(t=>t.status===status),column=node('section','board-column'),h=node('h3','',label);h.append(node('span','',items.length));column.append(h);for(const task of items){const card=node('article','task-card');append(card,node('h4','',task.title),node('p','',task.description||''));const meta=node('div','task-meta');append(meta,node('span','pill',nameOf(task.assigneeId)),node('span','pill',priorityLabels[task.priority]||task.priority||'Обычный'));card.append(meta);if(task.codeQa)renderQaCard(card,task);else if(!task.projectId&&mode==='live'&&typeof renderEngineeringTaskBind==='function')renderEngineeringTaskBind(card,task);if(task.projectId){renderAcceptance(card,state.tasks.find(t=>t.codeQa?.taskId===task.id&&!t.codeQa.changedHead)?.codeQa);const project=node('div','task-engineering'),info=node('div','task-engineering-info');append(info,node('span','pill',task.projectId),node('span','context-muted',typeof engineeringWorkspaceLabel==='function'?engineeringWorkspaceLabel(task.workspaceState):'Инженерная задача'));const workspace=node('button','button secondary','Рабочая копия');workspace.type='button';workspace.disabled=mode!=='live'||typeof openEngineeringTask!=='function';workspace.onclick=()=>void openEngineeringTask(task.id,task.title);append(project,info,workspace);card.append(project);}if(task.teamWorkId){const details=node('div','task-engineering'),info=node('div','task-engineering-info');append(info,node('span','pill','Совместная работа'),node('span','context-muted',typeof teamWorkStatusLabel==='function'?teamWorkStatusLabel(task.teamWorkStatus):'Сценарий команды'));const open=node('button','button secondary','Ход работы');open.type='button';open.disabled=typeof openTeamWorkDetail!=='function';open.onclick=()=>void openTeamWorkDetail(task.teamWorkId);append(details,info,open);card.append(details);}const dropdown=node('select');dropdown.setAttribute('aria-label','Статус задачи '+task.title);const allowed=(transitions[status]||[status]).filter(s=>!task.projectId||s!=="done"||status==="done");for(const s of allowed){const opt=node('option','',taskLabels[s]||s);opt.value=s;dropdown.append(opt);}dropdown.disabled=Boolean(task.teamWorkId||task.codeQa)||allowed.length===1;dropdown.value=status;dropdown.addEventListener('change',async()=>{const next=dropdown.value;if(next===status)return;if(!await action('/api/tasks/'+encodeURIComponent(task.id)+'/status',{status:next},()=>{task.status=next;syncDemoStatuses();addEvent('task.status',null,task.assigneeId,'Статус «'+task.title+'»: '+taskLabels[next],task.id);})){dropdown.value=status;}});card.append(dropdown);column.append(card);}root.append(column);}}
function renderActivities(){const events=orderedEvents().reverse();for(const [id,items] of [['activity-preview',events.slice(0,4)],['activity-full',events]]){const root=$(id);root.replaceChildren();if(!items.length){root.append(node('p','empty-line','Пока нет событий. Запустите демо-сценарий или создайте задачу.'));continue;}for(const e of items){const row=node('div','event-row'),mark=node('span','event-mark',e.type?.includes('message')?'↔':'▤'),body=node('div','event-content');append(body,node('strong','',(e.fromAgentId?nameOf(e.fromAgentId):'Founder / UI')+(e.toAgentId?' → '+nameOf(e.toAgentId):'')),node('p','',e.text||e.type),node('p','',originLabel(e.origin)));append(row,mark,body,node('time','',formatTime(e.createdAt)));root.append(row);}}}
async function refreshQueue({quiet=false}={}){if(mode!=='live'||queueState.loading||queueState.saving)return;queueState.loading=true;if(!quiet||!queueState.items)renderQueue();let changed=false;try{const r=await fetch('/api/work-items',{cache:'no-store',signal:AbortSignal.timeout(4000)});if(!r.ok)throw new Error('Очередь недоступна (HTTP '+r.status+').');const items=await r.json();if(!Array.isArray(items))throw new Error('Некорректный ответ очереди');changed=JSON.stringify(queueState.items)!==JSON.stringify(items)||Boolean(queueState.error);queueState.items=items;queueState.error='';}catch(e){const msg=String(e.message||e);changed=queueState.error!==msg;queueState.error=msg;}finally{queueState.loading=false;if(changed||!quiet||!queueState.items)renderQueue();if($('runtime-dialog').open){renderHandoff();for(const slot of liveSlots)renderLiveSlot(slot);}}}
function renderQueue(){const host=$('work-queue'),q=queueState,priorScroll=host.querySelector('.queue-list')?.scrollTop||0,keepFocus=host.contains(document.activeElement)&&document.activeElement.name==='queueTask';host.replaceChildren();const header=node('div','queue-heading'),title=node('div');append(title,node('h3','','Очередь исполнения'),node('p','','Очередь исполнения отделена от статусов задач. ДЕМО-воркер может обработать очередь только после явного запуска; внешние AI не запускаются.'));const refresh=node('button','button secondary','Обновить');refresh.type='button';refresh.disabled=mode!=='live'||q.loading||q.saving;refresh.onclick=()=>void refreshQueue();append(header,title,refresh);host.append(header);
 if(mode==='demo'){host.append(node('p','queue-empty','В локальном демо очередь исполнения недоступна. Подключите backend для работы с постоянной очередью.'));return;}
 if(mode==='offline')host.append(node('p','context-warning','Backend недоступен. Новые рабочие элементы не могут быть созданы.'));else if(q.error)host.append(node('p','context-warning',q.error));else if(q.loading&&!q.items)host.append(node('p','queue-empty','Загрузка очереди…'));
 if(q.items){const items=[...q.items].sort((a,b)=>String(b.updatedAt).localeCompare(String(a.updatedAt)));const list=node('div','queue-list');if(!items.length)list.append(node('p','queue-empty','Очередь пуста.'));for(const item of items){const task=state.tasks.find(t=>t.id===item.taskId),row=node('article','queue-row'),body=node('div','queue-main');append(body,node('strong','',task?.title||item.taskId),node('p','',nameOf(item.assigneeId)+(item.updatedAt?' · '+formatMoment(item.updatedAt):'')));if(item.note)body.append(node('p','queue-note',item.note));append(row,body,node('span','queue-badge '+(Object.keys(queueLabels).includes(item.status)?item.status:''),queueLabels[item.status]||item.status));list.append(row);}host.append(list);list.scrollTop=priorScroll;}
 const enqueued=new Set((q.items||[]).map(x=>x.taskId));const tasks=state.tasks.filter(t=>t.status!=='done'&&!t.projectId&&!t.teamWorkId&&!t.codeQa&&!enqueued.has(t.id));const form=node('form','queue-form'),label=node('label','','Задача'),select=node('select');select.name='queueTask';const placeholder=node('option','','Выберите задачу');placeholder.value='';select.append(placeholder);for(const t of tasks){const opt=node('option','',t.title+' · '+nameOf(t.assigneeId));opt.value=t.id;select.append(opt);}if(tasks.some(t=>t.id===q.taskId))select.value=q.taskId;else q.taskId='';select.required=true;select.disabled=mode!=='live'||q.saving||!q.items||Boolean(q.error);select.onchange=()=>{q.taskId=select.value;button.disabled=select.disabled||!q.taskId;};label.append(select);const button=node('button','button secondary',q.saving?'Постановка…':'Поставить в очередь');button.type='submit';button.disabled=select.disabled||!q.taskId;append(form,label,button);form.onsubmit=e=>{e.preventDefault();void enqueueTask();};host.append(form);if(keepFocus&&!select.disabled)select.focus({preventScroll:true});}
async function enqueueTask(){const q=queueState;if(mode!=='live'||q.saving||!q.taskId)return;const id=q.taskId;q.saving=true;renderQueue();try{const r=await fetch('/api/work-items',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({taskId:id}),signal:AbortSignal.timeout(5000)});if(!r.ok)throw new Error('HTTP '+r.status);q.taskId='';notify('Задача поставлена в очередь. Внешний AI не запущен.');}catch(e){notify('Не удалось поставить задачу в очередь: '+String(e.message).slice(0,100),true);}finally{q.saving=false;await refreshQueue();renderQueue();}}
function isRuntimeSnapshot(s){return Boolean(s&&typeof s.enabled==='boolean'&&typeof s.mode==='string'&&Array.isArray(s.runs)&&Array.isArray(s.providers)&&s.runs.every(r=>r&&typeof r.id==='string'&&typeof r.agentId==='string'&&typeof r.status==='string')&&s.providers.every(p=>p&&typeof p.id==='string'&&typeof p.isSimulation==='boolean'&&typeof p.available==='boolean'));}
function runtimeApiReady(){return mode==='live'&&state.demoMode===true&&runtimeState.supported===true&&runtimeState.fresh&&runtimeState.snapshot?.mode==='demo'&&!runtimeState.saving&&!runtimeState.loading;}
function runtimeDemoReady(){return runtimeApiReady()&&!ownerChatInFlight.size&&!ownerChatActive()&&!liveRequestBusy();}
function demoAdapterAvailable(){return Boolean(runtimeState.snapshot?.providers.some(p=>p.isSimulation&&p.available));}
function canRuntimeAction(kind){if(!runtimeDemoReady())return false;const enabled=runtimeState.snapshot.enabled;if(kind==='stop')return enabled;if(!demoAdapterAvailable())return false;return kind==='scenario'?(!liveSlots.some(slot=>['kitty','sam','victor','foxy'].includes(slot.agentId)&&slotBound(slot))):(!enabled&&(kind==='start'||kind==='step'));}
async function refreshRuntime({quiet=false,force=false}={}){
 const r=runtimeState;if(mode!=='live'||r.loading||r.saving||(!force&&Date.now()<r.retryAfter))return;
 r.loading=true;if(!quiet){renderRuntime();if(selection)renderAgentRuns(selection);}
 try{const response=await fetch('/api/runtime',{cache:'no-store',signal:AbortSignal.timeout(4000)});if(response.status===404||response.status===405){r.supported=false;r.fresh=false;r.retryAfter=Date.now()+15000;r.error='Этот сервер ещё не поддерживает оркестратор.';return;}if(!response.ok)throw new Error('HTTP '+response.status);const snapshot=await response.json();if(!isRuntimeSnapshot(snapshot))throw new Error('Некорректный ответ runtime API');if(mode!=='live')return;r.snapshot=snapshot;r.supported=true;r.fresh=true;r.error='';r.retryAfter=0;}
 catch(e){r.fresh=false;r.error='Не удалось получить состояние исполнения: '+String(e.message||e).slice(0,120);}
 finally{r.loading=false;renderRuntime();if(selection){renderAgentRuns(selection);renderOwnerChat(selection);}}
}
async function performRuntimeAction(kind){
 if(!canRuntimeAction(kind))return false;const r=runtimeState,paths={start:'start',stop:'stop',step:'step',scenario:'demo-scenario'};
 r.saving=true;renderRuntime();let success=false;
 try{const response=await fetch('/api/runtime/'+paths[kind],{method:'POST',headers:{'Content-Type':'application/json'},body:'{}',signal:AbortSignal.timeout(15000)});if(!response.ok)throw new Error('HTTP '+response.status);success=true;
  const notices={start:'ДЕМО-воркер запущен. Внешние AI не используются.',stop:'Новые демо-запуски остановлены. Активные могут завершиться.',step:'Команда одного демо-запуска обработана. См. журнал.',scenario:'Демонстрационная задача создана. См. очередь.'};
  if(kind==='step'){const result=await response.json().catch(()=>null);if(result?.run===null)notices.step='Нет доступной работы в очереди.';}notify(notices[kind]);
 }catch(e){notify('Команда исполнения не подтверждена: '+String(e.message||e).slice(0,120),true);}
 finally{r.saving=false;r.fresh=false;await refreshRuntime({force:true});if(mode==='live'){void poll();void refreshQueue();}renderRuntime();}
 return success;
}
function runtimeStatusText(){const r=runtimeState;if(mode==='demo')return 'Локальное демо';if(mode!=='live')return 'API недоступен';if(r.supported===false)return 'Версия API';if(!r.fresh)return r.loading?'Загрузка…':'Не подтверждён';if(r.snapshot.mode!=='demo'||state.demoMode!==true)return 'Внешний режим';return r.snapshot.enabled?'ДЕМО работает':'Остановлен';}
function runtimeExplanation(){const r=runtimeState;if(mode==='demo')return 'В браузерном демо нет сохранённых серверных запусков; управление отключено.';if(mode!=='live')return 'Нет связи с сервером. Действия отключены; ранее полученный журнал может быть устаревшим.';if(r.supported===false)return r.error;if(r.error)return r.error+' Действия отключены.';if(!r.fresh||r.loading)return 'Ожидается подтверждение состояния сервера.';if(r.snapshot.mode!=='demo'||state.demoMode!==true)return 'Внешнее исполнение из этого интерфейса не запускается.';if(!demoAdapterAvailable())return 'Доступный демо-адаптер не найден.';return r.snapshot.enabled?'ДЕМО обрабатывает очередь. Остановка не прерывает уже активный запуск.':'ДЕМО не обрабатывает очередь автоматически.';}
function newestRuns(items){return [...items].sort((a,b)=>String(b.createdAt||'').localeCompare(String(a.createdAt||''))||String(b.id).localeCompare(String(a.id)));}
function renderRunCard(run,{compact=false}={}){
 const card=node('article','runtime-run'),header=node('div','runtime-run-header'),title=node('strong','',state.tasks.find(t=>t.id===run.taskId)?.title||run.taskId||'Рабочий элемент'),kind=run.status==='running'?'running':run.status==='succeeded'?'completed':'blocked';
 append(header,title,node('span','queue-badge '+kind,runLabels[run.status]||run.status));card.append(header);
 const provider=runtimeState.snapshot?.providers.find(p=>p.id===run.runtimeId),meta=[compact?'':nameOf(run.agentId),run.runtimeId,liveProviderLabel(run.runtimeId)?liveProviderLabel(run.runtimeId)+' · реальный запуск':provider?(provider.isSimulation?'ДЕМО':'Внешний адаптер'):'Тип адаптера неизвестен',Number.isInteger(run.attempt)?'Попытка '+run.attempt:'',Number.isInteger(run.fence)?'Ревизия '+run.fence:'',formatMoment(run.createdAt)].filter(Boolean);
 card.append(node('p','runtime-run-meta',meta.join(' · ')));
 if(run.finishedAt)card.append(node('p','runtime-run-meta','Завершён: '+formatMoment(run.finishedAt)));
 if(run.sessionRef&&!liveSlotForRuntime(run.runtimeId))card.append(node('p','runtime-run-meta','Ссылка на сессию сохранена'));
 if(run.error)card.append(node('p','runtime-run-error',String(run.error)));
 if(run.output)card.append(node('p','runtime-run-result',typeof run.output==='string'?run.output:JSON.stringify(run.output)));
 return card;
}
/* Render the common Markdown elements of a model response using textContent only.
   Raw output remains available via Copy; HTML, links and scripts are never interpreted. */
function appendResultInline(parent,text){
 const pattern=/(`[^`\n]+`|\*\*[^*\n]+\*\*|__[^_\n]+__)/g;
 let at=0;for(const match of text.matchAll(pattern)){
  if(match.index>at)parent.append(document.createTextNode(text.slice(at,match.index)));
  const token=match[0],code=token.charCodeAt(0)===96;
  parent.append(node(code?'code':'strong','',code?token.slice(1,-1):token.slice(2,-2)));at=match.index+token.length;
 }
 if(at<text.length)parent.append(document.createTextNode(text.slice(at)));
 return parent;
}
function renderResultDocument(text){
 const doc=node('div','runtime-run-result employee-markdown'),lines=text.split(/\r?\n/);
 let paragraph=[],list=null;
 const flush=()=>{if(paragraph.length){doc.append(appendResultInline(node('p'),paragraph.join('\n')));paragraph=[];}list=null;};
 for(let i=0;i<lines.length;i++){
  const line=lines[i];
  if(/^\s*(?:`{3,}|~{3,})/.test(line)){
   flush();const fence=line.trim()[0],code=[];
   while(i+1<lines.length){const next=lines[++i];if(next.trim().startsWith(fence.repeat(3)))break;code.push(next);}
   const pre=node('pre');pre.append(node('code','',code.join('\n')));doc.append(pre);continue;
  }
  const cells=value=>value.trim().replace(/^\|/,'').replace(/\|$/,'').split(/(?<!\\)\|/).map(x=>x.trim().replace(/\\\|/g,'|'));
  if(line.includes('|')&&i+1<lines.length&&lines[i+1].includes('|')){
   const header=cells(line),separator=cells(lines[i+1]);
   if(header.length>1&&separator.length===header.length&&separator.every(x=>/^:?-{3,}:?$/.test(x))){
    flush();const table=node('table','employee-result-table'),thead=node('thead'),tr=node('tr');
    for(const col of header)tr.append(appendResultInline(node('th'),col));
    thead.append(tr);table.append(thead);const tbody=node('tbody');i++;
    while(i+1<lines.length&&lines[i+1].includes('|')){
     const row=cells(lines[i+1]);if(row.length!==header.length)break;i++;
     const tr=node('tr');for(const col of row)tr.append(appendResultInline(node('td'),col));tbody.append(tr);
    }
    table.append(tbody);doc.append(table);continue;
   }
  }
  const heading=line.match(/^\s*(#{1,6})\s+(.+)$/);
  if(heading){flush();doc.append(appendResultInline(node('h'+Math.min(6,heading[1].length+2)),heading[2]));continue;}
  if(/^\s*(?:-{3,}|\*{3,}|_{3,})\s*$/.test(line)){flush();doc.append(node('hr'));continue;}
  const item=line.match(/^(\s*)([-+*]|\d+[.)])\s+(.*)$/);
  if(item){
   if(paragraph.length)flush();
   const ordered=/^\d/.test(item[2]),tag=ordered?'ol':'ul';
   if(!list||list.tagName.toLowerCase()!==tag){list=node(tag);if(ordered)list.start=parseInt(item[2],10);doc.append(list);}
   const li=appendResultInline(node('li'),item[3]);if(item[1].length)li.style.marginInlineStart=Math.min(item[1].length*6,48)+'px';list.append(li);continue;
  }
  if(!line.trim()){flush();continue;}
  list=null;paragraph.push(line);
 }
 flush();return doc;
}
function selectedProfileRun(runs,selectedId){
 return runs.find(r=>r.id===selectedId)||runs[0]||null;
}
const consultationDrafts=new Map();
let consultationBusy=false;
async function consultationAction(path,body){
 if(consultationBusy||mode!=='live')return false;
 consultationBusy=true;
 try{return await action(path,body,()=>{});}
 finally{consultationBusy=false;if(selection)renderAgentRuns(selection);}
}
function renderConsultations(id,run){
 const host=$('profile-consultations'),link=$('profile-consultation-link');
 if(!Array.isArray(state.consultations)){host.hidden=true;link.hidden=true;return;}
 const items=state.consultations.filter(c=>c.fromAgentId===id||c.toAgentId===id);
 const canPropose=run?.status==='succeeded'&&!state.consultations.some(c=>c.sourceRunId===run.id||c.replyWorkItemId===run.workItemId);
 host.hidden=!items.length&&!canPropose;
 link.hidden=host.hidden;const pending=items.filter(c=>c.fromAgentId===id&&c.status==='proposed').length;
 const linkLabel=pending?'Консультации: ожидают решения ('+pending+')':items.length?'Консультации ('+items.length+')':'Запросить консультацию';
 if(link.textContent!==linkLabel)link.textContent=linkLabel;link.onclick=()=>selectProfileTab('dialogues',{focus:true});
 if(host.hidden)return;
 const demoReplyReady=canRuntimeAction('step');
 updateProfileRegion(host,[items,run?.id,canPropose,mode,consultationBusy,demoReplyReady,state.agents.map(a=>a.runtimeId)],()=>{
  const panel=node('section','employee-consultations'),heading=node('h3','employee-section-title','Консультации');panel.append(heading);
  for(const c of items.slice().reverse()){
   const card=node('article','consultation-card'),top=node('div','consultation-top'),labels={proposed:'Ожидает подтверждения',awaiting_reply:c.replyWorkStatus==='blocked'?'Ответ заблокирован':'Ожидает ответа',answered:c.replyOrigin==='scripted-demo'?'Демо-ответ получен':'Ответ получен',declined:'Отклонена'};
   append(top,node('strong','',nameOf(c.fromAgentId)+' → '+nameOf(c.toAgentId)),node('span','consultation-status',labels[c.status]||c.status));card.append(top);
   append(card,node('p','consultation-origin',c.origin==='claude-code'?'Предложение Claude Code':c.origin==='codex-cli'?'Предложение Codex':'Запрос владельца от имени сотрудника'),node('p','consultation-question',c.question));
   if(c.status==='proposed'&&c.fromAgentId===id){
    const actions=node('div','consultation-actions'),approve=node('button','button primary','Отправить вопрос и показать в офисе'),decline=node('button','button secondary','Отклонить');
    approve.disabled=decline.disabled=mode!=='live'||consultationBusy;
    approve.onclick=async()=>{if(await consultationAction('/api/consultations/'+encodeURIComponent(c.id)+'/approve',{})){$('profile-dialog').close();$('office').scrollIntoView({block:'nearest'});}};
    decline.onclick=()=>void consultationAction('/api/consultations/'+encodeURIComponent(c.id)+'/decline',{});
    actions.append(approve,decline);card.append(actions);
   }
   if(c.replyTaskId&&c.status==='awaiting_reply'){
    const demoRecipient=getAgent(c.toAgentId)?.runtimeId==='demo-script-v1';
    card.append(node('p','context-muted',demoRecipient?'Получатель пока ДЕМО. Можно проверить доставку тестового ответа без вызова AI.':'Задание на консультацию создано. Реальный запуск получателя — через «Исполнение» с явным согласием.'));
    if(demoRecipient&&c.replyWorkStatus==='pending'){
     const step=node('button','button secondary','Выполнить ДЕМО-ответ и показать в офисе');step.disabled=!demoReplyReady||consultationBusy;
     step.onclick=async()=>{if(await consultationAction('/api/runtime/step',{workItemId:c.replyWorkItemId})&&state.consultations.find(x=>x.id===c.id)?.status==='answered'){$('profile-dialog').close();$('office').scrollIntoView({block:'nearest'});}};
     card.append(step);
    }else if(!demoRecipient&&c.replyWorkStatus==='pending'){
     const open=node('button','button secondary','Открыть исполнение '+nameOf(c.toAgentId));open.disabled=mode!=='live'||consultationBusy;
     open.onclick=()=>{$('profile-dialog').close();showDialog('runtime-dialog');};card.append(open);
    }
   }
   if(c.replyText){const reply=node('details','consultation-reply');append(reply,node('summary','',nameOf(c.toAgentId)+': '+originLabel(c.replyOrigin)),renderResultDocument(c.replyText));card.append(reply);}
   if(c.status==='answered'&&c.fromAgentId===id&&['claude-code','codex-cli'].includes(c.replyOrigin)&&Object.hasOwn(c,'continuedAt')&&!(state.ownerChatTurns||[]).some(t=>t.runId===c.sourceRunId)){
    if(c.continuedAt)card.append(node('p','context-muted','Продолжение поставлено в очередь. Запуск — через «Исполнение».'));
    else{const cont=node('button','button secondary','Продолжить исходную задачу');cont.disabled=mode!=='live'||consultationBusy;
     cont.onclick=()=>void consultationAction('/api/consultations/'+encodeURIComponent(c.id)+'/continue',{});card.append(cont);}
   }
   panel.append(card);
  }
  if(canPropose){
   const details=node('details','consultation-manual'),summary=node('summary','','Запросить консультацию по выбранному запуску'),form=node('form','context-form');
   const draft=consultationDrafts.get(run.id)||{to:'',question:'',open:false};consultationDrafts.set(run.id,draft);details.open=draft.open;details.ontoggle=()=>{draft.open=details.open;};
   const label=node('label','','Коллега'),select=node('select');select.required=true;select.name='consultationRecipient';const placeholder=node('option','','Выбрать сотрудника');placeholder.value='';select.append(placeholder);
   for(const a of state.agents.filter(a=>a.id!==id)){const option=node('option','',a.name+' · '+a.role);option.value=a.id;select.append(option);}
   select.value=draft.to;label.append(select);
   const qlabel=node('label','','Вопрос'),question=node('textarea');question.name='consultationQuestion';question.maxLength=1000;question.required=true;question.value=draft.question;qlabel.append(question);
   const send=node('button','button secondary','Создать предложение');send.type='submit';send.disabled=mode!=='live'||consultationBusy;form.oninput=()=>{draft.to=select.value;draft.question=question.value;};
   form.onsubmit=async e=>{e.preventDefault();if(await consultationAction('/api/consultations',{sourceRunId:run.id,toAgentId:select.value,question:question.value.trim()})){consultationDrafts.delete(run.id);}};
   append(form,label,qlabel,send);append(details,summary,form);panel.append(details);
  }
  return [panel];
 });
}
function renderAgentRuns(id){
 if(selection!==id)return;const host=$('profile-runs');if(host.dataset.runtimeAgent!==id)return;
 const runs=newestRuns((runtimeState.snapshot?.runs||[]).filter(r=>r.agentId===id));
 const selected=selectedProfileRun(runs,profileRunId);profileRunId=selected?.id??null;
 if(!host.firstChild){
  const heading=node('div','employee-result-heading'),title=node('h3','','Результат работы'),counter=node('span','employee-run-count');append(heading,title,counter);
  const chooser=node('label','employee-run-picker','История запусков'),select=node('select');select.name='profileRun';select.setAttribute('aria-label','Выбрать запуск');select.onchange=()=>{profileRunId=select.value;renderAgentRuns(id);$('profile-work').scrollTop=0;};chooser.append(select);
  append(host,heading,chooser,node('div','employee-run-notice'),node('div','employee-run-content'));
 }
 const count=host.querySelector('.employee-run-count'),picker=host.querySelector('select'),notice=host.querySelector('.employee-run-notice'),content=host.querySelector('.employee-run-content');
 const options=runs.map(r=>[r.id,state.tasks.find(t=>t.id===r.taskId)?.title||r.taskId||'Рабочий элемент',runLabels[r.status]||r.status,formatMoment(r.createdAt)]);
 count.textContent=runs.length>1?'Запусков: '+runs.length:'';picker.closest('label').hidden=runs.length<2;
 const optionsKey=JSON.stringify(options);if(picker.dataset.renderKey!==optionsKey){
  const entries=options.map(([value,title,status,date])=>{const opt=node('option','',[date,title,status].filter(Boolean).join(' · '));opt.value=value;return opt;});
  if(!entries.length){const opt=node('option','','Нет сохранённых запусков');opt.value='';entries.push(opt);}
  picker.replaceChildren(...entries);picker.dataset.renderKey=optionsKey;picker.disabled=!runs.length;
 }
 if(picker.value!==(profileRunId||''))picker.value=profileRunId||'';
 const message=!runtimeState.fresh||mode!=='live'?runtimeExplanation():'';
 updateProfileRegion(notice,message,()=>message?[node('p','context-warning',message)]:[]);
 const provider=runtimeState.snapshot?.providers.find(p=>p.id===selected?.runtimeId);
 const title=state.tasks.find(t=>t.id===selected?.taskId)?.title||selected?.taskId;
 updateProfileRegion(content,[selected,title,provider],()=>{
  if(!selected)return [node('p','employee-empty','Здесь появится результат после первого запуска сотрудника.')];
  const card=renderRunCard(selected,{compact:true});
  const meta=[...card.querySelectorAll('.runtime-run-meta')];
  if(meta.length){
   const info=node('details','employee-run-details'),summary=node('summary','',selected.finishedAt?'Завершён '+formatMoment(selected.finishedAt)+' · Детали запуска':'Детали запуска');
   info.append(summary,...meta);card.insertBefore(info,card.children[1]||null);
  }
  const result=card.querySelector('.runtime-run-result');
  if(result){
   const raw=result.textContent,documentResult=renderResultDocument(raw);result.replaceWith(documentResult);const top=node('div','employee-output-heading');top.append(node('h4','','Ответ агента'));
   const copy=node('button','button secondary','Копировать текст');copy.type='button';copy.onclick=async()=>{try{await navigator.clipboard.writeText(raw);copy.textContent='Скопировано';setTimeout(()=>{copy.textContent='Копировать текст';},1500);}catch{copy.textContent='Выделите текст вручную';}};
   top.append(copy);card.insertBefore(top,documentResult);
  }else if(!selected.error)card.append(node('p','employee-empty',selected.status==='running'?'Агент выполняет задачу. Результат появится здесь.':'Текст результата отсутствует.'));
  return [card];
 });
 renderConsultations(id,selected);
}
function renderRuntime(){
 const r=runtimeState,s=r.snapshot,open=$('open-runtime');open.title='Исполнение: '+runtimeStatusText();if(!$('runtime-dialog').open)return;
 const status=$('runtime-status');status.textContent=runtimeStatusText();status.className='queue-badge '+(r.fresh&&s?.enabled?'running':'');
 $('runtime-notice').replaceChildren(node('p','context-muted',runtimeExplanation()));
 for(const kind of ['start','stop','step','scenario'])$('runtime-'+kind).disabled=!canRuntimeAction(kind);
 $('runtime-refresh').disabled=mode!=='live'||r.loading||r.saving;
 const providers=$('runtime-providers');providers.replaceChildren();
 if(s)for(const p of s.providers){const line=node('div','runtime-provider');append(line,node('strong','',(p.provider||p.id)+(liveSlotForRuntime(p.id)?' · '+liveSlotForRuntime(p.id).name:'')),node('span','context-muted',(p.isSimulation?'ДЕМО-адаптер':'Внешний адаптер')+' · '+(p.available?'доступен':'недоступен')+(Number.isFinite(p.maxBudgetUsd)&&p.maxBudgetUsd>0?' · расчётный бюджет запуска: $'+p.maxBudgetUsd.toFixed(2):'')));providers.append(line);}
 const runs=newestRuns(s?.runs||[]),list=$('runtime-runs');$('runtime-run-count').textContent=String(runs.length)+(r.fresh?'':' · последнее состояние');list.replaceChildren();
 if(!runs.length)list.append(node('p','context-muted','Сохранённых запусков пока нет.'));
 for(const run of runs.slice(0,100))list.append(renderRunCard(run));if(runs.length>100)list.append(node('p','context-muted','Показаны последние 100 из '+runs.length));
 const history=$('runtime-handoffs');history.replaceChildren();const events=orderedEvents().filter(e=>e.type==='work.handed_off').reverse();
 if(!events.length)history.append(node('p','context-muted','Передач пока нет.'));
 for(const e of events.slice(0,100)){const card=node('article','runtime-run');append(card,node('strong','',nameOf(e.fromAgentId)+' → '+nameOf(e.toAgentId)),node('p','runtime-run-result',e.text||'Передача работы'),node('p','runtime-run-meta',formatMoment(e.createdAt)));history.append(card);}
 renderHandoff();for(const slot of liveSlots)renderLiveSlot(slot);
}
function slotProvider(slot){return runtimeState.snapshot?.providers.find(p=>p.id===slot?.runtimeId&&!p.isSimulation);}
function slotBound(slot){return getAgent(slot.agentId)?.runtimeId===slot.runtimeId;}
function slotDemoBinding(slot){const id=getAgent(slot.agentId)?.runtimeId;return Boolean(id&&runtimeState.snapshot?.providers.some(p=>p.id===id&&p.isSimulation));}
function slotEligibleItems(slot){return (queueState.items||[]).filter(w=>w.assigneeId===slot.agentId&&w.status==='pending'&&Number.isSafeInteger(w.fence)&&state.tasks.some(t=>t.id===w.taskId&&t.status!=='done'&&!t.teamWorkId&&!t.projectId));}
function slotReady(slot){return runtimeApiReady()&&!ownerChatInFlight.size&&!ownerChatActive()&&!liveRequestBusy()&&slotProvider(slot)?.available===true&&runtimeState.snapshot.enabled===false;}
function canSlotBind(slot){const c=slot.state;return Boolean(slotReady(slot)&&slotDemoBinding(slot)&&!slotBound(slot)&&!c.boundObserved&&c.bindConsent&&!queueState.error&&!queueState.loading&&!queueState.saving&&Array.isArray(queueState.items)&&!queueState.items.some(w=>w.assigneeId===slot.agentId&&w.status==='running'));}
function canSlotStep(slot){const c=slot.state,w=slotEligibleItems(slot).find(w=>w.id===c.workItemId);return Boolean(slotReady(slot)&&slotBound(slot)&&!queueState.error&&!queueState.loading&&!queueState.saving&&w&&w.fence===c.fence&&c.stepConsent);}
function slotNotice(slot){
 const {provider:name,state:c}=slot,provider=slotProvider(slot);
 if(c.busy==='step')return 'Реальный запрос '+name+' выполняется. Не повторяйте запрос до проверки журнала.';
 if(c.busy==='bind')return 'Сохраняется привязка '+slot.genitive+'.';
 if(mode!=='live')return 'Требуется связь с локальным сервером. Реальные запросы отключены.';
 if(!runtimeState.fresh||runtimeState.loading)return 'Ожидается подтверждение состояния сервера.';
 if(!provider)return 'Этот сервер ещё не объявляет адаптер для '+slot.genitive+'.';
 if(!provider.available)return name+' недоступен для '+slot.genitive+' в локальной конфигурации. Реальные запросы отключены.'+(slot.agentId==='victor'?' Однократная настройка: Setup-Victor-Codex.cmd.':slot.agentId==='squirry'?' Однократная авторизация через Login-Squirry-Codex.cmd.':slot.agentId==='luis'?' Однократная авторизация: Login-Luis-Codex.cmd.':slot.agentId==='foxy'?' Однократная авторизация: Login-Foxy-Claude.cmd.':'');
 if(runtimeState.snapshot?.enabled)return 'Остановите ДЕМО-воркер перед подключением или ручным вызовом '+name+'.';
 if(liveRequestBusy())return 'Оркестратор выполняет другой реальный запрос.';
 if(slotBound(slot))return queueState.error?'Привязка сохранена, но очередь недоступна.':queueState.items&&!slotEligibleItems(slot).length?'Привязка сохранена. Нет ожидающей текстовой работы: можно назначить задачу и поставить её в очередь на доске.':'Привязка сохранена. Выберите поставленную в очередь текстовую работу и подтвердите отправку.';
 if(c.boundObserved)return 'Привязка сохранена. Ожидается обновление профиля.';
 if(!slotDemoBinding(slot))return 'Недопустимая текущая привязка. Изменения отключены.';
 return name+' доступен. Подключение выполняется только после вашего подтверждения.';
}
function renderLiveSlot(slot){
 if(!$('runtime-dialog').open)return;
 const {key,state:c}=slot,provider=slotProvider(slot),bound=slotBound(slot),advertised=mode==='live'&&runtimeState.fresh&&Boolean(provider),ready=slotReady(slot),items=slotEligibleItems(slot),selected=items.find(w=>w.id===c.workItemId);
 if(c.workItemId&&(!selected||selected.fence!==c.fence)){c.workItemId='';c.fence=null;c.stepConsent=false;}
 const badge=$(key+'-status');badge.textContent=c.busy==='step'?'Реальный запуск':c.busy?'Подключение…':!advertised?'Не подтверждён':!provider.available?'Недоступен':bound?'Подключён':'Доступен';badge.className='queue-badge '+(c.busy==='step'?'running':advertised&&provider.available&&bound?'completed':'');
 $(key+'-notice').textContent=slotNotice(slot);
 const bindPanel=$(key+'-bind-panel'),stepForm=$(key+'-step-form');bindPanel.hidden=!(advertised&&provider.available&&slotDemoBinding(slot)&&!bound&&!c.boundObserved);stepForm.hidden=!bound;
 const bindConsent=$(key+'-bind-consent'),stepConsent=$(key+'-step-consent'),work=$(key+'-work');
 bindConsent.checked=c.bindConsent;bindConsent.disabled=!ready||bindPanel.hidden;
 $(key+'-bind').disabled=!canSlotBind(slot);
 setOptions(work,[['','Выберите элемент очереди'],...items.map(w=>[w.id,(state.tasks.find(t=>t.id===w.taskId)?.title||w.taskId)+' · '+w.id])],c.workItemId);
 work.disabled=!ready||!bound||!!queueState.error||!queueState.items;
 stepConsent.checked=c.stepConsent;stepConsent.disabled=!ready||!bound||!c.workItemId;
 $(key+'-step').disabled=!canSlotStep(slot);$(key+'-result').textContent=c.result;
}
async function bindSlot(slot){
 if(!canSlotBind(slot))return false;const c=slot.state;c.busy='bind';c.bindConsent=false;c.result='';updateMode();renderRuntime();let confirmed=false;
 try{const response=await fetch('/api/runtime/'+slot.key+'/bind',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({agentId:slot.agentId}),signal:AbortSignal.timeout(10000)});if(!response.ok)throw new Error('HTTP '+response.status);const agent=await response.json();if(agent?.id!==slot.agentId||agent.runtimeId!==slot.runtimeId)throw new Error('Некорректное подтверждение');confirmed=true;c.boundObserved=true;c.result='Привязка '+slot.genitive+' сохранена. Запрос модели не выполнялся.';notify(c.result);}
 catch(e){c.result='Привязка не подтверждена: '+String(e.message||e).slice(0,100)+'. Проверьте профиль и состояние сервера перед повторной попыткой.';notify(c.result,true);}
 finally{c.busy='';runtimeState.fresh=false;if(mode==='live'){await poll();await refreshRuntime({force:true});await refreshQueue();}updateMode();renderRuntime();}
 return confirmed;
}
async function stepSlot(slot){
 if(!canSlotStep(slot))return false;const c=slot.state,workItemId=c.workItemId;c.busy='step';c.stepConsent=false;c.workItemId='';c.fence=null;c.result='';updateMode();renderRuntime();let confirmed=false;
 try{const response=await fetch('/api/runtime/'+slot.key+'/step',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({workItemId}),signal:AbortSignal.timeout(100000)});if(!response.ok)throw new Error('HTTP '+response.status);const result=await response.json(),run=result?.run;if(!run||run.workItemId!==workItemId||run.agentId!==slot.agentId||run.runtimeId!==slot.runtimeId)throw new Error('Некорректное подтверждение запуска');confirmed=true;c.result='Реальный запуск '+slot.provider+': '+(runLabels[run.status]||run.status)+'. Подробности в журнале запусков. Статус карточки меняется отдельно.';notify(c.result,run.status!=='succeeded');}
 catch(e){c.result='Исход запроса не подтверждён: '+String(e.message||e).slice(0,100)+'. Не повторяйте автоматически: вызов мог израсходовать квоту. Проверьте журнал и очередь.';notify(c.result,true);}
 finally{c.busy='';runtimeState.fresh=false;if(mode==='live'){await poll();await refreshRuntime({force:true});await refreshQueue();}updateMode();renderRuntime();}
 return confirmed;
}
function claudeReady(){return slotReady(liveSlots[0]);}
function steveBound(){return slotBound(liveSlots[0]);}
function annaBound(){return slotBound(liveSlots[1]);}
function bindClaude(){return bindSlot(liveSlots[0]);}
function stepClaude(){return stepSlot(liveSlots[0]);}
function bindCodex(){return bindSlot(liveSlots[1]);}
function stepCodex(){return stepSlot(liveSlots[1]);}
function canClaudeBind(){return canSlotBind(liveSlots[0]);}
function canClaudeStep(){return canSlotStep(liveSlots[0]);}
function canCodexBind(){return canSlotBind(liveSlots[1]);}
function canCodexStep(){return canSlotStep(liveSlots[1]);}
function eligibleHandoffItems(){return (queueState.items||[]).filter(w=>['pending','blocked','completed'].includes(w.status)&&Number.isSafeInteger(w.fence)&&w.fence>=0&&state.tasks.some(t=>t.id===w.taskId&&t.status!=='done'));}
function validateHandoff(){
 const d=runtimeState.handoff,current=eligibleHandoffItems().find(w=>w.id===d.workItemId);
 return Boolean(runtimeDemoReady()&&!queueState.error&&!queueState.loading&&!queueState.saving&&current&&!d.conflict&&current.fence===d.expectedFence&&d.assigneeId!==current.assigneeId&&state.agents.some(a=>a.id===d.assigneeId)&&d.reason.trim()&&d.reason.trim().length<=1000);
}
function setOptions(select,items,selected){
 const signature=JSON.stringify(items);if(select.dataset.options!==signature){select.replaceChildren();for(const [value,label] of items){const option=node('option','',label);option.value=value;select.append(option);}select.dataset.options=signature;}
 if(select.value!==selected)select.value=selected;
}
function renderHandoff(){
 if(!$('runtime-dialog').open)return;
 const d=runtimeState.handoff,items=eligibleHandoffItems(),current=items.find(w=>w.id===d.workItemId);if(d.workItemId&&(!current||current.fence!==d.expectedFence))d.conflict=true;
 const work=$('handoff-work'),assignee=$('handoff-assignee'),reason=$('handoff-reason'),ready=runtimeDemoReady()&&!queueState.error&&Boolean(queueState.items);
 setOptions(work,[['','Выберите элемент'],...items.map(w=>[w.id,(state.tasks.find(t=>t.id===w.taskId)?.title||w.taskId)+' · '+nameOf(w.assigneeId)+' · '+(queueLabels[w.status]||w.status)])],d.conflict?'':d.workItemId);
 setOptions(assignee,[['','Выберите сотрудника'],...state.agents.filter(a=>a.id!==current?.assigneeId).map(a=>[a.id,a.name])],d.assigneeId);
 if(reason.value!==d.reason)reason.value=d.reason;
 work.disabled=!ready;assignee.disabled=!ready||!current||d.conflict;reason.disabled=!ready;
 $('handoff-submit').disabled=!validateHandoff();
 $('runtime-handoff-notice').textContent=d.conflict?'Работа изменилась. Выберите элемент заново, причина сохранена.':!ready?(queueState.error||'Дождитесь подтверждённой очереди и runtime API.'):!items.length?'Нет доступных для передачи элементов.':'Передача сохраняет историю предыдущих запусков.';
}
async function submitHandoff(){
 if(!validateHandoff())return false;const r=runtimeState,d=r.handoff,w=d.workItemId,payload={expectedFence:d.expectedFence,assigneeId:d.assigneeId,reason:d.reason.trim()};r.saving=true;renderRuntime();let success=false;
 try{const response=await fetch('/api/work-items/'+encodeURIComponent(w)+'/handoff',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(payload),signal:AbortSignal.timeout(5000)});if(response.status===409)d.conflict=true;if(!response.ok)throw new Error('HTTP '+response.status);success=true;r.handoff={workItemId:'',expectedFence:null,assigneeId:'',reason:'',conflict:false};notify('Передача работы сохранена. Контексты сотрудников не изменены.');}
 catch(e){notify('Передача не подтверждена: '+String(e.message||e).slice(0,120),true);}
 finally{r.saving=false;r.fresh=false;await refreshQueue();await refreshRuntime({force:true});if(mode==='live')void poll();renderRuntime();}
 return success;
}
function showDialog(id){const d=$(id);if(!d.open)d.showModal();if(id==='board-dialog'){renderQueue();void refreshQueue();if(typeof loadEngineeringTaskProjects==='function')void loadEngineeringTaskProjects(mode==='live');}if(id==='runtime-dialog'){renderRuntime();void refreshRuntime({force:true});void refreshQueue();}}
$('open-product-chat').addEventListener('click',()=>{
 if(!getAgent('kitty'))return;
 selectAgent('kitty');
 selectProfileTab('chat');
 $('owner-chat-composer').querySelector('textarea')?.focus();
});
$('open-board').addEventListener('click',()=>showDialog('board-dialog'));$('open-activity').addEventListener('click',()=>showDialog('activity-dialog'));$('close-person').addEventListener('click',()=>$('profile-dialog').close());
$('profile-dialog').addEventListener('close',()=>{selection=null;delete $('profile').dataset.agent;renderTeam(state.agents);});
$('profile-tabs').addEventListener('click',e=>{const tab=e.target.closest('[data-profile-tab]');if(tab)selectProfileTab(tab.dataset.profileTab);});
$('profile-tabs').addEventListener('keydown',e=>{const index=profileTabNames.indexOf(e.target.dataset.profileTab);if(index<0)return;const next=e.key==='ArrowRight'?(index+1)%profileTabNames.length:e.key==='ArrowLeft'?(index+profileTabNames.length-1)%profileTabNames.length:e.key==='Home'?0:e.key==='End'?profileTabNames.length-1:-1;if(next>=0){e.preventDefault();selectProfileTab(profileTabNames[next],{focus:true});}});document.querySelectorAll('.nav-button').forEach(b=>b.addEventListener('click',()=>{if(b.dataset.view==='board')showDialog('board-dialog');else if(b.dataset.view==='activity')showDialog('activity-dialog');else if(b.dataset.view==='engineering')showDialog('engineering-dialog');else if(b.dataset.view!=='usage')window.scrollTo({top:0,behavior:'smooth'});}));document.querySelectorAll('.dialog-close').forEach(b=>b.addEventListener('click',()=>b.closest('dialog').close()));
$('task-form').addEventListener('submit',async e=>{e.preventDefault();const form=e.currentTarget,fd=new FormData(form),data=Object.fromEntries(fd.entries());data.title=data.title.trim();if(!data.title)return;const projectField=form.elements.projectId;if(projectField?.value&&(projectField.disabled||projectField.selectedOptions[0]?.disabled)){notify('Выбранный проект пока недоступен. Обновите доску или явно выберите «Без проекта».',true);return;}if(projectField?.value)data.projectId=projectField.value;if(!data.projectId)delete data.projectId;if(data.projectId&&mode!=='live'){notify('Инженерные задачи доступны только с backend.',true);return;}if(await action('/api/tasks',data,()=>{const id='DEMO-'+eventId().slice(0,8);state.tasks.push({...data,id,status:'backlog'});addEvent('task.assigned',null,data.assigneeId,'Назначена задача: '+data.title,id);})){form.elements.title.value='';form.elements.description.value='';notify('Задача создана');}});
$('step').addEventListener('click',()=>{if(liveRequestBusy()||(mode==='live'&&anyLiveBound()))return;if(mode==='demo')demoStep();else action('/api/demo/step',{},()=>{});});
$('open-runtime').addEventListener('click',()=>showDialog('runtime-dialog'));
for(const kind of ['start','stop','step','scenario'])$('runtime-'+kind).addEventListener('click',()=>void performRuntimeAction(kind));
$('runtime-refresh').addEventListener('click',()=>{void refreshRuntime({force:true});void refreshQueue();});
$('handoff-work').addEventListener('change',e=>{const d=runtimeState.handoff,w=eligibleHandoffItems().find(it=>it.id===e.target.value);d.workItemId=w?.id||'';d.expectedFence=w?.fence??null;d.assigneeId='';d.conflict=false;renderHandoff();});
$('handoff-assignee').addEventListener('change',e=>{runtimeState.handoff.assigneeId=e.target.value;$('handoff-submit').disabled=!validateHandoff();});
$('handoff-reason').addEventListener('input',e=>{runtimeState.handoff.reason=e.target.value;$('handoff-submit').disabled=!validateHandoff();});
$('runtime-handoff-form').addEventListener('submit',e=>{e.preventDefault();void submitHandoff();});
for(const slot of liveSlots){
 const key=slot.key,c=slot.state;
 $(key+'-bind-consent').addEventListener('change',e=>{c.bindConsent=e.target.checked;$(key+'-bind').disabled=!canSlotBind(slot);});
 $(key+'-bind').addEventListener('click',()=>void bindSlot(slot));
 $(key+'-work').addEventListener('change',e=>{const w=slotEligibleItems(slot).find(x=>x.id===e.target.value);c.workItemId=w?.id||'';c.fence=w?.fence??null;c.stepConsent=false;renderLiveSlot(slot);});
 $(key+'-step-consent').addEventListener('change',e=>{c.stepConsent=e.target.checked;$(key+'-step').disabled=!canSlotStep(slot);});
 $(key+'-step-form').addEventListener('submit',e=>{e.preventDefault();void stepSlot(slot);});
}

// Original low-resolution pixel-art assets. Scene is driven only by actual snapshots/events.
function rect(c,x,y,w,h,color){c.fillStyle=color;c.fillRect(Math.round(x),Math.round(y),w,h);}
function line(c,x,y,x2,y2,color,width=1){c.strokeStyle=color;c.lineWidth=width;c.beginPath();c.moveTo(x,y);c.lineTo(x2,y2);c.stroke();}
function drawSprite(c,x,y,id,walking=false,scale=1,phase=0){const info=known[id]||['','','','#779e99','#634c36'],shirt=info[3],hair=info[4];const p=3*scale,ox=x-6*p,oy=y-14*p;const r=(cx,cy,w,h,col)=>rect(c,ox+cx*p,oy+cy*p,w*p,h*p,col);r(1,13,10,1,'#b8b4a5');r(3,12,2,2,'#334d50');r(7,12,2,2,'#334d50');if(walking&&phase%2){r(2,12,3,2,'#334d50');r(7,11,2,2,'#334d50');}r(3,9,6,3,'#495e63');r(2,6,8,4,shirt);r(1,7,2,3,'#e1aa82');r(9,7,2,3,'#e1aa82');r(4,6,4,1,'#f9d1ad');r(3,2,6,4,'#f4c39b');r(2,3,1,3,'#e8ad84');r(9,3,1,3,'#e8ad84');r(3,1,6,2,hair);r(2,2,2,2,hair);r(8,2,2,2,hair);if(['kitty','squirry','anna','foxy'].includes(id)){r(2,3,1,4,hair);r(9,3,1,4,hair);}if(id==='squirry'||id==='foxy'){r(1,0,2,2,hair);r(9,0,2,2,hair);}r(4,4,1,1,'#39444a');r(7,4,1,1,'#39444a');r(5,5,2,1,'#bb826a');if(id==='steve')r(5,6,2,1,'#d6e2e6');if(id==='anna')r(4,4,4,1,'#55616d');}
function plant(x,y,small=false){const s=small?1:1.2,r=(a,b,w,h,col)=>rect(ctx,x+a*s,y+b*s,w*s,h*s,col);r(0,17,19,5,'#bbc7a8');r(3,6,13,13,'#75a573');r(0,3,8,10,'#4b8860');r(10,0,7,13,'#568f60');r(5,-3,6,10,'#a2c789');r(4,15,11,11,'#b98259');r(2,15,15,3,'#e0b58a');r(5,18,2,6,'#d0a472');}
function desk(x,y,id){rect(ctx,x-45,y+5,92,34,'#b4b9a7');rect(ctx,x-45,y,90,31,'#c49c72');rect(ctx,x-45,y,90,25,'#f0cf9f');rect(ctx,x-45,y,90,3,'#ffe4b8');rect(ctx,x-42,y+27,5,11,'#b89a76');rect(ctx,x+38,y+27,5,11,'#b89a76');rect(ctx,x-16,y-8,30,24,'#51646b');rect(ctx,x-13,y-5,24,17,'#d1e4dc');rect(ctx,x-10,y-2,16,3,'#a1cab3');rect(ctx,x-10,y+3,11,2,'#7fbc9e');rect(ctx,x-5,y+16,8,3,'#778687');rect(ctx,x-13,y+20,25,4,'#e9e7df');rect(ctx,x+28,y+9,10,13,'#fffaec');rect(ctx,x+30,y+12,6,1,'#8fb29e');rect(ctx,x+30,y+15,6,1,'#a7bba2');rect(ctx,x-38,y+8,8,9,'#b98964');rect(ctx,x-37,y+6,6,3,'#548e62');if(id==='kitty'||id==='sam')rect(ctx,x+18,y+4,5,6,'#e89b83');}
function chair(x,y){rect(ctx,x-15,y-12,30,25,'#b7c8b2');rect(ctx,x-12,y-12,24,23,'#799e88');rect(ctx,x-12,y-12,24,6,'#9db6a1');rect(ctx,x-10,y+12,20,4,'#617f74');rect(ctx,x-3,y+16,6,6,'#5a7168');rect(ctx,x-9,y+21,18,3,'#6a7a70');}
function wallShelf(x,y,w){rect(ctx,x,y,w,17,'#c9b28b');rect(ctx,x,y,w,4,'#edd8b4');for(let i=0;i<Math.floor((w-8)/12);i++){rect(ctx,x+4+i*12,y-10,8,14,['#b2c4a2','#d7a1a4','#7faaa4','#dec18c'][i%4]);rect(ctx,x+5+i*12,y-6,1,6,'#faf1df');}}
function floor(){rect(ctx,0,0,800,460,'#dfe8d8');rect(ctx,21,28,758,410,'#b2c0ab');rect(ctx,27,38,746,394,'#c7cdbb');rect(ctx,32,47,736,378,'#f4e6c9');for(let y=47;y<425;y+=19){for(let x=32;x<768;x+=64){const offset=(Math.floor((y-47)/19)%2)*32;let sx=x-offset;if(sx<32)sx=32;const sw=Math.min(64,768-sx);if(sw>0){rect(ctx,sx,y,sw,18,((x+y)%3===0)?'#f5e8cc':'#f1dfbf');if(sx+sw<768)rect(ctx,sx+sw-1,y,1,18,'#e0caac');}}rect(ctx,32,y+18,736,1,'#e5d2b1');}
 rect(ctx,21,28,758,32,'#d2dfc9');rect(ctx,21,28,758,5,'#edf2e6');rect(ctx,21,56,758,4,'#adbd9f');rect(ctx,21,60,11,373,'#d6dfcc');rect(ctx,768,60,11,373,'#bccab4');rect(ctx,21,426,758,11,'#c8cfb8');rect(ctx,28,429,744,4,'#d4d9c3');
 for(const x of [66,228,390]){rect(ctx,x,32,108,23,'#95adb0');rect(ctx,x+3,35,102,17,'#cbe4e7');rect(ctx,x+5,36,35,3,'#e8f5ed');rect(ctx,x+50,35,3,17,'#98b6b7');rect(ctx,x,53,108,3,'#fbf9df');rect(ctx,x+8,57,96,17,'#f8f0d587');}
 rect(ctx,39,212,550,54,'#dbdfc1');rect(ctx,39,216,550,46,'#e1e6cd');for(let i=0;i<9;i++)rect(ctx,45+i*60,219,30,2,'#d0d9bd');
 rect(ctx,604,126,151,286,'#e0e4cd');rect(ctx,607,129,145,280,'#e6ead7');rect(ctx,612,135,135,268,'#e2dfcc');for(let i=0;i<8;i++)rect(ctx,615,142+i*34,129,2,'#d0d7c2');
 for(const x of [602,746]){rect(ctx,x,120,5,113,'#a7b8a4');rect(ctx,x+1,120,3,113,'#d9e5d7');}rect(ctx,602,230,5,112,'#b1bca6');rect(ctx,744,230,6,112,'#b1bca6');
 wallShelf(46,82,76);wallShelf(170,82,68);plant(549,66,true);plant(42,389);plant(754,391,true);plant(575,390,true);
 for(const [id,seat] of Object.entries(seats)){desk(seat.x,seat.y-61,id);chair(seat.x,seat.y-10);}
 // Meeting corner with a rug, a table, seats and bookcase.
 rect(ctx,618,304,125,85,'#b9cbb5');rect(ctx,622,308,117,77,'#cad8bf');rect(ctx,627,313,107,67,'#d4dfc8');rect(ctx,636,326,89,42,'#99ae9a');rect(ctx,639,321,83,42,'#bd9a73');rect(ctx,639,321,83,35,'#ddba8a');rect(ctx,643,324,75,4,'#e9ceaa');for(const x of [651,702]){rect(ctx,x,310,16,10,'#819d8d');rect(ctx,x,368,16,10,'#819d8d');}rect(ctx,666,335,25,15,'#fdf6e7');rect(ctx,670,338,15,2,'#879e89');rect(ctx,670,343,11,2,'#c3b28d');
 rect(ctx,696,155,38,48,'#967e62');rect(ctx,696,155,38,4,'#e6c99e');for(const yy of [162,181]){rect(ctx,698,yy,34,2,'#d7b38c');for(let i=0;i<4;i++)rect(ctx,700+i*7,yy+3,5,11,['#749b89','#d2ac81','#c79283','#8da5b0'][i]);}rect(ctx,696,202,38,4,'#c19e76');plant(620,161);rect(ctx,625,230,108,41,'#e4e4cd');rect(ctx,632,238,94,25,'#bc9272');rect(ctx,632,232,94,29,'#dcb190');rect(ctx,637,233,84,11,'#edc8ac');rect(ctx,631,239,7,21,'#edc8ac');rect(ctx,722,239,7,21,'#edc8ac');rect(ctx,642,249,32,10,'#e9bea3');rect(ctx,681,249,32,10,'#e9bea3');
 drawBoard();}
function drawBoard(){const {x,y,w,h}=boardRect;rect(ctx,x-3,y+h, w+6,6,'#bdc8ae');rect(ctx,x,y,w,h,hoverBoard?'#6189a1':'#71917d');rect(ctx,x+3,y+3,w-6,h-6,'#fffdf1');rect(ctx,x+3,y+3,w-6,14,'#d9e6d6');ctx.font='bold 10px Segoe UI,sans-serif';ctx.fillStyle='#527963';ctx.textAlign='center';ctx.fillText('ДОСКА ЗАДАЧ',x+w/2,y+13);const colors=['#f7d796','#bad2e1','#cbbede','#bcdab5'];for(let i=0;i<4;i++){const cx=x+9+i*28;rect(ctx,cx,y+24,23,3,colors[i]);for(let j=0;j<Math.min(4,state.tasks.filter(t=>t.status===Object.keys(taskLabels)[i]).length);j++){rect(ctx,cx+1,y+31+j*9,20,6,colors[i]);}}ctx.font='9px Segoe UI,sans-serif';ctx.fillStyle='#84937d';ctx.fillText('нажмите, чтобы открыть',x+w/2,y+h-5);}
function startWalk(e){const a=seats[e.fromAgentId],b=seats[e.toAgentId];if(!a||!b)return;const targetX=b.x+(a.x<=b.x?-30:30);animations.set(e.fromAgentId,{started:performance.now(),points:[a,{x:a.x,y:239},{x:targetX,y:239},{x:targetX,y:b.y},{x:targetX,y:b.y}],event:e});}
function travel(anim,t){const pts=anim.points,durations=[430,660,430,150],sum=durations.reduce((a,b)=>a+b,0);let elapsed=t;for(let i=0;i<durations.length;i++){if(elapsed<=durations[i]){const q=elapsed/durations[i];return {x:pts[i].x+(pts[i+1].x-pts[i].x)*q,y:pts[i].y+(pts[i+1].y-pts[i].y)*q};}elapsed-=durations[i];}return pts[pts.length-1];}
function posOf(a,t){const home=seats[a.id];const anim=animations.get(a.id);if(!anim)return {...home,walking:false,talking:false};const elapsed=t-anim.started;if(elapsed<1670)return {...travel(anim,elapsed),walking:true,talking:true};if(elapsed<3450)return {...anim.points[3],walking:false,talking:true};if(elapsed<5120)return {...travel(anim,1670-(elapsed-3450)),walking:true,talking:true};animations.delete(a.id);queueMicrotask(()=>render());return {...home,walking:false,talking:false};}
function label(c,text,x,y,status,selected){c.font='bold 11px Segoe UI,sans-serif';const w=Math.ceil(c.measureText(text).width)+14;rect(c,x-w/2,y-12,w,16,selected?'#39815e':'#fcfff4');rect(c,x-w/2,y+4,w,1,'#b3c0a5');c.fillStyle=selected?'#ffffff':'#36584a';c.textAlign='center';c.fillText(text,x,y);const color=status==='working'?'#54a97c':status==='talking'?'#608fc6':status==='blocked'?'#d27966':'#abb7aa';rect(c,x-w/2+3,y-9,4,4,color);}
function drawFrame(t){floor();agentRects=[];const ordered=state.agents.filter(a=>seats[a.id]).map(a=>({a,p:posOf(a,t)})).sort((a,b)=>a.p.y-b.p.y);for(const {a,p} of ordered){const {x,y,walking,talking}=p;const s=talking||Array.from(animations.values()).some(anim=>anim.event.toAgentId===a.id)?'talking':a.status;if(selection===a.id){rect(ctx,x-22,y-4,44,5,'#5c9874');rect(ctx,x-22,y-1,44,2,'#9fc3a2');}drawSprite(ctx,x,y,a.id,walking,1,Math.floor(t/145));label(ctx,a.name,x,y-47,s,selection===a.id);if(s==='idle'){ctx.font='bold 13px monospace';ctx.textAlign='center';ctx.fillStyle='#8994ab';ctx.fillText('zzz',x+23,y-31+Math.sin(t/600)*2);}else if(s==='blocked'){rect(ctx,x+15,y-39,15,16,'#fff0dc');rect(ctx,x+16,y-40,13,1,'#bd6c49');rect(ctx,x+14,y-38,1,14,'#bd6c49');rect(ctx,x+30,y-38,1,14,'#bd6c49');rect(ctx,x+16,y-23,13,1,'#bd6c49');ctx.font='bold 13px monospace';ctx.textAlign='center';ctx.fillStyle='#a64f34';ctx.fillText('!',x+22,y-27);}else if(s==='talking'){rect(ctx,x+15,y-37,20,12,'#f8fdfb');rect(ctx,x+14,y-36,1,11,'#8cb4c5');rect(ctx,x+17,y-31,3,3,'#6f9caf');rect(ctx,x+23,y-31,3,3,'#6f9caf');rect(ctx,x+29,y-31,3,3,'#6f9caf');rect(ctx,x+18,y-25,4,4,'#f8fdfb');}agentRects.push({id:a.id,x:x-27,y:y-61,w:54,h:64});}requestAnimationFrame(drawFrame);}
function point(e){const r=canvas.getBoundingClientRect();return {x:(e.clientX-r.left)*canvas.width/r.width,y:(e.clientY-r.top)*canvas.height/r.height};}function contains(r,p){return p.x>=r.x&&p.x<=r.x+r.w&&p.y>=r.y&&p.y<=r.y+r.h;}
canvas.addEventListener('pointermove',e=>{const p=point(e);hoverBoard=contains(boardRect,p);canvas.style.cursor=hoverBoard||agentRects.some(r=>contains(r,p))?'pointer':'default';});canvas.addEventListener('pointerleave',()=>{hoverBoard=false;canvas.style.cursor='default';});canvas.addEventListener('click',e=>{const p=point(e);if(contains(boardRect,p)){showDialog('board-dialog');return;}const a=[...agentRects].reverse().find(r=>contains(r,p));if(a)selectAgent(a.id);});
requestAnimationFrame(drawFrame);connect();
