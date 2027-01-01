// Disposable schema V9 -> V13 migration and native-fixture usage accounting.
// No live provider or production database is contacted by this suite.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { DatabaseSync } from 'node:sqlite';

const [baseArg, phase, dbArg, claudeLogArg, codexLogArg, pidArg] = process.argv.slice(2);
const base = new URL(baseArg);
assert(base.protocol === 'http:' && base.hostname === '127.0.0.1' && base.port && base.port !== '5187');
assert(base.pathname === '/' && !base.username && !base.password && !base.search && !base.hash);
const runs = fs.realpathSync(path.join(path.dirname(fileURLToPath(import.meta.url)), '.runs'));
function inRuns(p, exists = true) {
  const resolved = exists ? fs.realpathSync(p) : path.join(fs.realpathSync(path.dirname(p)), path.basename(p));
  const relative = path.relative(runs, resolved);
  assert(relative && !path.isAbsolute(relative) && relative !== '..' && !relative.startsWith('..' + path.sep), 'Test data must be disposable');
  return resolved;
}
const db = inRuns(dbArg), claudeLog = inRuns(claudeLogArg, false), codexLog = inRuns(codexLogArg, false);
assert.equal(path.basename(db), 'office.db');
const witnessFile = path.join(path.dirname(db), 'usage-witness.json');
const runtimeIds = { steve:'claude-code-sonnet-v1', anna:'codex-cli-v1', luis:'demo-script-v1' };
const periodNames = ['day','week','month'];
const fields = ['inputTokens','outputTokens','cacheReadInputTokens','cacheWriteInputTokens','reasoningOutputTokens','totalTokens'];
const sqlFields = ['input_tokens','output_tokens','cache_read_input_tokens','cache_write_input_tokens','reasoning_output_tokens','total_tokens'];
const lines = p => fs.existsSync(p) ? fs.readFileSync(p,'utf8').trim().split('\n').filter(Boolean).map(JSON.parse) : [];
const counts = () => [lines(claudeLog).length, lines(codexLog).length];
const save = obj => fs.writeFileSync(witnessFile, JSON.stringify(obj));
const load = () => JSON.parse(fs.readFileSync(witnessFile,'utf8'));
const id = () => randomUUID().replaceAll('-','');
const timestamp = ms => new Date(ms).toISOString().replace(/Z$/,'0000+00:00');
function dates(period, now = Date.now()) {
  const parts = Object.fromEntries(new Intl.DateTimeFormat('en-CA', {
    timeZone:'Asia/Tbilisi', year:'numeric', month:'numeric', day:'numeric'
  }).formatToParts(now).map(p=>[p.type,p.value]));
  const y = Number(parts.year), m = Number(parts.month)-1, d = Number(parts.day);
  // Asia/Tbilisi currently uses UTC+04:00 without DST; use local civil dates for both bounds.
  const midnightUtc = Date.UTC(y,m,d)-4*3600_000;
  const weekday = (new Date(Date.UTC(y,m,d)).getUTCDay()+6)%7;
  if (period === 'day') return [midnightUtc,midnightUtc+86400_000];
  if (period === 'week') return [midnightUtc-weekday*86400_000,midnightUtc+(7-weekday)*86400_000];
  return [Date.UTC(y,m,1)-4*3600_000,Date.UTC(y,m+1,1)-4*3600_000];
}
async function req(route, { method='GET', body, headers={} }={}) {
  const r = await fetch(new URL(route,base), { method, redirect:'error',signal:AbortSignal.timeout(30_000),
    headers:{Origin:base.origin,'Sec-Fetch-Site':'same-origin',...(body===undefined?{}:{'Content-Type':'application/json'}),...headers},
    ...(body===undefined?{}:{body:JSON.stringify(body)}) });
  const raw=await r.text();let value;
  try { value = JSON.parse(raw); } catch { value = null; }
  return {status:r.status,value,raw,cache:r.headers.get('cache-control')};
}
async function get(route, status=200, headers={}) {
  const r = await req(route,{headers});
  assert.equal(r.status,status,`${route}: ${JSON.stringify(r.value)}`);
  if (route.startsWith('/api/usage') && status===200) assert.match(r.cache??'',/\bno-store\b/i);
  return r.value;
}
async function post(route,body,status=200) {
  const r = await req(route,{method:'POST',body});
  assert.equal(r.status,status,`${route}: ${JSON.stringify(r.value)}`);
  return r.value;
}
async function task(agent,title) {
  const t=await post('/api/tasks',{title,description:'Synthetic QA only; no provider access.',assigneeId:agent,priority:'medium'},201);
  return post('/api/work-items',{taskId:t.id});
}
function openDb(readOnly=false) {
  const sql=new DatabaseSync(db,{readOnly,enableForeignKeyConstraints:true});
  sql.exec('PRAGMA busy_timeout=3000');
  return sql;
}
function checkIntegrity(sql) {
  assert.equal(sql.prepare('PRAGMA integrity_check').get().integrity_check,'ok');
  assert.deepEqual(sql.prepare('PRAGMA foreign_key_check').all(),[]);
}
function realRows(sql) {
  return sql.prepare(`SELECT r.id,r.agent_id,r.runtime_id,r.created_at,r.status,${sqlFields.map(x=>'u.'+x).join(',')}
    FROM agent_runs r LEFT JOIN agent_run_usage u ON u.run_id=r.id
    WHERE r.runtime_id<>? AND r.status<>'running' ORDER BY r.id`).all(runtimeIds.luis).map(r=>({...r}));
}
function tokenRow(sql,runId) {
  const row = sql.prepare(`SELECT ${sqlFields.join(',')} FROM agent_run_usage WHERE run_id=?`).get(runId);
  return row ? sqlFields.map(key=>row[key]) : null;
}
function seedRun(sql,{agent,ms,status='succeeded',usage=null}) {
  const t=id(),w=id(),r=id(),created=timestamp(ms),finished=timestamp(ms+1000);
  sql.prepare(`INSERT INTO tasks(id,title,description,status,assignee_id,priority,created_at,updated_at)
    VALUES(?,?,'QA time boundary only','backlog',?,'medium',?,?)`).run(t,`QA boundary ${r}`,agent,created,finished);
  sql.prepare(`INSERT INTO work_items(id,task_id,assignee_id,status,fence,created_at,updated_at)
    VALUES(?,?,?,'completed',1,?,?)`).run(w,t,agent,created,finished);
  sql.prepare(`INSERT INTO agent_runs(id,work_item_id,task_id,agent_id,runtime_id,fence,attempt,status,created_at,finished_at)
    VALUES(?,?,?,?,?,1,1,?,?,?)`).run(r,w,t,agent,runtimeIds[agent],status,created,finished);
  if (usage) sql.prepare(`INSERT INTO agent_run_usage(run_id,${sqlFields.join(',')},recorded_at)
    VALUES(?,?,?,?,?,?,?,?)`).run(r,...usage,timestamp(Date.now()));
  return r;
}
function sums(rows,key) {
  const known=rows.filter(r=>r[key]!==null).map(r=>r[key]);
  return known.length?known.reduce((a,b)=>a+b,0):null;
}
async function checkReport(period, rows, {defaultPeriod=false}={}) {
  const report=await get('/api/usage'+(defaultPeriod?'':'?period='+period));
  assert.equal(report.period,period);
  assert.equal(report.timeZone,'Asia/Tbilisi');
  const [from,to]=dates(period);
  const actualFrom=Date.parse(report.from),actualTo=Date.parse(report.to);
  assert.equal(actualFrom,from,`${period} starts at Tbilisi civil midnight (Monday for weeks)`);
  assert.equal(actualTo,to,`${period} ends at exclusive next civil boundary`);
  assert(Array.isArray(report.rows));
  assert(!report.rows.some(r=>r.runtimeId===runtimeIds.luis), 'DEMO must not be counted as real tokens');
  assert.equal(new Set(report.rows.map(r=>r.agentId+'|'+r.runtimeId)).size,report.rows.length,'Distinct employee/runtime rows');
  const eligible=rows.filter(r=>Date.parse(r.created_at)>=from&&Date.parse(r.created_at)<to);
  for (const [agent,runtimeId] of Object.entries(runtimeIds).filter(([agent])=>agent!=='luis')) {
    const expected=eligible.filter(r=>r.agent_id===agent&&r.runtime_id===runtimeId);
    const row=report.rows.find(r=>r.agentId===agent&&r.runtimeId===runtimeId);
    assert(row,`Missing ${agent}/${period} usage row`);
    assert(typeof row.name==='string'&&row.name.length);
    assert.equal(row.runCount,expected.length,`${agent}/${period} all terminal real attempts`);
    assert.equal(row.knownRunCount,expected.filter(r=>r.total_tokens!==null).length,`${agent}/${period} total coverage`);
    fields.forEach((field,i)=>assert.equal(row[field],sums(expected,sqlFields[i]),`${agent}/${period} ${field} known-only sum`));
  }
  assert(report.rows.every(r=>['steve','anna'].includes(r.agentId)), 'No unbound DEMO employees in real report');
  return report;
}

