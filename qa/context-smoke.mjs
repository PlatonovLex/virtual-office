#!/usr/bin/env node
// Durable employee context API checks. Writes target a disposable SQLite database only.
import assert from 'node:assert/strict';
import { readFile, writeFile } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';

const args = new Map();
for (let i = 2; i < process.argv.length; i++) {
  const flag = process.argv[i];
  if (['--base','--capture','--verify-restart'].includes(flag)) {
    assert(process.argv[i+1] && !process.argv[i+1].startsWith('--'), `Missing value for ${flag}`);
    args.set(flag,process.argv[++i]);
  } else if (flag === '--write') args.set(flag,true);
  else throw new Error(`Unknown argument ${flag}`);
}
assert.equal(Boolean(args.has('--write')), Boolean(args.has('--capture')), '--write and --capture must be supplied together');
assert(!(args.has('--write') && args.has('--verify-restart')),'Use one mode at a time');
const base = new URL(args.get('--base') ?? 'http://127.0.0.1:5187');
assert(['localhost','127.0.0.1','[::1]'].includes(base.hostname),'Local test API only');
let passed = 0;
const check = description => { passed++; console.log(`PASS ${description}`); };

async function rawRequest(method,path,body) {
  const response = await fetch(new URL(path,base), {
    method,signal:AbortSignal.timeout(10_000),
    ...(body===undefined?{}:{headers:{'Content-Type':'application/json'},body:JSON.stringify(body)}),
  });
  const raw=await response.text();
  let data;
  try { data=JSON.parse(raw); } catch { data=raw; }
  return {status:response.status,data};
}
async function request(method,path,body,expected=200) {
  const {status,data}=await rawRequest(method,path,body);
  assert.equal(status,expected,`${method} ${path}: ${JSON.stringify(data)}`);
  return data;
}
const path=id=>`/api/agents/${encodeURIComponent(id)}/context`;
const get=id=>request('GET',path(id));
const append=(id,body,expected=200)=>request('POST',path(id),body,expected);
function validate(context,identity){
  assert.equal(context.agentId,identity.id,'Context agent must match requested employee');
  assert.equal(context.contextId,identity.contextId,'Context must match the stable ID in office projection');
  assert(Number.isSafeInteger(context.revision)&&context.revision>=0,'Context revision must be a nonnegative integer');
  assert(Array.isArray(context.entries));
  const ids=new Set(), revisions=[];
  for(const entry of context.entries){
    assert(typeof entry.id==='string'&&entry.id.length>0&&!ids.has(entry.id),'Unique entry ID required');ids.add(entry.id);
    assert(['note','checkpoint','decision'].includes(entry.kind),`Unknown context kind: ${entry.kind}`);
    assert(typeof entry.text==='string'&&entry.text.trim(),'Nonempty context text required');
    assert(!Number.isNaN(Date.parse(entry.createdAt)),'Valid entry timestamp required');
    assert(['manual','scripted-demo'].includes(entry.origin),`Origin must be explicit: ${entry.origin}`);
    assert(Number.isSafeInteger(entry.revision)&&entry.revision>0&&entry.revision<=context.revision,'Entry revision outside context revision range');
    revisions.push(entry.revision);
  }
  assert.equal(new Set(revisions).size,revisions.length,'Context entry revisions must be unique');
  return context;
}
const entryByText=(c,text)=>c.entries.find(e=>e.text===text);

