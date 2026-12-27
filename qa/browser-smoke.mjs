#!/usr/bin/env node
// Automated checks of the disconnected static DEMO, not a backend test.
// Uses installed Chrome/Edge via local CDP; no npm packages or external websites.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdir, mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { existsSync, createWriteStream } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../',import.meta.url));
const runs = join(root,'qa','.runs');
await mkdir(runs,{recursive:true});
const run = await mkdtemp(join(runs,'browser-'));
const browserExe = process.env.OFFICE_TEST_BROWSER ?? [
  'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
].find(existsSync);
assert(browserExe && existsSync(browserExe),'No supported installed browser');
const base = 'http://127.0.0.1:4177';
const sleeper = (ms) => new Promise(resolve=>setTimeout(resolve,ms));
const eventually = async (fn,label,timeout=12_000) => {
  const end = Date.now()+timeout; let last;
  do { try { const val = await fn(); if(val) return val; } catch(e) { last=e; } await sleeper(100); } while(Date.now()<end);
  throw new Error(`Timeout: ${label}${last?` (${last.message})`:''}`);
};

class CDP {
  constructor(url) {
    this.socket = new WebSocket(url); this.calls = new Map(); this.id = 0; this.exceptions=[];
    this.ready = new Promise((resolve,reject)=>{
      this.socket.addEventListener('open',resolve,{once:true});
      this.socket.addEventListener('error',reject,{once:true});
    });
    this.socket.addEventListener('message',({data})=>{
      const m = JSON.parse(data);
      if(m.method==='Runtime.exceptionThrown') this.exceptions.push(m.params.exceptionDetails.exception?.description ?? m.params.exceptionDetails.text);
      if(!m.id || !this.calls.has(m.id)) return;
      const c = this.calls.get(m.id); this.calls.delete(m.id); clearTimeout(c.timer);
      if(m.error) c.reject(new Error(m.error.message)); else c.resolve(m.result);
    });
  }
  async send(method,params={}) {
    await this.ready;
    return new Promise((resolve,reject)=>{
      const id=++this.id;
      const timer=setTimeout(()=>{this.calls.delete(id);reject(new Error(`CDP timeout ${method}`));},10_000);
      this.calls.set(id,{resolve,reject,timer}); this.socket.send(JSON.stringify({id,method,params}));
    });
  }
  async eval(expression) {
    const res=await this.send('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true});
    if(res.exceptionDetails) throw new Error(res.exceptionDetails.exception?.description ?? res.exceptionDetails.text);
    return res.result.value;
  }
  async click(selector) {
    const rect=await this.eval(`(()=>{const el=document.querySelector(${JSON.stringify(selector)});if(!el)return null;el.scrollIntoView({block:'center'});const r=el.getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()`);
    assert(rect,`Missing element: ${selector}`);
    await this.at(rect.x,rect.y);
  }
  async at(x,y) {
    await this.send('Input.dispatchMouseEvent',{type:'mousePressed',x,y,button:'left',buttons:1,clickCount:1});
    await this.send('Input.dispatchMouseEvent',{type:'mouseReleased',x,y,button:'left',buttons:0,clickCount:1});
  }
  async canvasAt(x,y) {
    const rect=await this.eval(`(()=>{const c=document.querySelector('#office');c.scrollIntoView({block:'center'});const r=c.getBoundingClientRect();return {x:r.x+${x}*r.width/c.width,y:r.y+${y}*r.height/c.height}})()`);
    await this.at(rect.x,rect.y);
  }
}
const processes=[];
let devtools, browser, preview, passed=0;
const check=(label)=>{passed++; console.log(`PASS ${label}`);};
function start(command,args,label) {
  const p=spawn(command,args,{cwd:root,windowsHide:true,stdio:['ignore','pipe','pipe']});
  p.stdout.pipe(createWriteStream(join(run,`${label}.stdout.log`))); p.stderr.pipe(createWriteStream(join(run,`${label}.stderr.log`))); p.on('error',err=>console.error(err.message)); processes.push(p); return p;
}
try {
  // Never disturb a user-run preview; fail if its port is already reachable.
  let occupied=false;
  try { await fetch(base,{signal:AbortSignal.timeout(600)}); occupied=true; } catch {}
  assert(!occupied,'Port 4177 already in use; stop that preview or choose an isolated test machine.');
  preview=start(process.execPath,['preview.mjs'],'preview');
  await eventually(async()=>{assert.equal(preview.exitCode,null);return (await fetch(base)).ok;},'preview server');
  const apiResponse=await fetch(`${base}/api/office`);
  assert.equal(apiResponse.status,404,'Preview must not emulate real API');
  check('Local static server responds, marks backend API unavailable');
  browser=start(browserExe,[`--user-data-dir=${join(run,'profile')}`,'--headless=new','--remote-debugging-port=0','--no-first-run','--no-default-browser-check','--disable-background-networking','--disable-extensions','--window-size=1440,1000','about:blank'],'browser');
  const marker=join(run,'profile','DevToolsActivePort');
  const port=await eventually(async()=>{assert.equal(browser.exitCode,null);if(!existsSync(marker))return null;return (await readFile(marker,'utf8')).split(/\r?\n/)[0];},'headless browser DevTools port');
  const targets=await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
  const tab=targets.find(t=>t.type==='page'); assert(tab,'No browser page target');
  devtools=new CDP(tab.webSocketDebuggerUrl);
  await devtools.send('Runtime.enable'); await devtools.send('Page.enable');
  await devtools.send('Emulation.setDeviceMetricsOverride',{width:1440,height:1000,deviceScaleFactor:1,mobile:false});
  await devtools.send('Page.navigate',{url:base});
  await eventually(()=>devtools.eval(`document.readyState==='complete' && document.querySelector('#team-list')?.children.length>=8`),'office render and roster');
  const roster=await devtools.eval(`document.querySelector('#team-list').innerText`);
  for(const name of ['Китти','Сэм','Сквирри','Анна','Стив','Виктор','Фокси','Луис']) assert(roster.includes(name),`Missing roster name: ${name}`);
  assert.match(await devtools.eval(`document.querySelector('#connection').innerText`),/demo|демо/i);
  check('All eight named employees rendered; disconnected mode clearly labelled DEMO');
  await devtools.click('#open-team-work');
  await eventually(()=>devtools.eval(`document.querySelector('#team-work-form-dialog').open && document.querySelector('#team-work-submit').disabled`),'Team work is unavailable in disconnected demo');
  assert.match(await devtools.eval(`document.querySelector('#team-work-availability').innerText`),/недоступен|демо/i);
  await devtools.click('#team-work-form-dialog .dialog-close');
  check('Team-work entry point renders, explicitly disables real execution in demo');
  const canvas=await devtools.eval(`(()=>{const c=document.querySelector('#office'); const ctx=c.getContext('2d'); const d=ctx.getImageData(0,0,c.width,c.height).data; const set=new Set();for(let i=0;i<d.length;i+=16)set.add(d[i]+','+d[i+1]+','+d[i+2]+','+d[i+3]);return {colors:set.size,width:c.width,height:c.height};})()`);
  assert(canvas.colors>20 && canvas.width>300 && canvas.height>200,'Empty/invalid office pixel scene');
  const shot=await devtools.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:false});
  await writeFile(join(run,'office.png'),Buffer.from(shot.data,'base64'));
  check('Office canvas renders pixel scene; screenshot captured');
  // Team list supplies an accessible alternative to the canvas hit targets.
  assert(await devtools.eval(`(()=>{const el=[...document.querySelectorAll('#team-list button,#team-list [role=button],#team-list > *')].find(x=>x.innerText.includes('Сэм'));if(!el)return false;el.click();return true;})()`),'Sam roster control missing');
  await eventually(()=>devtools.eval(`document.querySelector('#profile-dialog').open && document.querySelector('#profile').innerText.includes('Сэм')`),'Sam profile');
  const profile=await devtools.eval(`document.querySelector('#profile').innerText`);
  assert.match(profile,/Project Manager|менеджер проекта/i); assert.match(profile,/demo|демо/i);
  check('Sam profile opens with role and demo provider identity');
  await devtools.click('#close-person');
  await devtools.canvasAt(106,145);
  await eventually(()=>devtools.eval(`document.querySelector('#profile').innerText.includes('Китти')`),'Kitty canvas profile');
  check('Clicking the canvas employee opens the corresponding profile');
  await devtools.click('#close-person');
  await devtools.canvasAt(688,80);
  await eventually(()=>devtools.eval(`document.querySelector('#board-dialog').open && document.querySelector('#board-columns').children.length>=4`),'Kanban opens');
  check('Board dialog opens with four task status columns');
  const title=`QA browser smoke ${Date.now()}`;
  await devtools.eval(`(()=>{const f=document.querySelector('#task-form');f.elements.title.value=${JSON.stringify(title)};f.elements.description.value='UI smoke';f.elements.assigneeId.value='victor';f.elements.priority.value='medium';f.requestSubmit();})()`);
  await eventually(()=>devtools.eval(`document.querySelector('#board-columns').innerText.includes(${JSON.stringify(title)})`),'created task visible on board');
  check('New task created through board form in demo mode');
  await devtools.eval(`(()=>{const card=[...document.querySelectorAll('#board-columns .task-card')].find(x=>x.innerText.includes(${JSON.stringify(title)})); const s=card.querySelector('select'); s.value='in_progress';s.dispatchEvent(new Event('change',{bubbles:true}));})()`);
  await eventually(()=>devtools.eval(`document.querySelectorAll('#board-columns .board-column')[1].innerText.includes(${JSON.stringify(title)})`),'task moved to in progress');
  check('Status change moves newly created task to correct Kanban column');
  await devtools.click('#board-dialog .dialog-close');
  await devtools.eval(`[...document.querySelectorAll('#team-list button')].find(x=>x.innerText.includes('Китти')).click()`);
  await devtools.click('#profile-tab-dialogues');
  const chatText=`QA dialogue ${Date.now()}`;
  await devtools.eval(`(()=>{const f=document.querySelector('#profile .chat-form');f.elements.recipient.value='sam';f.elements.message.value=${JSON.stringify(chatText)};f.requestSubmit();})()`);
  await eventually(()=>devtools.eval(`document.querySelector('#profile').innerText.includes(${JSON.stringify(chatText)})`),'message in profile');
  check('Manual demo dialogue sent and visible in employee profile');
  await devtools.click('#close-person');
  const before=await devtools.eval(`document.querySelector('#activity-preview').innerText`);
  await devtools.click('#step');
  await eventually(()=>devtools.eval(`document.querySelector('#activity-preview').innerText!==${JSON.stringify(before)}`),'demo event appears');
  check('Explicit demo step renders a new activity event');
  await devtools.click('#open-activity');
  await eventually(()=>devtools.eval(`document.querySelector('#activity-dialog').open && document.querySelector('#activity-full').innerText.trim().length>0`),'activity opens');
  check('Full activity log opens');
  await devtools.click('#activity-dialog .dialog-close');
  // Reload persistence is browser-local demo persistence only, never SQLite.
  await devtools.send('Page.reload');
  await eventually(()=>devtools.eval(`document.readyState==='complete' && document.querySelector('#team-list')?.children.length>=8`),'office after reload');
  await devtools.click('#open-board');
  await eventually(()=>devtools.eval(`document.querySelector('#board-dialog').open && document.querySelector('#board-columns').innerText.includes(${JSON.stringify(title)})`),'demo task after reload');
  check('Browser-local demo task survives reload (not evidence of SQLite persistence)');
  assert.deepEqual(devtools.exceptions,[],'Unhandled JS exceptions during UI flow');
  check('No uncaught JavaScript exceptions observed');
  console.log(`Result: ${passed} browser checks passed; artifacts: ${run}`);
} catch(e) {
  console.error(`FAIL after ${passed} checks: ${e.message}`); console.error(`Artifacts: ${run}`); process.exitCode=1;
} finally {
  if(devtools) { try { await devtools.send('Browser.close'); } catch {} devtools.socket.close(); }
  for(const p of processes.reverse()) if(p.exitCode===null && !p.killed) p.kill();
}
