// Disposable DB + fake Codex/Claude executable only; no external model calls.
import assert from 'node:assert/strict';
import fs from 'node:fs';
const base=new URL(process.argv[2]), log=process.argv[3], claudeLog=process.argv[4], phase=process.argv[5];
assert.equal(base.hostname,'127.0.0.1');assert(base.port&&base.port!=='5187');
async function req(path,body,status=200){
 const r=await fetch(new URL(path,base),{method:body===undefined?'GET':'POST',headers:{Origin:base.origin,'Sec-Fetch-Site':'same-origin',...(body===undefined?{}:{'Content-Type':'application/json'})},...(body===undefined?{}:{body:JSON.stringify(body)}),signal:AbortSignal.timeout(35000)});
 const data=await r.json();assert.equal(r.status,status,JSON.stringify(data));return data;
}
const lines=p=>fs.existsSync(p)?fs.readFileSync(p,'utf8').trim().split('\n').filter(Boolean).map(JSON.parse):[];
const office=()=>req('/api/office');
async function task(assigneeId,title){
 const t=await req('/api/tasks',{title,description:'Synthetic QA only.',assigneeId,priority:'medium'},201);
 return req('/api/work-items',{taskId:t.id});
}
async function liveStep(runtime,w,expected='succeeded'){
 const {run}=await req('/api/runtime/'+runtime+'/step',{workItemId:w.id});assert.equal(run.status,expected);assert.equal(run.sessionRef,null);return run;
}
if(phase==='first'){
 const before=await office(),anna=before.agents.find(a=>a.id==='anna');
 assert.equal(anna.runtimeId,'demo-script-v1');
 await req('/api/runtime/codex/bind',{agentId:'steve'},400);
 const bound=await req('/api/runtime/codex/bind',{agentId:'anna'});
 assert.equal(bound.runtimeId,'codex-cli-v1');assert.equal(bound.contextId,anna.contextId);
 await req('/api/runtime/codex/bind',{agentId:'anna'},409);
 assert.equal(lines(log).length,0,'Binding cannot call model');
 const ctx=await req('/api/agents/anna/context');
 await req('/api/agents/anna/context',{expectedRevision:ctx.revision,kind:'note',text:'ANNA-QA-PRIVATE'});
 const source=await task('steve','[qa-consultation] V6 actual-route fixture');
 await req('/api/runtime/codex/step',{workItemId:source.id},409);
 const r=await liveStep('claude',source);
 const c=(await office()).consultations.find(c=>c.sourceRunId===r.id);assert(c&&c.toAgentId==='anna');
 const approved=await req('/api/consultations/'+c.id+'/approve',{});
 assert.equal(lines(log).length,0,'Approval cannot call model');
 await req('/api/runtime/step',{workItemId:approved.replyWorkItemId},409);
 await req('/api/runtime/claude/step',{workItemId:approved.replyWorkItemId},409);
 const ar=await liveStep('codex',{id:approved.replyWorkItemId});
 const answer=(await office()).consultations.find(x=>x.id===c.id);
 assert.equal(answer.replyOrigin,'codex-cli');assert.equal(answer.replyText,ar.output);assert.equal(answer.status,'answered');
 assert.deepEqual(lines(log).map(x=>[x.safe,x.own,x.other,x.resume,x.consultation]),[[true,true,false,false,true]]);
 const steve=await req('/api/agents/steve/context');
 assert(steve.entries.some(e=>e.origin==='codex-cli'&&e.text.includes('ANNA-QA-ANSWER')));
 const continued=await req('/api/consultations/'+c.id+'/continue',{});assert(continued.continuedAt);
 assert.equal((await req('/api/consultations/'+c.id+'/continue',{})).continuedAt,continued.continuedAt);
 const w=(await req('/api/work-items')).find(w=>w.id===source.id);assert.equal(w.status,'pending');
 assert.equal(lines(claudeLog).at(-1).annaAnswer,false);
 await liveStep('claude',w);assert.equal(lines(claudeLog).at(-1).annaAnswer,true,'Actual answer passed to Steve continuation');
 console.log('PASS Anna binding, exact recipient, real-route result provenance, explicit original-work continuation, no context cross-leak');
} else {
 const snap=await office();
 assert.equal(snap.agents.find(a=>a.id==='anna').runtimeId,'codex-cli-v1');
 const first=lines(log)[0];assert(first&&!first.resume);
 const w=await task('anna','V6 resumed Anna');
 await liveStep('codex',w);
 const resumed=lines(log).at(-1);assert.equal(resumed.thread,first.thread);assert(resumed.resume&&resumed.own&&!resumed.other);
 const quota=await task('anna','ANNA-QA-QUOTA');
 await liveStep('codex',quota,'quota');
 assert.equal((await req('/api/work-items')).find(w=>w.id===quota.id).status,'blocked');
 assert.equal((await req('/api/runtime')).runs.filter(r=>r.runtimeId==='codex-cli-v1'&&r.sessionRef!==null).length,0);
 console.log('PASS Anna native session resume after restart, quota blocks without fallback, public session handles redacted');
}
