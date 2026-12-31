// Disposable V8.9 API acceptance; never use real provider, user DB or project .git.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { createHash, randomUUID } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { DatabaseSync } from 'node:sqlite';

const [baseArg, phase, runArg, log, gitExe, pid, fixtureMode, reviewMode] = process.argv.slice(2);
const reviewEnabled=reviewMode==='review';
const base = new URL(baseArg);
assert.equal(base.protocol, 'http:'); assert.equal(base.hostname,'127.0.0.1'); assert(base.port && base.port !== '5187');
const runsRoot = fs.realpathSync(path.join(path.dirname(fileURLToPath(import.meta.url)),'.runs'));
const run = fs.realpathSync(runArg);
function disposable(candidate) { const rel=path.relative(run,path.resolve(candidate)); assert(rel && !path.isAbsolute(rel) && !rel.startsWith('..')); return candidate; }
assert(path.relative(runsRoot,run).startsWith('victor-doc-')); assert.equal(path.dirname(run).toLowerCase(),runsRoot.toLowerCase());
disposable(log); assert(['seeded','native'].includes(fixtureMode));
const dbPath=disposable(path.join(run,'office.db')), source=disposable(path.join(run,'source'));
const statePath=disposable(path.join(run,'state.json')), workspaceRoot=disposable(path.join(run,'engineering-workspaces'));
const docPath='docs/github-publishing-policy.md', victor='codex-cli-victor-v1', remote='git@github.com:PlatonovLex/virtual-office.git';
const hex=id=>{ assert.match(id,/^[a-f0-9]{32}$/); return id; }, uuid=()=>randomUUID(), digest=b=>createHash('sha256').update(b).digest('hex');
const observations=()=>fs.existsSync(log)?fs.readFileSync(log,'utf8').trim().split('\n').filter(Boolean).map(JSON.parse):[];
const reviewLog=disposable(path.join(path.dirname(log),'fixture-log.ndjson'));
const reviewObservations=()=>fs.existsSync(reviewLog)?fs.readFileSync(reviewLog,'utf8').trim().split('\n').filter(Boolean).map(JSON.parse):[];
const reviewTasks=['[qa-review-changes]','[qa-review-malformed]','review-tamper','[qa-review-slow]'];
const load=()=>JSON.parse(fs.readFileSync(statePath,'utf8')), save=s=>fs.writeFileSync(statePath,JSON.stringify(s,null,2));
function git(dir,...args) {
  disposable(dir);
  // No remote transport, user config, credential provider or command shell.
  return execFileSync(gitExe,['-C',dir,...args],{encoding:'utf8',timeout:20000,windowsHide:true,env:{...process.env,GIT_ALLOW_PROTOCOL:'file',GIT_CONFIG_NOSYSTEM:'1',GIT_CONFIG_GLOBAL:'NUL',GIT_TERMINAL_PROMPT:'0',GIT_OPTIONAL_LOCKS:'0'}}).trim();
}
function initRepo(dir) {
  disposable(dir); assert.equal(fs.readdirSync(dir).length,0);
  git(dir,'init','--template=','-b','main');
  git(dir,'remote','add','origin',remote);
  fs.mkdirSync(path.join(dir,'docs'));
  fs.writeFileSync(path.join(dir,'README.md'),'Synthetic project fixture.\n');
  fs.writeFileSync(path.join(dir,'docs','README.md'),'Synthetic policy directory.\n');
  git(dir,'add','--','README.md','docs/README.md');
  git(dir,'-c','user.name=Document QA','-c','user.email=qa@example.invalid','-c','commit.gpgsign=false','commit','-m','Synthetic base');
  assert.equal(git(dir,'status','--porcelain=v1'),'');
  return git(dir,'rev-parse','HEAD');
}
function tree(dir) {
  const rows=[];
  function walk(p) { const stat=fs.lstatSync(p); assert(!stat.isSymbolicLink()); if(stat.isDirectory()){for(const name of fs.readdirSync(p).sort())walk(path.join(p,name));}else{assert(stat.isFile());rows.push([path.relative(dir,p).replaceAll('\\','/'),digest(fs.readFileSync(p))]);}}
  walk(dir); return rows;
}
const worktree=(dir)=>tree(dir).filter(([name])=>!name.startsWith('.git/'));
const ws=(task)=>disposable(path.join(workspaceRoot,hex(task.workspaceId)));
const target=t=>disposable(path.join(ws(t),docPath));
const route=t=>'/api/engineering/tasks/'+hex(t.id);
const document=t=>route(t)+'/document';
async function request(route,body,expected=200,headers={}) {
  const response=await fetch(new URL(route,base),{method:body===undefined?'GET':'POST',redirect:'error',signal:AbortSignal.timeout(125000),headers:{Origin:base.origin,'Sec-Fetch-Site':'same-origin',...(body===undefined?{}:{'Content-Type':'application/json'}),...headers},...(body===undefined?{}:{body:JSON.stringify(body)})});
  const raw=await response.text(); assert.equal(response.status,expected,route+': '+raw.slice(0,500));
  if(route.startsWith('/api/engineering')&&expected===200)assert.match(response.headers.get('cache-control')??'',/no-store/i);
  let data=null;try{data=JSON.parse(raw);}catch{assert(expected>=400,'Expected JSON response');}return data;
}
const get=(r,s=200)=>request(r,undefined,s), post=(r,b,s=200,h)=>request(r,b,s,h);
const inspect=t=>get(route(t)), doc=t=>get(document(t)), propose=(t,b,s=200,h)=>post(document(t)+'/propose',b,s,h), apply=(t,b,s=200,h)=>post(document(t)+'/apply',b,s,h);
const body=t=>({clientId:uuid(),expectedWorkspaceId:t.workspaceId}), evidence=d=>({expectedWorkspaceId:d.workspaceId,runId:d.runId,expectedProposalSha256:d.proposalSha256});
const noWrites=t=>{assert(!fs.existsSync(target(t)));assert.equal(git(ws(t),'status','--porcelain=v1'),'');};
const sameSource=s=>assert.deepEqual(tree(source),s.sourceWitness,'source or its Git metadata changed');
const sameTask=(t,s)=>assert.equal(t.taskStatus,s);
async function newTask(title,assigneeId='victor') {
  const t=await post('/api/tasks',{title:'Synthetic doc '+title,description:'Create a GitHub publishing policy document for synthetic acceptance only.',assigneeId,priority:'medium',projectId:'virtual-office'},201);
  assert.equal(t.status,'backlog');assert.equal(t.workspaceState,'not_prepared');return {id:hex(t.id),title,assigneeId};
}
async function hiddenQueue(t) {
  assert(!(await get('/api/work-items')).some(w=>w.taskId===t.id));
  await post('/api/work-items',{taskId:t.id},409);
}
function checkCleanWorkspace(t,baseCommit) {
  const dir=ws(t);assert.equal(t.workspaceState,'ready');assert.equal(t.workspaceAssigneeId,t.assigneeId);assert.equal(t.branch,'vo/task-'+t.id);
  assert.equal(t.baseCommit,baseCommit);assert.equal(git(dir,'rev-parse','HEAD'),baseCommit);assert.equal(git(dir,'rev-parse','refs/heads/main'),baseCommit);
  assert.equal(git(dir,'symbolic-ref','--short','HEAD'),t.branch);assert.equal(git(dir,'remote','get-url','origin'),remote);assert.equal(git(dir,'status','--porcelain=v1'),'');
}
const denied=['[qa-doc-malformed]','[qa-doc-wrong-path]','[qa-doc-prose]','[qa-doc-duplicate-field]','[qa-doc-oversize]','[qa-doc-tool]','[qa-doc-duplicate]','[qa-doc-failed]'];

