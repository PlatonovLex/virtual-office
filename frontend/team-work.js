'use strict';

const teamWorkStatuses = { running: 'В работе', completed: 'План готов · на ревью', blocked: 'Остановлено' };
function teamWorkStatusLabel(status) {
  return Object.hasOwn(teamWorkStatuses, status) ? teamWorkStatuses[status] : 'Состояние неизвестно';
}

const teamWorkUI = (() => {
  const byId = id => document.getElementById(id);
  const ui = {
    open: byId('open-team-work'), summary: byId('team-work-summary'), summaryTitle: byId('team-work-summary-title'),
    summaryStatus: byId('team-work-summary-status'), summaryRoute: byId('team-work-route'),
    summaryResults: byId('team-work-open-results'), formDialog: byId('team-work-form-dialog'), form: byId('team-work-form'),
    description: byId('team-work-description'), consent: byId('team-work-consent'),
    availability: byId('team-work-availability'), submit: byId('team-work-submit'), formHistory: byId('team-work-form-history'),
    resultDialog: byId('team-work-results-dialog'), history: byId('team-work-history'), results: byId('team-work-results'),
    resultsNotice: byId('team-work-results-notice'),
    productPanel: byId('product-review-panel'), productConsent: byId('product-review-consent'),
    productNotice: byId('product-review-notice'), productSubmit: byId('product-review-submit'),
    revisionPanel: byId('product-revision-panel'), revisionHeading: byId('product-revision-heading'),
    revisionReason: byId('product-revision-reason'), revisionConsent: byId('product-revision-consent'), revisionNotice: byId('product-revision-notice'),
    revisionSubmit: byId('product-revision-submit'), pmRecoveryPanel: byId('pm-recovery-panel'),
    pmRecoveryNotice: byId('pm-recovery-notice'), pmRecoverySubmit: byId('pm-recovery-submit')
  };
  const participants = [
    { name: 'Стив', role: 'Подготовка решения', agentId: 'steve', runtimeId: 'claude-code-sonnet-v1', provider: 'Claude Code' },
    { name: 'Анна', role: 'Архитектурная проверка', agentId: 'anna', runtimeId: 'codex-cli-v1', provider: 'OpenAI Codex' },
    { name: 'Стив', role: 'Итоговый план', agentId: 'steve', runtimeId: 'claude-code-sonnet-v1', provider: 'Claude Code' }
  ];
  const stepStates = { not_started: 'Ожидает', pending: 'В очереди', running: 'Работает', succeeded: 'Завершено', blocked: 'Остановлено' };
  const awaitsPO = work => work?.productReview?.status === 'awaiting_po' && work.productReview.assigneeId === 'kitty';
  const productLabels = { awaiting_po: 'План готов · ожидает Китти (PO)', running_revision: 'Стив дорабатывает план', running_po: 'Китти проверяет план', changes_requested: 'Китти запросила доработку', running_pm: 'Сэм декомпозирует план', planned: 'План согласован · задачи в бэклоге', blocked: 'Продуктовая приёмка остановлена' };
  const productRunning = work => ['running_revision','running_po','running_pm'].includes(work?.productReview?.status);
  const workLabel = work => {
    const review=work?.productReview;
    if(review?.status==='running_revision'&&!review.revisionRunId)return 'Стив ожидает запуска доработки';
    if(review?.status==='running_po'&&!review.poRunId)return 'Китти ожидает запуска';
    if(review?.status==='running_pm'&&!review.pmRunId)return 'Сэм ожидает запуска';
    return Object.hasOwn(productLabels, review?.status) ? productLabels[review.status] : teamWorkStatusLabel(work.status);
  };
  const modernReview = work => work?.productReview?.teamWorkId === work.id && work.productReview.taskId === work.taskId && Array.isArray(work.productReview.createdTaskIds);
  const revisionContract = review => Number.isSafeInteger(review?.revisionRound) && review.revisionRound >= 0 && Array.isArray(review.reviewHistory);
  // A failed first-stage invocation is only retryable if the server proves it.
  // Old V8.5 responses never implicitly authorize another provider call.
  const retryRevision = work => work?.productReview?.status==='blocked'&&work.productReview.retryAvailable===true&&work.productReview.assigneeId==='steve';
  const awaitsPmRecovery = work => work?.productReview?.status==='blocked'&&work.productReview.pmRecoveryAvailable===true&&work.productReview.assigneeId==='sam';
  const awaitsRevision = work => work?.productReview?.status === 'changes_requested' || retryRevision(work);
  const revisionKey = work => work ? work.id + ':' + (work.productReview?.revisionRound ?? 0) : '';
  const validProductOutput = view => Array.isArray(view.createdTaskIds) && view.createdTaskIds.every(x => typeof x === 'string') &&
    ['poRunId','pmRunId','poOutput','pmOutput','error','updatedAt','revisionId','revisionRunId','revisionOutput'].every(k => validText(view[k]));
  const validReview = (review, id, taskId) => {
    if (review == null) return true;
    if (!Object.hasOwn(productLabels, review.status) || !['kitty','sam','steve'].includes(review.assigneeId) || !['kitty','sam','steve'].includes(review.nextAssigneeId)) return false;
    if (review.teamWorkId == null) return review.status === 'awaiting_po' && review.assigneeId === 'kitty'; // V8.3, never dispatch
    if (review.teamWorkId !== id || review.taskId !== taskId || !validProductOutput(review)) return false;
    if(review.retryAvailable!=null&&typeof review.retryAvailable!=='boolean')return false;
    if(review.retryAvailable===true&&!(review.status==='blocked'&&review.assigneeId==='steve'&&review.nextAssigneeId==='steve'&&review.revisionRound>0&&review.revisionRunId&&!review.poRunId&&!review.pmRunId&&review.createdTaskIds.length===0))return false;
    if(review.pmRecoveryAvailable!=null&&typeof review.pmRecoveryAvailable!=='boolean')return false;
    if(review.pmRecoveryAvailable===true&&!(review.status==='blocked'&&review.assigneeId==='sam'&&review.nextAssigneeId==='sam'&&review.revisionRound>0&&review.revisionRunId&&review.poRunId&&review.pmRunId&&review.createdTaskIds.length===0))return false;
    // V8.4, or a new server before the first product round has been created.
    if (review.reviewHistory == null && review.revisionRound == null) return review.assigneeId !== 'steve' && review.status !== 'running_revision';
    if (review.reviewHistory == null && review.revisionRound===0) return review.status==='awaiting_po' && review.assigneeId==='kitty' && review.nextAssigneeId==='sam';
    return revisionContract(review) && review.reviewHistory.every(entry => entry &&
      Number.isSafeInteger(entry.round) && entry.round >= 0 && entry.round <= review.revisionRound &&
      Object.hasOwn(productLabels, entry.status) && validProductOutput(entry));
  };
  const productStepStates = review => {
    if (!review) return ['not_started','not_started'];
    const po = review.status === 'running_po' ? (review.poRunId?'running':'pending') : review.status === 'awaiting_po' ? 'pending'
      : review.status === 'changes_requested' ? 'changes_requested' : review.status === 'running_revision' ? 'not_started'
      : review.status === 'blocked' && review.assigneeId==='kitty' ? 'blocked' : review.status==='blocked'&&review.assigneeId==='steve'?'not_started':'succeeded';
    const pm = review.status === 'running_pm' ? (review.pmRunId?'running':'pending') : review.status === 'planned' ? 'succeeded'
      : review.status === 'blocked' && review.assigneeId==='sam' ? 'blocked' : 'not_started';
    return [po,pm];
  };
  const el = (tag, cls, text) => {
    const element = document.createElement(tag);
    if (cls) element.className = cls;
    if (text !== undefined) element.textContent = String(text);
    return element;
  };
  let works = [], capability = null, productCapability = null, revisionCapability = null, pmRecoveryCapability = null, fresh = false, refreshing = false, posting = false;
  let productPosting = '', productConsentId = '', productNotice = '', productUnknown = new Set(), productAccepted = new Set();
  let revisionPosting = null, revisionConsentKey = '', revisionUnknown = new Set(), revisionAccepted = new Set();
  let pmRecoveryPosting = null, pmRecoveryNotices = new Map();
  let pending = null, selectedId = null, notice = '', retryAfter = 0, summaryKey = '', historyKey = '', detailKey = '';
  const validText = value => value == null || typeof value === 'string';
  const validWork = work => work && typeof work.id === 'string' && typeof work.taskId === 'string' &&
    typeof work.title === 'string' && typeof work.description === 'string' &&
    Object.hasOwn(teamWorkStatuses, work.status) && Number.isInteger(work.stage) && work.stage >= 1 && work.stage <= 3 &&
    validText(work.error) && Array.isArray(work.steps) && work.steps.length === 3 &&
    validReview(work.productReview, work.id, work.taskId) && work.steps.every((step, i) => step && step.stage === i + 1 &&
      step.agentId === participants[i].agentId && step.runtimeId === participants[i].runtimeId &&
      Object.hasOwn(stepStates, step.status) && ['output', 'error', 'runId'].every(key => validText(step[key])));
  const active = () => works.find(work => work.status === 'running' || productRunning(work));
  const latest = () => active() || (pending && works.find(work => work.id === pending.id)) || works[0] || null;
  const canStart = () => mode === 'live' && fresh && capability?.available === true && capability?.busy !== true &&
    !posting && !pending && !productPosting && !revisionPosting && !pmRecoveryPosting && !active() && ui.description.value.trim().length > 0 && ui.consent.checked;
  const titleFromPrompt = text => {
    const singleLine = text.replace(/\s+/g, ' ').trim();
    return singleLine.length > 110 ? singleLine.slice(0, 109).trimEnd() + '…' : singleLine;
  };
  const route = (steps, review) => {
    const tile = (name, role, status, label = stepStates[status]) => {
      const step = el('div', 'team-work-step ' + status);
      step.append(el('strong', '', name), el('span', '', role), el('small', '', label));
      return step;
    };
    const tiles = participants.map((person, i) => tile(person.name, person.role, steps?.[i]?.status ?? 'not_started'));
    if (!review) return tiles;
    const [po,pm] = productStepStates(review);
    if (review.revisionRound > 0) {
      const status = review.status==='running_revision' ? (review.revisionRunId?'running':'pending') :
        review.status==='blocked'&&review.assigneeId==='steve' ? 'blocked' : 'succeeded';
      tiles.push(tile('Стив','Доработка · раунд '+review.revisionRound,status));
    }
    tiles.push(tile('Китти',review.revisionRound>0?'Повторная приёмка':'Продуктовая приёмка',po,
      po==='changes_requested'?'Запросила доработку':po==='not_started'?'Не запущена':stepStates[po]));
    if (review.status==='changes_requested'&&review.assigneeId==='steve') tiles.push(tile('Стив','Следующая доработка','pending','Назначена · не запущена'));
    if (retryRevision({productReview:review})) tiles.push(tile('Стив','Повтор после остановки','pending','Доступен · не запущен'));
    const pmLabel = pm !== 'not_started' ? stepStates[pm] : review.status==='changes_requested'||review.status==='running_revision'||retryRevision({productReview:review}) ?
      'Не запущен · план требует доработки' : 'Не запущен · только после одобрения PO';
    tiles.push(tile('Сэм','Планирование',pm,pmLabel));
    return tiles;
  };
  function renderControls() {
    ui.submit.disabled = !canStart();
    ui.consent.disabled = posting || Boolean(pending) || Boolean(productPosting) || Boolean(revisionPosting) || Boolean(pmRecoveryPosting);
    const message = mode !== 'live' ? 'Локальный сервис недоступен. AI не запускается в демо или офлайн.' :
      !fresh ? (notice || 'Проверяем доступность команды…') :
      pending || posting || productPosting || revisionPosting || pmRecoveryPosting ? 'Ожидаем подтверждения предыдущего запроса.' :
      active() ? 'Команда уже выполняет поручение. Наблюдайте за ходом работы в офисе.' :
      !capability?.available ? (capability?.reason || 'Стив и Анна должны быть подключены к своим реальным моделям.') :
      capability.busy ? 'Оркестратор занят другим запуском.' :
      'Команда готова принять поручение.';
    ui.availability.textContent = message;
  }
  function renderSummary() {
    const current = latest();
    const uncertain = pending && !works.some(work => work.id === pending.id);
    ui.summary.hidden = !current && !pending && !notice;
    if (ui.summary.hidden) return;
    const key = JSON.stringify([current?.id, current?.title, current?.status, current?.productReview,
      current?.steps.map(s => s.status), uncertain ? pending?.title : null, fresh, notice]);
    if (key === summaryKey) return;
    summaryKey = key;
    ui.summaryTitle.textContent = uncertain ? pending.title : (current?.title || 'Совместная работа команды');
    ui.summaryStatus.textContent = uncertain ? (notice || 'Поручение отправлено. Ожидаем подтверждения сервера…') :
      (!fresh ? 'Последнее сохранённое состояние · обновление недоступно' :
        current ? workLabel(current) : notice);
    ui.summaryRoute.replaceChildren(...(uncertain || current ? route(uncertain ? null : current?.steps, uncertain ? null : current?.productReview) : []));
    ui.summaryResults.disabled = !works.length;
  }
  function renderReviewOutputs(container, review) {
    if (review.revisionRunId || review.revisionOutput) {
      container.append(el('strong','','Стив · Claude Code · доработка'));
      if (review.revisionOutput) container.append(el('p','team-result-text',review.revisionOutput));
      if (review.revisionRunId) container.append(el('small','context-muted','Запуск: '+review.revisionRunId));
    }
    if (review.poRunId || review.poOutput) {
      container.append(el('strong','','Китти · OpenAI Codex'));
      if (review.poOutput) {
        let decision = null;
        try { const payload = JSON.parse(review.poOutput); if (['approve','revise'].includes(payload?.decision) && typeof payload.reason==='string') decision=payload; } catch {}
        if (decision && review.status!=='blocked') container.append(el('p','team-result-text',(decision.decision==='approve'?'Одобрено: ':'Нужна доработка: ')+decision.reason));
        else container.append(el('p','team-result-text',review.poOutput));
      }
      if (review.poRunId) container.append(el('small','context-muted','Запуск: '+review.poRunId));
    }
    if (review.pmRunId || review.pmOutput) {
      container.append(el('strong','','Сэм · Claude Code'));
      if (review.pmOutput && review.status !== 'planned') container.append(el('p','team-result-text',review.pmOutput));
      if (review.pmRunId) container.append(el('small','context-muted','Запуск: '+review.pmRunId));
    }
    if (review.error) container.append(el('p','engineering-error',review.error));
  }
  function renderResults() {
    if (!ui.resultDialog.open) return;
    if (!works.some(work => work.id === selectedId)) selectedId = latest()?.id || null;
    const listKey = JSON.stringify(works.map(work => [work.id, work.title, work.status, work.productReview]));
    if (historyKey !== listKey) {
      historyKey = listKey;
      ui.history.replaceChildren(...works.map(work => {
        const option = el('option', '', work.title + ' · ' + workLabel(work));
        option.value = work.id;
        return option;
      }));
    }
    ui.history.disabled = !works.length;
    if (selectedId) ui.history.value = selectedId;
    ui.resultsNotice.textContent = !fresh ? (notice || 'Показаны последние полученные данные; соединение недоступно.') :
      !works.length ? 'Пока нет поручений.' : 'Результаты этапов сохранены в офисе. Итог — технический план, а не выполненное изменение кода.';
    const current = works.find(work => work.id === selectedId);
    const boardTasks = typeof state === 'undefined' ? [] : (state.tasks || []).filter(t => current?.productReview?.createdTaskIds?.includes(t.id));
    const key = JSON.stringify([current || null, boardTasks]);
    if (key === detailKey) return;
    detailKey = key;
    ui.results.replaceChildren();
    if (!current) return;
    const workHeader = el('section', 'team-result-header');
    workHeader.append(el('h3', '', current.title));
    if (current.title !== current.description) workHeader.append(el('p', 'team-result-text', current.description));
    workHeader.append(el('span', 'team-result-badge ' + current.status, workLabel(current)));
    if (current.error) workHeader.append(el('p', 'engineering-error', current.error));
    ui.results.append(workHeader);
    for (const [i, stage] of current.steps.entries()) {
      const person = participants[i], card = el('article', 'team-result-card');
      const header = el('div', 'team-result-stage-header'), identity = el('div', 'team-result-person');
      identity.append(el('strong', '', person.name + ' · ' + person.role), el('small', 'context-muted', person.provider));
      header.append(identity, el('span', 'team-result-badge ' + stage.status, stepStates[stage.status]));
      card.append(header);
      if (stage.output) card.append(el('p', 'team-result-text', stage.output));
      if (stage.error) card.append(el('p', 'engineering-error', stage.error));
      ui.results.append(card);
    }
    const review = current.productReview;
    if (review) {
      const handoff = el('section', 'team-result-card');
      handoff.append(el('h3', '', awaitsPO(current) ? 'Следующий этап · Китти (PO)' : 'Продуктовая приёмка и планирование'),
        el('span', 'team-result-badge '+(review.status==='planned'?'completed':productRunning(current)?'running':review.status==='blocked'?'blocked':''), workLabel(current)));
      if (awaitsPO(current)) handoff.append(el('p','team-result-text','Приёмка ещё не выполнена. Китти проверит ценность и критерии готовности, а Сэм получит план только при одобрении.'));
      if (awaitsPmRecovery(current)) handoff.append(el('p','team-result-text','Китти одобрила план. Сэм уже завершил запрос, но сохранённый ответ обрезан. Можно проверить полный ответ без новых вызовов AI.'));
      if (retryRevision(current)) {
        handoff.append(el('p','team-result-text','Доработка Стива остановлена. Прошлая попытка сохранена. Можно явно начать новый раунд с зафиксированным замечанием Китти.'));
        handoff.append(el('p','context-muted','Новый запрос может расходовать токены. Китти и Сэм ещё не запускались в остановленном раунде.'));
      } else if (awaitsRevision(current)) {
        handoff.append(el('p','team-result-text',review.assigneeId==='steve'?
          'План возвращён Стиву. Следующая доработка назначена и ждёт разрешения владельца.':
          'План не принят. Нужна доработка Стивом, но этот сервер ещё не назначил её автоматически.'));
        handoff.append(el('p','context-muted','Сэм не запускался; задачи не созданы. План требует доработки.'));
      }
      if (revisionContract(review) && review.reviewHistory.length) {
        handoff.append(el('h3','','История продуктовой приёмки'));
        const rounds = [...review.reviewHistory].sort((a,b)=>a.round-b.round);
        for (const round of rounds) {
          const entry = el('section','product-revision-entry');
          entry.append(el('h4','',round.round===0?'Первичная приёмка':'Доработка · раунд '+round.round),
            el('span','team-result-badge '+(round.status==='planned'?'completed':round.status==='blocked'?'blocked':productRunning({productReview:round})?'running':''),productLabels[round.status]));
          renderReviewOutputs(entry,round);
          handoff.append(entry);
        }
        if (!rounds.some(round=>round.round===review.revisionRound)) renderReviewOutputs(handoff,review);
      } else {
        renderReviewOutputs(handoff,review);
      }
      if (review.createdTaskIds?.length) {
        handoff.append(el('strong','','Созданные задачи · '+review.createdTaskIds.length));
        const list=el('ul','product-task-list');
        for(const id of review.createdTaskIds){
          const task=boardTasks.find(t=>t.id===id),item=el('li','');
          item.append(el('strong','',task?.title||id));
          if(task?.description)item.append(el('p','team-result-text',task.description));
          if(task?.assigneeId)item.append(el('small','context-muted',typeof nameOf==='function'?nameOf(task.assigneeId):task.assigneeId));
          list.append(item);
        }
        handoff.append(list);
        const board=el('button','button secondary','Открыть задачи на доске');board.type='button';board.disabled=typeof showDialog!=='function';
        board.addEventListener('click',()=>{if(typeof showDialog==='function'){ui.resultDialog.close();showDialog('board-dialog');}});
        handoff.append(board);
      }
      ui.results.append(handoff);
    }
  }
  const selectedWork = () => works.find(work=>work.id===selectedId);
  function canProductStart(){
    const work=selectedWork();
    return Boolean(ui.resultDialog.open&&!ui.productConsent.disabled&&mode==='live'&&fresh&&work?.status==='completed'&&awaitsPO(work)&&modernReview(work)&&productCapability?.available===true&&productCapability.busy!==true&&
      !productPosting&&!revisionPosting&&!pmRecoveryPosting&&!productUnknown.has(work.id)&&!productAccepted.has(work.id)&&!posting&&!pending&&!active()&&productConsentId===work.id&&ui.productConsent.checked);
  }
  function renderProductControls(){
    const work=selectedWork(),visible=Boolean(ui.resultDialog.open&&work?.status==='completed'&&(awaitsPO(work)||productPosting===work.id));
    ui.productPanel.hidden=!visible;
    if(!visible||productConsentId!==work?.id){ui.productConsent.checked=false;productConsentId='';}
    const ready=visible&&mode==='live'&&fresh&&modernReview(work)&&productCapability?.available===true&&productCapability.busy!==true&&!productPosting&&!revisionPosting&&!pmRecoveryPosting&&!productUnknown.has(work.id)&&!productAccepted.has(work.id)&&!posting&&!pending&&!active();
    if(!ready){ui.productConsent.checked=false;productConsentId='';}
    ui.productConsent.disabled=!ready;
    ui.productSubmit.disabled=!canProductStart();
    ui.productNotice.textContent=!visible?'':productPosting===work.id?'Ожидаем фактическое решение команды…':productUnknown.has(work.id)?productNotice:
      mode!=='live'||!fresh?'Нет подтверждённой связи с сервером.':
      !modernReview(work)||!productCapability?'Приёмка пока недоступна на этом сервере.':
      !productCapability.available?(productCapability.reason||'Сначала подключите отдельные AI-адаптеры Китти и Сэма в разделе «Исполнение».'):
      productCapability.busy||active()?'Оркестратор уже выполняет работу.':'Китти готова к продуктовой приёмке.';
  }
  async function startProductReview(){
    if(!canProductStart())return;
    const id=selectedId;productPosting=id;productConsentId='';ui.productConsent.checked=false;productNotice='';
    render();
    // The backend owns the fixed route and durable idempotency. Never replay a POST from polling.
    try{
      const response=await fetch('/api/team-work/'+encodeURIComponent(id)+'/product-review',{method:'POST',headers:{'Content-Type':'application/json'},body:'{}',signal:AbortSignal.timeout(230000)});
      if(!response.ok)throw new Error('HTTP '+response.status);
      const review=await response.json(),work=works.find(w=>w.id===id);
      if(!work||!validReview(review,id,work.taskId)||!review||review.teamWorkId!==id||review.status==='awaiting_po')throw new Error('Invalid response');
      productAccepted.add(id);
      works=works.map(w=>w.id===id?{...w,productReview:keepNewestReview(w.productReview,review)}:w);
    }catch{
      productUnknown.add(id);productNotice='Исход запроса не подтверждён. Не повторяйте автоматически: проверьте сохранённый ход работы.';
      fresh=false;
    }finally{
      productPosting='';render();await refresh(true);
      if(typeof poll==='function')void poll();
    }
  }
  // A confirmed revision advances the durable round; a prior reject is no longer
  // the terminal state. Never regress a round when an older GET arrives after its POST.
  function keepNewestReview(prior, incoming) {
    if (!prior) return incoming;
    if (!incoming) return prior;
    const before=prior.revisionRound??0, after=incoming.revisionRound??0;
    if(before!==after)return before>after?prior:incoming;
    if(prior.status==='planned'&&prior.createdTaskIds?.length&&incoming.status!=='planned')return prior;
    const rank=status=>({awaiting_po:0,running_revision:1,running_po:2,running_pm:3,changes_requested:4,planned:4,blocked:4}[status]??-1);
    if(rank(prior.status)>rank(incoming.status))return prior;
    if(prior.status===incoming.status){
      const runId={running_revision:'revisionRunId',running_po:'poRunId',running_pm:'pmRunId'}[prior.status];
      if(runId&&prior[runId]&&!incoming[runId])return prior;
      if(revisionContract(prior)&&!revisionContract(incoming))return prior;
    }
    return incoming;
  }
  function revisionReady(work) {
    return Boolean(ui.resultDialog.open&&mode==='live'&&fresh&&work?.status==='completed'&&awaitsRevision(work)&&
      modernReview(work)&&revisionContract(work.productReview)&&work.productReview.assigneeId==='steve'&&work.productReview.nextAssigneeId==='steve'&&
      revisionCapability?.available===true&&revisionCapability.busy!==true&&!posting&&!pending&&!productPosting&&!revisionPosting&&!pmRecoveryPosting&&
      !revisionUnknown.has(revisionKey(work))&&!revisionAccepted.has(revisionKey(work))&&!active());
  }
  function canRevisionStart() {
    const work=selectedWork();
    return revisionReady(work)&&!ui.revisionConsent.disabled&&ui.revisionConsent.checked&&revisionConsentKey===revisionKey(work);
  }
  function renderRevisionControls() {
    const work=selectedWork(), key=revisionKey(work), isPosting=Boolean(work&&revisionPosting?.id===work.id),
      visible=Boolean(ui.resultDialog.open&&work?.status==='completed'&&(awaitsRevision(work)||isPosting));
    ui.revisionPanel.hidden=!visible;
    const ready=visible&&revisionReady(work);
    if(!ready||revisionConsentKey!==key){ui.revisionConsent.checked=false;revisionConsentKey='';}
    ui.revisionConsent.disabled=!ready;
    ui.revisionSubmit.disabled=!canRevisionStart();
    const round=(isPosting?revisionPosting.expectedRound:work?.productReview?.revisionRound??0)+1;
    const retry=retryRevision(work);
    ui.revisionHeading.textContent=(retry?'Повтор доработки · раунд ':'Доработка плана · раунд ')+round;
    ui.revisionSubmit.textContent=retry?'Повторить доработку Стивом':'Запустить доработку Стивом';
    const previous=retry?[...work.productReview.reviewHistory].reverse().find(item=>item.status==='changes_requested'&&item.poOutput):null;
    const poOutput=retry?previous?.poOutput:awaitsRevision(work)?work.productReview.poOutput:null;
    let reason=poOutput;
    try { const parsed=JSON.parse(poOutput); if(parsed?.decision==='revise'&&typeof parsed.reason==='string') reason=parsed.reason; } catch {}
    ui.revisionReason.textContent=reason?'Замечание Китти: '+reason:'';
    ui.revisionReason.hidden=!reason;
    ui.revisionNotice.textContent=!visible?'':isPosting?'Запрос отправлен. Следим за фактическим ходом команды…':
      revisionUnknown.has(key)?'Исход запроса не подтверждён. Автоматический повтор запрещён; история должна подтвердить новый раунд.':
      revisionAccepted.has(key)?'Запрос принят. Проверяем сохранённый новый раунд.':
      mode!=='live'||!fresh?'Нет подтверждённой связи с сервером.':
      !revisionContract(work.productReview)||!revisionCapability?'Доработка пока недоступна на этом сервере.':
      work.productReview.assigneeId!=='steve'||work.productReview.nextAssigneeId!=='steve'?'Доработка ещё не назначена Стиву на сервере.':
      !revisionCapability.available?(revisionCapability.reason||'Подключите персональные AI-адаптеры Стива, Китти и Сэма.'):
      revisionCapability.busy||active()||posting||productPosting||revisionPosting||pmRecoveryPosting?'Оркестратор уже выполняет работу.':retry?
      'Предыдущая попытка остановлена. Новый явный запуск может расходовать лимиты; прежний результат не будет выдан за принятый.':'Стив готов к доработке. Сэм получит план только после одобрения Китти.';
  }
  async function startRevision() {
    if(!canRevisionStart())return;
    const work=selectedWork(), id=work.id, key=revisionKey(work),
      record={clientId:crypto.randomUUID(),expectedRound:work.productReview.revisionRound};
    revisionPosting={id,expectedRound:record.expectedRound};revisionConsentKey='';ui.revisionConsent.checked=false;render();
    // No automatic retry or implicit authorization of the next round.
    try {
      const response=await fetch('/api/team-work/'+encodeURIComponent(id)+'/product-revision',{
        method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(record),signal:AbortSignal.timeout(330000)});
      if(!response.ok)throw new Error('HTTP '+response.status);
      const review=await response.json();
      const normalized=value=>typeof value==='string'?value.replace(/-/g,'').toLowerCase():'';
      if(!validReview(review,id,work.taskId)||!revisionContract(review)||review.revisionRound!==record.expectedRound+1||
        normalized(review.revisionId)!==normalized(record.clientId))throw new Error('Invalid response');
      revisionAccepted.add(key);
      works=works.map(w=>w.id===id?{...w,productReview:keepNewestReview(w.productReview,review)}:w);
    } catch {
      revisionUnknown.add(key);fresh=false;
    } finally {
      revisionPosting=null;render();await refresh(true);
      if(typeof poll==='function')void poll();
    }
  }
  function pmRecoveryReady(work) {
    return Boolean(ui.resultDialog.open&&mode==='live'&&fresh&&work?.status==='completed'&&awaitsPmRecovery(work)&&
      modernReview(work)&&revisionContract(work.productReview)&&pmRecoveryCapability?.available===true&&pmRecoveryCapability.busy!==true&&
      !posting&&!pending&&!productPosting&&!revisionPosting&&!pmRecoveryPosting&&!active());
  }
  function renderPmRecoveryControls() {
    const work=selectedWork(), visible=Boolean(ui.resultDialog.open&&work?.status==='completed'&&(awaitsPmRecovery(work)||pmRecoveryPosting?.id===work.id));
    ui.pmRecoveryPanel.hidden=!visible;
    ui.pmRecoverySubmit.disabled=!visible||!pmRecoveryReady(work);
    ui.pmRecoveryNotice.textContent=!visible?'':pmRecoveryPosting?.id===work.id?'Проверяем сохранённый ответ и создаём карточки одной транзакцией…':
      mode!=='live'||!fresh?'Нет подтверждённой связи с сервером.':!pmRecoveryCapability?'Восстановление недоступно на этом сервере.':
      !pmRecoveryCapability.available?(pmRecoveryCapability.reason||'Недоступен локальный адаптер Сэма.'):
      pmRecoveryCapability.busy||active()||posting||productPosting||revisionPosting||pmRecoveryPosting?'Оркестратор уже выполняет работу.':
      pmRecoveryNotices.get(revisionKey(work))||'Старый ответ и решения остаются в истории. Повтор этого действия не создаёт дубликаты.';
  }
  async function recoverPm() {
    const work=selectedWork();if(!pmRecoveryReady(work))return;
    const id=work.id,key=revisionKey(work), expectedRound=work.productReview.revisionRound;
    pmRecoveryPosting={id,expectedRound};pmRecoveryNotices.delete(key);render();
    try {
      const response=await fetch('/api/team-work/'+encodeURIComponent(id)+'/recover-pm',{
        method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({expectedRound}),signal:AbortSignal.timeout(30000)});
      if(!response.ok)throw new Error('HTTP '+response.status);
      const review=await response.json();
      if(!validReview(review,id,work.taskId)||review.status!=='planned'||review.revisionRound!==expectedRound||review.pmRunId!==work.productReview.pmRunId||!review.createdTaskIds.length)throw new Error('Invalid response');
      works=works.map(w=>w.id===id?{...w,productReview:keepNewestReview(w.productReview,review)}:w);
    } catch {
      pmRecoveryNotices.set(key,'Восстановление не подтверждено. Проверяем историю; если сервер не создал задачи, допустим новый явный запрос проверки, без вызовов AI.');fresh=false;
    } finally {
      pmRecoveryPosting=null;render();await refresh(true);if(typeof poll==='function')void poll();
    }
  }
  function render() { renderControls(); renderSummary(); renderResults(); renderProductControls(); renderRevisionControls(); renderPmRecoveryControls(); }
  async function get(path) {
    const response = await fetch(path, { cache: 'no-store', signal: AbortSignal.timeout(5000) });
    if (!response.ok) { const error = new Error('HTTP ' + response.status); error.status = response.status; throw error; }
    return response.json();
  }
  async function refresh(force = false) {
    if (mode !== 'live') { fresh = false; productCapability=null; revisionCapability=null; pmRecoveryCapability=null; render(); return; }
    if (refreshing || (!force && Date.now() < retryAfter)) { render(); return; }
    refreshing = true;
    try {
      const [list, cap] = await Promise.all([get('/api/team-work'), get('/api/team-work/capabilities')]);
      if (mode !== 'live') return;
      if (!Array.isArray(list) || !list.every(validWork) || typeof cap?.available !== 'boolean' ||
          (cap.busy != null && typeof cap.busy !== 'boolean') || !validText(cap.reason)) throw new Error('Invalid response');
      // Ignore stale GETs that could regress an already acknowledged immutable product route.
      works = list.map(work=>{
        const prior=works.find(w=>w.id===work.id)?.productReview;
        if(modernReview(work)&&!awaitsPO(work))productAccepted.add(work.id);
        return prior?{...work,productReview:keepNewestReview(prior,work.productReview)}:work;
      });
      productCapability = null;
      if (works.some(work => modernReview(work) && (awaitsPO(work) || productRunning(work)))) {
        try {
          const value = await get('/api/team-work/product-capabilities');
          if (typeof value?.available === 'boolean' && typeof value.busy === 'boolean' && validText(value.reason)) productCapability = value;
        } catch {} // Older servers remain read-only for product review.
      }
      revisionCapability = null;
      if (works.some(work=>modernReview(work)&&revisionContract(work.productReview)&&(awaitsRevision(work)||productRunning(work)))) {
        try {
          const value = await get('/api/team-work/revision-capabilities');
          if (typeof value?.available==='boolean' && typeof value.busy==='boolean' && validText(value.reason)) revisionCapability=value;
        } catch {} // Older servers remain read-only; never suggest running a real unsupported route.
      }
      pmRecoveryCapability=null;
      if(works.some(work=>modernReview(work)&&revisionContract(work.productReview)&&awaitsPmRecovery(work))){
        try{const value=await get('/api/team-work/pm-recovery-capabilities');if(typeof value?.available==='boolean'&&typeof value.busy==='boolean'&&validText(value.reason))pmRecoveryCapability=value;}catch{}
      }
      if (mode !== 'live') return;
      capability = cap; fresh = true; retryAfter = 0;
      if (pending && works.some(work => work.id === pending.id)) {
        pending = null;
        notice = '';
      } else if (pending && !posting) {
        // The last POST outcome is unknown. No auto-retry. The fresh history
        // did not show this ID, so a NEW explicit submission may be made.
        pending = null;
        notice = 'Предыдущее поручение не найдено в истории. Автоматический повтор не выполнен.';
      } else if (!pending && !posting && works.some(work => work.status === 'running')) notice = '';
    } catch (error) {
      fresh = false; capability = null; productCapability = null; revisionCapability = null; pmRecoveryCapability = null;
      notice = error?.status === 404 ? 'Сервер ещё не поддерживает совместную работу V8.2.' :
        'Не удалось обновить состояние команды. Новые запросы отключены до восстановления связи.';
      retryAfter = Date.now() + 8000;
    } finally { refreshing = false; render(); }
  }
  function openResults(id = null) {
    if (ui.formDialog.open) ui.formDialog.close();
    selectedId = id || latest()?.id || null;
    if (!ui.resultDialog.open) ui.resultDialog.showModal();
    detailKey = ''; historyKey = '';
    render();
    void refresh(true);
  }
  ui.open.addEventListener('click', () => {
    if (!ui.formDialog.open) ui.formDialog.showModal();
    render(); void refresh(true);
  });
  ui.formHistory.addEventListener('click', () => openResults());
  ui.summaryResults.addEventListener('click', () => openResults());
  ui.history.addEventListener('change', () => { selectedId = ui.history.value; render(); });
  ui.resultDialog.addEventListener('close',()=>{
    productConsentId='';ui.productConsent.checked=false;ui.productSubmit.disabled=true;
    revisionConsentKey='';ui.revisionConsent.checked=false;ui.revisionSubmit.disabled=true;
  });
  ui.productConsent.addEventListener('change',()=>{if(ui.productConsent.disabled)ui.productConsent.checked=false;productConsentId=ui.productConsent.checked?selectedId:'';ui.productSubmit.disabled=!canProductStart();});
  ui.productSubmit.addEventListener('click',()=>void startProductReview());
  ui.revisionConsent.addEventListener('change',()=>{
    const work=selectedWork();
    if(ui.revisionConsent.disabled||!revisionReady(work))ui.revisionConsent.checked=false;
    revisionConsentKey=ui.revisionConsent.checked?revisionKey(work):'';
    ui.revisionSubmit.disabled=!canRevisionStart();
  });
  ui.revisionSubmit.addEventListener('click',()=>void startRevision());
  ui.pmRecoverySubmit.addEventListener('click',()=>void recoverPm());
  for (const input of [ui.description, ui.consent]) input.addEventListener('input', renderControls);
  ui.consent.addEventListener('change', renderControls);
  ui.form.addEventListener('submit', async event => {
    event.preventDefault();
    if (!canStart()) return;
    const description = ui.description.value.trim();
    const record = { clientId: crypto.randomUUID(), title: titleFromPrompt(description), description };
    const normalizedId = record.clientId.replace(/-/g, '').toLowerCase();
    posting = true;
    pending = { id: normalizedId, title: record.title };
    selectedId = normalizedId; notice = '';
    ui.consent.checked = false;
    ui.formDialog.close();
    render();
    try {
      const response = await fetch('/api/team-work', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(record),
        signal: AbortSignal.timeout(330000)
      });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const result = await response.json();
      if (!validWork(result) || result.id !== normalizedId) throw new Error('Invalid response');
      works = [result, ...works.filter(work => work.id !== result.id)];
      pending = null; selectedId = result.id; notice = '';
      ui.description.value = '';
    } catch {
      notice = 'Ответ на запуск не подтверждён. Проверяем сохранённую историю; автоматический повтор запрещён.';
      fresh = false;
    } finally {
      posting = false;
      render();
      await refresh(true);
      if (typeof poll === 'function') void poll();
    }
  });
  return { refresh, openResults, busy:()=>Boolean(posting||pending||productPosting||revisionPosting||pmRecoveryPosting||active()) };
})();
function teamWorkBusy(){return teamWorkUI.busy();}
function refreshTeamWork() { return teamWorkUI.refresh(); }
function openTeamWorkDetail(id) { return teamWorkUI.openResults(id); }
void refreshTeamWork();
