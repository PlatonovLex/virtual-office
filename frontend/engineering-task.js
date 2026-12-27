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
  const busy = () => selected && pending.has(selected);
  const canPrepare = () => Boolean(dialog.open && mode === 'live' && view && enabled && !busy() &&
    view.workspaceState === 'not_prepared' && ['backlog', 'in_progress'].includes(view.taskStatus) &&
    ['Developer', 'Tech Lead'].includes(taskRole(view.assigneeId)));
  const validDocument = (d, id) => d && d.taskId === id && typeof d.workspaceId === 'string' &&
    typeof d.runId === 'string' && ['proposing','proposal_ready','applying','applied','blocked'].includes(d.status) &&
    (d.path == null || d.path === 'docs/github-publishing-policy.md');
  const canDocument = () => Boolean(dialog.open && mode === 'live' && view?.projectId === 'virtual-office' &&
    view.assigneeId === 'victor' && view.workspaceState === 'ready' && documentCapability?.available === true &&
    documentCapability.busy !== true && documentFresh && !busy());
  async function documentAction(action, payload) {
    if (!canDocument()) return;
    if (action === 'propose' ? documentView !== null : documentView?.status !== 'proposal_ready') return;
    const id = selected, current = ++generation;
    pending.add(id); render(action === 'propose' ? 'Виктор готовит предложение…' : 'Проверяем и создаём файл рабочей копии…');
    try {
      const res = await fetch(taskPath(id) + '/document/' + action, { method: 'POST',
        headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload),
        signal: AbortSignal.timeout(180000) });
      if (!res.ok) throw new Error('HTTP ' + res.status);
      const result = await res.json();
      if (!validDocument(result, id) || result.workspaceId !== payload.expectedWorkspaceId) throw new Error('Некорректный ответ');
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
    if (!documentCapability || view?.assigneeId !== 'victor' || view.projectId !== 'virtual-office' || view.workspaceState !== 'ready') return;
    const panel = el('section', 'engineering-result');
    panel.append(el('h3', '', 'Документация GitHub — Виктор'));
    if (!documentFresh) { panel.append(el('p', 'context-muted', 'Состояние не подтверждено. Обновите рабочую копию.')); details.append(panel); return; }
    if (!documentCapability.available) panel.append(el('p', 'context-muted', documentCapability.reason || 'Инженерный режим пока недоступен.'));
    if (documentView) {
      const labels = { proposing: 'Виктор готовит предложение', proposal_ready: 'Предложение готово, файл ещё не создан',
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
        panel.append(el('p', 'context-muted', 'Локальное изменение подтверждено; публикация и независимое ревью ещё не выполнены.'));
      }
    } else {
      const ask = el('button', 'button primary', 'Поручить Виктору (1 запрос AI)'); ask.type = 'button'; ask.disabled = !canDocument();
      ask.addEventListener('click', () => void documentAction('propose', { clientId: crypto.randomUUID(), expectedWorkspaceId: view.workspaceId }));
      panel.append(el('p', 'context-muted', 'Первый инженерный шаг: Виктор подготовит документацию GitHub. Запись в файл — отдельное явное действие, ветка main не меняется.'), ask);
    }
    details.append(panel);
  }
  const render = (message = '') => {
    prepare.disabled = !canPrepare();
    refresh.disabled = Boolean(busy());
    notice.textContent = message;
    details.replaceChildren();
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
    renderDocumentSection();
  };
  async function load(id) {
    const current = ++generation;
    view = null; enabled = false; documentCapability = null; documentView = null; documentFresh = false;
    render('Загрузка состояния рабочей копии…');
    refresh.disabled = true;
    try {
      const [task, capability] = await Promise.all([get(taskPath(id)), get('/api/engineering/capabilities')]);
      if (!isView(task, id) || typeof capability?.workspaceCreationEnabled !== 'boolean') throw new Error('Некорректный ответ');
      if (current !== generation || !dialog.open || selected !== id) return;
      view = task; enabled = capability.workspaceCreationEnabled;
      if (capability.documentEngineering && task.assigneeId === 'victor' && task.projectId === 'virtual-office' && task.workspaceState === 'ready') {
        const result = await get(taskPath(id) + '/document');
        if (current !== generation || !dialog.open || selected !== id) return;
        if (!Object.hasOwn(result, 'document') || (result.document !== null && !validDocument(result.document, id))) throw new Error('Некорректное состояние документа');
        documentCapability = capability.documentEngineering; documentView = result.document; documentFresh = true;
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
        if (current === generation) { view = task; render(); }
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
  dialog.addEventListener('close', () => { ++generation; selected = null; view = null; enabled = false; });
  return { loadProjects, open };
})();

function loadEngineeringTaskProjects(live) { return engineeringTaskUI.loadProjects(live); }
function openEngineeringTask(id, title) { return engineeringTaskUI.open(id, title); }