try {
  const office=await request('GET','/api/office');
  const victorAgent=office.agents.find(a=>a.id==='victor');
  const foxyAgent=office.agents.find(a=>a.id==='foxy');
  assert(victorAgent&&foxyAgent,'Expected two employees');
  let victor=validate(await get('victor'),victorAgent), foxy=validate(await get('foxy'),foxyAgent);
  assert.notEqual(victor.contextId,foxy.contextId,'Employee contexts must have distinct identities');
  check('Context endpoints report stable distinct employee IDs and valid revision metadata');
  if(args.has('--verify-restart')){
    const witness=JSON.parse(await readFile(args.get('--verify-restart'),'utf8'));
    assert.deepEqual(victor,witness.victor,'Victor context changed across restart');
    assert.deepEqual(foxy,witness.foxy,'Foxy context changed across restart');
    check('Both employee contexts, revisions and all entries persisted exactly after restart');
  }else if(args.has('--write')){
    const token=randomUUID();
    const taskId=office.tasks.find(t=>t.assigneeId==='victor')?.id;
    assert(taskId,'Bootstrap fixture should have a Victor task for association test');
    const originalVictor=victor, originalFoxy=foxy;
    const note=`Контекст разработчика — ${token}`;
    victor=validate(await append('victor',{kind:'note',text:note,taskId,expectedRevision:victor.revision}),victorAgent);
    const newNote=entryByText(victor,note);
    assert.equal(victor.revision,originalVictor.revision+1);
    assert.equal(newNote?.kind,'note'); assert.equal(newNote.taskId,taskId); assert.equal(newNote.origin,'manual'); assert.equal(newNote.revision,victor.revision);
    assert.deepEqual(validate(await get('victor'),victorAgent),victor);
    assert.deepEqual(await get('foxy'),originalFoxy,'Appending Victor note mutated Foxy context');
    check('Manual Unicode note, task association, origin and incremented revision are persisted; other employee unchanged');

    const decision=`Решение ревьюера — ${token}`;
    foxy=validate(await append('foxy',{kind:'decision',text:decision,expectedRevision:foxy.revision}),foxyAgent);
    assert.equal(entryByText(foxy,decision)?.kind,'decision');
    assert.equal(foxy.revision,originalFoxy.revision+1);
    assert(!entryByText(foxy,note),'Victor entry leaked into Foxy context');
    assert(!entryByText(await get('victor'),decision),'Foxy entry leaked into Victor context');
    check('Two independent employee contexts retain distinct decisions and revisions');

    const stale=`Застаревшая запись — ${token}`;
    await append('victor',{kind:'checkpoint',text:stale,expectedRevision:originalVictor.revision},409);
    assert.deepEqual(await get('victor'),victor,'Rejected stale append mutated context');
    const badRequests=[
      {kind:'illegal',text:'invalid kind',expectedRevision:victor.revision},
      {kind:'note',text:'   ',expectedRevision:victor.revision},
      {kind:'note',text:'missing revision'},
    ];
    for(const body of badRequests) await append('victor',body,400);
    await append('victor',{kind:'note',text:'unknown task',taskId:randomUUID(),expectedRevision:victor.revision},404);
    await request('GET',path('nonexistent-agent'),undefined,404);
    await append('nonexistent-agent',{kind:'note',text:'unknown agent',expectedRevision:0},404);
    assert.deepEqual(await get('victor'),victor,'Invalid input mutated Victor context');
    assert.deepEqual(await get('foxy'),foxy,'Invalid input mutated Foxy context');
    check('Stale revision, invalid kind, blank text, missing revision, unknown task/agent rejected atomically');

    const revision=victor.revision;
    const textA=`Конкурентная запись A — ${token}`,textB=`Конкурентная запись B — ${token}`;
    const results=await Promise.all([textA,textB].map(text=>rawRequest('POST',path('victor'),{kind:'checkpoint',text,expectedRevision:revision})));
    assert.deepEqual(results.map(r=>r.status).sort(),[200,409],'Exactly one compare-and-swap append must win');
    const after=validate(await get('victor'),victorAgent);
    assert.equal(after.revision,revision+1,'Concurrent stale append must not advance revision twice');
    const winners=[textA,textB].filter(text=>entryByText(after,text));
    assert.equal(winners.length,1,'Exactly one concurrent entry must persist');
    assert.equal(entryByText(after,winners[0]).kind,'checkpoint');
    assert.equal(entryByText(after,winners[0]).origin,'manual');
    assert.deepEqual(await get('foxy'),foxy,'Concurrent writes leaked cross-employee data');
    check('Concurrent same-revision writes admit exactly one checkpoint and preserve context isolation');

    // Explicit demo steps must record an identifiable sender checkpoint, not invented live AI output.
    const allBefore = await Promise.all(office.agents.map(async a=>[a.id,validate(await get(a.id),a)]));
    const prior = new Map(allBefore);
    await request('POST','/api/demo/step',{});
    let demoEntries=0;
    for(const agent of office.agents){
      const next=validate(await get(agent.id),agent);
      const previous=prior.get(agent.id);
      assert(next.revision>=previous.revision,'Demo step regressed employee context revision');
      const priorIds=new Set(previous.entries.map(e=>e.id));
      const added=next.entries.filter(e=>!priorIds.has(e.id));
      for(const entry of added){assert.equal(entry.origin,'scripted-demo');assert.equal(entry.kind,'checkpoint');demoEntries++;}
    }
    assert(demoEntries>0,'Explicit demo step must persist a checkpoint with scripted-demo origin');
    check('Explicit demo action appends clearly labelled scripted-demo checkpoint');
    victor=validate(await get('victor'),victorAgent); foxy=validate(await get('foxy'),foxyAgent);
    await writeFile(args.get('--capture'),JSON.stringify({victor,foxy},null,2)+'\n',{flag:'wx'});
    console.log(`Captured context restart witness: ${args.get('--capture')}`);
  } else console.log('Read-only mode; no append/concurrency/restart tests executed.');
  console.log(`Result: ${passed} context checks passed.`);
}catch(error){console.error(`FAIL after ${passed} context checks: ${error.message}`);if(error.cause)console.error(error.cause.message);process.exitCode=1;}
