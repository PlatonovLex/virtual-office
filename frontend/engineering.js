'use strict';
(() => {
  const open = document.getElementById('open-engineering');
  const refreshButton = document.getElementById('engineering-refresh');
  const notice = document.getElementById('engineering-notice');
  const host = document.getElementById('engineering-projects');
  let generation = 0;
  const element = (tag, cls, value) => {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    if (value !== undefined) node.textContent = String(value);
    return node;
  };
  const isProject = p => p && ['id', 'name', 'repositoryPath', 'remoteUrl', 'baseBranch']
    .every(k => typeof p[k] === 'string' && p[k].length <= 4096);
  const statuses = {
    ready: ['Локальная проверка пройдена', 'good'], unborn: ['Нет первого коммита', 'warn'],
    blocked: ['Проверка не пройдена', 'warn'], unavailable: ['Git недоступен', 'warn'], timeout: ['Истекло время проверки', 'warn']
  };
  const resultRow = (label, value) => {
    const row = element('div', 'engineering-field');
    row.append(element('dt', '', label), element('dd', '', value));
    return row;
  };
  const checkLabel = value => value === true ? 'Совпадает' : value === false ? 'Не совпадает' : 'Не проверено';
  const stateLabel = value => value === true ? 'Нет изменений' : value === false ? 'Есть изменения' : 'Не проверено';
  const cardFor = (project, currentGeneration) => {
    const card = element('article', 'engineering-card');
    const header = element('div', 'engineering-card-header');
    const title = element('div', 'engineering-name');
    title.append(element('h3', '', project.name), element('span', 'context-muted', project.id));
    const button = element('button', 'button primary', 'Проверить Git');
    button.type = 'button';
    header.append(title, button);
    const fields = element('dl', 'engineering-fields');
    fields.append(resultRow('Рабочая папка', project.repositoryPath), resultRow('Разрешённый origin', project.remoteUrl), resultRow('Целевая ветка', project.baseBranch));
    const result = element('section', 'engineering-result');
    result.setAttribute('aria-live', 'polite');
    result.append(element('p', 'context-muted', 'Локальная проверка ещё не выполнена.'));
    button.addEventListener('click', async () => {
      if (button.disabled || generation !== currentGeneration) return;
      button.disabled = true;
      result.replaceChildren(element('p', 'context-muted', 'Проверяем Git и рабочую копию…'));
      try {
        const response = await fetch(`/api/engineering/projects/${encodeURIComponent(project.id)}/preflight`, {
          method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}', signal: AbortSignal.timeout(30000)
        });
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        const info = await response.json();
        if (!info || info.projectId !== project.id || !Object.hasOwn(statuses, info.state)) throw new Error('Некорректный ответ');
        if (generation !== currentGeneration) return;
        const [label, tone] = statuses[info.state];
        const details = element('dl', 'engineering-fields');
        details.append(resultRow('Корень репозитория', checkLabel(info.repositoryRootMatches)), resultRow('Origin', checkLabel(info.remoteMatches)), resultRow('Текущая ветка', typeof info.branch === 'string' ? info.branch : 'Не определена'), resultRow('HEAD', typeof info.head === 'string' ? info.head : 'Нет данных'), resultRow('Рабочая копия', stateLabel(info.isClean)));
        const message = typeof info.message === 'string' ? info.message.slice(0, 500) : '';
        result.replaceChildren(element('span', `engineering-badge ${tone}`, label), details, element('p', 'context-muted', message), element('p', 'context-muted', 'Содержимое submodules, права записи, аутентификация и push этой проверкой не подтверждаются.'));
      } catch (error) {
        if (generation === currentGeneration) result.replaceChildren(element('p', 'engineering-error', `Проверка недоступна: ${error?.name === 'TimeoutError' ? 'тайм-аут' : 'ошибка локального API'}.`));
      } finally { button.disabled = false; }
    });
    card.append(header, fields, result);
    return card;
  };
  const load = async () => {
    const current = ++generation;
    refreshButton.disabled = true;
    notice.textContent = 'Загрузка проектов…';
    host.replaceChildren();
    try {
      const response = await fetch('/api/engineering/projects', { cache: 'no-store', signal: AbortSignal.timeout(5000) });
      if (!response.ok) throw new Error(response.status === 503 ? 'Ошибка конфигурации проектов' : `HTTP ${response.status}`);
      const projects = await response.json();
      if (!Array.isArray(projects) || projects.some(p => !isProject(p))) throw new Error('Некорректный ответ API');
      if (generation !== current) return;
      notice.textContent = projects.length ? `Разрешённые проекты: ${projects.length}` : 'Нет настроенных инженерных проектов.';
      for (const project of projects) host.append(cardFor(project, current));
    } catch (error) {
      if (generation === current) notice.textContent = `Список проектов недоступен. ${error?.message === 'Ошибка конфигурации проектов' ? error.message + '.' : 'Проверьте подключение к локальному серверу.'}`;
    } finally { if (generation === current) refreshButton.disabled = false; }
  };
  open.addEventListener('click', () => void load());
  refreshButton.addEventListener('click', () => void load());
})();
