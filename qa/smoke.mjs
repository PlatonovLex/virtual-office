#!/usr/bin/env node
// Dependency-free HTTP smoke test for a disposable Virtual Office database.
import assert from 'node:assert/strict';
import { readFile, writeFile } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';

const options = new Map();
for (let i = 2; i < process.argv.length; i++) {
  const flag = process.argv[i];
  if (['--base', '--capture', '--capture-state', '--verify-restart'].includes(flag)) {
    assert(process.argv[i + 1] && !process.argv[i + 1].startsWith('--'), `Missing value for ${flag}`);
    options.set(flag, process.argv[++i]);
  } else if (['--write', '--help'].includes(flag)) options.set(flag, true);
  else throw new Error(`Unknown argument ${flag}`);
}
if (options.has('--help')) {
  console.log('node qa/smoke.mjs [--base http://127.0.0.1:5187] [--write [--capture qa/witness.json] | --capture-state qa/witness.json | --verify-restart qa/witness.json]');
  console.log('Default: read-only. --write: modifies a DISPOSABLE test database; never use against live data.');
  process.exit(0);
}
assert(!options.has('--capture') || options.has('--write'), '--capture requires --write');
assert(!(options.has('--write') && options.has('--verify-restart')), 'Use either --write or --verify-restart');
assert(!(options.has('--capture-state') && (options.has('--write') || options.has('--verify-restart'))),'State capture is read-only and must run separately');
const base = new URL(options.get('--base') ?? 'http://127.0.0.1:5187');
assert(['localhost', '127.0.0.1', '[::1]'].includes(base.hostname), 'Smoke tests intentionally allow localhost only');
const agents = new Map([
  ['kitty','Китти'], ['sam','Сэм'], ['squirry','Сквирри'], ['anna','Анна'],
  ['steve','Стив'], ['victor','Виктор'], ['foxy','Фокси'], ['luis','Луис'],
]);
const agentStatus = new Set(['idle','working','talking','blocked']);
const taskStatus = new Set(['backlog','in_progress','review','done']);
let passed = 0;
const check = (description) => { passed++; console.log(`PASS ${description}`); };
const nonEmpty = (value, label) => assert(typeof value === 'string' && value.trim(), `${label} must be a nonempty string`);
const time = (value, label) => { nonEmpty(value, label); assert(!Number.isNaN(Date.parse(value)), `${label} must be a timestamp`); };

