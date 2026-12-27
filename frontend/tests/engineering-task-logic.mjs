import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const source = await readFile(new URL('../engineering-task.js', import.meta.url), 'utf8');
const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
const app = await readFile(new URL('../app.js', import.meta.url), 'utf8');
const ids = ['task-project', 'engineering-task-dialog', 'engineering-task-subtitle',
  'engineering-task-detail', 'engineering-task-notice', 'engineering-task-refresh', 'engineering-task-prepare'];
for (const id of ids) assert.equal(html.split('id="' + id + '"').length, 2);
assert.match(html, /src="engineering-task\.js"/);
assert.match(app, /!t\.projectId&&!t\.teamWorkId&&!enqueued\.has/);
assert.match(app, /!task\.projectId\|\|s!=="done"/);
assert.doesNotMatch(source, /\b(?:localStorage|sessionStorage|innerHTML|insertAdjacentHTML|eval)\b/);

class Element {
  constructor(tag = 'div') { this.tag = tag; this.children = []; this.listeners = {}; this.disabled = false; this.value = ''; this.open = false; this._text = ''; }
  set textContent(value) { this._text = String(value); this.children = []; }
  get textContent() { return this._text + this.children.map(c => c.textContent).join(' '); }
  append(...items) { this.children.push(...items); }
  replaceChildren(...items) { this._text = ''; this.children = [...items]; this.value = items[0]?.value || ''; }
  addEventListener(kind, callback) { this.listeners[kind] = callback; }
  showModal() { this.open = true; }
  close() { this.open = false; this.listeners.close?.(); }
  click() { return this.listeners.click?.(); }
}
const nodes = new Map(ids.map(id => [id, new Element()]));
const [select, dialog, , details, notice, refresh, prepare] = ids.map(id => nodes.get(id));
const requests = [], replies = [];
const reply = (value, status = 200) => ({ ok: status === 200, status, json: async () => value });
const delayed = () => { let resolve; const result = new Promise(r => resolve = r); replies.push(result); return resolve; };
const settle = () => new Promise(r => setImmediate(r));
let polls = 0;
const context = vm.createContext({
  mode: 'live', document: { getElementById: id => nodes.get(id), createElement: tag => new Element(tag) },
  AbortSignal: { timeout: ms => ms },
  crypto: { randomUUID: () => '4df6f07e-8977-49c7-a3a0-905428e38819' },
  getAgent: id => ({ role: id === 'victor' ? 'Developer' : 'PO' }),
  nameOf: id => id, poll: async () => { polls++; },
  fetch: async (path, options) => {
    requests.push({ path, options }); assert.ok(replies.length, 'Unexpected request ' + path); return await replies.shift();
  }
});
vm.runInContext(source, context);
const id = 'task/a?1';
const task = { taskId: id, projectId: 'fixture', assigneeId: 'victor', taskStatus: 'backlog',
  workspaceState: 'not_prepared', workspaceId: null, workspaceAssigneeId: null, branch: null, baseCommit: null, error: null };
const ready = { ...task, workspaceState: 'ready', workspaceId: 'a'.repeat(32), workspaceAssigneeId: 'victor',
  branch: 'vo/task-test', baseCommit: 'b'.repeat(40) };
