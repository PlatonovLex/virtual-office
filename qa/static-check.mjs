// Parse/check local frontend source references without pretending to run the UI.
import assert from 'node:assert/strict';
import { readFile, access } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
const root=fileURLToPath(new URL('../',import.meta.url));
const html=await readFile(new URL('../frontend/index.html',import.meta.url),'utf8');
const js=await readFile(new URL('../frontend/app.js',import.meta.url),'utf8');
const ids=[...html.matchAll(/\bid="([^"]+)"/g)].map(m=>m[1]);
assert.equal(ids.length,new Set(ids).size,'Duplicate element IDs');
for(const m of js.matchAll(/\$\('([^']+)'\)/g)) assert(ids.includes(m[1]),`JavaScript references missing element #${m[1]}`);
for(const m of html.matchAll(/(?:src|href)="([^"#]+)"/g)) {
  assert(!/^(?:[a-z]+:|\/\/)/i.test(m[1]),`External asset dependency: ${m[1]}`);
  await access(new URL(`../frontend/${m[1]}`,import.meta.url));
}
for(const name of ['Китти','Сэм','Сквирри','Анна','Стив','Виктор','Фокси','Луис']) assert(js.includes(name),`Missing name ${name}`);
for(const file of ['frontend/app.js','frontend/engineering.js','frontend/engineering-task.js','frontend/team-work.js','qa/engineering-smoke.mjs','qa/workspace-smoke.mjs','preview.mjs','qa/smoke.mjs','qa/context-smoke.mjs','qa/queue-smoke.mjs','qa/runtime-smoke.mjs','qa/claude-smoke.mjs','qa/consultation-smoke.mjs','qa/codex-smoke.mjs','qa/owner-chat-smoke.mjs','qa/frontend-http.mjs','qa/browser-smoke.mjs','qa/static-check.mjs']) {
  const result=spawnSync(process.execPath,['--check',file],{cwd:root,encoding:'utf8'});
  assert.equal(result.status,0,`${file}: ${result.stderr}`);
}
console.log(`PASS asset references, ${ids.length} unique DOM IDs, literal element references, eight name strings and JavaScript syntax checks.`);
console.log('Static source checks only: no visual, interaction, backend or persistence claims.');