async function request(method, path, body, expected = 200) {
  const response = await fetch(new URL(path, base), {
    method, signal: AbortSignal.timeout(10_000),
    ...(body === undefined ? {} : {headers:{'Content-Type':'application/json'}, body:JSON.stringify(body)}),
  });
  const raw = await response.text();
  if (expected === '4xx') {
    assert(response.status >= 400 && response.status < 500, `${method} ${path}: expected client error, got ${response.status}: ${raw}`);
    return null;
  }
  assert.equal(response.status, expected, `${method} ${path}: ${raw}`);
  try { return JSON.parse(raw); } catch { throw new Error(`${method} ${path}: expected JSON, got ${raw}`); }
}
function assertUnique(records, label) {
  assert(Array.isArray(records), `${label} must be an array`);
  records.forEach(record => nonEmpty(record.id, `${label}.id`));
  assert.equal(new Set(records.map(record => record.id)).size, records.length, `duplicate ${label} IDs`);
}
function validateOffice(o) {
  assert.equal(o.demoMode,true,'Bootstrap backend must identify the scripted adapter as demo');
  nonEmpty(o.runtimeLabel,'office.runtimeLabel');
  for (const key of ['agents','tasks','messages','events']) assertUnique(o[key], key);
  const roster = new Set(o.agents.map(a => a.id));
  for (const [id,name] of agents) assert.equal(o.agents.find(a => a.id === id)?.name, name, `agent ${id} name`);
  const tasks = new Set(o.tasks.map(t => t.id));
  const contexts = new Set();
  for (const a of o.agents) {
    nonEmpty(a.name, 'agent.name'); nonEmpty(a.role, 'agent.role'); nonEmpty(a.provider, 'agent.provider');
    nonEmpty(a.runtimeId,'agent.runtimeId'); nonEmpty(a.contextId,'agent.contextId');
    assert(!contexts.has(a.contextId),'Agent context IDs must be distinct'); contexts.add(a.contextId);
    assert(agentStatus.has(a.status), `Invalid agent status: ${a.status}`);
    assert(Array.isArray(a.skills) && a.skills.length > 0, `Agent ${a.id} has no skills`);
    a.skills.forEach(s => nonEmpty(s, 'agent.skill'));
    if (a.currentTaskId != null) assert(tasks.has(a.currentTaskId), `Agent ${a.id} has missing currentTaskId`);
  }
  for (const t of o.tasks) {
    nonEmpty(t.title, 'task.title'); assert.equal(typeof t.description, 'string');
    nonEmpty(t.priority, 'task.priority'); assert(taskStatus.has(t.status), `Invalid task status: ${t.status}`);
    if (t.assigneeId != null) assert(roster.has(t.assigneeId), `Unknown task assignee ${t.assigneeId}`);
  }
  for (const m of o.messages) {
    assert(roster.has(m.fromAgentId), `Unknown sender ${m.fromAgentId}`);
    assert(roster.has(m.toAgentId), `Unknown recipient ${m.toAgentId}`);
    nonEmpty(m.text, 'message.text'); time(m.createdAt, 'message.createdAt');
    if (m.taskId != null) assert(tasks.has(m.taskId), 'Message refers to nonexistent task');
  }
  for (const e of o.events) {
    nonEmpty(e.type, 'event.type'); time(e.createdAt, 'event.createdAt');
    assert.equal(typeof e.text, 'string', 'event.text');
    if (e.fromAgentId != null) assert(roster.has(e.fromAgentId), `Unknown event actor ${e.fromAgentId}`);
    if (e.toAgentId != null) assert(roster.has(e.toAgentId), `Unknown event target ${e.toAgentId}`);
    if (e.taskId != null) assert(tasks.has(e.taskId), 'Event refers to nonexistent task');
  }
  return o;
}
const office = async () => validateOffice(await request('GET', '/api/office'));
const taskPath = (id) => `/api/tasks/${encodeURIComponent(id)}/status`;
const selectTask = (o,id) => o.tasks.find(t => t.id === id);
const selectMessage = (o,id) => o.messages.find(m => m.id === id);
const binding = (o) => Object.fromEntries(o.agents.map(a=>[a.id,{name:a.name,provider:a.provider,runtimeId:a.runtimeId,contextId:a.contextId}]));
const createWitness = (o, task, message) => ({
  agentBindings:binding(o), task:selectTask(o,task.id), message:selectMessage(o,message.id),
  taskIds:o.tasks.map(t=>t.id), messageIds:o.messages.map(m=>m.id), eventIds:o.events.map(e=>e.id),
});
const containsIds = (expected, actual, label) => {
  const set = new Set(actual.map(x=>x.id));
  for (const id of expected) assert(set.has(id), `${label} lost on restart: ${id}`);
};

