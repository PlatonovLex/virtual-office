'use strict';
(() => {
  const el = id => document.getElementById('backlog-' + id);
  const path = '/api/engineering/backlog';
  const labels = {select:'Выбор задачи', analysis:'Анализ требований', plan:'Критерии подзадачи', delivery:'В работе', merged:'В main', blocked:'Передано Стиву'};
  let current, sending = false, pendingId, serial = 0;
  function render(cycle) {
    current = cycle;
    el('panel').hidden = false;
    el('heading').textContent = 'Бэклог · ' + (labels[cycle?.phase] || 'Один цикл');
    const note = cycle?.note || 'Сэм может выбрать следующую задачу для команды.';
    el('state').textContent = note;
    el('note').textContent = note;
    el('choice').textContent = cycle?.parentTitle || '';
    el('reason').textContent = [cycle?.reason, cycle?.analysis && 'Анализ Сквирри. ' + cycle.analysis].filter(Boolean).join(' ');
    el('form').hidden = Boolean(cycle?.active);
    const pr = el('pr');
    pr.hidden = !Number.isSafeInteger(cycle?.prNumber);
    if (!pr.hidden) {
      pr.href = 'https://github.com/PlatonovLex/virtual-office/pull/' + cycle.prNumber;
      pr.textContent = 'Открыть PR #' + cycle.prNumber + (cycle.mergeSha ? ' · ' + cycle.mergeSha.slice(0,8) : '');
    }
    el('start').disabled = sending || Boolean(current?.active) || !el('allow').checked;
  }
  async function refresh() {
    if (sending) return;
    const stamp = ++serial;
    try {
      const response = await fetch(path, {cache:'no-store', signal:AbortSignal.timeout(5000)});
      if (!response.ok) throw new Error();
      const data = await response.json();
      if (stamp === serial) render(data.cycle);
    } catch {
      if (stamp === serial) {
        el('state').textContent = el('note').textContent = 'Состояние цикла недоступно.';
        el('form').hidden = true;
      }
    }
  }
  el('details').addEventListener('click', () => {
    el('allow').checked = false;
    el('start').disabled = true;
    el('error').textContent = '';
    el('dialog').showModal();
    void refresh();
  });
  el('allow').addEventListener('change', () => { el('start').disabled = sending || !el('allow').checked; });
  el('form').addEventListener('submit', async event => {
    event.preventDefault();
    if (sending || current?.active || !el('allow').checked) return;
    sending = true;
    serial++;
    el('start').disabled = true;
    el('error').textContent = '';
    pendingId ??= crypto.randomUUID();
    try {
      const response = await fetch(path, {method:'POST', headers:{'Content-Type':'application/json'},
        body:JSON.stringify({clientId:pendingId}), signal:AbortSignal.timeout(10000)});
      const data = await response.json();
      if (!response.ok) el('error').textContent = data.error || 'Цикл недоступен.';
      else { pendingId = undefined; render(data); }
    } catch {
      el('error').textContent = 'Запуск не подтверждён. При повторе офис проверит тот же запрос.';
    } finally {
      sending = false;
      el('allow').checked = false;
      void refresh();
    }
  });
  void refresh();
  setInterval(() => { if (!document.hidden) void refresh(); }, 8000);
})();