if (phase==='downgrade-v9') {
  assert.equal(pidArg,'offline');
  const sql=openDb();
  try {
    assert.equal(sql.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value,'35');
    for (const table of ['engineering_document_publications','engineering_document_reviews','engineering_document_runs','agent_run_product_outputs','agent_run_failure_kinds','product_revision_tasks','product_revision_steps','product_revision_rounds','product_workflow_tasks','product_workflow_steps','product_workflows']) {
      assert.equal(sql.prepare(`SELECT COUNT(*) n FROM ${table}`).get().n,0);
      sql.exec(`DROP TABLE ${table}`);
    }
    assert.equal(sql.prepare('SELECT COUNT(*) n FROM agent_run_usage').get().n,0);
    sql.exec("DROP TABLE agent_run_usage; UPDATE settings SET value='9' WHERE key='schema_version'");
    const historical=seedRun(sql,{agent:'steve',ms:Date.now()-2000});
    const baseline={...sql.prepare('SELECT * FROM agent_runs WHERE id=?').get(historical)};
    checkIntegrity(sql);save({historical,baseline});
    console.log('PASS disposable V9 schema reconstructed with a historical real run lacking usage');
  } finally { sql.close(); }
  process.exit(0);
}

if (phase==='seed-boundaries') {
  assert.equal(pidArg,'offline');
  const sql=openDb();
  try {
    // Independently seed exactly before/at/after every range boundary. Different
    // amounts and runtime identities prevent cross-boundary/employee blending.
    const boundaryTimes=[...new Set(periodNames.flatMap(p=>dates(p)))];
    let value=31;
    for(const bound of boundaryTimes) for(const ms of [bound-1000,bound,bound+1000]) {
      seedRun(sql,{agent:'anna',ms,status:'failed',usage:[value,2,4,null,1,value+2]}); value+=17;
    }
    // Explicit zero is known, not unknown. The DEMO row intentionally has usage
    // to prove the report's runtime filter remains authoritative even if a bad
    // future adapter accidentally writes telemetry for simulation.
    seedRun(sql,{agent:'steve',ms:Date.now(),usage:[0,0,0,0,null,0]});
    seedRun(sql,{agent:'luis',ms:Date.now(),usage:[8000,8000,null,null,null,16000]});
    const deltas={};
    for (const period of periodNames) {
      const session=randomUUID(), [start]=dates(period);
      const sample=(offset,n,delta)=>{
        const usage=x=>x===null?null:[x*11,x*5,x*4,null,x*2,x*16];
        const run=seedRun(sql,{agent:'anna',ms:start+offset*1000,usage:usage(n)});
        sql.prepare('UPDATE agent_runs SET session_ref=? WHERE id=?').run(session,run);
        deltas[run]=usage(delta)??sqlFields.map(()=>null);
      };
      sample(-1,8,8);sample(0,10,2);sample(1,10,0);sample(2,1,null);sample(3,4,3);
      sample(4,null,null);sample(5,12,null);sample(6,13,1);
    }
    checkIntegrity(sql);save({...load(),boundaryRows:realRows(sql),deltas});
    console.log('PASS disposable boundary fixture seeded: start included, end excluded, failed billed and zero known');
  } finally { sql.close(); }
  process.exit(0);
}

