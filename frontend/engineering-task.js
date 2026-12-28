'use strict';
const engineeringWorkspaceLabels = {
  not_prepared: 'Копия не подготовлена',
  preparing: 'Подготовка…',
  ready: 'Рабочая копия готова',
  blocked: 'Подготовка заблокирована'
};
function engineeringWorkspaceLabel(value) {
  return Object.hasOwn(engineeringWorkspaceLabels, value) ? engineeringWorkspaceLabels[value] : 'Состояние неизвестно';
}

const engineeringTaskUI = (() => {
  const projectSelect = document.getElementById('task-project');
  const dialog = document.getElementById('engineering-task-dialog');
  const subtitle = document.getElementById('engineering-task-subtitle');
  const details = document.getElementById('engineering-task-detail');
  const notice = document.getElementById('engineering-task-notice');
  const refresh = document.getElementById('engineering-task-refresh');
  const prepare = document.getElementById('engineering-task-prepare');
  let projectGeneration = 0, generation = 0, selected = null, view = null, enabled = false;
  let documentCapability = null, documentView = null, documentFresh = false;
  let codeCapability = null, codeView = null, codeFresh = false, codeApiSupported = false;
  const codeIntents = new Map();
  let reviewCapability = null, reviewView = null, reviewFresh = false, reviewPanel = null;
  let reviewTimer = null, reviewReads = 0;
  let publicationCapability = null, publicationView = null, publicationFresh = false, publicationPanel = null;
  let publicationTimer = null, publicationReads = 0;
  let prReviewCapability = null, prReviewView = null, prReviewFresh = false, prReviewPanel = null;
  let prReviewTimer = null, prReviewReads = 0, prReviewLoading = false, prReviewPublication = null;
  let prReviewReading = null;
  let revisionCapability = null, revisionView = null, revisionFresh = false, revisionPanel = null;
  let revisionTimer = null, revisionReads = 0, revisionReading = null, revisionPriorReview = null;
  let revisionLoading = false;
  let revisionHistory = [], revisionCampaign = null, revisionModern = false;
  const revisionSnapshots = new Map();
  // Remember a submission even after closing/reopening the task or losing its response.
  // The server independently enforces the one-retry limit for the exact revision.
  const prRetryRequests = new Map();
  // A second model invocation or push must never be triggered by a lost HTTP reply.
  const revisionRequests = new Map();
  const pending = new Set();
  const el = (tag, cls, value) => {
    const result = document.createElement(tag);
    if (cls) result.className = cls;
    if (value !== undefined) result.textContent = String(value);
    return result;
  };
  const option = (value, label) => {
    const result = el('option', '', label);
    result.value = value;
    return result;
  };
  const row = (label, value) => {
    const result = el('div', 'engineering-field');
    result.append(el('dt', '', label), el('dd', '', value || '—'));
    return result;
  };
  const isView = (v, id) => v && v.taskId === id && typeof v.projectId === 'string' &&
    typeof v.assigneeId === 'string' && typeof v.taskStatus === 'string' &&
    Object.hasOwn(engineeringWorkspaceLabels, v.workspaceState) &&
    ['workspaceId', 'workspaceAssigneeId', 'branch', 'baseCommit', 'error']
      .every(k => v[k] == null || typeof v[k] === 'string');
  const get = async path => {
    const response = await fetch(path, { cache: 'no-store', signal: AbortSignal.timeout(5000) });
    if (!response.ok) throw new Error('HTTP ' + response.status);
    return response.json();
  };
  const taskPath = id => '/api/engineering/tasks/' + encodeURIComponent(id);
  const taskRole = id => typeof getAgent === 'function' ? getAgent(id)?.role : null;
  const agentLabel = id => typeof nameOf === 'function' ? nameOf(id) : id;
  // Missing identity fields are supported only for the legacy Victor/Steve API.
  const pairOf = d => {
    if (!d) return null;
    if ((d.authorId == null) !== (d.reviewerId == null)) return null;
    const a = d.authorId ?? 'victor', r = d.reviewerId ?? 'steve';
    return ((a === 'victor' && ['steve','foxy'].includes(r)) || (a === 'foxy' && r === 'victor')) ? {a,r} : null;
  };
  const pairMatches = (d, rec) => {
    const p=pairOf(d), q=pairOf(rec);
    return Boolean(p && q && p.a === q.a && p.r === q.r);
  };
  const requestedPeer = () => documentCapability && Object.hasOwn(documentCapability,'peerAvailable');
  const knownDeveloper = id => ['victor','foxy'].includes(id);
  const displayPair = () => pairOf(documentView) || (requestedPeer() ?
    (view?.assigneeId === 'foxy' ? {a:'foxy',r:'victor'} : {a:'victor',r:'foxy'}) : {a:'victor',r:'steve'});
  const nameForms = {victor:['Виктор','Виктора','Виктору','Виктором'], steve:['Стив','Стива','Стиву','Стивом'], foxy:['Фокси','Фокси','Фокси','Фокси']};
  // Translate only UI-owned static labels, never the raw model verdict/content.
  const who = s => {
    const p = displayPair();
    return s.replace(/Виктор(?:ом|а|у)?|Стив(?:ом|а|у)?/g, match => {
      const source = match.startsWith('Виктор') ? 'victor' : 'steve';
      const target = source === 'victor' ? p.a : p.r;
      return nameForms[target][nameForms[source].indexOf(match)] || match;
    });
  };
  const busy = () => selected && pending.has(selected);
  const canPrepare = () => Boolean(dialog.open && mode === 'live' && view && enabled && !busy() &&
    view.workspaceState === 'not_prepared' && ['backlog', 'in_progress'].includes(view.taskStatus) &&
    ['Developer', 'Tech Lead'].includes(taskRole(view.assigneeId)));
  const validDocument = (d, id) => d && d.taskId === id && typeof d.workspaceId === 'string' &&
    typeof d.runId === 'string' && ['proposing','proposal_ready','applying','applied','blocked'].includes(d.status) &&
    pairOf(d)?.a === view?.assigneeId &&
    (d.path == null || d.path === 'docs/github-publishing-policy.md');
  const validReview = (r, id, doc) => r && r.taskId === id && r.workspaceId === doc.workspaceId &&
    r.documentRunId === doc.runId && r.documentSha256 === doc.proposalSha256 &&
    ['running','approved','changes_requested','blocked'].includes(r.status) &&
    (r.runId == null || typeof r.runId === 'string') && (r.summary == null || typeof r.summary === 'string') &&
    (r.error == null || typeof r.error === 'string') && (r.findings == null ||
      (Array.isArray(r.findings) && r.findings.length <= 8 && r.findings.every(f => typeof f === 'string'))) &&
    (r.status === 'approved' ? r.decision === 'approve' && typeof r.summary === 'string' && r.findings?.length === 0 :
      r.status === 'changes_requested' ? r.decision === 'changes_requested' && typeof r.summary === 'string' && r.findings?.length > 0 :
      r.decision == null);
  function cancelReviewRead() {
    if (reviewTimer !== null) clearTimeout(reviewTimer);
    reviewTimer = null;
  }
  function renderReview() {
    if (!reviewPanel) return;
    reviewPanel.replaceChildren();
    reviewPanel.append(el('h3', '', who('Стив — инженерное ревью')));
    if (!reviewFresh) {
      reviewPanel.append(el('p', 'context-muted', 'Не удалось подтвердить состояние ревью. Обновите состояние.'));
      return;
    }
    if (!reviewView) {
      const automatic = reviewCapability?.automatic === true;
      const label = !automatic ? 'Автоматическое ревью отключено' :
        reviewCapability?.available !== true ? who('Ожидает доступности Стива') : who('Ожидает автоматической передачи Стиву');
      reviewPanel.append(el('span', 'engineering-badge warn', label));
      if (reviewCapability?.reason) reviewPanel.append(el('p', 'context-muted', reviewCapability.reason));
      reviewPanel.append(el('p', 'context-muted', automatic ? 'Действия пользователя не требуются. Публикация пока не разрешена.' :
        'Ревью не запускается до разрешения инженерного режима. Публикация пока не разрешена.'));
      return;
    }
    const labels = { running: who('Стив проверяет документ'), approved: who('Стив одобрил локальный документ'),
      changes_requested: who('Стив вернул замечания Виктору'), blocked: 'Ревью остановлено' };
    reviewPanel.append(el('span', 'engineering-badge ' + (reviewView.status === 'approved' ? 'good' : 'warn'), labels[reviewView.status]));
    if (reviewView.summary) reviewPanel.append(el('p', '', reviewView.summary));
    if (reviewView.findings?.length) {
      const list = el('ul', 'engineering-review-findings');
      for (const finding of reviewView.findings) list.append(el('li', '', finding));
      reviewPanel.append(list);
    }
    if (reviewView.error) reviewPanel.append(el('p', 'engineering-error', reviewView.error));
    if (reviewView.status === 'approved') reviewPanel.append(el('p', 'context-muted', 'Одобрено только проверенное содержимое файла. Commit, push и публикация PR ещё не выполнены.'));
    else if (reviewView.status === 'changes_requested') reviewPanel.append(el('p', 'context-muted', who('Нужны исправления Виктора. Документ не одобрен, публикация не разрешена.')));
    else if (reviewView.status === 'blocked') reviewPanel.append(el('p', 'context-muted', 'Автоматический повтор запрещён; требуется устранить причину.'));
  }
  async function readReview(id, current, doc) {
    try {
      const result = await get(taskPath(id) + '/document/review');
      if (current !== generation || !dialog.open || selected !== id || documentView !== doc) return;
      if (!Object.hasOwn(result, 'review') || (result.review !== null && !validReview(result.review, id, doc))) throw new Error('Некорректное состояние ревью');
      reviewView = result.review; reviewFresh = true;
    } catch {
      if (current !== generation || !dialog.open || selected !== id || documentView !== doc) return;
      reviewView = null; reviewFresh = false;
    }
    renderReview();
    scheduleReviewRead(id, current, doc);
  }
  function scheduleReviewRead(id, current, doc) {
    cancelReviewRead();
    if (reviewReads >= 40 || typeof setTimeout !== 'function' || !reviewFresh ||
        !(reviewView?.status === 'running' || (!reviewView && reviewCapability?.automatic === true))) return;
    reviewTimer = setTimeout(() => {
      reviewTimer = null;
      if (current !== generation || !dialog.open || selected !== id || documentView !== doc) return;
      reviewReads++;
      void readReview(id, current, doc);
    }, 2500);
  }
  const publicationStates = ['committing','committed','pushing','pushed','creating_pr','pr_created','blocked'];
  const canonicalPullRequest = (number, url) => Number.isInteger(number) && number > 0 && number <= 2147483647 &&
    url === `https://github.com/PlatonovLex/virtual-office/pull/${number}`;
  const validPublication = (p, id, doc) => p && p.taskId === id && p.workspaceId === doc.workspaceId &&
    p.documentRunId === doc.runId && p.documentSha256 === doc.proposalSha256 && publicationStates.includes(p.status) &&
    (p.error == null || typeof p.error === 'string') &&
    (p.commitSha == null || /^[a-f0-9]{40}$/.test(p.commitSha)) &&
    (['committed','pushing','pushed','creating_pr','pr_created'].includes(p.status) ? typeof p.commitSha === 'string' : true) &&
    (p.status === 'pr_created' ? canonicalPullRequest(p.prNumber,p.prUrl) : p.prNumber == null && p.prUrl == null);
  function cancelPublicationRead() {
    if (publicationTimer !== null) clearTimeout(publicationTimer);
    publicationTimer = null;
  }
  function renderPublication() {
    if (!publicationPanel) return;
    publicationPanel.replaceChildren();
    publicationPanel.append(el('h3', '', who('Виктор — публикация в GitHub')));
    if (!publicationFresh) {
      publicationPanel.append(el('p', 'context-muted', 'Не удалось подтвердить состояние публикации. Обновите состояние.'));
      return;
    }
    if (!publicationView) {
      const automatic = publicationCapability?.automatic === true;
      const label = !automatic ? 'Автоматическая публикация отключена' :
        publicationCapability?.available !== true ? 'Ожидает доступа к GitHub' : 'Ожидает автоматической публикации';
      publicationPanel.append(el('span', 'engineering-badge warn', label));
      if (typeof publicationCapability?.reason === 'string') publicationPanel.append(el('p', 'context-muted', publicationCapability.reason));
      publicationPanel.append(el('p', 'context-muted', who('Сначала commit и push в ветку задачи, затем PR в GitHub. Ревью Стива в GitHub ещё не отправлено.')));
      return;
    }
    const labels = { committing: who('Виктор создаёт commit'), committed: 'Commit подтверждён', pushing: who('Виктор отправляет ветку в GitHub'),
      pushed: 'Ветка отправлена', creating_pr: who('Виктор создаёт Pull Request'), pr_created: 'Pull Request создан', blocked: 'Публикация остановлена' };
    publicationPanel.append(el('span', 'engineering-badge ' + (publicationView.status === 'pr_created' ? 'good' : 'warn'), labels[publicationView.status]));
    if (publicationView.commitSha) publicationPanel.append(row('Commit SHA', publicationView.commitSha));
    if (publicationView.status === 'pr_created') {
      // Only a canonical, exact GitHub HTTPS URL for the verified PR may become a link.
      const link = el('a', 'button secondary', `Открыть Pull Request #${publicationView.prNumber}`);
      link.href = `https://github.com/PlatonovLex/virtual-office/pull/${publicationView.prNumber}`;
      link.target = '_blank'; link.rel = 'noopener noreferrer';
      publicationPanel.append(link, el('p', 'context-muted', prReviewCapability ?
        'Статус ревью указан отдельно. Merge этой операцией не выполняется.' :
        who('PR открыт для ревью. Ревью Стива в GitHub ещё не отправлено; одобрение и merge не выполнены.')));
    } else if (publicationView.status === 'blocked') {
      if (publicationView.error) publicationPanel.append(el('p', 'engineering-error', publicationView.error));
      publicationPanel.append(el('p','context-muted',who('Автоматический повтор запрещён; некоторые шаги могли завершиться. Ревью Стива в GitHub не подтверждено.')));
    } else publicationPanel.append(el('p', 'context-muted', 'Действия пользователя не требуются. GitHub-ревью ещё не отправлено.'));
  }
  async function readPublication(id, current, doc) {
    try {
      const result = await get(taskPath(id) + '/document/publication');
      if (current !== generation || !dialog.open || selected !== id || documentView !== doc) return;
      if (!result || !Object.hasOwn(result, 'publication') || (result.publication !== null && !validPublication(result.publication, id, doc))) throw new Error('Некорректное состояние публикации');
      publicationView = result.publication; publicationFresh = true;
    } catch {
      if (current !== generation || !dialog.open || selected !== id || documentView !== doc) return;
      publicationView = null; publicationFresh = false;
    }
    renderPublication();
    // Publication and review are separate durable operations. A confirmed PR is the
    // sole entry point for the latter; do not ask for it while Git is still publishing.
    if (prReviewCapability && publicationFresh && publicationView?.status === 'pr_created') {
      await startPrReviewRead(id, current, doc, publicationView);
    } else renderPrReview();
    if (current !== generation || !dialog.open || selected !== id || documentView !== doc) return;
    schedulePublicationRead(id, current, doc);
  }
  function schedulePublicationRead(id, current, doc) {
    cancelPublicationRead();
    if (publicationReads >= 120 || typeof setTimeout !== 'function' || !publicationFresh ||
        !(publicationView && publicationView.status !== 'pr_created' && publicationView.status !== 'blocked' ||
          !publicationView && publicationCapability?.automatic === true)) return;
    publicationTimer = setTimeout(() => {
      publicationTimer = null;
      if (current !== generation || !dialog.open || selected !== id || documentView !== doc) return;
      publicationReads++;
      void readPublication(id, current, doc);
    }, 2500);
  }
  const prReviewStates = ['running', 'verdict_ready', 'posting', 'commented', 'blocked'];
  const canonicalPrReview = (pub, reviewId, reviewUrl) =>
    Number.isSafeInteger(reviewId) && reviewId > 0 &&
    canonicalPullRequest(pub.prNumber, pub.prUrl) && reviewUrl === pub.prUrl + '#pullrequestreview-' + reviewId;
  const safeRunId = value => typeof value === 'string' && /^[a-f0-9]{32}$/.test(value);
  const reviewText = (value, limit) => typeof value === 'string' && value.trim().length > 0 && value.length <= limit;
  function validPrReview(rec, id, doc, pub) {
    if (!rec || rec.taskId !== id || rec.commitSha !== pub.commitSha || rec.prNumber !== pub.prNumber ||
        rec.prUrl !== pub.prUrl || !canonicalPullRequest(rec.prNumber, rec.prUrl) || !pairMatches(doc,rec) ||
        (rec.workspaceId != null && rec.workspaceId !== doc.workspaceId) ||
        (rec.documentRunId != null && rec.documentRunId !== doc.runId) ||
        (rec.documentSha256 != null && rec.documentSha256 !== doc.proposalSha256) ||
        !prReviewStates.includes(rec.status) ||
        typeof rec.updatedAt !== 'string' || !Number.isFinite(Date.parse(rec.updatedAt)) ||
        (rec.runId != null && !safeRunId(rec.runId)) ||
        (rec.status !== 'blocked' && !safeRunId(rec.runId)) ||
        (rec.status === 'blocked' ? !reviewText(rec.error, 500) : rec.error != null) ||
        !Array.isArray(rec.findings) || rec.findings.length > 8 || rec.findings.some(f => !reviewText(f, 1000)) ||
        (rec.status === 'commented' ? !canonicalPrReview(pub, rec.reviewId, rec.reviewUrl) :
          rec.reviewId != null || rec.reviewUrl != null)) return false;
    const noVerdict = rec.decision == null && rec.summary == null && rec.findings.length === 0;
    const validVerdict = safeRunId(rec.runId) && reviewText(rec.summary, 1200) &&
      (rec.decision === 'approve' ? rec.findings.length === 0 :
        rec.decision === 'changes_requested' && rec.findings.length > 0);
    if (['retryAvailable', 'previousRunId', 'retryCount'].some(k => Object.hasOwn(rec, k))) {
      if (typeof rec.retryAvailable !== 'boolean' || ![0, 1].includes(rec.retryCount) ||
          (rec.retryCount === 0 ? rec.previousRunId !== null :
            !safeRunId(rec.previousRunId) || !safeRunId(rec.runId) || rec.previousRunId === rec.runId) ||
          (rec.retryAvailable && (rec.retryCount !== 0 || rec.status !== 'blocked' || !noVerdict || !safeRunId(rec.runId)))) return false;
    }
    return rec.status === 'running' ? noVerdict :
      rec.status === 'blocked' ? noVerdict || validVerdict : validVerdict;
  }
  const canReadPrReview = () => typeof prReviewCapability?.available === 'boolean' &&
    typeof prReviewCapability?.automatic === 'boolean';
  const prRetryKey = review => review.taskId + ':' + review.runId;
  const prRetryForRevision = (id, pub) => [...prRetryRequests.values()].find(attempt =>
    attempt.taskId === id && attempt.commitSha === pub?.commitSha && attempt.prNumber === pub?.prNumber);
  const canRetryPrReview = (review, id, current, doc, pub) => Boolean(mode === 'live' &&
    currentPrReview(id, current, doc, pub) && prReviewFresh && prReviewView === review &&
    validPrReview(review, id, doc, pub) && review.retryAvailable === true &&
    safeRunId(doc.workspaceId) && safeRunId(doc.runId) && /^[a-f0-9]{64}$/.test(doc.proposalSha256 || '') &&
    review.workspaceId === doc.workspaceId && review.documentRunId === doc.runId &&
    review.documentSha256 === doc.proposalSha256 &&
    prReviewCapability?.available === true && prReviewCapability?.automatic === true &&
    prReviewCapability?.busy === false && !busy() && !prRetryForRevision(id, pub));
  const retryNotice = attempt => attempt.phase === 'unknown' ?
    'Результат запроса не подтверждён. При необходимости обновите состояние; повторный запрос не отправится.' :
    'Запрос на повтор отправлен. Статус проверяется отдельно, без дополнительных вызовов AI.';
  async function retryPrReview(review, id, current, doc, pub) {
    if (!canRetryPrReview(review, id, current, doc, pub)) return;
    if (typeof confirm !== 'function' || !confirm(who('Запустить повторное ревью Стива через закреплённый AI-адаптер? Это один новый реальный вызов AI, который может расходовать квоту подписки.'))) return;
    if (!canRetryPrReview(review, id, current, doc, pub)) return;
    const attempt = { taskId: id, runId: review.runId, commitSha: review.commitSha, prNumber: review.prNumber, phase: 'sending' };
    prRetryRequests.set(prRetryKey(review), attempt);
    prReviewReads = 0;
    renderPrReview();
    // The endpoint may remain open while Claude runs. Poll GET independently of POST;
    // only a confirmed GET may supply a new run, verdict, or GitHub review link.
    schedulePrReviewRead(id, current, doc, pub);
    try {
      const response = await fetch(taskPath(id) + '/document/pr-review/retry', { method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ expectedRunId: attempt.runId, expectedCommit: attempt.commitSha, prNumber: attempt.prNumber }),
        signal: AbortSignal.timeout(420000) });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      attempt.phase = 'accepted';
    } catch {
      attempt.phase = 'unknown';
    }
    // A late POST response may only update its own local notice, even if the task
    // was reopened. It must not overwrite a different revision or confirmed new run.
    const shownId = selected, shownGeneration = generation, shownDoc = documentView, shownPub = publicationView;
    if (currentPrReview(shownId, shownGeneration, shownDoc, shownPub) && prRetryForRevision(shownId, shownPub) === attempt) {
      if (attempt.phase === 'unknown' && (!prReviewFresh || prReviewView?.runId === attempt.runId)) renderPrReview();
      if (prReviewTimer === null && !prReviewReading) schedulePrReviewRead(shownId, shownGeneration, shownDoc, shownPub);
    }
  }
  function cancelPrReviewRead() {
    if (prReviewTimer !== null) clearTimeout(prReviewTimer);
    prReviewTimer = null;
  }
  function renderPrReview() {
    if (!prReviewPanel) return;
    prReviewPanel.replaceChildren();
    prReviewPanel.hidden = !(prReviewCapability && publicationFresh && publicationView?.status === 'pr_created');
    if (prReviewPanel.hidden) return;
    prReviewPanel.append(el('h3', '', who('Стив — ревью Pull Request')));
    if (prReviewLoading) {
      prReviewPanel.append(el('p', 'context-muted', 'Проверяем состояние ревью…'));
      return;
    }
    if (!prReviewFresh) {
      prReviewPanel.append(el('p', 'context-muted', 'Не удалось подтвердить состояние PR-ревью. Обновите состояние.'));
      const attempt = prRetryForRevision(selected, publicationView);
      if (attempt) prReviewPanel.append(el('p', 'context-muted', retryNotice(attempt)));
      return;
    }
    if (!prReviewView) {
      const automatic = prReviewCapability?.automatic === true;
      const label = !automatic ? 'Автоматическое PR-ревью отключено' :
        prReviewCapability?.available !== true ? who('Ожидает доступности Стива') : 'Ожидает автоматической проверки PR';
      prReviewPanel.append(el('span', 'engineering-badge warn', label));
      if (typeof prReviewCapability?.reason === 'string') prReviewPanel.append(el('p', 'context-muted', prReviewCapability.reason));
      prReviewPanel.append(el('p', 'context-muted', who('PR опубликован, заключение Стива и комментарий в GitHub ещё не подтверждены.')));
      return;
    }
    const labels = { running: who('Стив проверяет Pull Request'), verdict_ready: who('Заключение Стива готово'),
      posting: who('Стив публикует комментарий в GitHub'), commented: 'Комментарий опубликован в GitHub',
      blocked: 'PR-ревью остановлено' };
    prReviewPanel.append(el('span', 'engineering-badge ' + (prReviewView.status === 'commented' ? 'good' : 'warn'),
      labels[prReviewView.status]));
    if (prReviewView.retryCount === 1) {
      prReviewPanel.append(row('Предыдущая попытка (тайм-аут)', prReviewView.previousRunId),
        row('Повторное ревью (1 из 1)', prReviewView.runId));
    }
    if (prReviewView.decision) {
      prReviewPanel.append(row(who('Заключение Стива'), prReviewView.decision === 'changes_requested' ?
        'Требуются исправления' : 'Замечаний нет'));
    }
    if (prReviewView.summary) prReviewPanel.append(el('p', 'engineering-pr-review-summary', prReviewView.summary));
    if (prReviewView.findings.length) {
      const list = el('ul', 'engineering-review-findings');
      for (const finding of prReviewView.findings) list.append(el('li', '', finding));
      prReviewPanel.append(list);
    }
    if (prReviewView.error) prReviewPanel.append(el('p', 'engineering-error', prReviewView.error));
    if (prReviewView.status === 'commented') {
      const link = el('a', 'button secondary', who('Открыть комментарий Стива в GitHub'));
      link.href = publicationView.prUrl + '#pullrequestreview-' + prReviewView.reviewId;
      link.target = '_blank'; link.rel = 'noopener noreferrer';
      prReviewPanel.append(link);
      if (prReviewView.decision === 'changes_requested') {
        prReviewPanel.append(el('p', 'context-muted', revisionCapability ?
          who('Замечания первого ревью переданы Виктору.') :
          who('Замечания переданы Виктору. Исправления и повторное ревью ещё не выполнены.')));
      }
      prReviewPanel.append(el('p', 'context-muted', 'Это опубликованный комментарий (COMMENT), а не формальное одобрение PR. Merge не выполнен.'));
    } else if (prReviewView.status === 'blocked') {
      prReviewPanel.append(el('p', 'context-muted', 'Публикация комментария не подтверждена. Автоматический повтор запрещён; требуется разбор причины.'));
      const attempt = prRetryForRevision(selected, publicationView);
      if (attempt && attempt.runId === prReviewView.runId) {
        prReviewPanel.append(el('p', 'context-muted', retryNotice(attempt)));
      } else if (canRetryPrReview(prReviewView, selected, generation, documentView, publicationView)) {
        const review = prReviewView, id = selected, current = generation, doc = documentView, pub = publicationView;
        const retry = el('button', 'button primary', 'Повторить ревью (1 вызов AI)');
        retry.type = 'button';
        retry.addEventListener('click', () => retryPrReview(review, id, current, doc, pub));
        prReviewPanel.append(retry, el('p', 'context-muted', 'Только одна ручная попытка для того же PR и коммита. Может расходовать квоту Claude Code.'));
      }
    } else {
      prReviewPanel.append(el('p', 'context-muted', who('Заключение Стива в офисе не означает публикацию комментария или формальное одобрение PR в GitHub.')));
    }
  }
  const currentPrReview = (id, current, doc, pub) => current === generation && dialog.open && selected === id &&
    documentView === doc && publicationFresh && publicationView === pub && prReviewPublication === pub &&
    pub?.status === 'pr_created';
  async function startPrReviewRead(id, current, doc, pub) {
    if (current !== generation || !dialog.open || selected !== id || documentView !== doc || publicationView !== pub ||
        pub?.status !== 'pr_created') return;
    if (prReviewPublication === pub) return;
    cancelPrReviewRead();
    prReviewPublication = pub; prReviewView = null; prReviewFresh = false; prReviewReads = 0; prReviewReading = null;
    if (!canReadPrReview()) { renderPrReview(); return; }
    await readPrReview(id, current, doc, pub);
  }
  async function readPrReview(id, current, doc, pub) {
    if (!currentPrReview(id, current, doc, pub) || prReviewReading) return;
    const reading = {}; prReviewReading = reading;
    const wasFresh = prReviewFresh;
    const before = prReviewFresh ? JSON.stringify(prReviewView) : null;
    prReviewLoading = !prReviewFresh && prReviewReads === 0;
    const showedLoading = prReviewLoading;
    if (prReviewLoading) renderPrReview();
    try {
      const result = await get(taskPath(id) + '/document/pr-review');
      if (!currentPrReview(id, current, doc, pub) || prReviewReading !== reading) return;
      if (!result || !Object.hasOwn(result, 'review') ||
          (result.review !== null && !validPrReview(result.review, id, doc, pub))) throw new Error('Некорректное состояние PR-ревью');
      prReviewView = result.review; prReviewFresh = true;
    } catch {
      if (!currentPrReview(id, current, doc, pub) || prReviewReading !== reading) return;
      prReviewView = null; prReviewFresh = false;
    }
    prReviewLoading = false; prReviewReading = null;
    // Replacing an unchanged panel would reset text selection and focus on the GitHub
    // link during every poll. Leave existing DOM intact unless the record changed.
    if (showedLoading || wasFresh !== prReviewFresh || (prReviewFresh && before !== JSON.stringify(prReviewView))) renderPrReview();
    if (eligiblePriorReview(id, current, doc, pub, prReviewView)) {
      await startRevisionRead(id, current, doc, pub, prReviewView);
    } else renderRevision();
    if (!currentPrReview(id, current, doc, pub)) return;
    schedulePrReviewRead(id, current, doc, pub);
  }
  function schedulePrReviewRead(id, current, doc, pub) {
    cancelPrReviewRead();
    const attempt = prRetryForRevision(id, pub);
    const awaitingRetry = attempt && (!prReviewFresh || !prReviewView || prReviewView.runId === attempt.runId);
    const activeReview = prReviewFresh && (prReviewView?.status === 'running' || prReviewView?.status === 'posting' ||
      ((!prReviewView || prReviewView.status === 'verdict_ready') && prReviewCapability?.automatic === true));
    if (prReviewReads >= (attempt || prReviewView?.retryCount === 1 ? 168 : 120) || typeof setTimeout !== 'function' ||
        !currentPrReview(id, current, doc, pub) || (!activeReview && !awaitingRetry)) return;
    prReviewTimer = setTimeout(() => {
      prReviewTimer = null;
      if (!currentPrReview(id, current, doc, pub)) return;
      prReviewReads++;
      void readPrReview(id, current, doc, pub);
    }, 2500);
  }
  // The original publication/review is immutable. A bounded owner-authorized
  // campaign may run several rounds, each anchored to its preceding review.
  const revisionStates = ['revising','proposal_ready','committing','committed','pushing','pushed',
    'reviewing','verdict_ready','posting','commented','blocked'];
  const validSha256 = value => typeof value === 'string' && /^[a-f0-9]{64}$/.test(value);
  const validSha = value => typeof value === 'string' && /^[a-f0-9]{40}$/.test(value);
  const canReadRevision = () => typeof revisionCapability?.available === 'boolean' &&
    typeof revisionCapability?.automatic === 'boolean' && (revisionCapability.reason == null || typeof revisionCapability.reason === 'string');
  const eligiblePriorReview = (id, current, doc, pub, prior) => revisionCapability &&
    currentPrReview(id, current, doc, pub) && prReviewFresh && prior === prReviewView &&
    validPrReview(prior, id, doc, pub) && prior.status === 'commented' && prior.decision === 'changes_requested' &&
    safeRunId(doc.workspaceId) && safeRunId(doc.runId) && validSha256(doc.proposalSha256) &&
    prior.workspaceId === doc.workspaceId && prior.documentRunId === doc.runId &&
    prior.documentSha256 === doc.proposalSha256 && safeRunId(prior.runId) && canonicalPrReview(pub, prior.reviewId, prior.reviewUrl);
  const currentRevision = (id, current, doc, pub, prior) =>
    eligiblePriorReview(id, current, doc, pub, prior) && revisionPriorReview === prior;
  const revisionKey = (id, pub, prior) => `${id}:${pub.commitSha}:${prior.reviewId}`;
  const revisionAttempt = (id, pub, prior) => pub && prior ? [...revisionRequests.values()].find(a =>
    a.origin === revisionKey(id, pub, prior) && !a.confirmed) : null;
  const revisionObserved = new Set();
  const revisionAuthorRetryKey = (id,r) => `${id}:author-retry:${r.roundNumber}:${r.victorRunId}`;
  const beforeAnyProposal = r => Boolean(r && safeRunId(r.victorRunId) &&
    r.content == null && r.documentSha256 == null && r.commitSha == null && r.steveRunId == null &&
    r.decision == null && r.summary == null && Array.isArray(r.findings) && !r.findings.length &&
    r.reviewId == null && r.reviewUrl == null);
  const preProposalBlocked = r => beforeAnyProposal(r) && r.status === 'blocked';
  const validRevision = (r, id, doc, pub, prior) => {
    if (!r || !pairMatches(doc,r) || r.taskId !== id || r.workspaceId !== doc.workspaceId || r.prNumber !== pub.prNumber ||
        r.prUrl !== pub.prUrl || r.previousCommit !== pub.commitSha || r.previousReviewId !== prior.reviewId ||
        r.previousReviewRunId !== prior.runId || r.previousDocumentSha256 !== doc.proposalSha256 ||
        !revisionStates.includes(r.status) || typeof r.createdAt !== 'string' || !Number.isFinite(Date.parse(r.createdAt)) ||
        typeof r.updatedAt !== 'string' || !Number.isFinite(Date.parse(r.updatedAt)) ||
        (r.victorRunId != null && !safeRunId(r.victorRunId)) || (r.status !== 'blocked' && !safeRunId(r.victorRunId)) ||
        (r.steveRunId != null && (!safeRunId(r.steveRunId) || r.steveRunId === prior.runId || r.steveRunId === r.victorRunId)) ||
        (r.status === 'blocked' ? !reviewText(r.error, 500) : r.error != null) ||
        (r.commitSha != null && (!validSha(r.commitSha) || r.commitSha === pub.commitSha)) ||
        !Array.isArray(r.findings) || r.findings.length > 8 || r.findings.some(f => !reviewText(f, 1000))) return false;
    const noContent = r.content == null && r.documentSha256 == null;
    const hasContent = reviewText(r.content, 20000) && validSha256(r.documentSha256) && r.documentSha256 !== doc.proposalSha256;
    const noVerdict = r.decision == null && r.summary == null && r.findings.length === 0;
    const hasVerdict = reviewText(r.summary, 1200) && (r.decision === 'approve' ? !r.findings.length :
      r.decision === 'changes_requested' && r.findings.length > 0);
    if ((!noContent && !hasContent) || (!noVerdict && !hasVerdict) ||
        (r.commitSha != null && (!hasContent || !safeRunId(r.victorRunId))) ||
        (r.steveRunId != null && !r.commitSha) || (hasVerdict && !safeRunId(r.steveRunId))) return false;
    if (r.status === 'commented' ? !canonicalPrReview(pub, r.reviewId, r.reviewUrl) || r.reviewId === prior.reviewId :
      r.reviewId != null || r.reviewUrl != null) return false;
    if ((Object.hasOwn(r,'authorRetryAvailable') && typeof r.authorRetryAvailable !== 'boolean') ||
        (r.previousVictorRunId == null ? r.previousVictorError != null :
          !safeRunId(r.previousVictorRunId) || !safeRunId(r.victorRunId) ||
          [r.victorRunId,r.steveRunId,prior.runId].includes(r.previousVictorRunId) ||
          !reviewText(r.previousVictorError,500)) ||
        (r.authorRetryAvailable === true && (!preProposalBlocked(r) || r.previousVictorRunId != null))) return false;
    if (r.status === 'blocked') return true;
    if (r.status === 'revising') return noContent && r.commitSha == null && r.steveRunId == null && noVerdict;
    if (!hasContent) return false;
    if (r.status === 'proposal_ready' || r.status === 'committing') return r.commitSha == null && r.steveRunId == null && noVerdict;
    if (!r.commitSha) return false;
    if (['committed','pushing','pushed'].includes(r.status)) return r.steveRunId == null && noVerdict;
    if (!safeRunId(r.steveRunId)) return false;
    return r.status === 'reviewing' ? noVerdict : hasVerdict;
  };
  const revisionLimit = 6, campaignLimit = 3;
  const campaignStates = ['running','approved','budget_exhausted','blocked','interrupted'];
  const sameRecord = (a,b) => Boolean(a && b && Object.keys(a).length === Object.keys(b).length &&
    Object.keys(a).every(k => JSON.stringify(a[k]) === JSON.stringify(b[k])));
  // Retry eligibility is a live availability hint. It can change without
  // changing any durable fields of an otherwise immutable terminal round.
  const withoutAuthorRetryHint = ({authorRetryAvailable,previousVictorRunId=null,previousVictorError=null,...r}) =>
    ({...r,previousVictorRunId,previousVictorError});
  const sameDurableRevision = (a,b) => Boolean(a && b &&
    sameRecord(withoutAuthorRetryHint(a),withoutAuthorRetryHint(b)));
  const sameRevisionLineage = (a,b) => pairMatches(a,b) && ['taskId','workspaceId','roundNumber','campaignId','campaignLastRound',
    'prNumber','prUrl','previousCommit','previousReviewId','previousReviewRunId','previousDocumentSha256','createdAt']
    .every(k => a[k] === b[k]);
  const isAuthorRetryTransition = (before,after) => beforeAnyProposal(before) &&
    ['revising','blocked'].includes(before.status) && before.previousVictorRunId == null &&
    before.campaignId != null && after && sameRevisionLineage(before,after) &&
    after.previousVictorRunId === before.victorRunId &&
    (before.status === 'blocked' ? after.previousVictorError === before.error : reviewText(after.previousVictorError,500)) &&
    safeRunId(after.victorRunId) && after.victorRunId !== before.victorRunId && after.authorRetryAvailable !== true;
  const confirmedChanges = r => r?.status === 'commented' && r.decision === 'changes_requested';
  const validCampaign = (c,id,history) => {
    if (c === null) return !history.some(r => r.campaignId != null);
    if (!c || c.taskId !== id || !safeRunId(c.id) || !campaignStates.includes(c.status) ||
        !Number.isInteger(c.firstRound) || !Number.isInteger(c.lastRound) || c.firstRound < 1 ||
        c.lastRound < c.firstRound || c.lastRound > revisionLimit || c.lastRound - c.firstRound >= campaignLimit ||
        (c.error != null && !reviewText(c.error,500)) ||
        (['running','approved','budget_exhausted'].includes(c.status) && c.error != null)) return false;
    if (history.length < c.firstRound - 1 || history.length > c.lastRound) return false;
    if (history.slice(0,c.firstRound - 1).some(r => r.campaignId === c.id) ||
        history.slice(c.firstRound - 1).some(r => r.campaignId !== c.id || r.campaignLastRound !== c.lastRound)) return false;
    // A campaign may be recorded just before its first round starts. Until the
    // next GET supplies a matching round, it is not evidence of a new commit.
    const latest = history.at(-1);
    if (c.status === 'approved') return history.length >= c.firstRound && latest?.status === 'commented' && latest.decision === 'approve';
    if (c.status === 'budget_exhausted') return history.length === c.lastRound && confirmedChanges(latest);
    return true;
  };
  function parseRevisionResult(result,id,doc,pub,prior) {
    if (!result || !Object.hasOwn(result,'revision')) throw new Error('Некорректное состояние доработки');
    const hasHistory = Object.hasOwn(result,'history'), hasCampaign = Object.hasOwn(result,'campaign');
    const key = revisionKey(id,pub,prior), existing = revisionSnapshots.get(key);
    if (!hasHistory && !hasCampaign) {
      if (existing || (result.revision !== null && !validRevision(result.revision,id,doc,pub,prior)))
        throw new Error('Некорректное состояние доработки');
      return { modern:false, history:result.revision ? [result.revision] : [], campaign:null, revision:result.revision };
    }
    if (!hasHistory || !hasCampaign || !Array.isArray(result.history) || result.history.length > revisionLimit ||
        (result.history.length ? !sameRecord(result.history.at(-1),result.revision) : result.revision !== null))
      throw new Error('Некорректная история доработки');
    const history = result.history;
    let previousDoc = doc, previousPub = pub, previousReview = prior;
    const commits = new Set([pub.commitSha]), reviews = new Set([prior.reviewId]), runs = new Set([doc.runId,prior.runId]);
    const campaigns = new Map();
    for (const [i,r] of history.entries()) {
      if (!validRevision(r,id,previousDoc,previousPub,previousReview) || r.roundNumber !== i+1 ||
          (i < history.length-1 && !confirmedChanges(r)) ||
          (r.campaignId == null ? i !== 0 || r.campaignLastRound != null :
            !safeRunId(r.campaignId) || !Number.isInteger(r.campaignLastRound) ||
            r.campaignLastRound < r.roundNumber || r.campaignLastRound > revisionLimit) ||
          [r.victorRunId,r.steveRunId,r.previousVictorRunId].some(v => v != null && runs.has(v)) ||
          (r.previousVictorRunId != null && r.campaignId == null) ||
          (r.authorRetryAvailable === true && (i !== history.length-1 || r.campaignId == null ||
            result.campaign?.id !== r.campaignId || result.campaign?.status !== 'blocked')) ||
          (r.commitSha != null && commits.has(r.commitSha)) || (r.reviewId != null && reviews.has(r.reviewId)))
        throw new Error('Некорректная цепочка раундов доработки');
      if (r.campaignId != null) {
        const group = campaigns.get(r.campaignId) || {first:r.roundNumber,last:r.campaignLastRound};
        if (group.last !== r.campaignLastRound || group.last-group.first >= campaignLimit ||
            (campaigns.has(r.campaignId) && history[i-1]?.campaignId !== r.campaignId))
          throw new Error('Некорректная цепочка кампаний');
        campaigns.set(r.campaignId,group);
      }
      if (r.victorRunId) runs.add(r.victorRunId);
      if (r.steveRunId) runs.add(r.steveRunId);
      if (r.previousVictorRunId) runs.add(r.previousVictorRunId);
      if (r.commitSha) commits.add(r.commitSha);
      if (r.reviewId) reviews.add(r.reviewId);
      previousDoc = {...doc, proposalSha256:r.documentSha256};
      previousPub = {...pub, commitSha:r.commitSha};
      previousReview = {runId:r.steveRunId,reviewId:r.reviewId};
    }
    if (!validCampaign(result.campaign,id,history)) throw new Error('Некорректное состояние кампании');
    if (existing) {
      // Completed rounds are immutable except for one explicitly audited
      // replacement of an author attempt that failed before any proposal.
      // The old run ID and error must survive and all lineage must match.
      const recovered = existing.history.some((r,i) => isAuthorRetryTransition(r,history[i]));
      if (history.length < existing.history.length || existing.history.some((r,i) =>
        isAuthorRetryTransition(r,history[i]) ? false :
        ['commented','blocked'].includes(r.status) ? !sameDurableRevision(r,history[i]) :
          ['roundNumber','campaignId','campaignLastRound','previousCommit','previousReviewId','previousReviewRunId','previousDocumentSha256',
            'victorRunId','previousVictorRunId','previousVictorError','commitSha','documentSha256','content','steveRunId','decision','summary'].some(k => r[k] != null && r[k] !== history[i][k]) ||
          (history[i].status !== 'blocked' && revisionStates.indexOf(history[i].status) < revisionStates.indexOf(r.status))))
        throw new Error('Устаревшая история доработки');
      const old = existing.campaign, next = result.campaign;
      if (old && (!next || next.firstRound < old.firstRound ||
          (next.firstRound === old.firstRound && (next.id !== old.id || next.lastRound !== old.lastRound ||
            (old.status !== 'running' && !sameRecord(old,next) && !(recovered && old.status === 'blocked'))))))
        throw new Error('Устаревшая кампания доработки');
    }
    return {modern:true,history,campaign:result.campaign,revision:result.revision};
  }
  const revisionAnchor = (pub,prior) => revisionView ?
    {commit:revisionView.commitSha,reviewId:revisionView.reviewId} : {commit:pub.commitSha,reviewId:prior.reviewId};
  const canStartRevision = (id, current, doc, pub, prior) => Boolean(mode === 'live' &&
    currentRevision(id, current, doc, pub, prior) && revisionFresh &&
    (revisionModern ? revisionHistory.length < revisionLimit && (!revisionView || confirmedChanges(revisionView)) &&
      (!revisionCampaign || ['budget_exhausted','interrupted'].includes(revisionCampaign.status)) : revisionView === null) &&
    view?.taskStatus === 'review' && knownDeveloper(view.assigneeId) && pairMatches(doc,prior) && view.projectId === 'virtual-office' &&
    view.workspaceState === 'ready' && view.workspaceId === doc.workspaceId &&
    revisionCapability?.available === true && revisionCapability?.automatic === true &&
    revisionCapability?.busy === false && !busy() && !revisionAttempt(id, pub, prior) &&
    !revisionRequests.has(`${id}:${revisionAnchor(pub,prior).commit}:${revisionAnchor(pub,prior).reviewId}`) &&
    (revisionModern || !revisionObserved.has(revisionKey(id, pub, prior))));
  const canRetryRevisionAuthor = (id,current,doc,pub,prior) => Boolean(mode === 'live' &&
    currentRevision(id,current,doc,pub,prior) && revisionFresh && revisionModern &&
    sameRecord(revisionView,revisionHistory.at(-1)) && preProposalBlocked(revisionView) &&
    revisionView.authorRetryAvailable === true && revisionView.previousVictorRunId == null &&
    revisionCampaign?.id === revisionView.campaignId && revisionCampaign.status === 'blocked' &&
    view?.taskStatus === 'review' && knownDeveloper(view.assigneeId) && pairMatches(doc,revisionView) && view.projectId === 'virtual-office' &&
    view.workspaceState === 'ready' && view.workspaceId === doc.workspaceId &&
    revisionCapability?.available === true && revisionCapability?.automatic === true &&
    revisionCapability?.busy === false && !busy() && !revisionAttempt(id,pub,prior) &&
    !revisionRequests.has(revisionAuthorRetryKey(id,revisionView)));
  function cancelRevisionRead() {
    if (revisionTimer !== null) clearTimeout(revisionTimer);
    revisionTimer = null;
  }
  const revisionNotice = attempt => attempt?.phase === 'unknown' ?
    'Результат запуска не подтверждён. Проверяем состояние; повторный запрос заблокирован.' :
    attempt?.authorRetry ? 'Запрос на повторную попытку отправлен. Ожидаем подтверждения запуска.' :
      'Запрос на доработку отправлен. Ожидаем подтверждения запуска.';
  async function launchRevision(id, current, doc, pub, prior, maxRounds = 1) {
    if (!canStartRevision(id, current, doc, pub, prior)) return;
    const modern = revisionModern, anchor = revisionAnchor(pub,prior), startRound = revisionHistory.length + 1;
    if (!Number.isInteger(maxRounds) || maxRounds < 1 || maxRounds > Math.min(campaignLimit,revisionLimit-revisionHistory.length) ||
        (!modern && maxRounds !== 1)) return;
    const scope = modern ? who(`Запустить серию доработок, максимум раундов: ${maxRounds}? Виктор исправит замечания, Стив проверит каждую новую версию. До ${2*maxRounds} реальных вызовов AI могут расходовать квоту. Офис опубликует новые коммиты в той же ветке и повторные комментарии в том же PR, остановится при отсутствии замечаний, исчерпании лимита раундов или ошибке. Merge и изменение main не выполняются.`) :
      who('Запустить доработку Виктором и повторное ревью Стивом в этом PR? До двух реальных вызовов AI могут расходовать квоту. После проверки офис опубликует новый коммит в той же ветке. Merge и изменение main не выполняются.');
    if (typeof confirm !== 'function' || !confirm(scope)) return;
    if (!canStartRevision(id, current, doc, pub, prior) || revisionModern !== modern ||
        revisionAnchor(pub,prior).commit !== anchor.commit || revisionAnchor(pub,prior).reviewId !== anchor.reviewId ||
        revisionHistory.length + 1 !== startRound) return;
    const attempt = {phase:'sending',origin:revisionKey(id,pub,prior),startRound,maxRounds,anchor,modern};
    revisionRequests.set(`${id}:${anchor.commit}:${anchor.reviewId}`, attempt);
    revisionReads = 0;
    renderRevision();
    scheduleRevisionRead(id, current, doc, pub, prior);
    try {
      const response = await fetch(taskPath(id) + '/document/revision', { method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ expectedCommit: anchor.commit, expectedReviewId: anchor.reviewId, ...(modern ? {maxRounds} : {}) }),
        signal: AbortSignal.timeout(1080000 * maxRounds) });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      attempt.phase = 'accepted';
    } catch { attempt.phase = 'unknown'; }
    // Never trust the POST body as publication or review evidence, even after success.
    const shownId = selected, shownGeneration = generation, shownDoc = documentView, shownPub = publicationView, shownPrior = prReviewView;
    if (currentRevision(shownId, shownGeneration, shownDoc, shownPub, shownPrior) && revisionAttempt(shownId, shownPub, shownPrior) === attempt) {
      if (!revisionFresh || !revisionView || attempt.modern) renderRevision();
      if (revisionTimer === null && !revisionReading) scheduleRevisionRead(shownId, shownGeneration, shownDoc, shownPub, shownPrior);
    }
  }
  async function retryRevisionAuthor(id,current,doc,pub,prior) {
    if (!canRetryRevisionAuthor(id,current,doc,pub,prior)) return;
    const blocked = revisionView;
    const anchor = {commit:blocked.previousCommit,reviewId:blocked.previousReviewId};
    const key = revisionAuthorRetryKey(id,blocked);
    const scope = who(`Повторить остановленную попытку Виктора в раунде ${blocked.roundNumber}? До двух реальных вызовов AI (доработка Виктора и проверка Стива) могут расходовать квоту. Только этот раунд, прежняя ветка и тот же PR; старая неудачная попытка останется в истории. Новый PR, Merge и изменение main не выполняются.`);
    if (typeof confirm !== 'function' || !confirm(scope)) return;
    if (!canRetryRevisionAuthor(id,current,doc,pub,prior) ||
        revisionAuthorRetryKey(id,revisionView) !== key || !sameDurableRevision(blocked,revisionView)) return;
    const attempt = {phase:'sending',origin:revisionKey(id,pub,prior),startRound:blocked.roundNumber,anchor,
      authorRetry:true,expectedRunId:blocked.victorRunId,modern:true,failedRecord:blocked};
    revisionRequests.set(key,attempt);
    revisionReads = 0;
    renderRevision();
    scheduleRevisionRead(id,current,doc,pub,prior);
    try {
      const response = await fetch(taskPath(id) + '/document/revision/retry-author', {method:'POST',
        headers:{'Content-Type':'application/json'},body:JSON.stringify({expectedRound:blocked.roundNumber,
          expectedRunId:blocked.victorRunId,expectedCommit:anchor.commit,expectedReviewId:anchor.reviewId}),
        signal:AbortSignal.timeout(1080000)});
      if (!response.ok) throw new Error('HTTP ' + response.status);
      attempt.phase = 'accepted';
    } catch { attempt.phase = 'unknown'; }
    // Success is an acknowledgement only; GET must independently confirm the
    // new author run and its link to the old failed attempt.
    const shownId=selected,shownGeneration=generation,shownDoc=documentView,shownPub=publicationView,shownPrior=prReviewView;
    if (currentRevision(shownId,shownGeneration,shownDoc,shownPub,shownPrior) &&
        revisionAttempt(shownId,shownPub,shownPrior) === attempt) {
      renderRevision();
      if (revisionTimer === null && !revisionReading) scheduleRevisionRead(shownId,shownGeneration,shownDoc,shownPub,shownPrior);
    }
  }
  function renderRevision() {
    if (!revisionPanel) return;
    revisionPanel.replaceChildren();
    revisionPanel.hidden = !eligiblePriorReview(selected, generation, documentView, publicationView, prReviewView);
    if (revisionPanel.hidden) return;
    revisionPanel.append(el('h3', '', 'Доработка и повторное ревью'));
    const attempt = revisionAttempt(selected, publicationView, prReviewView);
    if (revisionLoading || !revisionFresh) {
      revisionPanel.append(el('p', 'context-muted', revisionLoading ? 'Проверяем состояние доработки…' :
        'Не удалось подтвердить состояние доработки. Обновите состояние.'));
      if (attempt) revisionPanel.append(el('p', 'context-muted', revisionNotice(attempt)));
      return;
    }
    if (revisionModern) {
      const left = revisionLimit-revisionHistory.length;
      revisionPanel.append(row('Использовано раундов', `${revisionHistory.length} из ${revisionLimit}`),
        row('Осталось раундов', String(left)));
      if (revisionCampaign) {
        const c = revisionCampaign;
        const labels = {running:'Серия доработок выполняется',approved:who('Стив подтвердил отсутствие замечаний'),
          budget_exhausted:'Лимит серии исчерпан, остались замечания',blocked:'Серия доработок остановлена',
          interrupted:'Серия доработок прервана'};
        revisionPanel.append(el('span','engineering-badge '+(c.status === 'approved' ? 'good' : 'warn'),labels[c.status]),
          row('Раунды серии', `${c.firstRound}–${c.lastRound}`));
        if (c.status === 'running') revisionPanel.append(row('Ещё не начато в серии',String(c.lastRound-revisionHistory.length)),
          el('p','context-muted','Офис продолжает серию без новых действий владельца.'));
        if (c.error) revisionPanel.append(el('p','engineering-error',c.error));
      }
      if (attempt) revisionPanel.append(el('p','context-muted',revisionNotice(attempt)));
      if (canRetryRevisionAuthor(selected,generation,documentView,publicationView,prReviewView)) {
        const id=selected,current=generation,doc=documentView,pub=publicationView,prior=prReviewView;
        const control=el('div','engineering-revision-control');
        const button=el('button','button primary',who('Повторить доработку Виктора (до 2 вызовов AI)')); button.type='button';
        button.addEventListener('click',()=>retryRevisionAuthor(id,current,doc,pub,prior));
        control.append(el('p','context-muted',who('Предложение Виктора не прошло проверку до коммита. Разрешён один безопасный повтор этого раунда. Неудачная попытка сохранится в истории.')),button);
        revisionPanel.append(control);
      } else if (canStartRevision(selected,generation,documentView,publicationView,prReviewView)) {
        const id = selected, current = generation, doc = documentView, pub = publicationView, prior = prReviewView;
        const max = Math.min(campaignLimit,left), control = el('div','engineering-revision-control');
        const label = el('label','', 'Максимум раундов в новой серии'), rounds = el('select','');
        for (let n=1;n<=max;n++) rounds.append(option(String(n),String(n)));
        rounds.value=String(max); label.append(rounds);
        const button = el('button','button primary', 'Запустить серию доработок'); button.type='button';
        const estimate = el('p','context-muted',`До ${2*max} реальных вызовов AI. Доработка и публикация комментариев только в текущем PR, без merge.`);
        rounds.addEventListener('change',()=>{ estimate.textContent=`До ${2*Number(rounds.value)} реальных вызовов AI. Доработка и публикация комментариев только в текущем PR, без merge.`; });
        button.addEventListener('click',()=>launchRevision(id,current,doc,pub,prior,Number(rounds.value)));
        control.append(label,estimate,button); revisionPanel.append(control);
      } else if (!left && confirmedChanges(revisionView)) {
        revisionPanel.append(el('p','engineering-error','Общий лимит доработок исчерпан. Требуется решение владельца.'));
      } else if (!attempt && !revisionCampaign && !revisionView) {
        revisionPanel.append(el('span','engineering-badge warn','Доработка пока недоступна'));
        if (typeof revisionCapability?.reason === 'string') revisionPanel.append(el('p','context-muted',revisionCapability.reason));
      } else if (!attempt && confirmedChanges(revisionView) && revisionCampaign?.status !== 'running' && left) {
        revisionPanel.append(el('p','context-muted',revisionCampaign?.status === 'blocked' ?
          'Новая серия недоступна до разбора причины остановки.' : (revisionCapability?.reason || 'Новая серия пока недоступна. Обновите состояние.')));
      } else if (!attempt && revisionView?.status === 'blocked') {
        revisionPanel.append(el('p','context-muted',revisionView.authorRetryAvailable === true ?
          'Безопасный повтор сейчас недоступен. Обновите состояние и проверьте, свободен ли офис.' :
          'Дальнейшее исполнение остановлено; требуется разбор причины.'));
      }
      if (revisionHistory.length) revisionPanel.append(el('h4','','История доработок'));
      for (const r of revisionHistory) {
        const round = el('section','engineering-revision-round');
        round.append(el('h4','','Раунд '+r.roundNumber));
        renderRevisionRound(round,r,true);
        revisionPanel.append(round);
      }
      return;
    }
    if (!revisionView) {
      if (attempt) { revisionPanel.append(el('p', 'context-muted', revisionNotice(attempt))); return; }
      if (revisionObserved.has(revisionKey(selected, publicationView, prReviewView))) {
        revisionPanel.append(el('p', 'context-muted', 'Ранее доработка была подтверждена. Повторный запуск недоступен. Обновите состояние.'));
        return;
      }
      if (canStartRevision(selected, generation, documentView, publicationView, prReviewView)) {
        const id = selected, current = generation, doc = documentView, pub = publicationView, prior = prReviewView;
        const launch = el('button', 'button primary', 'Запустить доработку (до 2 вызовов AI)');
        launch.type = 'button'; launch.addEventListener('click', () => launchRevision(id, current, doc, pub, prior));
        revisionPanel.append(el('p', 'context-muted', who('Виктор исправит замечания, офис опубликует новый коммит в этом же PR, а Стив проверит обновлённую версию.')), launch);
      } else {
        revisionPanel.append(el('span', 'engineering-badge warn', 'Доработка пока недоступна'));
        if (typeof revisionCapability?.reason === 'string') revisionPanel.append(el('p', 'context-muted', revisionCapability.reason));
      }
      return;
    }
    renderRevisionRound(revisionPanel,revisionView,false);
  }
  function renderRevisionRound(panel,r,modern) {
    const labels = { revising: who('Виктор исправляет замечания'), proposal_ready: who('Предложение Виктора готово'),
      committing: 'Офис создаёт новый коммит', committed: 'Новый локальный коммит подтверждён',
      pushing: 'Офис публикует коммит в той же ветке', pushed: 'Новая ревизия опубликована в PR',
      reviewing: who('Стив проверяет обновлённый PR'), verdict_ready: who('Новое заключение Стива готово'),
      posting: 'Публикуется повторный комментарий в GitHub', commented: 'Повторное ревью опубликовано в GitHub',
      blocked: 'Доработка остановлена' };
    panel.append(el('span', 'engineering-badge ' + (r.status === 'commented' && (!modern || r.decision === 'approve') ? 'good' : 'warn'), labels[r.status]),
      row('Исходный commit SHA', r.previousCommit));
    if (r.previousVictorRunId) panel.append(row(who('Неудачная попытка Виктора'),r.previousVictorRunId),
      el('p','engineering-error',r.previousVictorError));
    if (r.victorRunId) panel.append(row(r.previousVictorRunId ? who('Повторная попытка Виктора') : who('Доработка Виктора'), r.victorRunId));
    if (r.commitSha) panel.append(row('Новый commit SHA', r.commitSha));
    if (r.steveRunId) panel.append(row(who('Повторная проверка Стива'), r.steveRunId));
    if (r.content) {
      const preview = el('details', 'engineering-revision-preview');
      preview.append(el('summary', '', 'Документ после доработки'), el('pre', 'engineering-document-preview', r.content));
      panel.append(preview);
    }
    if (r.decision) panel.append(row(who('Заключение Стива'), r.decision === 'changes_requested' ? 'Требуются исправления' : 'Замечаний нет'));
    if (r.summary) panel.append(el('p', 'engineering-pr-review-summary', r.summary));
    if (r.findings.length) {
      const list = el('ul', 'engineering-review-findings');
      for (const finding of r.findings) list.append(el('li', '', finding));
      panel.append(list);
    }
    if (r.status === 'commented') {
      const link = el('a', 'button secondary', 'Открыть повторное ревью в GitHub');
      link.href = publicationView.prUrl + '#pullrequestreview-' + r.reviewId;
      link.target = '_blank'; link.rel = 'noopener noreferrer';
      panel.append(link, el('p', 'context-muted', 'Это опубликованный комментарий (COMMENT), не формальное одобрение PR. Merge не выполнен.'));
      if (!modern && r.decision === 'changes_requested') panel.append(el('p', 'context-muted', 'Остаются замечания. Новый цикл автоматически не запускается.'));
    } else if (r.status === 'blocked') {
      if (r.error) panel.append(el('p', 'engineering-error', r.error));
      panel.append(el('p', 'context-muted', 'Результат следующего этапа не подтверждён. Автоматический повтор запрещён; требуется разбор причины.'));
    } else if (r.status === 'verdict_ready' || r.status === 'posting') {
      panel.append(el('p', 'context-muted', 'Заключение в офисе ещё не подтверждает комментарий в GitHub.'));
    }
  }
  async function startRevisionRead(id, current, doc, pub, prior) {
    if (!eligiblePriorReview(id, current, doc, pub, prior) || revisionPriorReview === prior) return;
    cancelRevisionRead();
    revisionView = null; revisionFresh = false; revisionReads = 0; revisionReading = null;
    revisionHistory = []; revisionCampaign = null; revisionModern = false;
    revisionPriorReview = prior;
    if (!canReadRevision()) { renderRevision(); return; }
    await readRevision(id, current, doc, pub, prior);
  }
  async function readRevision(id, current, doc, pub, prior) {
    if (!currentRevision(id, current, doc, pub, prior) || revisionReading) return;
    const reading = {}; revisionReading = reading;
    const wasFresh = revisionFresh;
    const before = revisionFresh ? JSON.stringify([revisionView,revisionHistory,revisionCampaign,revisionModern]) : null;
    revisionLoading = !revisionFresh && revisionReads === 0;
    const showedLoading = revisionLoading;
    if (revisionLoading) renderRevision();
    try {
      const result = await get(taskPath(id) + '/document/revision');
      if (!currentRevision(id, current, doc, pub, prior) || revisionReading !== reading) return;
      const parsed = parseRevisionResult(result,id,doc,pub,prior);
      revisionView = parsed.revision; revisionFresh = true;
      revisionHistory = parsed.history; revisionCampaign = parsed.campaign; revisionModern = parsed.modern;
      if (revisionModern) revisionSnapshots.set(revisionKey(id,pub,prior),parsed);
      const attempt = revisionAttempt(id,pub,prior), observed = attempt && revisionHistory[attempt.startRound-1];
      if (observed && observed.previousCommit === attempt.anchor.commit && observed.previousReviewId === attempt.anchor.reviewId &&
          (!attempt.authorRetry || isAuthorRetryTransition(attempt.failedRecord,observed)))
        attempt.confirmed = true;
      if (revisionView) revisionObserved.add(revisionKey(id, pub, prior));
    } catch {
      if (!currentRevision(id, current, doc, pub, prior) || revisionReading !== reading) return;
      revisionView = null; revisionFresh = false;
    }
    revisionLoading = false; revisionReading = null;
    if (showedLoading || wasFresh !== revisionFresh || (revisionFresh && before !== JSON.stringify([revisionView,revisionHistory,revisionCampaign,revisionModern]))) renderRevision();
    scheduleRevisionRead(id, current, doc, pub, prior);
  }
  function scheduleRevisionRead(id, current, doc, pub, prior) {
    cancelRevisionRead();
    if (typeof setTimeout !== 'function' || !currentRevision(id,current,doc,pub,prior)) return;
    const attempt = revisionAttempt(id,pub,prior), snapshot = revisionSnapshots.get(revisionKey(id,pub,prior));
    if (revisionReads >= (revisionModern || snapshot || attempt?.modern ? 420*campaignLimit : 420)) return;
    const active = (revisionFresh && revisionView && !['commented','blocked'].includes(revisionView.status)) ||
      (revisionFresh ? revisionCampaign?.status === 'running' : snapshot?.campaign?.status === 'running');
    const awaiting = attempt || ((!revisionFresh || !revisionView) && revisionObserved.has(revisionKey(id,pub,prior)));
    if (!active && !awaiting) return;
    revisionTimer = setTimeout(() => {
      revisionTimer = null;
      if (!currentRevision(id, current, doc, pub, prior)) return;
      revisionReads++;
      void readRevision(id, current, doc, pub, prior);
    }, 2500);
  }
  const canDocument = () => Boolean(dialog.open && mode === 'live' && view?.projectId === 'virtual-office' &&
    knownDeveloper(view.assigneeId) && view.workspaceState === 'ready' &&
    (!codeCapability || codeFresh && !codeView) &&
    ((documentView ? pairOf(documentView)?.r !== 'steve' : requestedPeer()) ? documentCapability?.peerAvailable === true : documentCapability?.available === true && view.assigneeId === 'victor') &&
    documentCapability.busy !== true && documentFresh && !busy());
  async function documentAction(action, payload) {
    if (!canDocument()) return;
    if (action === 'propose' ? documentView !== null : documentView?.status !== 'proposal_ready') return;
    const id = selected, current = ++generation;
    pending.add(id); render(action === 'propose' ? who('Виктор готовит предложение…') : 'Проверяем и создаём файл рабочей копии…');
    try {
      const res = await fetch(taskPath(id) + '/document/' + action, { method: 'POST',
        headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload),
        signal: AbortSignal.timeout(180000) });
      if (!res.ok) throw new Error('HTTP ' + res.status);
      const result = await res.json();
      if (!validDocument(result, id) || result.workspaceId !== payload.expectedWorkspaceId ||
          (action === 'propose' ? (payload.peerReview === true) !== (pairOf(result).r !== 'steve') :
            !pairMatches(documentView,result))) throw new Error('Некорректный ответ');
      pending.delete(id);
      if (selected === id && dialog.open && generation === current) await load(id);
      if (typeof poll === 'function') void poll();
    } catch {
      pending.delete(id);
      if (selected === id && dialog.open && generation === current) {
        documentFresh = false; render('Результат инженерного действия не подтверждён. Обновите состояние; автоматического повтора нет.');
      }
      if (typeof poll === 'function') void poll();
    }
  }
  function renderDocumentSection() {
    if (codeView) return;
    if (!documentCapability || !knownDeveloper(view?.assigneeId) || view.projectId !== 'virtual-office' || view.workspaceState !== 'ready') return;
    const panel = el('section', 'engineering-result');
    panel.append(el('h3', '', revisionCapability && documentView?.status === 'applied' ?
      who('Исходная документация GitHub — Виктор') : who('Документация GitHub — Виктор')));
    if (!documentFresh) { panel.append(el('p', 'context-muted', 'Состояние не подтверждено. Обновите рабочую копию.')); details.append(panel); return; }
    if (displayPair().r !== 'steve') panel.append(el('p','context-muted',who('Автор — Виктор; независимый ревьюер — Стив. Пара закрепляется на весь жизненный цикл PR.')));
    if (displayPair().r !== 'steve' ? documentCapability.peerAvailable !== true : !documentCapability.available)
      panel.append(el('p', 'context-muted', displayPair().r !== 'steve' ? 'Ожидается доступность двух закреплённых AI-адаптеров. Автоматической замены ревьюера нет.' : (documentCapability.reason || 'Инженерный режим пока недоступен.')));
    if (documentView) {
      const labels = { proposing: who('Виктор готовит предложение'), proposal_ready: 'Предложение готово, файл ещё не создан',
        applying: 'Создание файла', applied: 'Файл создан в локальной рабочей копии', blocked: 'Работа остановлена' };
      panel.append(el('span', 'engineering-badge ' + (documentView.status === 'applied' ? 'good' : 'warn'), labels[documentView.status]));
      if (documentView.path) panel.append(row('Файл', documentView.path));
      if (typeof documentView.proposalContent === 'string') panel.append(el('pre', 'engineering-document-preview', documentView.proposalContent));
      if (documentView.error) panel.append(el('p', 'engineering-error', documentView.error));
      if (documentView.status === 'proposal_ready' && /^[a-f0-9]{64}$/.test(documentView.proposalSha256 || '')) {
        const apply = el('button', 'button primary', 'Создать предложенный файл'); apply.type = 'button'; apply.disabled = !canDocument();
        apply.addEventListener('click', () => void documentAction('apply', { expectedWorkspaceId: view.workspaceId,
          runId: documentView.runId, expectedProposalSha256: documentView.proposalSha256 }));
        panel.append(apply, el('p', 'context-muted', 'Применение не вызывает AI, не коммитит и не пушит. Файл создаётся только после повторной проверки рабочей копии.'));
      } else if (documentView.status === 'applied') {
        panel.append(el('p', 'context-muted', publicationCapability ? 'Локальное изменение подтверждено; отдельное состояние публикации указано в этой задаче.' : 'Локальное изменение подтверждено; публикация ещё не выполнена.'));
      }
    } else {
      const ask = el('button', 'button primary', who('Поручить Виктору (1 запрос AI)')); ask.type = 'button'; ask.disabled = !canDocument();
      ask.addEventListener('click', () => void documentAction('propose', { clientId: crypto.randomUUID(), expectedWorkspaceId: view.workspaceId, ...(requestedPeer() ? {peerReview:true} : {}) }));
      panel.append(el('p', 'context-muted', who('Первый инженерный шаг: Виктор подготовит документацию GitHub. Запись в файл — отдельное явное действие, ветка main не меняется.')), ask);
    }
    details.append(panel);
  }
  const codeStates = {proposing:'Разработчик готовит изменения',proposal_ready:'Предложение готово, файлы ещё не изменены',
    applying:'Применяем изменения в рабочей копии',applied:'Изменения применены локально',blocked:'Работа остановлена — нужна проверка'};
  const codeSha = value => typeof value === 'string' && /^[a-f0-9]{64}$/.test(value);
  const validCode = (c,id) => c && c.taskId === id && c.workspaceId === view?.workspaceId &&
    typeof c.runId === 'string' && typeof c.clientId === 'string' && Object.hasOwn(codeStates,c.status) &&
    c.authorId === view?.assigneeId && c.reviewerId === (c.authorId === 'victor' ? 'foxy' : 'victor') &&
    Array.isArray(c.baselines) && c.baselines.length >= 1 && c.baselines.length <= 4 && c.baselines.every(f =>
      typeof f.path === 'string' && (f.content == null ? f.beforeSha256 == null : typeof f.content === 'string' && codeSha(f.beforeSha256))) &&
    (c.changes == null || (Array.isArray(c.changes) && c.changes.length > 0 && c.changes.length <= 4 && c.changes.every(f =>
      typeof f.content === 'string' && codeSha(f.sha256) && c.baselines.some(b => b.path === f.path && b.beforeSha256 === f.beforeSha256)))) &&
    (!['proposal_ready','applying','applied'].includes(c.status) || c.changes?.length > 0 && codeSha(c.proposalSha256));
  const canCode = () => Boolean(dialog.open && mode === 'live' && codeCapability?.available === true &&
    codeCapability.busy !== true && codeFresh && documentFresh && !documentView && !busy());
  async function codeAction(action, payload) {
    if (!canCode() || (action === 'propose' ? codeView !== null : codeView?.status !== 'proposal_ready')) return;
    const id = selected, current = ++generation;
    pending.add(id); render(action === 'propose' ? 'Разработчик готовит предложение. Запущен один запрос AI.' : 'Проверяем и применяем предложение.');
    let message = '';
    try {
      const res = await fetch(taskPath(id) + '/code/' + action,{method:'POST',headers:{'Content-Type':'application/json'},
        body:JSON.stringify(payload),signal:AbortSignal.timeout(480000)});
      if (!res.ok) {
        const failure = await res.json().catch(()=>null);
        message = typeof failure?.error === 'string' ? failure.error : 'HTTP ' + res.status;
      } else {
        const result = await res.json();
        if (selected === id && generation === current && (!validCode(result,id) ||
            (action==='propose' ? result.clientId.replace(/-/g,'')!==payload.clientId.replace(/-/g,'') ||
              JSON.stringify(result.baselines.map(f=>f.path))!==JSON.stringify(payload.paths) :
              result.runId!==payload.runId || result.proposalSha256!==payload.expectedProposalSha256)))
          message = 'Некорректное подтверждение. Проверьте состояние.';
      }
    } catch { message = 'Ответ не подтверждён. Автоматического повтора нет; обновите состояние.'; }
    finally {
      pending.delete(id);
      if (selected === id && dialog.open && generation === current) {
        await load(id);
        if (selected === id && dialog.open && message) notice.textContent = message;
      }
      if (typeof poll === 'function') void poll();
    }
  }
  function renderCodeSection() {
    if (!codeCapability || !knownDeveloper(view?.assigneeId) || view.projectId !== 'virtual-office' || view.workspaceState !== 'ready' || documentView) return;
    const panel = el('section','engineering-result');
    const current=generation, id=selected;
    const stillCurrent=()=>current===generation&&id===selected&&dialog.open;
    panel.append(el('h3','','Изменения исходного кода'));
    details.append(panel);
    if (!codeFresh) { panel.append(el('p','context-muted','Состояние разработки не подтверждено. Обновите рабочую копию.')); return; }
    if (codeView) {
      panel.append(row('Разработчик',agentLabel(codeView.authorId)),row('Будущий рецензент',agentLabel(codeView.reviewerId)),
        el('span','engineering-badge '+(codeView.status === 'applied'?'good':'warn'),codeStates[codeView.status]));
      for (const base of codeView.baselines) {
        const file = el('details','engineering-result');
        const change = codeView.changes?.find(f=>f.path===base.path);
        file.append(el('summary','',base.path + (change ? (base.content == null ? ' · новый файл' : ' · изменение') : ' · без изменений')));
        if (base.content != null) file.append(el('p','context-muted','Было'),el('pre','engineering-document-preview',base.content));
        if (change) file.append(el('p','context-muted','Станет'),el('pre','engineering-document-preview',change.content));
        panel.append(file);
      }
      if (codeView.error) panel.append(el('p','engineering-error',codeView.error));
      if (codeView.status === 'proposal_ready') {
        const apply = el('button','button primary','Применить к отдельной рабочей копии'); apply.type='button'; apply.disabled=!canCode();
        apply.addEventListener('click',()=>{if(stillCurrent()&&!apply.disabled)void codeAction('apply',{expectedWorkspaceId:view.workspaceId,runId:codeView.runId,expectedProposalSha256:codeView.proposalSha256});});
        panel.append(apply);
      }
      panel.append(el('p','context-muted','Тесты, commit, PR и независимое ревью для кода ещё не подключены. Задача не считается выполненной.'));
      return;
    }
    if (codeCapability.available !== true) { panel.append(el('p','context-muted',codeCapability.reason || 'Опция пока недоступна.')); return; }
    if (!documentFresh) { panel.append(el('p','context-muted','Невозможно подтвердить отсутствие другого инженерного запуска.')); return; }
    const label = el('label','','Разрешённые файлы: по одному относительному пути на строку (до 4).');
    const input = el('textarea',''); input.rows=4; input.placeholder='frontend/app.js\nfrontend/tests/example.mjs';
    input.value = (codeIntents.get(selected)?.paths || []).join('\n'); input.disabled=!canCode(); label.append(input);
    const ask = el('button','button primary',`Поручить ${agentLabel(view.assigneeId)} работу с кодом (1 запрос AI)`); ask.type='button';
    const paths = () => input.value.split(/\r?\n/).map(p=>p.trim()).filter(Boolean);
    const update = () => {const p=paths(); ask.disabled=!canCode() || !['backlog','in_progress'].includes(view.taskStatus) || p.length<1 || p.length>4 || new Set(p.map(x=>x.toLowerCase())).size!==p.length;};
    input.addEventListener('input',update); update();
    ask.addEventListener('click',()=>{
      if (!stillCurrent() || ask.disabled) return;
      const p=paths(); const previous=codeIntents.get(selected);
      const intent=previous && JSON.stringify(previous.paths)===JSON.stringify(p) ? previous : {clientId:crypto.randomUUID(),paths:p};
      codeIntents.set(selected,intent);
      void codeAction('propose',{...intent,expectedWorkspaceId:view.workspaceId});
    });
    panel.append(el('p','context-muted','Только указанные исходники из зафиксированного Git-коммита; без удаления файлов, команд и прямой правки main.'),label,ask);
  }
  const render = (message = '') => {
    prepare.disabled = !canPrepare();
    refresh.disabled = Boolean(busy());
    notice.textContent = message;
    details.replaceChildren();
    reviewPanel = null; publicationPanel = null; prReviewPanel = null; revisionPanel = null;
    if (!view) return;
    const section = el('section', 'engineering-result');
    section.append(el('span', 'engineering-badge ' + (view.workspaceState === 'ready' ? 'good' : 'warn'),
      engineeringWorkspaceLabel(view.workspaceState)));
    const fields = el('dl', 'engineering-fields');
    fields.append(row('Проект', view.projectId), row('Исполнитель', agentLabel(view.assigneeId)));
    if (view.workspaceAssigneeId) fields.append(row('Владелец копии', agentLabel(view.workspaceAssigneeId)));
    if (view.workspaceId) fields.append(row('ID рабочей копии', view.workspaceId));
    if (view.branch) fields.append(row('Ветка', view.branch));
    if (view.baseCommit) fields.append(row('Базовый коммит', view.baseCommit));
    section.append(fields);
    if (view.error) section.append(el('p', 'engineering-error', view.error));
    if (!enabled) section.append(el('p', 'context-muted', 'Создание копий отключено в конфигурации сервиса.'));
    else if (view.workspaceState === 'not_prepared' && !canPrepare() && !busy())
      section.append(el('p', 'context-muted', 'Копию можно подготовить для задачи разработчика или техлида в бэклоге или в работе.'));
    if (view.workspaceState === 'blocked')
      section.append(el('p', 'context-muted', 'Автоматический повтор и перезапись копии запрещены. Требуется разбор причины.'));
    section.append(el('p', 'context-muted', 'Копируется только зафиксированная базовая ветка из локального Git. Исходная папка не меняется; незакоммиченные файлы не копируются. AI, сеть, commit и push не запускаются.'));
    details.append(section);
    if (publicationCapability && documentView?.status === 'applied') {
      publicationPanel = el('section', 'engineering-result');
      renderPublication();
      details.append(publicationPanel);
      if (prReviewCapability) {
        prReviewPanel = el('section', 'engineering-result engineering-pr-review');
        renderPrReview();
        details.append(prReviewPanel);
        if (revisionCapability) {
          revisionPanel = el('section', 'engineering-result engineering-revision');
          renderRevision();
          details.append(revisionPanel);
        }
      }
    } else if (!prReviewCapability && reviewCapability && documentView?.status === 'applied') {
      reviewPanel = el('section', 'engineering-result');
      renderReview();
      details.append(reviewPanel);
    }
    renderCodeSection();
    renderDocumentSection();
  };
  async function load(id) {
    const current = ++generation;
    cancelReviewRead(); reviewReads = 0; reviewCapability = null; reviewView = null; reviewFresh = false;
    cancelPublicationRead(); publicationReads = 0; publicationCapability = null; publicationView = null; publicationFresh = false;
    cancelPrReviewRead(); prReviewReads = 0; prReviewCapability = null; prReviewView = null;
    prReviewFresh = false; prReviewLoading = false; prReviewPublication = null; prReviewReading = null;
    cancelRevisionRead(); revisionReads = 0; revisionCapability = null; revisionView = null;
    revisionHistory = []; revisionCampaign = null; revisionModern = false;
    revisionFresh = false; revisionLoading = false; revisionPriorReview = null; revisionReading = null;
    view = null; enabled = false; documentCapability = null; documentView = null; documentFresh = false;
    codeCapability = null; codeView = null; codeFresh = false; codeApiSupported = false;
    render('Загрузка состояния рабочей копии…');
    refresh.disabled = true;
    try {
      const [task, capability] = await Promise.all([get(taskPath(id)), get('/api/engineering/capabilities')]);
      if (!isView(task, id) || typeof capability?.workspaceCreationEnabled !== 'boolean') throw new Error('Некорректный ответ');
      if (current !== generation || !dialog.open || selected !== id) return;
      view = task; enabled = capability.workspaceCreationEnabled;
      codeApiSupported = Boolean(capability.codeEngineering);
      if (capability.codeEngineering && knownDeveloper(task.assigneeId) && task.projectId === 'virtual-office' && task.workspaceState === 'ready') {
        codeCapability=capability.codeEngineering;
        const result=await get(taskPath(id)+'/code');
        if (current!==generation || !dialog.open || selected!==id) return;
        if (!Object.hasOwn(result,'code') || (result.code!==null && !validCode(result.code,id))) throw new Error('Invalid code state');
        codeView=result.code; codeFresh=true;
      }
      if (capability.documentEngineering && knownDeveloper(task.assigneeId) && task.projectId === 'virtual-office' && task.workspaceState === 'ready') {
        const result = await get(taskPath(id) + '/document');
        if (current !== generation || !dialog.open || selected !== id) return;
        if (!Object.hasOwn(result, 'document') || (result.document !== null && !validDocument(result.document, id))) throw new Error('Некорректное состояние документа');
        documentCapability = capability.documentEngineering; documentView = result.document; documentFresh = true;
        if (documentView?.status === 'applied' && Object.hasOwn(capability, 'documentPrReview')) {
          prReviewCapability = capability.documentPrReview && typeof capability.documentPrReview === 'object' ?
            capability.documentPrReview : {};
        }
        if (prReviewCapability && Object.hasOwn(capability, 'documentRevision')) {
          revisionCapability = capability.documentRevision && typeof capability.documentRevision === 'object' ?
            capability.documentRevision : {};
        }
        if (documentView?.status === 'applied' && Object.hasOwn(capability,'documentPublication')) {
          publicationCapability = capability.documentPublication && typeof capability.documentPublication === 'object' ? capability.documentPublication : {};
          if (typeof publicationCapability.automatic === 'boolean') {
            await readPublication(id, current, documentView);
            if (current !== generation || !dialog.open || selected !== id) return;
          }
        } else if (!prReviewCapability && documentView?.status === 'applied' && capability.documentReview && typeof capability.documentReview.automatic === 'boolean') {
          reviewCapability = capability.documentReview;
          await readReview(id, current, documentView);
          if (current !== generation || !dialog.open || selected !== id) return;
        }
      }
      render(busy() ? 'Подготовка уже запрошена…' : '');
    } catch {
      if (current === generation && dialog.open && selected === id) render('Не удалось получить состояние. Проверьте подключение к сервису.');
    }
  }
  async function loadProjects(live) {
    const current = ++projectGeneration;
    const prior = projectSelect.value;
    projectSelect.disabled = true;
    projectSelect.replaceChildren(option('', live ? 'Загрузка проектов…' : 'Без проекта'));
    // Preserve the user's explicit project choice even if a later GET fails. A stale
    // choice must never be silently serialized as an ordinary, unbound task.
    const markUnavailable = () => {
      projectSelect.replaceChildren(option('', 'Без проекта'));
      if (!prior) {
        projectSelect.replaceChildren(option('', 'Проекты недоступны — без проекта'));
        projectSelect.disabled = true;
        return;
      }
      const stale = option(prior, 'Недоступен: ' + prior);
      stale.disabled = true;
      projectSelect.append(stale);
      projectSelect.value = prior;
      projectSelect.disabled = false;
    };
    if (!live) { if (prior) markUnavailable(); return; }
    if (prior) { projectSelect.append(option(prior, 'Проверяем: ' + prior)); projectSelect.value = prior; }
    try {
      const projects = await get('/api/engineering/projects');
      if (current !== projectGeneration) return;
      if (mode !== 'live') { markUnavailable(); return; }
      if (!Array.isArray(projects) || projects.some(p => !p || typeof p.id !== 'string' || typeof p.name !== 'string')) throw new Error('Некорректный ответ');
      projectSelect.replaceChildren(option('', 'Без проекта'));
      for (const project of projects) projectSelect.append(option(project.id, project.name));
      if (prior && !projects.some(p => p.id === prior)) {
        const stale = option(prior, 'Недоступен: ' + prior);
        stale.disabled = true;
        projectSelect.append(stale);
      }
      if (prior) projectSelect.value = prior;
      projectSelect.disabled = !projects.length && !prior;
    } catch {
      if (current === projectGeneration) markUnavailable();
    }
  }
  async function open(id, title) {
    selected = id;
    subtitle.textContent = title;
    if (!dialog.open) dialog.showModal();
    await load(id);
  }
  refresh.addEventListener('click', () => { if (selected && !busy()) void load(selected); });
  prepare.addEventListener('click', async () => {
    if (!canPrepare()) return;
    const id = selected, current = ++generation;
    pending.add(id);
    render('Подготавливаем отдельную локальную Git-копию…');
    try {
      const response = await fetch(taskPath(id) + '/workspace', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}',
        signal: AbortSignal.timeout(180000)
      });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const task = await response.json();
      if (!isView(task, id)) throw new Error('Некорректный ответ');
      pending.delete(id);
      if (selected === id && dialog.open) {
        if (current === generation) { if (codeApiSupported) await load(id); else { view = task; render(); } }
        else await load(id);
      }
      if (typeof poll === 'function') void poll();
    } catch {
      pending.delete(id);
      if (selected === id && dialog.open) {
        // Unknown outcome: never retry a write automatically, require a new GET first.
        view = null; enabled = false;
        render('Результат запроса не подтверждён. Обновите состояние перед повторными действиями.');
      }
    }
  });
  dialog.addEventListener('close', () => { ++generation; cancelReviewRead(); cancelPublicationRead(); cancelPrReviewRead(); cancelRevisionRead(); selected = null; view = null; enabled = false; });
  return { loadProjects, open };
})();

function loadEngineeringTaskProjects(live) { return engineeringTaskUI.loadProjects(live); }
function openEngineeringTask(id, title) { return engineeringTaskUI.open(id, title); }
