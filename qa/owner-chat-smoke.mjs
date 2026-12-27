// Never targets the persistent office or a real AI. The launcher uses disposable CLI fixtures.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import {randomUUID} from 'node:crypto';
const base=new URL(process.argv[2]),codexLog=process.argv[3],claudeLog=process.argv[4],phase=process.argv[5];
assert.equal(base.hostname,'127.0.0.1');assert(base.port&&base.port!=='5187');
async function req(path,body,status=200){
 const r=await fetch(new URL(path,base),{method:body===undefined?'GET':'POST',headers:{Origin:base.origin,'Sec-Fetch-Site':'same-origin',...(body===undefined?{}:{'Content-Type':'application/json'})},...(body===undefined?{}:{body:JSON.stringify(body)}),signal:AbortSignal.timeout(35000)});
 const data=await r.json();assert.equal(r.status,status,JSON.stringify(data));return data;
}
const count=p=>fs.existsSync(p)?fs.readFileSync(p,'utf8').trim().split('\n').filter(Boolean).length:0;
const office=()=>req('/api/office'),queue=()=>req('/api/work-items');
const chat=(agent,text,clientTurnId=randomUUID(),status=200)=>req('/api/chat/'+agent,{text,clientTurnId},status);
const steveText='[qa-claude-second] Hello Steve. PRIVATE-OWNER-STEVE-91725';
const annaText='Hello Anna. PRIVATE-OWNER-ANNA-91725';
if(phase==='first'){
 const initial=await office(),initialQueue=await queue(),beforeC=count(claudeLog),beforeA=count(codexLog);
 assert.equal(initial.ownerChatTurns.length,0);
 await chat('kitty','hello',randomUUID(),409);
 await chat('steve','hello','bad',400);
 const id=randomUUID(),s=await chat('steve',steveText,id);
 assert.equal(s.status,'succeeded');assert.equal(s.origin,'claude-code');assert(s.reply);assert(s.runId);
 assert.equal(count(claudeLog),beforeC+1);
 assert.deepEqual(await chat('steve',steveText,id),s);assert.equal(count(claudeLog),beforeC+1);
 await chat('steve','different',id,409);
 const a=await chat('anna',annaText);
 assert.equal(a.status,'succeeded');assert.equal(a.origin,'codex-cli');assert(a.reply.includes('ANNA-QA-ANSWER'));
 assert.equal(count(codexLog),beforeA+1);
 const snap=await office();
 assert.equal(snap.ownerChatTurns.length,2);assert.equal(snap.tasks.length,initial.tasks.length);
 assert.equal((await queue()).length,initialQueue.length);
 assert(!snap.tasks.some(t=>t.id===s.taskId||t.id===a.taskId));
 const ctxS=await req('/api/agents/steve/context'),ctxA=await req('/api/agents/anna/context');
 assert(ctxS.entries.some(e=>e.text.includes(steveText)));assert(ctxA.entries.some(e=>e.text.includes(annaText)));
 assert(!ctxS.entries.some(e=>e.text.includes(annaText)));assert(!ctxA.entries.some(e=>e.text.includes(steveText)));
 console.log('PASS direct chat on both fixed AI adapters, exactly one call per message, no board or queue pollution, isolated context.');
}else{
 const snap=await office(),s=snap.ownerChatTurns.find(t=>t.text===steveText),a=snap.ownerChatTurns.find(t=>t.text===annaText);
 assert(s?.reply&&a?.reply);assert.equal(s.status,'succeeded');assert.equal(a.status,'succeeded');
 assert(!snap.tasks.some(t=>t.id===s.taskId||t.id===a.taskId));
 const c=count(claudeLog),d=count(codexLog);
 await chat('steve',steveText,s.id);await chat('anna',annaText,a.id);
 assert.equal(count(claudeLog),c);assert.equal(count(codexLog),d);
 const next=await chat('steve','[qa-claude-second] Continue our conversation');
 assert.equal(next.status,'succeeded');assert.equal(count(claudeLog),c+1);
 assert.equal((await office()).ownerChatTurns.length,3);
 console.log('PASS owner chat history survives restart; duplicate sends never call model; new message resumes existing employee context.');
}
