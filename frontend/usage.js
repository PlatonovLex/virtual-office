'use strict';

(() => {
  const byId = id => document.getElementById(id);
  const open = byId('open-usage'), dialog = byId('usage-dialog'), period = byId('usage-period');
  if (!open || !dialog || !period) return;
  const refresh = byId('usage-refresh'), rows = byId('usage-rows'), notice = byId('usage-notice');
  const total = byId('usage-total'), coverage = byId('usage-coverage'), range = byId('usage-range');
  const fmt = new Intl.NumberFormat('ru-RU');
  const number = value => value == null ? '—' : fmt.format(value);
  const providers = { 'claude-code-sonnet-v1': 'Claude Code', 'codex-cli-v1': 'OpenAI Codex', 'codex-cli-kitty-v1': 'OpenAI Codex', 'claude-code-sam-sonnet-v1': 'Claude Code', 'codex-cli-victor-v1': 'OpenAI Codex', 'codex-cli-luis-v1': 'OpenAI Codex', 'codex-cli-squirry-v1': 'OpenAI Codex', 'claude-code-foxy-sonnet-v1': 'Claude Code' };
  const node = (tag, text, css) => {
    const el = document.createElement(tag);
    el.textContent = text;
    if (css) el.className = css;
    return el;
  };
  let request = 0;
  function clear() {
    total.textContent = '—'; coverage.textContent = ''; range.textContent = '';
    rows.replaceChildren();
  }
  function render(report) {
    if (!Array.isArray(report.rows) || report.period !== period.value || !report.timeZone ||
        !Number.isFinite(Date.parse(report.from)) || !Number.isFinite(Date.parse(report.to))) throw new Error('Invalid report');
    const date = new Intl.DateTimeFormat('ru-RU', { timeZone: report.timeZone, day: 'numeric', month: 'long', year: 'numeric' });
    range.textContent = `${date.format(new Date(report.from))} — ${date.format(new Date(Date.parse(report.to) - 1))} · ${report.timeZone}`;
    let all = 0, known = 0, tokens = 0;
    for (const row of report.rows) { all += row.runCount; known += row.knownRunCount; tokens += row.totalTokens ?? 0; }
    const sortedRows = [...report.rows].sort((a, b) => {
      const aKnown = a.totalTokens != null;
      const bKnown = b.totalTokens != null;
      if (aKnown !== bKnown) return aKnown ? -1 : 1;
      if (aKnown && bKnown) return b.totalTokens - a.totalTokens;
      return 0;
    });
    const elements = sortedRows.map(row => {
      const tr = document.createElement('tr');
      const identity = document.createElement('td');
      identity.append(node('strong', row.name), node('small', providers[row.runtimeId] ?? row.runtimeId, 'context-muted'));
      const counts = document.createElement('td');
      counts.append(node('strong', row.totalTokens == null ? (row.runCount ? 'Нет данных' : 'Нет запусков') : number(row.totalTokens)));
      if ([row.inputTokens, row.outputTokens, row.cacheReadInputTokens, row.cacheWriteInputTokens, row.reasoningOutputTokens].some(n => n != null)) {
        const details = [`Вход: ${number(row.inputTokens)} · Выход: ${number(row.outputTokens)}`];
        if (row.cacheReadInputTokens != null) details.push(`Кэш чтения: ${number(row.cacheReadInputTokens)}`);
        if (row.cacheWriteInputTokens != null) details.push(`Кэш записи: ${number(row.cacheWriteInputTokens)}`);
        if (row.reasoningOutputTokens != null) details.push(`Reasoning: ${number(row.reasoningOutputTokens)}`);
        for (const detail of details) counts.append(node('small', detail, 'context-muted'));
      }
      const count = document.createElement('td');
      count.append(node('strong', `${number(row.knownRunCount)} из ${number(row.runCount)}`),
        node('small', row.runCount && row.knownRunCount < row.runCount ? 'Неполный учёт' : row.runCount ? 'Полные итоги' : 'Нет запусков', 'context-muted'));
      tr.append(identity, counts, count);
      return tr;
    });
    rows.replaceChildren(...elements);
    total.textContent = known ? number(tokens) : (all ? 'Нет данных' : 'Нет запусков');
    coverage.textContent = `Полные сведения: ${number(known)} из ${number(all)} завершённых запусков`;
    notice.textContent = !report.rows.length ? 'Нет подключённых реальных AI-сотрудников.' :
      all > known ? 'Часть запусков не вернула полный расход токенов. Показана только подтверждённая сумма.' : '';
  }
  async function load() {
    const id = ++request;
    clear(); notice.textContent = 'Загрузка…'; refresh.disabled = true;
    try {
      const response = await fetch(`/api/usage?period=${encodeURIComponent(period.value)}`, { cache: 'no-store', signal: AbortSignal.timeout(6000) });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const report = await response.json();
      if (id === request && dialog.open) render(report);
    } catch {
      if (id === request) { clear(); notice.textContent = 'Не удалось получить отчёт. Проверьте локальный сервис и нажмите «Обновить».'; }
    } finally { if (id === request) refresh.disabled = false; }
  }
  open.addEventListener('click', () => { if (!dialog.open) dialog.showModal(); void load(); });
  refresh.addEventListener('click', () => void load());
  period.addEventListener('change', () => void load());
  dialog.addEventListener('close', () => { ++request; refresh.disabled = false; });
})();
