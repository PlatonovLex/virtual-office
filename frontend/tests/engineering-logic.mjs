// Contract tests for the actual engineering UI; all HTTP and DOM operations are stand-ins.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const code = await readFile(new URL('../engineering.js', import.meta.url), 'utf8');
const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
const ids = ['open-engineering', 'engineering-refresh', 'engineering-notice', 'engineering-projects'];
for (const id of ids) assert.equal([...html.matchAll(new RegExp(`id=["']${id}["']`, 'g'))].length, 1, `Missing or duplicate integration element ${id}`);
assert.match(html, /<script\b[^>]*\bsrc=["'](?:\.\/)?engineering\.js["']/);
assert.doesNotMatch(code, /\b(?:localStorage|sessionStorage|indexedDB|innerHTML|insertAdjacentHTML|eval)\b/, 'No persisted/synthetic results or HTML injection surface');

class MockElement {
  constructor(tag = 'div') {
    this.tagName = tag.toUpperCase(); this.className = ''; this.attributes = new Map();
    this.children = []; this.listeners = new Map(); this.disabled = false; this._text = '';
  }
  set textContent(value) { this._text = String(value); this.children = []; }
  get textContent() { return this._text + this.children.map(child => child.textContent).join(''); }
  set innerHTML(_value) { throw new Error('UI must use textContent and DOM nodes'); }
  append(...nodes) { for (const node of nodes) { assert.ok(node instanceof MockElement); this.children.push(node); } }
  replaceChildren(...nodes) { this.children = []; this._text = ''; this.append(...nodes); }
  setAttribute(key, value) { this.attributes.set(key, value); }
  addEventListener(name, callback) {
    if (!this.listeners.has(name)) this.listeners.set(name, []);
    this.listeners.get(name).push(callback);
  }
  // Intentionally permit delivering events even on disabled/detached elements: this tests
  // the component's own duplicate/stale guards rather than relying on browser behaviour.
  async click() { await Promise.all((this.listeners.get('click') ?? []).map(callback => callback())); }
  query(predicate) { return this.children.flatMap(node => [node, ...node.query(predicate)]).filter(predicate); }
}
const elements = new Map(ids.map(id => [id, new MockElement()]));
const [open, refresh, notice, host] = ids.map(id => elements.get(id));
const pendingReplies = [], requests = [];
const enqueue = response => { pendingReplies.push(response); };
const reply = (status, data) => ({ ok: status >= 200 && status < 300, status, json: async () => structuredClone(data) });
const responseLater = () => {
  let resolve, reject;
  const promise = new Promise((a, b) => { resolve = a; reject = b; });
  enqueue(promise);
  return { resolve, reject };
};
const settle = () => new Promise(resolve => setImmediate(resolve));

const sandbox = vm.createContext({
  console, AbortSignal: { timeout: milliseconds => ({ milliseconds }) },
  document: { getElementById: id => elements.get(id), createElement: tag => new MockElement(tag) },
  fetch: async (path, options = {}) => {
    requests.push({ path, method: options.method ?? 'GET', body: options.body ?? null,
      headers: options.headers ? JSON.parse(JSON.stringify(options.headers)) : null,
      cache: options.cache ?? null, timeout: options.signal?.milliseconds });
    assert.ok(pendingReplies.length > 0, `Unexpected request: ${path}`);
    return await pendingReplies.shift();
  }
});
vm.runInContext(code, sandbox);
assert.equal(requests.length, 0, 'Opening the page itself must not launch any Git check');

const buttons = () => host.query(el => el.tagName === 'BUTTON');
const badges = () => host.query(el => el.className.split(' ').includes('engineering-badge'));
const errors = () => host.query(el => el.className.split(' ').includes('engineering-error'));
const postCount = () => requests.filter(r => r.method === 'POST').length;
const createProject = (id = 'demo-project', name = 'Fixture') => ({ id, name,
  repositoryPath: 'C:\\Fixture', remoteUrl: 'git@github.com:fixture/sample.git', baseBranch: 'main' });
const project = createProject('a/b?# text', '<script>not HTML</script>');
const checked = id => ({ projectId: id, state: 'ready', available: true,
  repositoryRootMatches: true, remoteMatches: true, branch: 'feature/work', head: 'a'.repeat(40),
  isClean: false, message: 'Только локальная проверка.' });

// Empty allowlist states are real API results, not a fictitious repository.
enqueue(reply(200, []));
await open.click(); await settle();
assert.deepEqual(requests.at(-1), { path: '/api/engineering/projects', method: 'GET', body: null, headers: null, cache: 'no-store', timeout: 5000 });
assert.equal(host.children.length, 0);
assert.match(notice.textContent, /Нет\s+настроенных\s+инженерных\s+проектов/i);
assert.equal(refresh.disabled, false);

// Project values are rendered as text. Loading the list still makes no preflight call.
enqueue(reply(200, [project]));
await refresh.click(); await settle();
assert.equal(host.children.length, 1);
assert.equal(buttons().length, 1);
assert.ok(host.textContent.includes(project.name));
assert.ok(host.textContent.includes(project.repositoryPath));
assert.ok(host.textContent.includes(project.remoteUrl));
assert.equal(host.query(el => el.tagName === 'SCRIPT').length, 0);
assert.equal(postCount(), 0);

// User-initiated read-only POST, encoded id, empty JSON payload, disabled while pending.
const p = responseLater(), button = buttons()[0], checking = button.click();
await settle();
assert.equal(button.disabled, true);
assert.equal(postCount(), 1);
assert.deepEqual(requests.at(-1), { path: `/api/engineering/projects/${encodeURIComponent(project.id)}/preflight`,
  method: 'POST', body: '{}', headers: { 'Content-Type': 'application/json' }, cache: null, timeout: 30000 });
await button.click();
assert.equal(postCount(), 1, 'Duplicate click while Git is running must not generate another request');
const ready = checked(project.id);
p.resolve(reply(200, ready));
await checking; await settle();
assert.equal(button.disabled, false);
assert.equal(badges().length, 1);
assert.ok(badges()[0].className.split(' ').includes('good'));
for (const text of [ready.branch, ready.head, ready.message]) assert.ok(host.textContent.includes(text));
assert.match(host.textContent, /Есть\s+изменени/i);
assert.match(host.textContent, /push[^.]*не\s+подтвержд(?:ены|аются)/i, 'Local preflight must not imply successful remote publication');

// Blocked result keeps prior success from being shown; no false readiness.
enqueue(reply(200, { ...ready, state: 'blocked', available: false,
  remoteMatches: false, head: null, isClean: null, message: 'Origin не совпадает.' }));
await button.click(); await settle();
assert.equal(badges().length, 1);
assert.ok(badges()[0].className.split(' ').includes('warn'));
assert.ok(host.textContent.includes('Origin не совпадает.'));
assert.ok(!host.textContent.includes(ready.head));

// Unknown, mismatched, and failed responses are errors, not persisted old checks.
for (const response of [reply(200, { ...ready, projectId: 'wrong-project' }),
  reply(200, { ...ready, state: 'not-a-state' }), reply(503, null)]) {
  enqueue(response);
  const before = postCount(); await button.click(); await settle();
  assert.equal(errors().length, 1); assert.equal(badges().length, 0);
  assert.equal(postCount(), before + 1, 'No automatic retry on failed or ambiguous preflight');
}
const network = responseLater(), failing = button.click();
await settle(); network.reject(new Error('synthetic network failure'));
await failing; await settle();
assert.equal(errors().length, 1); assert.equal(button.disabled, false);

// Stale POST cannot render into the new project list after an explicit refresh.
const delayed = responseLater(), staleButton = buttons()[0], staleCheck = staleButton.click();
await settle();
const newer = createProject('new-project', 'New project');
enqueue(reply(200, [newer]));
await refresh.click(); await settle();
assert.ok(host.textContent.includes(newer.name));
const beforeStaleClick = postCount();
delayed.resolve(reply(200, ready));
await staleCheck; await settle();
await staleButton.click();
assert.equal(postCount(), beforeStaleClick, 'Detached stale card must be inert');
assert.equal(badges().length, 0);
assert.ok(!host.textContent.includes(ready.head));

// Stale list response cannot supersede a more recent list request.
const slowList = responseLater();
await open.click(); await settle();
enqueue(reply(200, [newer]));
await refresh.click(); await settle();
slowList.resolve(reply(200, [project])); await settle();
assert.ok(host.textContent.includes(newer.name));
assert.ok(!host.textContent.includes(project.name));
assert.equal(refresh.disabled, false);

// Empty/error/malformed responses keep the UI honest and do not auto-check or invent a project.
for (const response of [reply(503, null), reply(200, { items: [newer] }), reply(200, [{ id: 'incomplete' }])]) {
  enqueue(response); const before = postCount();
  await refresh.click(); await settle();
  assert.equal(host.children.length, 0);
  assert.match(notice.textContent, /Список\s+проектов\s+недоступен/i);
  assert.equal(refresh.disabled, false);
  assert.equal(postCount(), before);
}
assert.equal(pendingReplies.length, 0);
console.log('PASS engineering UI: explicit read-only check, empty/ready/blocked/errors, encoded id + empty payload, no duplicate/retry, stale list/result guards, safe text, no persistence. Mock HTTP only.');
