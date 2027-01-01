'use strict';
(() => {
  const el = id => document.getElementById('backlog-' + id);
  const path = '/api/engineering/backlog';
  const labels = {resolve:'Стив разбирает блокировку',resumed:'Возвращено в работу',select:'Выбор задачи', analysis:'Анализ требований', plan:'Критерии подзадачи', delivery:'В работе', sync:'Обновление main', assess:'Приёмка задачи', merged:'В main', blocked:'Передано Стиву'};
  let current, sending = false, pendingId, pendingQueue, serial = 0;
  function render(cycle, stopping=false) {
    current = cycle;
    el('panel').hidden = false;
    el('heading').textContent = 'Бэклог · ' + (labels[cycle?.phase] || 'Один цикл');
    const note = cycle?.note || 'Сэм может выбрать следующую задачу для команды.';
    el('state').textContent = note;
    el('note').textContent = note;
    el('choice').textContent = cycle?.parentTitle || '';
    el('reason').textContent = [cycle?.reason, cycle?.analysis && 'Анализ Сквирри. ' + cycle.analysis].filter(Boolean).join(' ');
    el('form').hidden = Boolean(cycle?.active);
    el('stop').hidden = !cycle?.series || !cycle?.active || stopping;
    el('progress').textContent = cycle?.series && cycle.active
      ? (stopping ? 'Остановка после текущей доработки.' : 'Автономная очередь · доработка ' + cycle.iteration + ' из 3')
      : (cycle?.assessment || '');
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
      if (stamp === serial) render(data.cycle, data.stopping);
    } catch {
      if (stamp === serial) {
        el('state').textContent = el('note').textContent = 'Состояние цикла недоступно.';
        el('form').hidden = true;
      }
    }
  }
  el('details').addEventListener('click', () => {
    el('queue').checked = pendingQueue ?? false;
    el('start').textContent=el('queue').checked ? 'Начать очередь' : 'Начать один цикл';
    el('allow').checked = false;
    el('start').disabled = true;
    el('error').textContent = '';
    el('dialog').showModal();
    void refresh();
  });
  el('stop').addEventListener('click', async () => {
    if (!current?.active || !current.series || sending) return;
    sending=true;
    serial++;
    try {
      const response=await fetch(path+'/stop',{method:'POST',headers:{'Content-Type':'application/json'},
        body:JSON.stringify({series:current.series}),signal:AbortSignal.timeout(10000)});
      if(!response.ok) throw new Error();
    } catch { el('error').textContent='Остановка очереди не подтверждена.'; }
    finally { sending=false; void refresh(); }
  });
  el('queue').addEventListener('change', () => {
    el('allow').checked=false;
    el('start').disabled=true;
    el('start').textContent=el('queue').checked ? 'Начать очередь' : 'Начать один цикл';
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
    pendingQueue ??= Boolean(el('queue').checked);
    el('queue').disabled = true;
    try {
      const response = await fetch(pendingQueue ? path+'/recovery' : path, {method:'POST', headers:{'Content-Type':'application/json'},
        body:JSON.stringify({clientId:pendingId}), signal:AbortSignal.timeout(10000)});
      const data = await response.json();
      if (!response.ok) el('error').textContent = data.error || 'Цикл недоступен.';
      else render(data);
      pendingId=pendingQueue=undefined;
      el('queue').disabled=false;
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