if (phase==='overflow-seed') {
  assert.equal(pidArg,'offline');
  const sql=openDb();
  try {
    assert.equal(sql.prepare('SELECT COUNT(*) n FROM agent_runs').get().n,0);
    const max=9223372036854775807n;
    seedRun(sql,{agent:'steve',ms:Date.now()-1000,usage:[max,0,null,null,null,max]});
    seedRun(sql,{agent:'steve',ms:Date.now(),usage:[max,0,null,null,null,max]});
    checkIntegrity(sql);
    console.log('PASS seeded two extreme long.MaxValue counters into a separate disposable database');
  } finally { sql.close(); }
  process.exit(0);
}

const health=await get('/api/health');
assert.equal(health.pid,Number(pidArg),'Refuse testing unidentified API');assert.equal(health.status,'ok');
assert.equal(health.build,'V8.31');
assert.equal((await get('/api/runtime')).providers.find(p=>p.id==='codex-cli-victor-v1')?.available,false,'Victor is unavailable in the token fixture');
if(phase==='setup') {
  const initial=counts();
  await post('/api/runtime/claude/bind',{agentId:'steve'});
  await post('/api/runtime/codex/bind',{agentId:'anna'});
  await checkReport('day',[],{defaultPeriod:true});
  assert.deepEqual(counts(),initial);
  console.log('PASS initial report on empty DB; binding and report are read-only with respect to model usage');
} else if(phase==='overflow-setup') {
  assert.equal((await get('/api/usage')).rows.length,0);
  console.log('PASS separate empty overflow database ready');
} else if(phase==='overflow') {
  const before=counts();
  for(const period of periodNames) {
    const r=await req('/api/usage?period='+period);
    assert.equal(r.status,200,'Aggregate larger than Int64 must not fail reporting');
    assert.equal(r.value.rows.length,1);
    assert.equal(r.value.rows[0].runCount,2);assert.equal(r.value.rows[0].knownRunCount,2);
    // Inspect the exact serialized decimal; JS Number would lose precision here.
    assert.match(r.raw,/"totalTokens":18446744073709551614(?=[,}])/);
    assert.match(r.raw,/"inputTokens":18446744073709551614(?=[,}])/);
  }
  assert.deepEqual(counts(),before);
  console.log('PASS exact aggregation > Int64 (raw JSON, no provider calls) for day/week/month');
} else if(phase==='live-fixture') {
  const w=load(),sql=openDb(true);
  try {
    assert.equal(sql.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value,'35');
    assert.deepEqual({...sql.prepare('SELECT * FROM agent_runs WHERE id=?').get(w.historical)},w.baseline);
    assert.equal(tokenRow(sql,w.historical),null,'Do not invent usage for pre-V10 real runs');
    await checkReport('day',realRows(sql),{defaultPeriod:true});
  } finally { sql.close(); }
  const liveBefore=counts();
  const first=await task('steve','[qa-claude-success] Usage QA success');
  const races=await Promise.all([req('/api/runtime/claude/step',{method:'POST',body:{workItemId:first.id}}),req('/api/runtime/claude/step',{method:'POST',body:{workItemId:first.id}})]);
  assert.deepEqual(races.map(x=>x.status).sort(),[200,409]);
  const claude=races.find(x=>x.status===200).value.run;assert.equal(claude.status,'succeeded');
  assert.equal(counts()[0],liveBefore[0]+1,'Duplicate request did not bill twice');
  const codex=(await post('/api/runtime/codex/step',{workItemId:(await task('anna','Usage QA Codex success')).id})).run;
  assert.equal(codex.status,'succeeded');
  const quotaItem=await task('steve','[qa-claude-quota] Usage QA partial quota');
  const quota=(await post('/api/runtime/claude/step',{workItemId:quotaItem.id})).run;assert.equal(quota.status,'quota');
  await post('/api/runtime/claude/step',{workItemId:quotaItem.id},409);
  const budgetItem=await task('steve','[qa-claude-budget] Usage QA budget cutoff');
  const budget=(await post('/api/runtime/claude/step',{workItemId:budgetItem.id})).run;
  assert.equal(budget.status,'budget');
  await post('/api/runtime/claude/step',{workItemId:budgetItem.id},409);
  const emptyBudget=(await post('/api/runtime/claude/step',{workItemId:(await task('steve','[qa-claude-budget-zero] Usage QA budget cutoff unknown amounts')).id})).run;
  assert.equal(emptyBudget.status,'budget');
  const error=(await post('/api/runtime/claude/step',{workItemId:(await task('steve','[qa-claude-error] Usage QA missing usage')).id})).run;
  assert.equal(error.status,'failed');
  const demo=(await post('/api/runtime/step',{workItemId:(await task('luis','Usage QA DEMO exclusion')).id})).run;
  assert.equal(demo.status,'succeeded');
  const settledCounts=counts();
  const dbRead=openDb(true);
  try {
    assert.deepEqual(tokenRow(dbRead,claude.id),[5,2,7,3,null,17]);
    assert.deepEqual(tokenRow(dbRead,codex.id),[11,5,4,null,2,16]);
    assert.deepEqual(tokenRow(dbRead,quota.id),[5,2,null,null,null,null]);
    assert.deepEqual(tokenRow(dbRead,budget.id),[2,1677,0,20405,null,22084]);
    assert.equal(tokenRow(dbRead,emptyBudget.id),null,'All-zero budget-cutoff envelope is not a confirmed zero-token attempt.');
    for(const r of [budget,emptyBudget]) {
      assert.equal(dbRead.prepare('SELECT status FROM agent_runs WHERE id=?').get(r.id).status,'failed');
      assert.equal(dbRead.prepare('SELECT kind FROM agent_run_failure_kinds WHERE run_id=?').get(r.id).kind,'budget');
    }
    assert.equal(dbRead.prepare('SELECT kind FROM agent_run_failure_kinds WHERE run_id=?').get(quota.id),undefined);
    assert.equal(tokenRow(dbRead,error.id),null);
    assert.equal(tokenRow(dbRead,demo.id),null);
    const rows=realRows(dbRead);
    assert.equal(rows.length,7,'one historical plus exactly six new real attempts');
    for(const period of periodNames) await checkReport(period,rows);
    await get('/api/usage?period=year',400);
    await get('/api/usage?period=day',403,{Origin:'https://qa.example.invalid','Sec-Fetch-Site':'cross-site'});
    const day=await checkReport('day',rows);
    assert.deepEqual(await checkReport('day',rows),day,'Repeated GET stable');
    assert.deepEqual(counts(),settledCounts,'Reports neither call nor retry providers');
    checkIntegrity(dbRead);save({...w,fixtureRows:rows,settledCounts});
  } finally { dbRead.close(); }
  console.log('PASS V9 migration: actual synthetic native amounts, quota partial, budget positive tokens preserved, zero cutoff unknown, errors/history unknown, DEMO excluded, duplicate and API guards');
} else if(phase==='restart') {
  const w=load(),sql=openDb(true);
  try {
    assert.deepEqual(realRows(sql),w.boundaryRows,'All usage records and real history survived backend restart unchanged');
    const expected=w.boundaryRows.map(r=>w.deltas[r.id]?
      {...r,...Object.fromEntries(sqlFields.map((name,i)=>[name,w.deltas[r.id][i]]))}:r);
    for(const period of periodNames) await checkReport(period,expected);
    const day=await checkReport('day',expected,{defaultPeriod:true});
    assert.deepEqual(await checkReport('day',expected),day);
    console.log('PASS cumulative Codex across day/week/month boundaries, resets, gaps and zero deltas');
    assert.deepEqual(counts(),w.settledCounts,'Restart/report must not invoke providers');
    checkIntegrity(sql);
  } finally { sql.close(); }
  console.log('PASS day/week/month boundary calculations, historical amounts preserved across restart, known/unknown/zero coverage');
} else assert.fail(`Unexpected phase ${phase}`);
