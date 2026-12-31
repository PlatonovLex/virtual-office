// Reads a single reviewed usage.js from stdin. No office API, filesystem, or PR test code.
import vm from 'node:vm';
import assert from 'node:assert/strict';
import { stdin } from 'node:process';
import { text } from 'node:stream/consumers';

class Element {
  children = [];
  handlers = {};
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children = children; }
  addEventListener(name, fn) { this.handlers[name] = fn; }
  showModal() { this.open = true; }
}
const nodes = new Map();
function get(id) {
  if (!nodes.has(id)) nodes.set(id, new Element());
  return nodes.get(id);
}
let report, path;
vm.runInNewContext(await text(stdin), {
  document: { getElementById: get, createElement: () => new Element() }, AbortSignal,
  fetch: async url => { path = url; return { ok: true, json: async () => report }; }
}, { timeout: 1000, contextCodeGeneration: { strings: false, wasm: false } });

const results = [];
for (const [period, tokens, expected, total] of [
  ['day', [null, 0, 6, 9, 6, null], 'DCEBAF', 21],
  ['week', [0, null, 7, 7, null, 10], 'FCDABE', 24],
  ['month', [4, null, 4, null, 0, 3], 'ACFEBD', 11]
]) {
  const rows = tokens.map((n, i) => ({ name: 'ABCDEF'[i], totalTokens: n, runCount: i === 0 ? 2 : 1, knownRunCount: n == null ? 0 : 1 }));
  report = { period, rows, timeZone: 'UTC', from: '2026-12-01', to: '2027-01-01' };
  const initial = JSON.stringify(report);
  get('usage-period').value = period;
  if (period === 'day') get('open-usage').handlers.click();
  else get('usage-period').handlers.change();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(path, '/api/usage?period=' + period);
  const rendered = get('usage-rows').children;
  const order = rendered.map(row => row.children[0].children[0].textContent).join('');
  assert.equal(order, expected);
  for (const [i, row] of rendered.entries()) {
    const input = rows.find(r => r.name === expected[i]);
    assert.equal(row.children[1].children[0].textContent, input.totalTokens == null ? 'Нет данных' : String(input.totalTokens));
    assert.equal(row.children[2].children[0].textContent, input.knownRunCount + ' из ' + input.runCount);
  }
  assert.equal(get('usage-total').textContent, String(total));
  assert.match(get('usage-coverage').textContent, /4 из 7/);
  assert.equal(JSON.stringify(report), initial);
  results.push(period + ' ABCDEF=' + JSON.stringify(tokens) + ' → ' + order + ', сумма ' + total + ', покрытие 4/7');
}
console.log('PASS ' + results.join(' | ') + '. Строки, значения, покрытие по сотрудникам и исходный ответ API сохранены.');