if(phase==='source') {
  assert.equal(pid,'0');const commit=initRepo(source);assert.match(commit,/^[a-f0-9]{40,64}$/);save({commit,sourceWitness:tree(source)});
  console.log('PASS independent native synthetic source created; no clone or remote contact.');
} else if(phase==='seed-ready') {
  // Explicit test fixture, not production code or a substitute for workspace clone acceptance.
  assert.equal(pid,'0');assert.equal(fixtureMode,'seeded');const s=load();sameSource(s);
  fs.mkdirSync(workspaceRoot);
  const db=new DatabaseSync(dbPath);try {
    for(const t of s.tasks.filter(t=>t.assigneeId==='victor')) {
      const id=uuid().replaceAll('-',''), dir=path.join(workspaceRoot,id), branch='vo/task-'+t.id;
      fs.mkdirSync(dir);assert.equal(initRepo(dir),s.commit,'independent fixture commit must be byte-identical');git(dir,'switch','-c',branch);
      const result=db.prepare("UPDATE engineering_tasks SET state='ready',workspace_id=?,workspace_assignee_id='victor',branch=?,base_commit=? WHERE task_id=? AND project_id='virtual-office' AND state='not_prepared'").run(id,branch,s.commit,t.id);
      assert.equal(result.changes,1);
    }
    assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok');assert.equal(db.prepare('PRAGMA foreign_key_check').all().length,0);
  }finally{db.close();}
  console.log('FIXTURE: independently committed native Git copies + offline reserved ready rows; provisioning not exercised.');
} else {
  const health=await get('/api/health');assert.equal(health.build,'V8.25');assert.equal(health.pid,Number(pid));
  const s=load();
  if(phase==='disabled') {
    assert.equal((await get('/api/engineering/capabilities')).documentEngineering.available,false);
    assert.equal((await get('/api/engineering/capabilities')).documentReview.available,false);
    assert.equal((await get('/api/engineering/capabilities')).documentPublication.available,false);
    assert.equal((await get('/api/engineering/capabilities')).documentPublication.automatic,false);
    assert.equal((await get('/api/engineering/capabilities')).documentPrReview.available,false);
    assert.equal((await get('/api/engineering/capabilities')).documentPrReview.automatic,false);
    assert.equal((await get('/api/engineering/capabilities')).documentRevision.available,false);
    assert.equal((await get('/api/engineering/capabilities')).documentRevision.automatic,false);
    await post('/api/engineering/pr-review-automation',{enabled:true},409);
    await post('/api/engineering/pr-review-automation',{enabled:true,prNumber:1},400);
    await post('/api/engineering/pr-review-automation',{enabled:true},403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    await post('/api/engineering/pr-review-automation',{enabled:true},415,{'Content-Type':'text/plain'});
    await post('/api/engineering/publication-automation',{enabled:true},409);
    await post('/api/engineering/publication-automation',{enabled:true,remote:'invalid'},400);
    await post('/api/engineering/publication-automation',{enabled:true},403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    await post('/api/engineering/review-automation',{enabled:true},409);
    const t=await newTask('disabled capability');assert.equal((await doc(t)).document,null);
    const retryBody={expectedRunId:'a'.repeat(32),expectedCommit:'b'.repeat(40),prNumber:1};
    const revisionBody={expectedCommit:'b'.repeat(40),expectedReviewId:123};
    const authorRetry={expectedRound:5,expectedRunId:'a'.repeat(32),...revisionBody};
    await post(document(t)+'/revision/retry-author',authorRetry,409);
    await post(document(t)+'/revision/retry-author',{...authorRetry,expectedRound:0},400);
    await post(document(t)+'/revision/retry-author',{...authorRetry,expectedRound:7},400);
    await post(document(t)+'/revision/retry-author',{...authorRetry,expectedRunId:'invalid'},400);
    await post(document(t)+'/revision/retry-author',{...authorRetry,expectedCommit:'bad'},400);
    await post(document(t)+'/revision/retry-author',{...authorRetry,expectedReviewId:0},400);
    await post(document(t)+'/revision/retry-author',{...authorRetry,content:'untrusted'},400);
    await post(document(t)+'/revision/retry-author',authorRetry,403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    await post(document(t)+'/revision',revisionBody,409);
    await post(document(t)+'/revision',{...revisionBody,model:'other'},400);
    await post(document(t)+'/revision',{...revisionBody,expectedReviewId:0},400);
    await post(document(t)+'/revision',{...revisionBody,expectedCommit:'invalid'},400);
    await post(document(t)+'/revision',{...revisionBody,maxRounds:0},400);
    await post(document(t)+'/revision',{...revisionBody,maxRounds:4},400);
    await post(document(t)+'/revision',{...revisionBody,maxRounds:'3'},400);
    await post(document(t)+'/revision',{...revisionBody,maxRounds:3},409);
    await post(document(t)+'/revision',revisionBody,403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    assert.equal((await get(document(t)+'/revision')).revision,null);
    assert.deepEqual((await get(document(t)+'/revision')).history,[]);
    assert.equal((await get(document(t)+'/revision')).campaign,null);
    await post(document(t)+'/pr-review/retry',retryBody,409);
    await post(document(t)+'/pr-review/retry',{...retryBody,model:'other'},400);
    await post(document(t)+'/pr-review/retry',{...retryBody,expectedRunId:'invalid'},400);
    await post(document(t)+'/pr-review/retry',{...retryBody,prNumber:0},400);
    await post(document(t)+'/pr-review/retry',retryBody,403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    assert.equal((await get(document(t)+'/publication')).publication,null);
    assert.equal((await get(document(t)+'/pr-review')).review,null);
    await propose(t,{clientId:uuid(),expectedWorkspaceId:'a'.repeat(32)},409);
    await apply(t,{expectedWorkspaceId:'a'.repeat(32),runId:'b'.repeat(32),expectedProposalSha256:'c'.repeat(64)},409);
    assert.equal(observations().length,0);assert(!fs.existsSync(workspaceRoot));sameSource(s);
    console.log('PASS default opt-out, no task provider or filesystem operation.');
  }else if(phase==='tasks') {
    assert.equal((await get('/api/engineering/capabilities')).documentEngineering.available,true);
    assert.equal((await post('/api/runtime/victor-codex/bind',{agentId:'victor'})).runtimeId,victor);
    if(reviewEnabled) assert.equal((await post('/api/runtime/claude/bind',{agentId:'steve'})).runtimeId,'claude-code-sonnet-v1');
    const c=await get('/api/agents/victor/context');await post('/api/agents/victor/context',{expectedRevision:c.revision,kind:'note',text:'VICTOR-QA-PRIVATE-829'});
    const t=await newTask('unprepared');const b={clientId:uuid(),expectedWorkspaceId:'a'.repeat(32)};
    await propose(t,b,409);await propose(t,{...b,path:docPath},400);await propose(t,{...b,clientId:'invalid'},400);
    await propose(t,{...b,expectedWorkspaceId:'A'.repeat(32)},400);await propose(t,b,403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    await propose(t,b,415,{'Content-Type':'text/plain'});await apply(t,{expectedWorkspaceId:'a'.repeat(32),runId:'b'.repeat(32),expectedProposalSha256:'c'.repeat(64),content:'UNAUTHORIZED'},400);
    assert.equal((await doc(t)).document,null);await hiddenQueue(t);assert.equal(observations().length,0);
    s.tasks=[];for(const title of ['good','stale','conflict','apply-conflict',...denied,...(reviewEnabled?reviewTasks:[])])s.tasks.push(await newTask(title));
    const lead=await newTask('wrong author','steve');await propose(lead,b,409);assert.equal((await doc(lead)).document,null);
    if(fixtureMode==='native') {
      for(const task of s.tasks){const ready=await post(route(task)+'/workspace',{});if(ready.workspaceState!=='ready'){
        console.error('BLOCKED native Git workspace provisioning: '+JSON.stringify({state:ready.workspaceState,error:ready.error})+'; full document acceptance not executed.');
        assert.equal(observations().length,0);sameSource(s);process.exit(3);
      }checkCleanWorkspace({...task,...ready},s.commit);}
    }save(s);sameSource(s);console.log('PASS exact request fields, origin/media guards, unprepared/wrong-assignee checks, no hidden queue or AI invocation.');
  }else if(phase==='propose-apply') {
    for(const t of s.tasks){Object.assign(t,await inspect(t));checkCleanWorkspace(t,s.commit);}
    const by=name=>s.tasks.find(t=>t.title===name), good=by('good'), stale=by('stale'), conflict=by('conflict'), applyConflict=by('apply-conflict');
    const pristine=tree(ws(good)); const goodRequest=body(good);
    await propose(good,{...goodRequest,expectedWorkspaceId:'f'.repeat(32)},409);
    await apply(good,{expectedWorkspaceId:good.workspaceId,runId:'b'.repeat(32),expectedProposalSha256:'c'.repeat(64)},409);
    assert.equal(observations().length,0);const proposal=await propose(good,goodRequest);
    assert.equal(proposal.status,'proposal_ready');assert.equal(proposal.path,docPath);assert.equal(proposal.taskId,good.id);assert.equal(proposal.workspaceId,good.workspaceId);assert(proposal.proposalContent.length>4000);assert.match(proposal.proposalContent,/EXACT-DOC-TAIL\n$/);assert.equal(digest(Buffer.from(proposal.proposalContent)),proposal.proposalSha256);
    assert.deepEqual((await doc(good)).document,proposal);noWrites(good);sameTask(await inspect(good),'in_progress');assert.deepEqual(tree(ws(good)),pristine);sameSource(s);
    assert.equal(observations().length,1);assert.deepEqual(await propose(good,goodRequest),proposal);await propose(good,body(good),409);await hiddenQueue(good);
    await apply(good,{...evidence(proposal),expectedProposalSha256:'0'.repeat(64)},409);await apply(good,{...evidence(proposal),runId:'0'.repeat(32)},409);await apply(good,evidence(proposal),403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});noWrites(good);
    const result=await apply(good,evidence(proposal));assert.equal(result.status,'applied');assert(result.appliedAt);sameTask(await inspect(good),'review');assert.equal(digest(fs.readFileSync(target(good))),proposal.proposalSha256);assert.equal(fs.readFileSync(target(good),'utf8'),proposal.proposalContent);
    const modified=tree(ws(good));assert.deepEqual(modified.filter(([name])=>name!==docPath),pristine,'only approved file may differ');assert.equal(git(ws(good),'status','--porcelain=v1'),'?? '+docPath);sameSource(s);
    assert.deepEqual(await apply(good,evidence(proposal)),result);assert.deepEqual(await propose(good,goodRequest),result);assert.equal(observations().length,1);
    console.log('PASS full >4000-character proposal and SHA-256, no pre-apply write, explicit exact single untracked file, review and replay without provider.');
    const staleFile=path.join(ws(stale),'README.md');fs.appendFileSync(staleFile,'Stale workspace.\n');await propose(stale,body(stale),409);assert.equal((await doc(stale)).document,null);assert(!fs.existsSync(target(stale)));
    fs.writeFileSync(target(conflict),'Already exists; do not overwrite.\n');await propose(conflict,body(conflict),409);assert.equal((await doc(conflict)).document,null);assert.equal(fs.readFileSync(target(conflict),'utf8'),'Already exists; do not overwrite.\n');assert.equal(observations().length,1);
    const conflictProposal=await propose(applyConflict,body(applyConflict));assert.equal(conflictProposal.status,'proposal_ready');fs.writeFileSync(target(applyConflict),'External conflicting content.\n');
    const blocked=await apply(applyConflict,evidence(conflictProposal));assert.equal(blocked.status,'blocked');assert.equal(fs.readFileSync(target(applyConflict),'utf8'),'External conflicting content.\n');sameTask(await inspect(applyConflict),'in_progress');await apply(applyConflict,evidence(conflictProposal),409);
    assert.equal(observations().length,2);console.log('PASS stale worktree and pre/post-proposal target conflicts; no overwrite, no repeat provider.');
    for(const title of denied) {
      const t=by(title), before=tree(ws(t)), count=observations().length, req=body(t);
      const view=await propose(t,req);assert.equal(view.status,'blocked',title+': '+JSON.stringify(view));assert.equal(view.proposalContent,null);assert.equal(view.proposalSha256,null);assert(view.error);assert.deepEqual((await doc(t)).document,view);assert.deepEqual(await propose(t,req),view);assert.equal(observations().length,count+1);
      assert.deepEqual(tree(ws(t)),before);noWrites(t);await hiddenQueue(t);await apply(t,{expectedWorkspaceId:t.workspaceId,runId:view.runId,expectedProposalSha256:'0'.repeat(64)},409);sameTask(await inspect(t),'in_progress');
    }
    const rows=observations();assert.equal(rows.length,2+denied.length);assert(rows.every(r=>r.safe&&r.victor&&r.victorEngineeringDocument&&r.victorPrompt&&!r.victorOwn&&!r.victorOther));assert.equal(new Set(rows.map(r=>r.cwd)).size,1);assert.equal(path.basename(rows[0].cwd),'victor-cwd');assert.deepEqual(fs.readdirSync(path.join(run,'victor-cwd')),[]);
    assert.equal(rows[0].resume,false);assert(rows.slice(1).every(r=>r.resume&&r.thread===rows[0].thread));
    const usage=(await get('/api/usage?period=month')).rows.find(r=>r.agentId==='victor');assert.equal(usage.runtimeId,victor);assert.equal(usage.runCount,rows.length);assert.equal(usage.knownRunCount,rows.length-1);assert.equal(usage.totalTokens,16*(rows.length-1));assert.equal(usage.inputTokens,11*(rows.length-1));assert.equal(usage.outputTokens,5*(rows.length-1));
    const runs=(await get('/api/runtime')).runs.filter(r=>r.agentId==='victor');assert(runs.every(r=>r.sessionRef===null));assert.equal(runs.find(r=>r.id===proposal.runId).status,'succeeded');sameSource(s);
    const db=new DatabaseSync(dbPath,{readOnly:true});try{const stored=db.prepare('SELECT run_id,work_item_id,proposal_content,proposal_sha256 FROM engineering_document_runs WHERE task_id=?').get(good.id);assert.equal(stored.run_id,proposal.runId);assert.equal(stored.proposal_content,proposal.proposalContent);assert.equal(stored.proposal_sha256,proposal.proposalSha256);assert(!((await get('/api/work-items')).some(w=>w.id===stored.work_item_id)));await post('/api/runtime/victor-codex/step',{workItemId:stored.work_item_id},409);}finally{db.close();}
    s.good={task:good,request:goodRequest,result};s.count=rows.length;s.usage=usage;save(s);console.log('PASS malformed/prose/wrong-path/duplicate/oversize/tool/failed output blocks without edit or retry; private prompt, hidden queue and token evidence.');
  }else if(phase==='restart') {
    assert.equal(observations().length,s.count);assert.deepEqual((await doc(s.good.task)).document,s.good.result);assert.deepEqual(await propose(s.good.task,s.good.request),s.good.result);assert.deepEqual(await apply(s.good.task,evidence(s.good.result)),s.good.result);assert.equal(observations().length,s.count);assert.equal(digest(fs.readFileSync(target(s.good.task))),s.good.result.proposalSha256);sameSource(s);
    assert.deepEqual((await get('/api/usage?period=month')).rows.find(r=>r.agentId==='victor'),s.usage);const db=new DatabaseSync(dbPath,{readOnly:true});try{assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok');assert.equal(db.prepare('PRAGMA foreign_key_check').all().length,0);}finally{db.close();}console.log('PASS restart: proposal/apply evidence, exact bytes, replay no AI and SQLite integrity.');
  }else if(phase==='review') {
    assert(reviewEnabled);assert.equal((await get('/api/engineering/capabilities')).documentReview.available,true);
    assert.equal((await get('/api/engineering/capabilities')).documentReview.automatic,false);
    const state=async t=>(await get(document(t)+'/review')).review;
    const cases=[{task:s.good.task,expected:'approved',digest:s.good.result.proposalSha256}];
    for(const title of reviewTasks){const t=s.tasks.find(t=>t.title===title);Object.assign(t,await inspect(t));
      const proposal=await propose(t,body(t));assert.equal(proposal.status,'proposal_ready');assert.equal((await apply(t,evidence(proposal))).status,'applied');
      const expected=title.includes('changes')?'changes_requested':'blocked';cases.push({task:t,expected,digest:proposal.proposalSha256});
      if(title==='review-tamper')fs.appendFileSync(target(t),'Tampered after apply.\n');
    }
    for(const {task} of cases)assert.equal(await state(task),null);
    assert.equal(reviewObservations().length,0,'no model before owner opt-in');
    await post('/api/engineering/review-automation',{enabled:true,agent:'sam'},400);
    await post('/api/engineering/review-automation',{enabled:true},403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    assert.equal((await post('/api/engineering/review-automation',{enabled:true})).automatic,true);
    const started=Date.now();let results, changedDuringReview=false;
    do{
      await new Promise(r=>setTimeout(r,500));
      results=await Promise.all(cases.map(c=>state(c.task)));
      if(!changedDuringReview&&reviewObservations().some(r=>r.reviewFixture==='[qa-review-slow]')){
        assert.equal(results[4].status,'running');fs.appendFileSync(target(cases[4].task),'Modified during active model review.\n');changedDuringReview=true;
      }
    }while(results.some(r=>!r||r.status==='running')&&Date.now()-started<85000);
    assert(changedDuringReview,'must exercise post-review byte verification');
    assert.deepEqual(results.map(r=>r?.status),cases.map(c=>c.expected));
    for(const [i,c] of cases.entries()) {
      const r=results[i];assert.equal(r.taskId,c.task.id);assert.equal(r.documentSha256,c.digest);sameTask(await inspect(c.task),'review');
      if(c.task.title!=='review-tamper'&&c.task.title!=='[qa-review-slow]')assert.equal(digest(fs.readFileSync(target(c.task))),c.digest);
      assert.equal(git(ws(c.task),'status','--porcelain=v1'),'?? '+docPath);
    }
    assert.equal(results[0].decision,'approve');assert.equal(results[1].decision,'changes_requested');assert(results[1].findings.length>0);
    assert.equal(results[3].runId,null,'tampered file must consume no model call');
    assert(results[4].runId,'in-flight tamper consumes one already accepted model run');assert.equal(results[4].decision,null);
    const logs=reviewObservations();assert.equal(logs.length,4);assert(logs.every(r=>r.engineeringReview&&r.reviewShaValid&&r.reviewExactTail&&r.reviewDocLength>4000));
    const runs=(await get('/api/runtime')).runs.filter(r=>r.agentId==='steve');assert.equal(runs.length,4);assert(runs.every(r=>r.sessionRef===null));
    assert.equal(runs.filter(r=>r.status==='succeeded').length,2);
    assert.equal((await post('/api/engineering/review-automation',{enabled:true})).automatic,true);
    await new Promise(r=>setTimeout(r,3500));assert.equal(reviewObservations().length,4);
    sameSource(s);s.reviewCases=cases;s.reviewResults=results;save(s);
    console.log('PASS auto hand-off consent, real verified file, independent verdict, changes requested, malformed result, tamper before and during review blocked, no retry or Git mutation.');
  }else if(phase==='review-restart') {
    assert.equal((await get('/api/engineering/capabilities')).documentReview.automatic,true);
    for(const [i,c] of s.reviewCases.entries()) assert.deepEqual((await get(document(c.task)+'/review')).review,s.reviewResults[i]);
    await new Promise(r=>setTimeout(r,3500));assert.equal(reviewObservations().length,4);
    assert.equal((await post('/api/engineering/review-automation',{enabled:false})).automatic,false);sameSource(s);
    const db=new DatabaseSync(dbPath,{readOnly:true});try{assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok');assert.equal(db.prepare('PRAGMA foreign_key_check').all().length,0);}finally{db.close();}
    console.log('PASS automatic review restart, durable consent/verdicts, no new provider invocation, explicit disable and SQLite integrity.');
  }else throw new Error('Unknown phase '+phase);
}
