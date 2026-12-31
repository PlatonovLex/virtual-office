import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const source = await readFile(new URL('../team-work.js', import.meta.url), 'utf8');
const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
const app = await readFile(new URL('../app.js', import.meta.url), 'utf8');
const ids = [...source.matchAll(/byId\('([^']+)'\)/g)].map(match => match[1]);
for (const id of ids) assert.equal(html.split('id="' + id + '"').length, 2, id);
assert.match(html, /src="team-work\.js"/);
assert.match(app, /!t\.teamWorkId&&!t\.codeQa&&!enqueued\.has/);
assert.match(app, /dropdown\.disabled=Boolean\(task\.teamWorkId\|\|task\.codeQa\)/);
assert.doesNotMatch(source, /\b(?:localStorage|sessionStorage|innerHTML|insertAdjacentHTML|eval)\b/);

class Element {
  constructor() { this.children = []; this.events = {}; this.value = ''; this.checked = false; this.open = false; this.hidden = false; this.disabled = false; this._text = ''; }
  set textContent(value) { this._text = String(value); this.children = []; }
  get textContent() { return this._text + this.children.map(child => child.textContent).join(' '); }
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this._text = ''; this.children = children; }
  addEventListener(kind, handler) { this.events[kind] = handler; }
  showModal() { this.open = true; }
  close() { this.open = false; }
  trigger(kind) { return this.events[kind]?.({ preventDefault() {} }); }
}
const nodes = new Map(ids.map(id => [id, new Element()]));
const get = id => nodes.get(id);
const pendingReplies = [], requests = [];
const reply = (data, status = 200) => ({ ok: status === 200, status, json: async () => structuredClone(data) });
const defer = () => {
  let resolve, reject;
  pendingReplies.push(new Promise((res, rej) => { resolve = res; reject = rej; }));
  return { resolve, reject };
};
const ready = { available: true, reason: null, busy: false };
const enqueueList = (list, cap = ready) => pendingReplies.push(reply(list), reply(cap));
const tick = () => new Promise(resolve => setImmediate(resolve));
const idsForRuns = ['00000000-0000-4000-8000-000000000011', '00000000-0000-4000-8000-000000000022'];
let guidIndex = 0, polls = 0;
const context = vm.createContext({
  mode: 'live', console, document: { getElementById: get, createElement: () => new Element() },
  AbortSignal: { timeout: ms => ({ ms }) }, crypto: { randomUUID: () => idsForRuns[guidIndex++] },
  poll: async () => { polls++; },
  fetch: async (path, options = {}) => {
    requests.push({ path, method: options.method || 'GET', body: options.body, cache: options.cache, timeout: options.signal?.ms });
    assert.ok(pendingReplies.length, 'Unexpected fetch ' + path); return await pendingReplies.shift();
  }
});
const workId = idsForRuns[0].replace(/-/g, '');
const step = (stage, status, output = null) => ({
  stage, status, output, error: null, runId: status === 'not_started' ? null : 'run-' + stage,
  agentId: stage === 2 ? 'anna' : 'steve', runtimeId: stage === 2 ? 'codex-cli-v1' : 'claude-code-sonnet-v1'
});
const running = { id: workId, taskId: 'task-fixture', title: 'Проверить API <literal>', description: 'Проверить API <literal>',
  status: 'running', stage: 2, error: null, steps: [step(1, 'succeeded', 'S1 proposal'), step(2, 'running'), step(3, 'not_started')] };
const completed = { ...running, status: 'completed', stage: 3,
  productReview: { status: 'awaiting_po', assigneeId: 'kitty', nextAssigneeId: 'sam' },
  steps: [step(1, 'succeeded', 'S1 proposal'), step(2, 'succeeded', 'A2 review <script>literal</script>'), step(3, 'succeeded', 'S3 final plan')] };
const posts = () => requests.filter(r => r.method === 'POST');
const submit = get('team-work-submit'), form = get('team-work-form'), consent = get('team-work-consent');
const open = get('open-team-work'), description = get('team-work-description');
const route = get('team-work-route'), status = get('team-work-summary-status'), results = get('team-work-results');

enqueueList([], { available: false, reason: 'No bindings', busy: false });
vm.runInContext(source, context);
await tick();
assert.equal(posts().length, 0, 'Never launch a provider on startup');
assert.equal(submit.disabled, true);
enqueueList([]);
await open.trigger('click'); await tick();
assert.equal(submit.disabled, true, 'Explicit task and consent required');
description.value = running.description;
description.trigger('input'); assert.equal(submit.disabled, true);
consent.checked = true; consent.trigger('change'); assert.equal(submit.disabled, false);
const delayed = defer(), submission = form.trigger('submit');
assert.equal(posts().length, 1);
assert.equal(posts()[0].path, '/api/team-work');
assert.deepEqual(JSON.parse(posts()[0].body), { clientId: idsForRuns[0], title: running.title, description: running.description });
assert.equal(get('team-work-form-dialog').open, false, 'User sees scene while workflow runs');
assert.equal(submit.disabled, true);
assert.match(status.textContent, /Ожидаем подтверждения/);
await form.trigger('submit'); assert.equal(posts().length, 1);
enqueueList([running], { ...ready, busy: true });
await context.refreshTeamWork();
assert.ok(route.children[0].className.includes('succeeded'));
assert.ok(route.children[1].className.includes('running'));
assert.ok(route.children[2].className.includes('not_started'));
assert.equal(submit.disabled, true);
enqueueList([completed]);
delayed.resolve(reply(completed)); await submission;
assert.match(status.textContent, /План готов/);
assert.match(status.textContent, /ожидает Китти/);
assert.equal(polls, 1);
assert.equal(posts().length, 1);
enqueueList([completed]);
context.openTeamWorkDetail(workId); await tick();
assert.ok(results.textContent.includes('S1 proposal'));
assert.ok(results.textContent.includes('A2 review <script>literal</script>'));
assert.ok(results.textContent.includes('S3 final plan'));
assert.ok(results.textContent.includes('Следующий этап · Китти (PO)'));
assert.ok(results.textContent.includes('Приёмка ещё не выполнена'));
assert.equal(get('team-work-history').value, workId);
context.mode = 'offline';
const before = requests.length;
await context.refreshTeamWork();
assert.equal(requests.length, before); assert.equal(submit.disabled, true);
context.mode = 'live';
enqueueList([completed]); await open.trigger('click'); await tick();
description.value = 'Second request'; consent.checked = true; consent.trigger('change');
assert.equal(submit.disabled, false);
const failure = defer(), second = form.trigger('submit');
enqueueList([completed]);
failure.reject(new Error('network unknown')); await second;
assert.equal(posts().length, 2, 'Unknown POST outcome is never automatically retried');
assert.equal(consent.checked, false);
assert.equal(submit.disabled, true, 'Consent must be explicit each time');
assert.equal(pendingReplies.length, 0);
console.log('PASS team-work UI: actual-state route, consent + binding, one bounded POST, progress while POST runs, safe results, offline rejection, no retry.');