const open = async (t, enabled) => {
  replies.push(reply(t), reply({ workspaceCreationEnabled: enabled }));
  await context.openEngineeringTask(t.taskId, 'Task title');
};
const posts = () => requests.filter(r => r.options.method === 'POST');
assert.equal(requests.length, 0);
await context.loadEngineeringTaskProjects(false);
assert.equal(requests.length, 0); assert.equal(select.disabled, true);
replies.push(reply([{ id: 'fixture', name: 'Fixture <not markup>' }]));
await context.loadEngineeringTaskProjects(true);
assert.equal(select.disabled, false); assert.equal(select.children[1].value, 'fixture');
assert.equal(select.children[1].textContent, 'Fixture <not markup>');
select.value = 'fixture';
const projectsResponse = delayed(), projectsLoading = context.loadEngineeringTaskProjects(true);
assert.equal(select.value, 'fixture'); assert.equal(select.disabled, true);
projectsResponse(reply(null, 503)); await projectsLoading;
assert.equal(select.value, 'fixture'); assert.equal(select.children[1].disabled, true);
assert.equal(select.disabled, false);
replies.push(reply([{ id: 'other', name: 'Other project' }]));
await context.loadEngineeringTaskProjects(true);
assert.equal(select.value, 'fixture'); assert.equal(select.children.at(-1).disabled, true);
assert.match(app, /projectField\.selectedOptions\[0\]\?\.disabled/);
await open(task, false);
assert.equal(prepare.disabled, true); await prepare.click(); assert.equal(posts().length, 0);
await open({ ...task, assigneeId: 'kitty' }, true);
assert.equal(prepare.disabled, true);
await open({ ...task, taskStatus: 'review' }, true);
assert.equal(prepare.disabled, true);
await open(task, true);
assert.equal(prepare.disabled, false);
const resolve = delayed(), preparing = prepare.click();
assert.equal(prepare.disabled, true); assert.equal(refresh.disabled, true);
await prepare.click(); assert.equal(posts().length, 1);
assert.equal(posts()[0].path, '/api/engineering/tasks/' + encodeURIComponent(id) + '/workspace');
assert.equal(posts()[0].options.body, '{}');
resolve(reply(ready)); await preparing;
assert.equal(prepare.disabled, true); assert.equal(polls, 1);
assert.ok(details.textContent.includes(ready.baseCommit));
assert.ok(details.textContent.includes(ready.branch));
await open(task, true);
replies.push(reply(null, 503)); await prepare.click();
assert.equal(prepare.disabled, true); assert.match(notice.textContent, /не подтверждён/);
await prepare.click(); assert.equal(posts().length, 2);
replies.push(reply({ ...task, workspaceState: 'blocked', error: 'Safe error' }), reply({ workspaceCreationEnabled: true }));
await refresh.click(); await settle();
assert.equal(prepare.disabled, true); assert.ok(details.textContent.includes('Safe error'));
// A delayed response to task A must not overwrite the state or subtitle of task B.
const older = delayed(); replies.push(reply({ workspaceCreationEnabled: true }));
const olderLoad = context.openEngineeringTask(id, 'Older task');
await open({ ...task, taskId: 'new-task', projectId: 'new-project' }, true);
older(reply(ready)); await olderLoad;
assert.ok(details.textContent.includes('new-project'));
assert.ok(!details.textContent.includes(ready.baseCommit));
dialog.close(); await prepare.click(); assert.equal(posts().length, 2);
assert.equal(replies.length, 0);
console.log('PASS engineering task UI: projects live only, role/status/opt-in gates, explicit one POST, ready/blocked, uncertain outcome, stale GET, safe text.');

// V8.9: separate, owner-authorized proposal and file application, never auto-run from GET.
const docTask = { ...ready, taskId: 'e'.repeat(32), projectId: 'virtual-office', branch: 'vo/task-' + 'e'.repeat(32) };
const cap = { workspaceCreationEnabled: true, documentEngineering: { available: true, busy: false } };
const runId = 'd'.repeat(32), digest = 'c'.repeat(64);
const proposal = { taskId: docTask.taskId, workspaceId: docTask.workspaceId, runId, status: 'proposal_ready',
  path: 'docs/github-publishing-policy.md', proposalSha256: digest, proposalContent: '# Policy\n<not markup>' };
const find = (root, text) => root.tag === 'button' && root.textContent === text ? root : root.children.map(c => find(c, text)).find(Boolean);
const openDoc = async (document, capability = cap, taskView = docTask) => {
  replies.push(reply(taskView), reply(capability), reply({ document }));
  await context.openEngineeringTask(taskView.taskId, 'GitHub policy');
};
dialog.close(); context.mode = 'live';
await openDoc(null, { ...cap, documentEngineering: { available: false, busy: false } });
assert.equal(find(details, 'Поручить Виктору (1 запрос AI)').disabled, true);
const priorPostCount = posts().length;
await openDoc(null);
const propose = find(details, 'Поручить Виктору (1 запрос AI)'); assert(!propose.disabled);
const docReply = delayed();
const proposing = propose.click(); await propose.click();
assert.equal(posts().length, priorPostCount + 1);
assert.equal(posts().at(-1).path, '/api/engineering/tasks/' + docTask.taskId + '/document/propose');
assert.deepEqual(JSON.parse(posts().at(-1).options.body), {clientId:'4df6f07e-8977-49c7-a3a0-905428e38819', expectedWorkspaceId:docTask.workspaceId});
replies.push(reply(docTask), reply(cap), reply({ document: proposal }));
docReply(reply(proposal)); await proposing; await settle();
assert.match(details.textContent, /<not markup>/);
const apply = find(details, 'Создать предложенный файл'); assert(!apply.disabled);
const applied = { ...proposal, status:'applied' };
replies.push(reply(applied), reply({ ...docTask, taskStatus:'review' }), reply(cap), reply({document:applied}));
await apply.click(); await settle();
assert.equal(posts().length, priorPostCount + 2);
assert.deepEqual(JSON.parse(posts().at(-1).options.body), {expectedWorkspaceId:docTask.workspaceId,runId,expectedProposalSha256:digest});
assert.match(details.textContent, /публикация и независимое ревью ещё не выполнены/);
assert.equal(find(details, 'Создать предложенный файл'), undefined);
await openDoc(proposal);
const failing = find(details,'Создать предложенный файл'); replies.push(reply(null,409)); await failing.click(); await settle();
assert.match(notice.textContent, /не подтверждён/); await failing.click(); assert.equal(posts().length,priorPostCount+3);
console.log('PASS engineering document UI: capability, explicit proposal, full safe preview, separate digest-bound apply, zero auto-replay.');
