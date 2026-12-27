import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const source = await readFile(new URL('../engineering-task-bind.js', import.meta.url), 'utf8');
const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
const app = await readFile(new URL('../app.js', import.meta.url), 'utf8');
assert.match(html, /src="engineering-task-bind\.js"/);
assert.match(app, /renderEngineeringTaskBind\(card,task\)/);
assert.doesNotMatch(source, /\b(?:innerHTML|localStorage|sessionStorage|eval)\b/);
class Element {
  constructor(tag) { this.tag = tag; this.children = []; this.listeners = {}; this.open = false; this.value = ''; this.disabled = false; }
  append(...nodes) { this.children.push(...nodes); }
  replaceChildren(...nodes) { this.children = nodes; this.value = nodes[0]?.value || ''; }
  addEventListener(event, fn) { this.listeners[event] = fn; }
  setAttribute() {}
  showModal() { this.open = true; }
  close() { this.open = false; this.listeners.close?.(); }
}
const body = new Element('body');
const replies = [], requests = [];
let polls = 0;
const ctx = vm.createContext({ mode: 'live', document: { body, createElement: tag => new Element(tag) },
  AbortSignal: { timeout: x => x }, getAgent: id => ({ role: id === 'victor' ? 'Developer' : 'Product Owner' }),
  poll: async () => { polls++; }, fetch: async (url, options) => {
    requests.push({ url, options }); assert(replies.length, 'Unexpected API call');
    const reply = await replies.shift(); return { ok: reply.status === 200, status: reply.status, json: async () => reply.body };
  } });
vm.runInContext(source, ctx);
const task = { id: 'b'.repeat(32), status: 'backlog', title: 'Original', description: 'Scope', assigneeId: 'victor', updatedAt: '2026-12-27T10:00:00Z' };
ctx.task = task;
const card = new Element('article'); ctx.card = card;
vm.runInContext('renderEngineeringTaskBind(card, {...task, assigneeId:"kitty"}); renderEngineeringTaskBind(card, {...task, status:"in_progress"}); renderEngineeringTaskBind(card, {...task, projectId:"a"});', ctx);
assert.equal(card.children.length, 0);
vm.runInContext('renderEngineeringTaskBind(card, task)', ctx);
assert.equal(card.children.length, 1);
const open = () => vm.runInContext('engineeringBacklogBind.open(task)', ctx);
const response = (body, status = 200) => ({ body, status });
replies.push(response({ backlogBindingEnabled: false }), response([{ id: 'a', name: 'A' }]));
await open();
const dialog = body.children[0], form = dialog.children[1].children[0];
const [project, title, amendment] = form.children.slice(0, 3).map(field => field.children[0]);
const [, notice, submit] = form.children.slice(3);
assert(submit.disabled); assert.match(notice.textContent, /недоступна/);
dialog.close();
replies.push(response({ backlogBindingEnabled: true }), response([{ id: 'virtual-office', name: 'Office' }]));
await open();
assert.equal(project.value, 'virtual-office'); assert(submit.disabled);
title.value = 'GitHub rulesets'; amendment.value = 'Owner: GitHub, no containers'; amendment.listeners.input();
assert(!submit.disabled);
let resolve;
replies.push(new Promise(r => { resolve = r; }));
const submitForm = () => form.listeners.submit({ preventDefault() {} });
const first = submitForm(); await submitForm(); // same action still pending, no duplicate
assert.equal(requests.filter(r => r.options.method === 'POST').length, 1);
const post = requests.at(-1);
assert.equal(post.url, `/api/engineering/tasks/${task.id}/bind`);
assert.deepEqual(JSON.parse(post.options.body), { projectId: 'virtual-office', expectedUpdatedAt: task.updatedAt, title: title.value, amendment: amendment.value });
resolve(response({ ...task, title: title.value, projectId: 'virtual-office', workspaceState: 'not_prepared' }));
await first; assert.equal(dialog.open, false); assert.equal(polls, 1);
replies.push(response({ backlogBindingEnabled: true }), response([{ id: 'virtual-office', name: 'Office' }]));
await open(); amendment.value = 'Clarification'; amendment.listeners.input();
replies.push(response({}, 409)); await submitForm();
assert(submit.disabled); assert.match(notice.textContent, /не подтверждён/); await submitForm();
assert.equal(requests.filter(r => r.options.method === 'POST').length, 2);
assert.equal(polls, 2);
console.log('PASS existing backlog binding UI: eligibility, capability, exact explicit POST, duplicate guard, unchanged assignment, unknown outcome/no retry. Mock DOM/HTTP only.');
