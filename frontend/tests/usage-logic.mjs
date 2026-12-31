import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const source = await readFile(new URL('../usage.js', import.meta.url), 'utf8');
const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
const ids = [...source.matchAll(/byId\('([^']+)'\)/g)].map(m => m[1]);
for (const id of ids) assert.equal(html.split('id="' + id + '"').length, 2, id);
assert.match(html, /src="usage\.js"/);
assert.doesNotMatch(source, /innerHTML|insertAdjacentHTML|localStorage|sessionStorage/);

class Element {
  children = []; events = {}; value = ''; open = false; disabled = false; _text = '';
  set textContent(v) { this._text = String(v); this.children = []; }
  get textContent() { return this._text + this.children.map(x => x.textContent).join(' '); }
  append(...xs) { this.children.push(...xs); }
  replaceChildren(...xs) { this._text = ''; this.children = xs; }
  addEventListener(k, f) { this.events[k] = f; }
  showModal() { this.open = true; }
  trigger(k) { this.events[k]?.(); }
}
const nodes = new Map(ids.map(id => [id, new Element()]));
const get = id => nodes.get(id);
const replies = [], calls = [];
const report = (period, rows) => ({ period, rows, timeZone: 'Asia/Tbilisi', from: '2026-12-26T20:00:00Z', to: '2026-12-27T20:00:00Z' });
const row = (agentId, name, counts) => ({ agentId, name, runtimeId: 'claude-code-sonnet-v1', inputTokens: null, outputTokens: null, cacheReadInputTokens: null, cacheWriteInputTokens: null, reasoningOutputTokens: null, ...counts });
const respond = data => ({ ok: true, json: async () => data });
const tick = () => new Promise(resolve => setImmediate(resolve));
const ctx = vm.createContext({ document: { getElementById: get, createElement: () => new Element() }, AbortSignal, Intl,
  fetch: async (path, options) => { calls.push([path, options]); assert.ok(replies.length); return await replies.shift(); } });
get('usage-period').value = 'day';
vm.runInContext(source, ctx);
assert.equal(calls.length, 0, 'No poll while closed');
replies.push(respond(report('day', [row('steve', 'Стив <literal>', { runCount: 2, knownRunCount: 1, totalTokens: 17 }), row('anna', 'Анна', { runCount: 2, knownRunCount: 0, totalTokens: null })])));
get('open-usage').trigger('click'); await tick();
assert.equal(get('usage-total').textContent, '17');
assert.match(get('usage-coverage').textContent, /1 из 4/);
assert.match(get('usage-notice').textContent, /Часть запусков/);
assert.match(get('usage-rows').textContent, /Стив <literal>/);
assert.match(get('usage-rows').textContent, /Нет данных/);
let resolveSlow;
replies.push(new Promise(resolve => { resolveSlow = resolve; }));
get('usage-period').value = 'week'; get('usage-period').trigger('change');
replies.push(respond(report('month', [row('anna', 'Анна', { runCount: 1, knownRunCount: 1, totalTokens: 0 })])));
get('usage-period').value = 'month'; get('usage-period').trigger('change'); await tick();
assert.equal(get('usage-total').textContent, '0', 'Explicit measured zero is not unknown');
resolveSlow(respond(report('week', []))); await tick();
assert.equal(get('usage-total').textContent, '0', 'Late period response cannot replace newer report');
replies.push({ ok: false, status: 503 }); get('usage-refresh').trigger('click'); await tick();
assert.equal(get('usage-total').textContent, '—');
assert.match(get('usage-notice').textContent, /Не удалось/);
assert.equal(get('usage-refresh').disabled, false);
assert.deepEqual(calls.map(x => x[0]), ['/api/usage?period=day', '/api/usage?period=week', '/api/usage?period=month', '/api/usage?period=month']);
assert.ok(calls.every(x => x[1].method == null));
console.log('PASS usage UI: periods, coverage, unknown vs zero, safe text, no closed polling, stale responses and error.');
// Sort: confirmed totalTokens first desc, unknown after, stable for equal values
replies.push(respond(report('month', [
  row('x', 'Alice', { runCount: 1, knownRunCount: 1, totalTokens: 100 }),
  row('y', 'Bob',   { runCount: 1, knownRunCount: 0, totalTokens: null }),
  row('z', 'Carol', { runCount: 1, knownRunCount: 1, totalTokens: 300 }),
  row('w', 'Dave',  { runCount: 1, knownRunCount: 1, totalTokens: 100 }),
  row('v', 'Eve',   { runCount: 1, knownRunCount: 0, totalTokens: null }),
])));
get('usage-refresh').trigger('click'); await tick();
{ const trs = get('usage-rows').children;
  assert.match(trs[0].textContent, /Carol/, 'Carol 300 first');
  assert.match(trs[1].textContent, /Alice/, 'Alice 100 second');
  assert.match(trs[2].textContent, /Dave/, 'Dave 100 third — stable tie');
  assert.match(trs[3].textContent, /Bob/, 'Bob null fourth');
  assert.match(trs[4].textContent, /Eve/, 'Eve null fifth — stable'); }
// Zero totalTokens is known, sorted among known by value; null shown after all known
replies.push(respond(report('month', [
  row('r', 'Ruth',  { runCount: 1, knownRunCount: 0, totalTokens: null }),
  row('p', 'Paul',  { runCount: 1, knownRunCount: 1, totalTokens: 0 }),
  row('q', 'Quinn', { runCount: 1, knownRunCount: 1, totalTokens: 50 }),
])));
get('usage-refresh').trigger('click'); await tick();
{ const trs = get('usage-rows').children;
  assert.match(trs[0].textContent, /Quinn/, 'Quinn 50 before Paul 0');
  assert.match(trs[1].textContent, /Paul/, 'Paul 0 is known, not null');
  assert.match(trs[2].textContent, /Ruth/, 'Ruth null last'); }
console.log('PASS usage UI: sort by totalTokens desc, unknown after known, stable ties, zero is known.');
