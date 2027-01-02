// V8.32 isolated scoped-code acceptance. No production DB/source, actual provider or remote operation.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { createHash, randomUUID } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { DatabaseSync } from 'node:sqlite';
const [baseArg, phase, runArg, fixtureLog, gitExe, backendPid] = process.argv.slice(2);
const base = new URL(baseArg); assert.equal(base.protocol,'http:'); assert.equal(base.hostname,'127.0.0.1'); assert(base.port && base.port!=='5187');
const runsRoot=fs.realpathSync(path.join(path.dirname(fileURLToPath(import.meta.url)),'.runs'));
const run=fs.realpathSync(runArg);assert.equal(path.dirname(run).toLowerCase(),runsRoot.toLowerCase());assert(path.basename(run).startsWith('scoped-code-api-'));
function inside(candidate){const r=path.relative(run,path.resolve(candidate));assert(r&&!path.isAbsolute(r)&&!r.startsWith('..'));return candidate;}
inside(fixtureLog); const src=inside(path.join(run,'source')), dbPath=inside(path.join(run,'office.db')), statePath=inside(path.join(run,'state.json'));
const workRoot=inside(path.join(run,'engineering-workspaces')), paths=['frontend/example.js','frontend/tests/new.mjs'];
const before='export const original = 1;\n', after='export const original = 2;\n', addition='export const fixture = true;\n';
const remote='git@github.com:PlatonovLex/virtual-office.git', runtimes={victor:'codex-cli-victor-v1',foxy:'claude-code-foxy-sonnet-v1'};
const hash=x=>createHash('sha256').update(x).digest('hex'), hex=x=>{assert.match(x,/^[a-f0-9]{32}$/);return x;};
const uuid=()=>randomUUID(), load=()=>JSON.parse(fs.readFileSync(statePath,'utf8')), save=s=>fs.writeFileSync(statePath,JSON.stringify(s,null,2));
const logs=()=>fs.existsSync(fixtureLog)?fs.readFileSync(fixtureLog,'utf8').trim().split('\n').filter(Boolean).map(JSON.parse):[];
function git(dir,...args){inside(dir);return execFileSync(gitExe,['-C',dir,...args],{encoding:'utf8',timeout:20000,windowsHide:true,env:{...process.env,GIT_ALLOW_PROTOCOL:'file',GIT_CONFIG_NOSYSTEM:'1',GIT_CONFIG_GLOBAL:'NUL',GIT_TERMINAL_PROMPT:'0',GIT_OPTIONAL_LOCKS:'0'}}).trim();}
function init(dir){assert.equal(fs.readdirSync(inside(dir)).length,0);git(dir,'init','--template=','-b','main');git(dir,'remote','add','origin',remote);fs.mkdirSync(path.join(dir,'frontend','tests'),{recursive:true});fs.writeFileSync(path.join(dir,paths[0]),before);fs.writeFileSync(path.join(dir,'frontend/tests/keep.mjs'),'// synthetic\n');git(dir,'add','--','frontend');git(dir,'-c','user.name=Scoped Code QA','-c','user.email=qa@example.invalid','-c','commit.gpgsign=false','commit','-m','Synthetic base');assert.equal(git(dir,'status','--porcelain=v1'),'');return git(dir,'rev-parse','HEAD');}
function tree(dir){let r=[];function walk(p){const s=fs.lstatSync(p);assert(!s.isSymbolicLink());if(s.isDirectory())for(const f of fs.readdirSync(p).sort())walk(path.join(p,f));else {assert(s.isFile());r.push([path.relative(dir,p).replaceAll('\\','/'),hash(fs.readFileSync(p))]);}}walk(dir);return r;}
const checkSource=s=>assert.deepEqual(tree(src),s.sourceWitness), ws=t=>inside(path.join(workRoot,hex(t.workspaceId)));
const route=t=>'/api/engineering/tasks/'+hex(t.id), code=t=>route(t)+'/code';
async function call(url,body,status=200,headers={}){const response=await fetch(new URL(url,base),{method:body===undefined?'GET':'POST',redirect:'error',signal:AbortSignal.timeout(300000),headers:{Origin:base.origin,'Sec-Fetch-Site':'same-origin',...(body===undefined?{}:{'Content-Type':'application/json'}),...headers},...(body===undefined?{}:{body:JSON.stringify(body)})});const raw=await response.text();assert.equal(response.status,status,url+': '+raw.slice(0,350));if(url.startsWith('/api/engineering')&&status===200)assert.match(response.headers.get('cache-control')??'',/no-store/i);try{return JSON.parse(raw);}catch{assert(status>=400,'Expected JSON');return null;}}
const get=(u,s=200)=>call(u,undefined,s),post=(u,b,s=200,h)=>call(u,b,s,h);
const propose=(t,b,s=200,h)=>post(code(t)+'/propose',b,s,h),apply=(t,b,s=200,h)=>post(code(t)+'/apply',b,s,h);
const body=t=>({clientId:t.clientId,expectedWorkspaceId:t.workspaceId,paths});
const evidence=c=>({expectedWorkspaceId:c.workspaceId,runId:c.runId,expectedProposalSha256:c.proposalSha256});
function original(t){assert.equal(fs.readFileSync(path.join(ws(t),paths[0]),'utf8'),before);assert(!fs.existsSync(path.join(ws(t),paths[1])));assert.equal(git(ws(t),'status','--porcelain=v1'),'');}
function applied(t,s){assert.equal(fs.readFileSync(path.join(ws(t),paths[0]),'utf8'),after);assert.equal(fs.readFileSync(path.join(ws(t),paths[1]),'utf8'),addition);assert.equal(git(ws(t),'rev-parse','HEAD'),s.commit);assert.deepEqual(git(ws(t),'status','--porcelain=v1').split('\n').map(l=>l.trim()).sort(),['?? frontend/tests/new.mjs','M frontend/example.js'].sort());assert.equal(git(ws(t),'diff','--cached','--name-only'),'');}
if(phase==='source'){
  assert.equal(backendPid,'0');const commit=init(src);save({commit,sourceWitness:tree(src)});console.log('PASS isolated synthetic source fixture.');
}else if(phase==='seed'){
  assert.equal(backendPid,'0');const s=load();checkSource(s);fs.mkdirSync(workRoot);const db=new DatabaseSync(dbPath);try{
    for(const t of s.tasks){t.workspaceId=uuid().replaceAll('-','');const dir=ws(t);fs.mkdirSync(dir);assert.equal(init(dir),s.commit);git(dir,'switch','-c','vo/task-'+t.id);assert.equal(db.prepare("UPDATE engineering_tasks SET state='ready',workspace_id=?,workspace_assignee_id=?,branch=?,base_commit=? WHERE task_id=? AND project_id='virtual-office' AND state='not_prepared'").run(t.workspaceId,t.author,'vo/task-'+t.id,s.commit,t.id).changes,1);}
    assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok');assert.equal(db.prepare('PRAGMA foreign_key_check').all().length,0);
  }finally{db.close();}save(s);console.log('FIXTURE: isolated prepared Git copies and offline ready rows; clone provisioning not exercised.');
}else{
  const health=await get('/api/health');assert.equal(health.build,'V8.32');assert.equal(health.pid,Number(backendPid));const s=load();checkSource(s);
  if(phase==='tasks'){
    assert.equal((await get('/api/engineering/backlog')).cycle,null);
    await post('/api/engineering/backlog',{clientId:uuid(),paths:['backend/File.cs']},400);
    await post('/api/engineering/backlog',{clientId:uuid()},403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});
    await post('/api/engineering/backlog',{clientId:uuid()},409);
    assert.equal((await get('/api/engineering/backlog')).cycle,null);
    assert.equal((await get('/api/engineering/capabilities')).codeEngineering.available,false);
    for(const author of ['victor','foxy']){const slot=author==='victor'?'victor-codex':'foxy-claude';assert.equal((await post('/api/runtime/'+slot+'/bind',{agentId:author})).runtimeId,runtimes[author]);const c=await get('/api/agents/'+author+'/context');await post('/api/agents/'+author+'/context',{expectedRevision:c.revision,kind:'note',text:'PRIVATE-SCOPE-FIXTURE'});}
    s.tasks=[];for(const [author,label] of [['victor','success'],['foxy','success'],['victor','wrong-path'],['foxy','tamper']]){const t=await post('/api/tasks',{title:`Scoped QA [${label}]`,description:'Synthetic scoped code acceptance.',assigneeId:author,priority:'medium',projectId:'virtual-office'},201);s.tasks.push({id:hex(t.id),author,label,clientId:uuid()});}
    const t=s.tasks[0];assert.equal((await get(code(t))).code,null);await propose(t,{...body(t),expectedWorkspaceId:'a'.repeat(32)},409);assert.equal(logs().length,0);save(s);console.log('PASS disabled code capability, both fixed native bindings and no provider calls.');
  }else if(phase==='propose-apply'){
    assert.equal((await get('/api/engineering/capabilities')).codeEngineering.available,true);
    const results=[];for(const t of s.tasks){original(t);await propose(t,{...body(t),paths:['../escape.js']},400);await propose(t,{...body(t),extra:true},400);await propose(t,body(t),403,{Origin:'https://qa.invalid','Sec-Fetch-Site':'cross-site'});await propose(t,body(t),415,{'Content-Type':'text/plain'});assert.equal((await get(code(t))).code,null);
      const c=await propose(t,body(t));assert.equal(c.authorId,t.author);assert.equal(c.reviewerId,t.author==='victor'?'foxy':'victor');assert.equal(c.workspaceId,t.workspaceId);assert.equal(c.status,t.label==='wrong-path'?'blocked':'proposal_ready');assert.equal(c.baselines[0].beforeSha256,hash(before));assert.equal(c.baselines[0].content,before);assert.equal(c.baselines[1].beforeSha256,null);assert.equal(c.baselines[1].content,null);original(t);
      assert.deepEqual(await propose(t,body(t)),c);await propose(t,{...body(t),paths:[...paths].reverse()},409);await propose(t,{...body(t),clientId:uuid()},409);assert.equal(logs().length,results.length+1);
      if(t.label==='wrong-path'){assert.equal(c.changes,null);assert.equal(c.proposalSha256,null);assert.match(c.error,/формата JSON/);results.push(c);continue;}
      assert.equal(c.changes[0].sha256,hash(after));assert.equal(c.changes[1].sha256,hash(addition));assert.equal(c.proposalSha256,hash(JSON.stringify({files:c.baselines,changes:c.changes})));await apply(t,{...evidence(c),expectedProposalSha256:'a'.repeat(64)},409);original(t);
      if(t.label==='tamper')fs.writeFileSync(path.join(ws(t),paths[0]),'// tampered\n');
      const done=await apply(t,evidence(c));assert.equal(done.status,t.label==='tamper'?'blocked':'applied');
      if(t.label==='tamper'){assert.equal(fs.readFileSync(path.join(ws(t),paths[0]),'utf8'),'// tampered\n');assert(!fs.existsSync(path.join(ws(t),paths[1])));}
      else{applied(t,s);assert.deepEqual(await apply(t,evidence(c)),done);assert.equal((await get(route(t))).taskStatus,'in_progress');}
      assert.equal((await get(route(t)+'/document')).document,null);assert.equal((await get(route(t)+'/document/publication')).publication,null);assert.equal(logs().length,results.length+1);results.push(done);
    }
    assert(logs().every(l=>l.safe&&l.verified));assert.deepEqual(logs().map(l=>l.author),s.tasks.map(t=>t.author));checkSource(s);s.results=results;save(s);console.log('PASS both scoped authors, exact context/digests, idempotency, malicious path and tamper rejection; no commit, PR or remote calls.');
  }else if(phase==='restart'){
    for(let i=0;i<s.tasks.length;i++){const t=s.tasks[i],result=s.results[i];assert.deepEqual((await get(code(t))).code,result);assert.deepEqual(await propose(t,body(t)),result);if(result.status==='applied'){assert.deepEqual(await apply(t,evidence(result)),result);applied(t,s);}assert.equal(git(ws(t),'rev-parse','HEAD'),s.commit);}
    assert.equal(logs().length,s.tasks.length);assert.notEqual(logs().find(l=>l.author==='victor').session,logs().find(l=>l.author==='foxy').session);checkSource(s);
    const db=new DatabaseSync(dbPath,{readOnly:true});try{assert.equal(db.prepare("SELECT value FROM settings WHERE key='schema_version'").get().value,'36');assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check,'ok');assert.equal(db.prepare('PRAGMA foreign_key_check').all().length,0);}finally{db.close();}console.log('PASS durable scoped workflow, no duplicate native calls, independent sessions and SQLite V36 integrity.');
  }else throw new Error('Unknown phase');
}
