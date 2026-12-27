'use strict';

const engineeringBacklogBind = (() => {
  let dialog, project, title, amendment, notice, submit, close, form;
  let selected = null, generation = 0, busy = false, ready = false;
  const el = (tag, cls, value) => {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    if (value !== undefined) node.textContent = value;
    return node;
  };
  const role = task => typeof getAgent === 'function' ? getAgent(task.assigneeId)?.role : null;
  const eligible = task => task && /^[0-9a-f]{32}$/.test(task.id) && !task.projectId && !task.teamWorkId &&
    task.status === 'backlog' && typeof task.updatedAt === 'string' && ['Developer', 'Tech Lead'].includes(role(task));
  const option = (id, label) => { const node = el('option', '', label); node.value = id; return node; };
  const field = (label, input) => { const node = el('label', '', label); node.append(input); return node; };
  const guard = () => Boolean(dialog?.open && selected && ready && !busy && mode === 'live' &&
    project.value && title.value.trim() && amendment.value.trim());
  const render = (message) => {
    submit.disabled = !guard(); project.disabled = !ready || busy; title.disabled = busy; amendment.disabled = busy;
    close.disabled = busy; if (message !== undefined) notice.textContent = message;
  };
  const get = async path => {
    const res = await fetch(path, { cache: 'no-store', signal: AbortSignal.timeout(5000) });
    if (!res.ok) throw new Error('HTTP ' + res.status);
    return res.json();
  };
  const ensure = () => {
    if (dialog) return;
    dialog = el('dialog', 'dialog engineering-dialog');
    dialog.setAttribute('aria-label', 'Связать задачу с проектом');
    const header = el('div', 'dialog-header');
    close = el('button', 'button icon', '×'); close.type = 'button'; close.setAttribute('aria-label', 'Закрыть');
    close.addEventListener('click', () => { if (!busy) dialog.close(); });
    header.append(el('h2', '', 'Уточнение инженерной задачи'), close);
    const body = el('div', 'engineering-body');
    form = el('form', 'team-work-form');
    project = el('select'); project.required = true;
    title = el('input'); title.required = true; title.maxLength = 200;
    amendment = el('textarea'); amendment.required = true; amendment.maxLength = 1500; amendment.rows = 5;
    amendment.placeholder = 'Уточните требования к этой задаче перед началом работы.';
    notice = el('p', 'context-muted'); notice.setAttribute('role', 'status');
    submit = el('button', 'button primary', 'Сохранить и связать с проектом'); submit.type = 'submit';
    form.append(field('Проект', project), field('Название задачи', title), field('Уточнение владельца', amendment),
      el('p', 'context-muted', 'Исходное описание и исполнитель сохраняются. Задача останется в backlog; AI и Git не запускаются.'),
      notice, submit);
    body.append(form); dialog.append(header, body); document.body.append(dialog);
    for (const input of [project, title, amendment]) input.addEventListener('input', () => render());
    dialog.addEventListener('cancel', e => { if (busy) e.preventDefault(); });
    dialog.addEventListener('close', () => { generation++; selected = null; ready = false; });
    form.addEventListener('submit', async e => {
      e.preventDefault(); if (!guard()) return;
      const original = selected, current = generation;
      const payload = { projectId: project.value, expectedUpdatedAt: original.updatedAt,
        title: title.value.trim(), amendment: amendment.value.trim() };
      busy = true; render('Сохраняем уточнение…');
      try {
        const res = await fetch('/api/engineering/tasks/' + encodeURIComponent(original.id) + '/bind', {
          method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload),
          signal: AbortSignal.timeout(15000)
        });
        if (!res.ok) throw new Error('HTTP ' + res.status);
        const saved = await res.json();
        if (saved.id !== original.id || saved.projectId !== payload.projectId || saved.title !== payload.title ||
            saved.status !== 'backlog' || saved.assigneeId !== original.assigneeId || saved.workspaceState !== 'not_prepared')
          throw new Error('Некорректный ответ');
        if (current === generation) { busy = false; ready = false; dialog.close(); }
        if (typeof poll === 'function') void poll();
      } catch {
        if (current === generation) { ready = false; render('Результат не подтверждён. Закройте окно и обновите доску; автоматического повтора нет.'); }
        if (typeof poll === 'function') void poll();
      } finally { busy = false; if (dialog.open && current === generation) render(); }
    });
  };
  const open = async task => {
    if (busy || !eligible(task) || mode !== 'live') return;
    ensure(); selected = { ...task }; const current = ++generation; ready = false;
    title.value = task.title; amendment.value = ''; project.replaceChildren(option('', 'Выберите проект'));
    if (!dialog.open) dialog.showModal(); render('Проверяем доступность проекта…');
    try {
      const [cap, projects] = await Promise.all([get('/api/engineering/capabilities'), get('/api/engineering/projects')]);
      if (current !== generation || !dialog.open) return;
      if (cap?.backlogBindingEnabled !== true || !Array.isArray(projects) || projects.some(p =>
        typeof p?.id !== 'string' || typeof p?.name !== 'string')) throw new Error('Недоступно');
      for (const p of projects) project.append(option(p.id, p.name));
      if (projects.length === 1) project.value = projects[0].id;
      ready = projects.length > 0; render(ready ? '' : 'Нет зарегистрированных проектов.');
    } catch { if (current === generation) render('Привязка недоступна. Требуется актуальный backend.'); }
  };
  return { eligible, open };
})();

function renderEngineeringTaskBind(card, task) {
  if (!engineeringBacklogBind.eligible(task)) return;
  const button = document.createElement('button'); button.className = 'button secondary';
  button.type = 'button'; button.textContent = 'Связать с проектом';
  button.addEventListener('click', () => void engineeringBacklogBind.open(task));
  card.append(button);
}