try {
  const health = await request('GET','/api/health');
  assert.deepEqual(health,{status:'ok',mode:'demo'});
  check('Healthy local backend explicitly reports demo mode');
  const initial = await office();
  check('GET /api/office returns valid data, expected roster and references');
  check(`Provider binding present for eight expected employees (${[...new Set(initial.agents.map(a=>a.provider))].join(', ')})`);
  if (options.has('--verify-restart')) {
    const w = JSON.parse(await readFile(options.get('--verify-restart'),'utf8'));
    assert.deepEqual(binding(initial), w.agentBindings, 'Agent assignments/providers changed across restart');
    if (Array.isArray(w.tasks) && Array.isArray(w.messages)) {
      assert.deepEqual(initial.tasks,w.tasks,'Tasks changed across restart');
      assert.deepEqual(initial.messages,w.messages,'Messages changed across restart');
    } else {
      assert.deepEqual(selectTask(initial,w.task.id), w.task, 'Task not preserved byte-for-byte as JSON');
      assert.deepEqual(selectMessage(initial,w.message.id), w.message, 'Message not preserved across restart');
    }
    containsIds(w.taskIds,initial.tasks,'Task'); containsIds(w.messageIds,initial.messages,'Message'); containsIds(w.eventIds,initial.events,'Event');
    assert.equal(initial.tasks.length,w.taskIds.length,'Spurious tasks appeared during restart');
    assert.equal(initial.messages.length,w.messageIds.length,'Spurious messages appeared during restart');
    check('Captured SQLite-backed tasks, messages, events and provider identities persisted after restart without duplicate tasks/messages');
  } else if (options.has('--capture-state')) {
    await writeFile(options.get('--capture-state'),JSON.stringify({
      agentBindings:binding(initial),tasks:initial.tasks,messages:initial.messages,
      taskIds:initial.tasks.map(t=>t.id),messageIds:initial.messages.map(m=>m.id),eventIds:initial.events.map(e=>e.id),
    },null,2)+'\n',{flag:'wx'});
    console.log(`Captured all current tasks, messages, event IDs and provider bindings: ${options.get('--capture-state')}`);
  } else if (options.has('--write')) {
    const token = randomUUID();
    const title = `QA smoke — ${token}`;
    const payload = {title, description:'Кириллица «ревью» и UTF-8: тест', assigneeId:'victor', priority:'medium'};
    const task = await request('POST','/api/tasks',payload,201);
    nonEmpty(task.id,'created task.id');
    assert.equal(task.status,'backlog');
    const created = selectTask(await office(),task.id);
    assert.equal(created.title,title); assert.equal(created.description,payload.description); assert.equal(created.assigneeId,'victor');
    await request('POST',taskPath(task.id),{status:'done'},'4xx');
    assert.equal(selectTask(await office(),task.id).status,'backlog');
    check('Create assigned task and retrieve exact Unicode title/description');

    let current;
    for (const status of ['in_progress','review','in_progress','review','done']) {
      current = await request('POST',taskPath(task.id),{status});
      assert.equal(current.status,status);
      assert.equal(selectTask(await office(),task.id).status,status);
    }
    check('Allowed task progression, review rework and completion persist');

    const messagePayload = {fromAgentId:'foxy',toAgentId:'victor',text:`Ревью завершено — ${token}`,taskId:task.id};
    const message = await request('POST','/api/messages',messagePayload,201);
    nonEmpty(message.id,'message.id');
    const updated = await office();
    const savedMessage = selectMessage(updated,message.id);
    for (const [key,value] of Object.entries(messagePayload)) assert.equal(savedMessage[key],value);
    assert(updated.events.some(e=>e.fromAgentId==='foxy'&&e.toAgentId==='victor'&&e.taskId===task.id), 'Expected message event with actor, recipient and task');
    check('Agent conversation preserved with actor/target/task-linked event');

    const beforeInvalid = await office();
    await request('POST',taskPath(task.id),{status:'done'});
    const afterRepeat = await office();
    assert.deepEqual(afterRepeat.tasks,beforeInvalid.tasks,'Repeating status changed the task');
    assert.deepEqual(afterRepeat.events,beforeInvalid.events,'Repeating status duplicated event');
    check('Repeated same status is idempotent');
    await request('POST','/api/tasks',{...payload,assigneeId:'not-an-agent'},'4xx');
    await request('POST','/api/tasks',{...payload,priority:'invalid'},'4xx');
    await request('POST','/api/tasks',{...payload,title:'   '},'4xx');
    await request('POST',taskPath(task.id),{status:'garbage'},'4xx');
    await request('POST',taskPath(task.id),{status:'backlog'},'4xx');
    await request('POST',taskPath(randomUUID()),{status:'in_progress'},'4xx');
    await request('POST','/api/messages',{...messagePayload,fromAgentId:'not-an-agent'},'4xx');
    await request('POST','/api/messages',{...messagePayload,toAgentId:'not-an-agent'},'4xx');
    await request('POST','/api/messages',{...messagePayload,toAgentId:messagePayload.fromAgentId},'4xx');
    await request('POST','/api/messages',{...messagePayload,text:'   '},'4xx');
    await request('POST','/api/messages',{...messagePayload,taskId:randomUUID()},'4xx');
    const afterInvalid = await office();
    assert.deepEqual(afterInvalid.tasks,beforeInvalid.tasks,'Rejected operation changed tasks');
    assert.deepEqual(afterInvalid.messages,beforeInvalid.messages,'Rejected operation changed messages');
    assert.deepEqual(afterInvalid.agents,beforeInvalid.agents,'Rejected operation changed agent state');
    check('Invalid assignment, status, transition, task, sender and recipient rejected without state mutation');

    const beforeDemoIds = new Set(afterInvalid.events.map(e=>e.id));
    await request('POST','/api/demo/step',{});
    const afterDemo = await office();
    assert(afterDemo.events.some(e=>!beforeDemoIds.has(e.id)), 'Demo step must produce an observable event');
    assert.deepEqual(binding(afterDemo),binding(initial),'Demo switched agent provider identity');
    assert.equal(selectTask(afterDemo,task.id).status,'done','Demo modified independently created task');
    check('Explicit demo step creates observable event without switching runtime identity');
    if (options.has('--capture')) {
      await writeFile(options.get('--capture'),JSON.stringify(createWitness(afterDemo,task,message),null,2)+'\n',{flag:'wx'});
      console.log(`Captured restart witness: ${options.get('--capture')}. Restart backend using same DB; then run --verify-restart.`);
    }
  } else console.log('Read-only mode; mutation/restart checks not executed.');
  console.log(`Result: ${passed} checks passed.`);
} catch(error) {
  console.error(`FAIL after ${passed} checks: ${error.message}`);
  if (error.cause) console.error(error.cause.message);
  process.exitCode = 1;
}
